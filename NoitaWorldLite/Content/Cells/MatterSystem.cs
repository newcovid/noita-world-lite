using NoitaWorld.Core;
using NoitaWorld.Content.Diagnostics;
using NW = NoitaWorld.Content.World;
using System;
using System.IO;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.ObjectData;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Hosts the Noita matter layer in the Terraria world: one <see cref="CellWorld"/> per world (1 cell = 1 Noita
/// pixel), stepped once per update after the world, its events applied to Terraria under the fusion rules (1.5):
/// chemistry turns tiles into cells and never drops their item (ores and gems drop the item and leave no cells),
/// burnable tiles catch fire as matter, resting cheap matter crystallizes back into tiles, resting Noita water /
/// lava goes back to Terraria's liquids. Saved with the world. Runs in single player and on the server; clients
/// render committed projections.
/// </summary>
public sealed partial class MatterSystem : ModSystem
{
	internal static NoitaMaterials BaseRules { get; private set; }
	internal static IReadOnlyDictionary<uint, ushort> BodyImagePalette { get; private set; }
	public static NoitaMaterials Rules => World?.Rules ?? Multiplayer.NetworkFungalProfiles.ClientRules ?? BaseRules;
	private static readonly MatterWorldState State = new();
	internal static PhysicalRain Rain { get; } = new();
	public static CellWorld World { get => Multiplayer.TerrainPrediction.SimulationMatter ?? State.World; private set => State.World = value; }
	public static double LastStepMs { get => State.LastStepMs; private set => State.LastStepMs = value; }
	public static int LastEvents { get => State.LastEvents; private set => State.LastEvents = value; }
	internal static long LastStepHostUpdate => State.LastStepHostUpdate;

	/// <summary>Chemistry hits on one tile before it gives way (a quarter tile; reactions touch its exposed face).</summary>
	public const int HitsToBreak = WorldScale.TileArea / 4;

	private static ushort[] _tileMaterial = Array.Empty<ushort>();
	private static ushort[] _crystalTile = Array.Empty<ushort>();
	private static readonly Stopwatch Watch = new();
	private static bool _loadingWorld;
	[ThreadStatic] private static bool _dedicatedAutogenLoad;
	[ThreadStatic] private static bool _internalLiquidWrite;
	[ThreadStatic] private static bool _replacingTile;
	[ThreadStatic] private static bool _bypassMatterSandSupport;
	internal static bool ReplacingTile => _replacingTile;
	internal static bool DedicatedAutogenLoad => _dedicatedAutogenLoad;
	internal static void ForgetMatterSupportedFallingTile(int i, int j) => State.MatterSupportedFallingTiles.Remove(new Point(i, j));
	private static bool PreserveLoadedLiquids => _loadingWorld && State.SavedLiquidsRestored && !WorldGen.generatingWorld;

	internal sealed class TileHits
	{
		public int Count, LastFrame;
		public bool Ignite;
		public int? SpreadHeat;
		public byte SourceFlags;
		public CellCastSource Cause;
		public readonly Dictionary<ushort, int> Products = new();
		private List<(CellEvent Event, CellCastSource Source, int Frame)> _private;
		internal void Add(CellEvent e, CellCastSource source, int frame, bool remember)
		{
			if (remember) (_private ??= new()).Add((e, source, frame));
			SourceFlags |= e.SourceFlags;
			Cause = CellCastSource.Join(Cause, source);
			Count++;
			LastFrame = frame;
			if (e.Kind == CellEventKind.SolidIgnited || e.S == "ignite") {
				Ignite = true;
				if (e.Kind == CellEventKind.SolidIgnited) SpreadHeat ??= e.B;
			}
			else Products[(ushort)e.A] = Products.GetValueOrDefault((ushort)e.A) + 1;
		}
		internal bool Reject(IReadOnlySet<CastEventKey> rejected)
		{
			if (_private == null || Cause?.Intersects(rejected) != true) return false;
			_private.RemoveAll(item => item.Source?.Intersects(rejected) == true);
			Count = LastFrame = 0; Ignite = false; SpreadHeat = null; SourceFlags = 0; Cause = null; Products.Clear();
			foreach (var item in _private) Add(item.Event, item.Source, item.Frame, remember: false);
			return Count == 0;
		}
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CellWorld, HostReactionQueue> PrivateReactions = new();
	private static HostReactionQueue Reactions => Multiplayer.TerrainPrediction.SimulationMatter is { } cells
		? PrivateReactions.GetOrCreateValue(cells) : State.Reactions;
	internal static SpellWorld ReactionWorld => Multiplayer.TerrainPrediction.Simulating ? OwnerCastRuntime.World : TWorld.Instance;
	internal static bool SpawningReactionEntity { get; private set; }
	private const byte SavedMotionFlags = CellChunk.Stuck | CellChunk.Loose | CellChunk.Burning | CellChunk.Spent |
		CellChunk.FallPaused;

	public override void Load()
	{
		NativeTerrainMasks.Load(Mod.GetFileBytes("Data/NativeTerrainMasks.bin"));
		On_WorldGen.KillTile += KillTile;
		On_Liquid.AddWater += AddWater;
		On_Liquid.UpdateLiquid += UpdateLiquid;
		On_Liquid.QuickWater += QuickWater;
		On_NetMessage.sendWater += SendWater;
		On_WorldGen.WaterCheck += WaterCheck;
		On_WorldFile.LoadWorld += LoadWorld;
		On_WorldGen.PlaceTile += PlaceTile;
		On_WorldGen.ReplaceTile += ReplaceTile;
		On_WorldGen.CanPoundTile += CanPoundTile;
		On_WorldGen.SlopeTile += SlopeTile;
		On_WorldGen.PoundTile += PoundTile;
		On_WorldGen.SpawnFallingBlockProjectile += SpawnFallingBlockProjectile;
		On_WorldGen.BlockBelowMakesSandFall += BlockBelowMakesSandFall;
		On_WorldGen.OpenDoor += OpenDoor;
		On_WorldGen.CloseDoor += CloseDoor;
		On_WorldGen.ShiftTrapdoor += ShiftTrapdoor;
		On_WorldGen.ShiftTallGate += ShiftTallGate;
		On_TileObject.Place += PlaceTileObject;
		On_WorldGen.PlaceWall += PlaceWall;
		On_WorldGen.KillWall += KillWall;
		On_WorldGen.ReplaceWall += ReplaceWall;
		On_WorldGen.ConvertWall += ConvertWall;
	}

	public override void Unload()
	{
		On_WorldGen.KillTile -= KillTile;
		On_Liquid.AddWater -= AddWater;
		On_Liquid.UpdateLiquid -= UpdateLiquid;
		On_Liquid.QuickWater -= QuickWater;
		On_NetMessage.sendWater -= SendWater;
		On_WorldGen.WaterCheck -= WaterCheck;
		On_WorldFile.LoadWorld -= LoadWorld;
		On_WorldGen.PlaceTile -= PlaceTile;
		On_WorldGen.ReplaceTile -= ReplaceTile;
		On_WorldGen.CanPoundTile -= CanPoundTile;
		On_WorldGen.SlopeTile -= SlopeTile;
		On_WorldGen.PoundTile -= PoundTile;
		On_WorldGen.SpawnFallingBlockProjectile -= SpawnFallingBlockProjectile;
		On_WorldGen.BlockBelowMakesSandFall -= BlockBelowMakesSandFall;
		On_WorldGen.OpenDoor -= OpenDoor;
		On_WorldGen.CloseDoor -= CloseDoor;
		On_WorldGen.ShiftTrapdoor -= ShiftTrapdoor;
		On_WorldGen.ShiftTallGate -= ShiftTallGate;
		On_TileObject.Place -= PlaceTileObject;
		On_WorldGen.PlaceWall -= PlaceWall;
		On_WorldGen.KillWall -= KillWall;
		On_WorldGen.ReplaceWall -= ReplaceWall;
		On_WorldGen.ConvertWall -= ConvertWall;
		BaseRules = null; BodyImagePalette = null;
		World = null;
		_tableBuilt = false;
		TileClassifier.Declared.Clear();
		TileClassifier.Overridden.Clear();
		TileClassifier.Modded.Clear();
		TileClassifier.Vanilla.Clear();
		TileClassifier.NamedOres.Clear();
		_loadingWorld = false;
	}

	private static void LoadWorld(On_WorldFile.orig_LoadWorld orig, bool cloud)
	{
		_loadingWorld = true;
		_dedicatedAutogenLoad = Main.dedServ && Main.autoGen && !cloud && !File.Exists(Main.worldPathName);
		try { orig(cloud); }
		finally {
			_dedicatedAutogenLoad = false;
			_loadingWorld = false;
		}
	}

	// WorldFile runs these after ModSystem.LoadWorldData and PostWorldLoad, with WorldGen.gen=true.
	// Their vanilla rounding/filling would change an already restored host/grid volume, and WaterCheck
	// also deletes liquid in partly bitten host tiles. Saved pools resume through the normal pixel scan.
	private static void QuickWater(On_Liquid.orig_QuickWater orig, int verbose, int minY, int maxY)
	{
		if (!PreserveLoadedLiquids) orig(verbose, minY, maxY);
	}
	private static void WaterCheck(On_WorldGen.orig_WaterCheck orig)
	{
		if (!PreserveLoadedLiquids) orig();
	}

	public override void PostSetupContent()
	{
		if (!NoitaRuntime.Available)
			return;
		try {
			var (defs, reactions) = MaterialsXml.Parse(NoitaRuntime.Vfs.ReadText("data/materials.xml"));
			BaseRules = NoitaMaterials.Build(defs, reactions, FusionMap.Spec(), NoitaRuntime.Image, NoitaRuntime.Vfs);
			BodyImagePalette = Core.Physics.BodyMaterialImage.Palette(defs, BaseRules.Id);
			_tileMaterial = new ushort[TileLoader.TileCount]; // filled once recipes exist (PostAddRecipes)
			PrepareMaterialConversions();
			Mod.Logger.Info($"Matter: {Rules.Table.Count} materials, {Rules.Reactions.Length} reactions");
		}
		catch (Exception e) {
			BaseRules = null; BodyImagePalette = null;
			Mod.Logger.Error("Matter: failed to build the material rules", e);
		}
	}

	internal static void PrepareMaterialConversions()
	{
		_loose = new ushort[Rules.Table.Count];
		for (int m = 1; m < Rules.Table.Count; m++)
			_loose[m] = Rules.Table.Kind[m] == CellKind.Powder ? (ushort)m
				: FusionMap.LooseForm.TryGetValue(Rules.Table.Name(m), out string loose) ? Rules.Id(loose) : (ushort)0;
		_crystalTile = new ushort[Rules.Table.Count];
		Array.Fill(_crystalTile, ushort.MaxValue);
		foreach (var (name, type) in FusionMap.CrystalTile)
			if (Rules.Id(name) is var m and > 0)
				_crystalTile[m] = type;
	}

	/// <summary>Tile materials: vanilla's table and other mods' classified blocks (which buildings are needs the recipes).</summary>
	public override void PostAddRecipes()
	{
		if (Rules == null)
			return;
		BuildHostMaterialTable();
		Mod.Logger.Info($"Matter: other mods' tiles: {TileClassifier.Summary()} (by {TileClassifier.Reasons()})");
	}

	internal static void BuildHostMaterialTable()
	{
		_tileMaterial = FusionMap.BuildTileTable(Rules.Id);
		_tableBuilt = true;
	}

	private static bool _tableBuilt;

	/// <summary>Again after a mod declared a material or the config changed; ground already in the matter layer follows.</summary>
	public static void RebuildTileTable()
	{
		if (!_tableBuilt || Rules == null)
			return;
		_tileMaterial = FusionMap.BuildTileTable(Rules.Id);
		World?.RefreshAllSolids();
	}

	/// <summary>The Noita material name a tile type stands for (before the buildings rule), or null.</summary>
	public static string MaterialNameOfType(int type) =>
		Rules != null && type >= 0 && type < _tileMaterial.Length && _tileMaterial[type] != 0 ? Rules.Table.Name(_tileMaterial[type]) : null;

	/// <summary>Noita material a tile stands for, or 0 = inert (buildings, protected structures, config off).</summary>
	public static ushort MaterialOfTile(int tx, int ty, Tile t)
	{
		if (!ChemistryAllowed(tx, ty)) return 0;
		ushort type = t.TileType;
		if (NW.NoitaTileKinds.IsNoitaTile(type)) {
			// Native Noita material, with sacred material remaining inert.
			ushort nm = NW.NoitaTileData.MaterialAt(tx, ty);
			return NW.NoitaTileKinds.Of(nm) == NW.NoitaTileKind.Sacred ? (ushort)0 : nm;
		}
		if (CrystallizedAppearance.MaterialOf(tx, ty, type) is var native and > 0)
			return native;
		return HostMaterial(type);
	}
	internal static ushort HostMaterial(ushort type) => type < _tileMaterial.Length ? _tileMaterial[type] : (ushort)0;

	public static bool ChemistryAllowed(int x, int y) => WorldGen.InWorld(x, y) && !TerrainProtection.IsProtectedTile(x, y) && (NoitaWorldConfig.MatterOnTiles switch {
		MatterTileMode.Off => false,
		MatterTileMode.ExceptBuildings => !TerrainProtection.IsBuilding(x, y),
		_ => true,
	});

	private static ushort[] _loose;

	/// <summary>The loose powder blasted pixels of a ground material become (0: none, they are gone).</summary>
	public static ushort LooseOf(ushort material) => _loose != null && material < _loose.Length ? _loose[material] : (ushort)0;

	public static bool TryCrystalTile(ushort material, out ushort tile)
	{
		tile = material < _crystalTile.Length ? _crystalTile[material] : ushort.MaxValue;
		return tile != ushort.MaxValue;
	}

	public static bool GeneratedLayerPreserved => State.GeneratedLayerPreserved;
	public static void KeepGeneratedWorld() => State.KeepGeneratedWorld();
	internal static NoitaMaterials SelectWorldRecipes(uint seed)
	{
		return BaseRules = BaseRules.WithWorldSeed(seed);
	}

	public override void OnWorldLoad()
	{
		if (!State.BeginWorldLoad())
			ResetWorld();
		State.CompleteWorldLoad();
	}

	/// <summary>A fresh, empty matter layer for the current world (world load; tests after rebuilding an arena).</summary>
	public static void ResetWorld()
	{
		Rain.Reset();
		FungalShiftRuntime.Reset();
		State.ResetLayer();
		if (BaseRules == null || Main.netMode == NetmodeID.MultiplayerClient)
			return;
		SelectWorldRecipes(unchecked((uint)(Main.ActiveWorldFileData?.Seed ?? 0)));
		World = new CellWorld(BaseRules, Main.maxTilesX * WorldScale.NoitaPixelsPerTile,
			Main.maxTilesY * WorldScale.NoitaPixelsPerTile, NoitaRuntime.SeedAllocator) {
			Solids = new TileSolids(),
			Liquids = new TerrariaLiquids(),
			Tiles = new TerrariaTiles(),
			MadeColour = MadeColour,
			RecolourSolid = NW.NoitaTileData.Recolour,
			BodyStainable = Runtime.BodyStains.Stainable,
			BodyStainableInBox = Runtime.BodyStains.HasAnyInBox,
			RecolourBody = Runtime.BodyStains.Recolour,
			ExternalTemperatureReact = HostTemperature.React,
			TrackChemicalSound = Main.netMode == NetmodeID.SinglePlayer,
			TrackGrainSound = Main.netMode == NetmodeID.SinglePlayer,
			TrackLiquidFlowSound = Main.netMode == NetmodeID.SinglePlayer,
			TrackFireSound = Main.netMode == NetmodeID.SinglePlayer,
			IsDedicatedServer = Main.dedServ,
		};
		Runtime.ProjectileGroundSprites.Bind(World, static () => TWorld.Instance);
		// a walker's first step sounds Noita's materials/electric_spark there; a server sends it to its clients with the
		// stamps, to sound when they show them
		World.Electricity.RollEngine = static () => TWorld.Instance?.RollEngine15();
		World.Electricity.CreateSplitChild = Runtime.Electric.SpawnSplitChild;
		World.Electricity.Sounded = static spark => {
			if (TWorld.Instance is not { } world)
				return;
			const string cue = "materials/electric_spark";
			world.AccountVoiceStart(cue, new Vector2(spark.X, spark.Y));
			world.PlaySound("data/audio/Desktop/materials.bank", cue, spark.X, spark.Y);
		};
		World.FireEmission = IgnitionFire;
		World.QueueConnectedFireConversion = MaterialBodyConversions.QueueIgnition;
		World.DirectBurnExplosion = Explode;
		World.ApplyWorkerEvent = Handle;
		// a conductive biome (its modifier's everything_is_conductive) carries the spark through every cell
		World.Electricity.EverythingConductive = NW.NoitaBiomeModifiers.Conductive;
		World.Electricity.BodyAt = Runtime.ElectricBodies.At;
		// a moist, freezing or hot biome puts out, freezes or melts its cells
		World.ModifiersAt = NW.NoitaBiomeModifiers.CellRules;
		// every player's camera gets Noita's forced update of a chunk in view a frame
		World.Cameras = Cameras;
		World.RollForcedWorker = static () => TWorld.Instance?.RollEngine15();
		World.Particles.CollectHitboxes = CollectHitboxes;
		World.Particles.LocalViews = LocalParticleViews;
		World.Particles.CosmeticCount = static appearance => TWorld.Instance?.Particles.CountInPool(appearance) ?? 0;
		World.RollBurningBirth = static () => TWorld.Instance?.RollEngine15();
		World.Particles.ConvertOwnedLanding = Perks.LitePerkMatter.ConvertVomitOnLanding;
		if (Main.netMode == NetmodeID.Server) {
			World.UseInputLineage();
			World.CastPageWrite = Multiplayer.CastMatterDelivery.WrotePage;
			World.CastDirectPageWrite = Multiplayer.CastMatterDelivery.WroteDirect;
			Multiplayer.ElectricReplica.Serve(World);
			// each frame's cameras and random pick go to the clients' display copies (WorldReplication.RecordFacts)
			World.RandomForced = (cx, cy) => State.Picked = (cx, cy);
		}
		PhysicsSystem.Reset();
		BodyCells.Clear();
	}

	private static void CollectHitboxes(CellParticles particles) => CollectHitboxes(particles, TWorld.Instance);
	internal static void CollectHitboxes(CellParticles particles, EntityWorld world)
	{
		if (world == null)
			return;
		foreach (NoitaEntity entity in world.RawWithTag("hittable")) {
			if (!entity.HasHitbox || entity.Dying || entity.Wreck ||
				entity is PlayerProxy { Player: { active: false } or { dead: true } or { ghost: true } } ||
				entity is NpcProxy { Npc.active: false })
				continue;
			foreach (NoitaComponent box in entity.ComponentsOf("HitboxComponent")) {
				Vec2 offset = box.V("offset");
				float x = entity.X + offset.X * entity.ScaleX, y = entity.Y + offset.Y * entity.ScaleY;
				if (particles.TryAddHitbox(x + box.F("aabb_min_x"), y + box.F("aabb_min_y"),
					x + box.F("aabb_max_x"), y + box.F("aabb_max_y")))
					break;
			}
		}
	}


	/// <summary>A dedicated server's particle view (a 2560×1440 screen), which clients' display copies use too so their particles end where the server's do.</summary>
	internal static (int, int) ServerParticleView => ((int)(2560 / WorldScale.WorldPixelsPerNoitaPixel), (int)(1440 / WorldScale.WorldPixelsPerNoitaPixel));
	private static readonly List<ParticleUpdateBounds> ParticleLocalRegions = new();

	// The native pass tests the blast origin against the visible grid rectangle plus 256 pixels.
	internal static bool InBlastSmokeView(float x, float y)
	{
		const int margin = 256;
		if (Main.netMode != NetmodeID.Server) {
			var b = ParticleContactGrid.LocalBounds;
			return x >= b.Left - margin && x <= b.Right + 1 + margin && y >= b.Top - margin && y <= b.Bottom + 1 + margin;
		}
		var (width, height) = ServerParticleView;
		foreach (var (cx, cy) in Cameras())
			if (MathF.Abs(x - cx) <= width * .5f + margin && MathF.Abs(y - cy) <= height * .5f + margin) return true;
		return false;
	}

	private static IReadOnlyList<ParticleUpdateBounds> LocalParticleViews()
	{
		ParticleLocalRegions.Clear();
		if (Main.netMode != NetmodeID.Server) {
			ParticleLocalRegions.Add(ParticleContactGrid.LocalBounds);
			return ParticleLocalRegions;
		}
		return DedicatedParticleViews(Cameras(), ParticleLocalRegions);
	}

	internal static IReadOnlyList<ParticleUpdateBounds> DedicatedParticleViews(IReadOnlyList<(int X, int Y)> cameras,
		List<ParticleUpdateBounds> regions)
	{
		regions.Clear();
		var (width, height) = ServerParticleView;
		width += 5; height += 2;
		foreach (var (cx, cy) in cameras) {
			int x = (int)(cx - width * .5f) - 2, y = (int)(cy - height * .5f);
			regions.Add(new(x, y, x + width - 1, y + height - 1));
		}
		return regions;
	}

	/// <summary>
	/// The view about each camera grid particles live in (<see cref="CellWorld.ParticleView"/>), in cells: what the screen
	/// shows at its zoom, at least Noita's view; a dedicated server, which has no screen, takes a 2560×1440 one
	/// (<see cref="ServerParticleView"/>).
	/// </summary>
	internal static (int, int) ParticleView()
	{
		double px = WorldScale.WorldPixelsPerNoitaPixel;
		if (Main.dedServ)
			return ServerParticleView;
		float zoom = Math.Max(0.1f, Main.GameViewMatrix.Zoom.X);
		return (Math.Max(CellWorld.ViewWidth, (int)Math.Ceiling(Main.screenWidth / zoom / px)),
			Math.Max(CellWorld.ViewHeight, (int)Math.Ceiling(Main.screenHeight / zoom / px)));
	}

	/// <summary>A cell's colour as made, from its colour origin (<see cref="CellWorld.MadeColour"/>): the stains' start.</summary>
	internal static uint MadeColour(ushort m, uint origin) => MatterRenderer.CellColor(m, (int)(origin & 0xFFFF), (int)(origin >> 16));

	/// <summary>Each active player's centre in matter cells: the cameras Noita's forced updates follow (<see cref="CellWorld.Cameras"/>).</summary>
	internal static IReadOnlyList<(int X, int Y)> Cameras()
	{
		if (RuntimeTestHooks.ReplayMatterCameras is { } recorded) return recorded;
		State.Cameras.Clear();
		if (RuntimeTestHooks.MatterCamera is { } sample) {
			State.Cameras.Add(sample);
			return State.Cameras;
		}
		foreach (Player p in Main.ActivePlayers)
			if (!p.dead)
				State.Cameras.Add(((int)(p.Center.X / WorldScale.WorldPixelsPerNoitaPixel), (int)(p.Center.Y / WorldScale.WorldPixelsPerNoitaPixel)));
		return State.Cameras;
	}

	public override void OnWorldUnload()
	{
		Rain.Reset();
		FungalShiftRuntime.Reset();
		State.ClearObservations();
		State.ResetLayer();
		State.ClearWorldQueues();
		BodyCells.Clear();
	}

	public override void PreUpdatePlayers() => AdvanceGrid();

	internal void AdvanceGrid()
	{
		if (World == null || !Core.Multiplayer.Authority.Write())
			return;
		if (State.SolidsStale) {
			State.SolidsStale = false;
			World.RefreshAllSolids();
		}
		if (RuntimeTestHooks.FreezeMatter) return;
		Watch.Restart();
		Focus();
		World.Simulated = InRange;
		World.ParticleView = ParticleView();
		BodyCells.FinishFire(World);
		BodyCells.Stamp(World);
		BodyCells.PrepareFire(World);
		FungalShiftRuntime.Refresh(World);
		ScanLiquidEdges();
		Rain.Tick(World);
		State.Picked = (-1, -1);
		// Noita finishes the grid before the live entity systems of the same update. Surface emitters and ambience
		// prepare this grid in the preceding entity phase.
		long prevFrame = World.Frame;
		uint factoryAtStep = World.FactoryRandom;
		NativeAudioSystem.PrepareMatterSounds(World);
		if (TWorld.Instance is { } nativeWorld)
			World.StepWithPlacementRandom(ref nativeWorld.EngineRandomState, finishAppearance: false);
		else
			World.Step(finishAppearance: false);
		State.LastStepHostUpdate = (long)Main.GameUpdateCount;
		MaterialBodyConversions.FlushWorkerConversions();
		NativeAudioSystem.PresentMatterSounds(World);
		BodyCells.FinishFire(World);
		RuntimeDiagnostics.Observer?.AfterMatterStep(World);
		BodyCells.Unstamp();
		BodyCells.MaterializeDistant(World);
		BodyCells.Cleanup(World);
		if (NoitaWorldConfig.GroundSpriteDespawnSeconds > 0)
			World.ExpireProjectileGroundSprites(AutoDespawnRules.TimeoutFramesInt(NoitaWorldConfig.GroundSpriteDespawnSeconds));
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.RecordFacts(World.Frame, State.Picked, Cameras(), factoryAtStep,
				World.NewWorkerSeeds, World.LastFreshPlacementRandom);
		LastWorldStepMs = Watch.Elapsed.TotalMilliseconds;
		if (World.BlobsAtHostLiquid > 0 && !_blobNoted) {
			_blobNoted = true;
			NoitaWorldMod.Instance?.Logger.Warn("Matter [blob_host]: a reaction blob stopped at Terraria's liquid, which stays the host's (Noita's blob would take it).");
		}
		if (World.SheetsStoppedAtShapedTiles > 0 && !_sheetNoted) {
			_sheetNoted = true;
			NoitaWorldMod.Instance?.Logger.Warn("Matter [sheet_shaped_tile]: a sheet of Terraria's liquid stopped at a part-solid tile on its way to an edge (Noita's cells would run on over its pixels).");
		}
		int events = DrainEvents();
		Runtime.BodyStains.Flush();
		LastEventsMs = Watch.Elapsed.TotalMilliseconds - LastWorldStepMs;
		ApplyPixelHits();
		ApplyHits();
		ApplyTerminalHostHeat();
		NaturalBarrelSoilRuntime.Apply(World);
		WakeMatterSupportedFallingTiles(prevFrame);
		if (!_barrelReactionNoted && World.UnsupportedBarrelReaction > 0) {
			_barrelReactionNoted = true;
			Mod.Logger.Warn("A reaction involving natural barrel water was deferred because its native material owners could not be preserved.");
		}
		LastHitsMs = Watch.Elapsed.TotalMilliseconds - LastWorldStepMs - LastEventsMs;
		LastEvents = events;
		LastStepMs = Watch.Elapsed.TotalMilliseconds;
	}

	private static int DrainEvents()
	{
		int count = World.WorkerEventsDelivered;
		while (World.Events.TryDequeue(out var e)) {
			count++;
			Handle(e);
		}
		Reactions.EvaporatedPixels.Clear();
		return count;
	}

	internal static void ConsumePrivateReactions()
	{
		if (!Multiplayer.TerrainPrediction.Simulating) return;
		DrainEvents();
		ApplyPixelHits();
		ApplyHits();
		ApplyTerminalHostHeat();
	}

	internal static void RejectReactions(CellWorld world, IReadOnlySet<CastEventKey> rejected)
	{
		// The step may have stopped at a missing neighbour before draining the concurrent worker queue.
		for (int left = world.Events.Count; left > 0 && world.Events.TryDequeue(out var e); left--)
			if (e.CastSource?.Intersects(rejected) != true) world.Events.Enqueue(e);
		if (!PrivateReactions.TryGetValue(world, out var q)) return;
		q.PixelHits.RemoveAll(hit => hit.Cast?.Intersects(rejected) == true);
		if (q.TerminalHeat.RemoveAll(hit => hit.Event.CastSource?.Intersects(rejected) == true) > 0) {
			q.TerminalHeatSites.Clear();
			foreach (var item in q.TerminalHeat) q.TerminalHeatSites.Add((item.Event.X, item.Event.Y, item.ProjectionVersion));
		}
		foreach (var (at, hit) in q.Whole) if (hit.Reject(rejected)) q.Whole.Remove(at);
	}

	public override void PostUpdateEverything() => World?.FinishAppearance();

	/// <summary>
	/// In play Noita moves liquid: Terraria's own flow doesn't run. The tiles Terraria queued for it (a bucket, a
	/// pump, a tile mined beside a pool, the matter layer's own writes) are the matter layer's to check instead;
	/// Terraria's checks on queuing (torches and the like in lava or water, the sync to clients) already ran, and its
	/// checks on a tile's liquid (<see cref="TerrariaSideEffects"/>) run here. World generation settles liquid with
	/// Terraria's flow as before. A multiplayer client's tiles hold the server's levels, which its matter layer sends:
	/// the client's own queue is dropped, nothing flows there.
	/// </summary>
	private static void UpdateLiquid(On_Liquid.orig_UpdateLiquid orig)
	{
		if (PreserveLoadedLiquids) {
			// Drain only queue metadata: the load-time settling loop ends without moving saved liquid.
			for (int i = 0; i < Liquid.numLiquid; i++) ClearQueued(Main.liquid[i].x, Main.liquid[i].y);
			for (int i = 0; i < LiquidBuffer.numLiquidBuffer; i++) ClearQueued(Main.liquidBuffer[i].x, Main.liquidBuffer[i].y);
			Liquid.numLiquid = LiquidBuffer.numLiquidBuffer = 0;
			return;
		}
		if (!WorldGen.gen && Main.netMode == NetmodeID.MultiplayerClient && Rules != null) {
			for (int i = 0; i < Liquid.numLiquid; i++)
				if (WorldGen.InWorld(Main.liquid[i].x, Main.liquid[i].y)) {
					Tile t = Main.tile[Main.liquid[i].x, Main.liquid[i].y];
					t.CheckingLiquid = false;
					t.SkipLiquid = false;
				}
			for (int i = 0; i < LiquidBuffer.numLiquidBuffer; i++)
				if (WorldGen.InWorld(Main.liquidBuffer[i].x, Main.liquidBuffer[i].y)) {
					Tile t = Main.tile[Main.liquidBuffer[i].x, Main.liquidBuffer[i].y];
					t.CheckingLiquid = false;
					t.SkipLiquid = false;
				}
			Liquid.numLiquid = 0;
			LiquidBuffer.numLiquidBuffer = 0;
			return;
		}
		if (WorldGen.gen || World == null) {
			orig();
			return;
		}
		State.Requeue.Clear();
		for (int i = 0; i < Liquid.numLiquid; i++)
			TakeQueued(Main.liquid[i].x, Main.liquid[i].y);
		Liquid.numLiquid = 0;
		for (int i = 0; i < LiquidBuffer.numLiquidBuffer; i++)
			TakeQueued(Main.liquidBuffer[i].x, Main.liquidBuffer[i].y);
		LiquidBuffer.numLiquidBuffer = 0;
		foreach (Point p in State.Requeue)
			NotifyInternalAddWater(p.X, p.Y);
	}

	internal static void NotifyInternalAddWater(int x, int y)
	{
		bool previous = _internalLiquidWrite;
		_internalLiquidWrite = true;
		try { Liquid.AddWater(x, y); }
		finally { _internalLiquidWrite = previous; }
	}

	private static void AddWater(On_Liquid.orig_AddWater orig, int x, int y)
	{
		orig(x, y);
		if (!_internalLiquidWrite)
			SyncExternalHostLiquid(x, y, fromServerNet: false);
	}

	private static void SendWater(On_NetMessage.orig_sendWater orig, int x, int y)
	{
		orig(x, y);
		if (Main.netMode == NetmodeID.Server && !_internalLiquidWrite)
			SyncExternalHostLiquid(x, y, fromServerNet: true);
	}

	/// <summary>
	/// Synchronizes the matter layer's cached host-liquid occupancy and active flow edges after external vanilla or
	/// third-party liquid mutations (drains to 0 that vanilla <see cref="Liquid.AddWater"/> drops early, half-block/slope
	/// writes that vanilla skips, and dedicated-server liquid syncs via <see cref="NetMessage.sendWater"/> or
	/// <see cref="MessageID.LiquidUpdate"/>). Avoids recording dry chunks in <see cref="MatterWorldState.LiquidChunks"/>.
	/// </summary>
	internal static void SyncExternalHostLiquid(int x, int y, bool fromServerNet)
	{
		if (WorldGen.gen || PreserveLoadedLiquids || World is not { } world ||
			Main.netMode == NetmodeID.MultiplayerClient || !WorldGen.InWorld(x, y) ||
			(uint)x >= Main.tile.Width || (uint)y >= Main.tile.Height)
			return;
		Tile t = Main.tile[x, y];
		bool cacheChanged = world.SyncHostLiquid(x, y);
		if (t.LiquidAmount == 0) {
			if (cacheChanged)
				HostLiquidChanged(x, y);
			WakeAdjacentHostLiquids(world, x, y);
			if (Main.netMode == NetmodeID.Server && (fromServerNet || cacheChanged))
				Multiplayer.WorldReplication.TileChanged(x, y);
			return;
		}
		byte kind = (byte)(t.LiquidType + 1);
		bool canFlow = world.Liquids is not { } liquids || !liquids.Sealed(x, y) || liquids.LiquidPassage(x, y, kind);
		if (fromServerNet || (!t.CheckingLiquid && (canFlow || cacheChanged))) {
			HostLiquidChanged(x, y);
			world.Disturb(x, y);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(x, y);
		}
		else if (cacheChanged && Main.netMode == NetmodeID.Server) {
			Multiplayer.WorldReplication.TileChanged(x, y);
		}
	}

	private static void WakeAdjacentHostLiquids(CellWorld world, int x, int y)
	{
		WakeHostLiquid(world, x, y, x - 1, y);
		WakeHostLiquid(world, x, y, x + 1, y);
		WakeHostLiquid(world, x, y, x, y - 1);
	}

	private static void WakeHostLiquid(CellWorld world, int openedX, int openedY, int x, int y)
	{
		if (!WorldGen.InWorld(x, y) || (uint)x >= Main.tile.Width || (uint)y >= Main.tile.Height)
			return;
		Tile neighbor = Main.tile[x, y];
		if (neighbor.LiquidAmount == 0)
			return;
		byte kind = (byte)(neighbor.LiquidType + 1);
		if (world.Liquids is { } liquids && liquids.Sealed(openedX, openedY) && !liquids.LiquidPassage(openedX, openedY, kind))
			return;
		world.Disturb(x, y);
	}

	private static void ClearQueued(int x, int y)
	{
		if (!WorldGen.InWorld(x, y)) return;
		Tile tile = Main.tile[x, y]; tile.CheckingLiquid = tile.SkipLiquid = false;
	}


	internal static void HostLiquidChanged(int x, int y) => State.LiquidChunks.Add(new Point(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits));

	private static void TakeQueued(int x, int y)
	{
		if (!WorldGen.InWorld(x, y))
			return;
		Tile t = Main.tile[x, y];
		HostLiquidChanged(x, y);
		t.CheckingLiquid = false;
		t.SkipLiquid = false;
		TerrariaSideEffects(x, y);
		World.Disturb(x, y);
	}

	/// <summary>
	/// What Terraria's liquid update does to a tile besides moving its liquid (Liquid.Update, Liquid.DelWater): water in
	/// the underworld boils off, 2 a check, the tile checked again until it is gone; lava burns the grass round it to dirt
	/// (jungle and mushroom grass to mud).
	/// </summary>
	private static void TerrariaSideEffects(int x, int y)
	{
		Tile t = Main.tile[x, y];
		if (t.LiquidAmount == 0)
			return;
		if (y > Main.UnderworldLayer && t.LiquidType == LiquidID.Water) {
			t.LiquidAmount = (byte)Math.Max(0, t.LiquidAmount - 2);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(x, y);
			if (t.LiquidAmount > 0)
				State.Requeue.Add(new Point(x, y));
			return;
		}
		if (t.LiquidType != LiquidID.Lava)
			return;
		for (int i = x - 1; i <= x + 1; i++)
			for (int j = y - 1; j <= y + 1; j++) {
				if (!WorldGen.InWorld(i, j))
					continue;
				Tile g = Main.tile[i, j];
				if (!g.HasTile || !ChemistryAllowed(i, j))
					continue;
				// -1: not grass (dirt's own id is 0)
				int burnt = g.TileType switch {
					TileID.Grass or TileID.CorruptGrass or TileID.HallowedGrass or TileID.CrimsonGrass or TileID.GolfGrass or TileID.GolfGrassHallowed => TileID.Dirt,
					TileID.JungleGrass or TileID.MushroomGrass or TileID.CorruptJungleGrass or TileID.CrimsonJungleGrass => TileID.Mud,
					_ => -1,
				};
				if (burnt < 0)
					continue;
				g.TileType = (ushort)burnt;
				WorldGen.SquareTileFrame(i, j);
				if (Main.netMode == NetmodeID.Server)
					Multiplayer.WorldReplication.TileChanged(i, j);
			}
	}

	/// <summary>Slices the rows round each player are scanned in, one a frame: liquid that may flow there is found within half a second.</summary>
	private const int ScanSlices = 30;

	private static void ScanLiquidEdges()
	{
		State.ScanSlice = (State.ScanSlice + 1) % ScanSlices;
		const int rows = 2 * RangeY + 1, per = (rows + ScanSlices - 1) / ScanSlices;
		foreach (Player p in Main.ActivePlayers) {
			int cx = (int)(p.Center.X / 16), cy = (int)(p.Center.Y / 16);
			int y0 = cy - RangeY + State.ScanSlice * per;
			World.ScanForEdges(Math.Max(5, cx - RangeX), Math.Max(5, y0), Math.Min(Main.maxTilesX - 6, cx + RangeX),
				Math.Min(Main.maxTilesY - 6, Math.Min(cy + RangeY, y0 + per - 1)),
				Main.netMode == NetmodeID.Server ? NativeTerrainMasks.FrameWaterBank : null);
		}
	}

	/// <summary>The last frame's parts (ms): the cell world's step, handling its events, breaking the tiles they hit.</summary>
	public static double LastWorldStepMs { get => State.LastWorldStepMs; set => State.LastWorldStepMs = value; }
	public static double LastEventsMs { get => State.LastEventsMs; set => State.LastEventsMs = value; }
	public static double LastHitsMs { get => State.LastHitsMs; set => State.LastHitsMs = value; }

	/// <summary>How far from a player matter moves, in tiles (well past the screen at Noita's camera or Terraria's).</summary>
	public const int RangeX = 160, RangeY = 110;


	internal static (int, int, int, int) UpdateRange(int x, int y)
	{
		const int scale = WorldScale.NoitaPixelsPerTile;
		return ((x - RangeX * scale) >> CellChunk.Bits, (y - RangeY * scale) >> CellChunk.Bits,
			(x + RangeX * scale) >> CellChunk.Bits, (y + RangeY * scale) >> CellChunk.Bits);
	}

	/// <summary>The chunk rectangles around each player this frame.</summary>
	internal static void Focus()
	{
		State.Focus.Clear();
		if (RuntimeTestHooks.ReplayMatterCameras is { } recorded) {
			const int tileMask = ~(WorldScale.NoitaPixelsPerTile - 1);
			foreach (var (x, y) in recorded) State.Focus.Add(UpdateRange(x & tileMask, y & tileMask));
			return;
		}
		if (RuntimeTestHooks.MatterCamera is { } sample) State.Focus.Add(UpdateRange(sample.X, sample.Y));
		foreach (Player p in Main.ActivePlayers)
			State.Focus.Add(UpdateRange((int)(p.Center.X / 16) * WorldScale.NoitaPixelsPerTile,
				(int)(p.Center.Y / 16) * WorldScale.NoitaPixelsPerTile));
	}

	internal static bool InRange(int cx, int cy) => InRange(State.Focus, cx, cy);

	internal static bool InRange(List<(int, int, int, int)> ranges, int cx, int cy)
	{
		foreach (var (x0, y0, x1, y1) in ranges)
			if (cx >= x0 && cx <= x1 && cy >= y0 && cy <= y1) return true;
		return false;
	}

	internal static void Handle(CellEvent e)
	{
		using var origin = CellOrigin.Enter(e.SourceFlags);
		var cause = World.ActiveSources(e.CastSource);
		if (cause == null && Multiplayer.TerrainPrediction.Simulating) return;
		using var feedback = Feedback(e, cause);
		if (Multiplayer.TerrainPrediction.Simulating && IsFeedback(e.Kind) && !CastEvents.Current.HasValue) return;
		using var cast = CellCastOrigin.Enter(CellCastSource.Join(cause, CellCastOrigin.Current));
		switch (e.Kind) {
			case CellEventKind.CarrierThawed: {
				int tx = e.X >> WorldScale.TileBits, ty = e.Y >> WorldScale.TileBits;
				if (WorldGen.InWorld(tx, ty, 2) && ChemistryAllowed(tx, ty) && TerrainProtection.AllowsSource() &&
					new SpellTerrain.Foreground(tx, ty) is var carrier && carrier.HasTile &&
					(carrier.Changed ? carrier.State.Look != null : CrystallizedAppearance.MaterialOf(tx, ty, carrier.Type) == e.B) &&
					carrier.Bitable(out ushort existing) && existing == e.B) {
					ushort product = (ushort)e.A;
					// The native liquid class changes its definition in place, without scheduling another scan.
					bool inPlace = Rules.LiquidCell[existing] && !Rules.Table.Rigid[existing] &&
						Rules.LiquidCell[product] && !Rules.Table.Rigid[product];
					Reactions.PixelHits.Add(new(e.X, e.Y, product, false, null, e.SourceFlags, inPlace, 0, false, cause));
				}
				break;
			}
			case CellEventKind.SolidChanged:
			case CellEventKind.SolidIgnited: {
				if (e.TerminalBoxHeat) {
					StageTerminalHostHeat(e);
					break;
				}
				if (e.NaturalBoxHeat) {
					bool reaction = e.NaturalExpected != 0;
					ushort expected = reaction ? e.NaturalExpected : (ushort)e.A;
					string rejected = NaturalHeatBiteRejected(e.X, e.Y, expected);


					if (rejected == null)
						Reactions.PixelHits.Add(new(e.X, e.Y, (ushort)e.A, !reaction, reaction ? null : e.B,
							e.SourceFlags, false, expected, !reaction && e.Kind != CellEventKind.SolidIgnited, cause));
					break;
				}
				if (!TerrainProtection.AllowsSource() || !ChemistryAllowed(e.X >> WorldScale.TileBits, e.Y >> WorldScale.TileBits)) break;
				var tile = new Point(e.X >> WorldScale.TileBits, e.Y >> WorldScale.TileBits);
				bool spread = e.Kind == CellEventKind.SolidIgnited;
				bool ignite = spread || e.S == "ignite";
				int? spreadHeat = spread ? e.B : null;
				var current = new SpellTerrain.Foreground(tile.X, tile.Y);
				// pixel-exact ground: the one pixel the reaction reached goes (ores and gems still give way whole, below)
				if (WorldGen.InWorld(tile.X, tile.Y, 2) && current.Bitable(out ushort ground)) {
					if (!spread || ground == e.A)
						Reactions.PixelHits.Add(new(e.X, e.Y, ignite ? ground : (ushort)e.A, ignite, spreadHeat, e.SourceFlags, false, 0, false, cause));
					break;
				}
				if (spread && (!current.HasTile || current.Material != e.A))
					break;
				if (!Reactions.Whole.TryGetValue(tile, out TileHits h))
					Reactions.Whole[tile] = h = new TileHits();
				h.Add(e, cause, (int)World.Frame, Multiplayer.TerrainPrediction.Simulating);
				break;
			}
			case CellEventKind.SpawnEntity:
				SpawnReactionEntity(e);
				break;
			case CellEventKind.Explode:
			case CellEventKind.ReactionExplode:
				ApplyExplosion(e);
				break;
			case CellEventKind.BodyExplode:
				if (e.BodyExplosion is { } bodyBlast) BodyBurnBlasts.Execute(World, e.X, e.Y, (ushort)e.A, bodyBlast);
				break;
			case CellEventKind.Cosmetic:
				Cosmetic(e.X, e.Y, (ushort)e.A);
				break;
			case CellEventKind.Fire:
				IgnitionFire(e.X, e.Y, e.A);
				break;
			case CellEventKind.HostWaterEvaporate: {
				var pixel = new Point(e.X, e.Y);
				if (e.NaturalBoxHeat && !AllowsNaturalWaterTile(e.X, e.Y)) {
					break;
				}
				if (!Reactions.EvaporatedPixels.Contains(pixel) && HostTemperature.AllowsLiquid(e.X, e.Y) &&
					World.TryConvertHostLiquidPixel(e.X, e.Y, (ushort)e.A, (ushort)e.B,
						e.NaturalBoxHeat ? AllowsNaturalWaterOutlet : null)) {
					Reactions.EvaporatedPixels.Add(pixel);
				}
				break;
			}
			case CellEventKind.Stain: {
				if (!NW.NoitaTileData.StainPixel(e.X, e.Y, e.A, unchecked((uint)e.B)))
					Runtime.BodyStains.Stain(e.X, e.Y, e.A, unchecked((uint)e.B));
				break;
			}
			// Crystallize / SettleLiquid only come as events without hosts (headless tests)
		}
	}

	private static void SpawnReactionEntity(CellEvent request)
	{
		RuntimeDiagnostics.Observer?.BeforeReactionSpawn(request);
		bool previous = SpawningReactionEntity;
		SpawningReactionEntity = true;
		try {
			if ((request.SourceFlags & CellChunk.PerkPowder) != 0 && Perks.LitePerkMatter.HandlePowder(World, request))
				return;
			if (!string.IsNullOrEmpty(request.S))
				ReactionWorld?.Spawn(request.S, request.X, request.Y);
		}
		finally { SpawningReactionEntity = previous; }
	}

	private static bool IsFeedback(CellEventKind kind) => kind is not
		(CellEventKind.SolidChanged or CellEventKind.SolidIgnited or CellEventKind.CarrierThawed);
	private static CastEvents.Scope Feedback(CellEvent e, CellCastSource cause)
	{
		if (cause == null || !IsFeedback(e.Kind))
			return new(null);
		return new(SpellTerrain.SettlementKey(cause,World,(byte)(0x80 | (byte)e.Kind),e.X,e.Y));
	}

	/// <summary>
	/// A reaction blob's visual particle (cosmetic_particle), as Noita gives one off at each cell a blob changes:
	/// (−10..10, −20..−10) px/s, rising at 5 px/s², 0.5–1.2 s, fading, through the ground.
	/// </summary>
	private static void Cosmetic(int x, int y, ushort material)
	{
		if (ReactionWorld is not { } w || Rules is not { } rules || material >= rules.Table.Color.Length)
			return;
		var vel = new Vector2(CastEvents.UnitRandom() * 20 - 10, CastEvents.UnitRandom() * 10 - 20) / NoitaScale.TicksPerSecondF * NoitaScale.Px;
		w.Particles.Emit(new Vector2(x + 0.5f, y + 0.5f) * NoitaScale.Px, vel, new Color { PackedValue = rules.Table.Color[material] | 0xFF000000 },
			30 + CastEvents.UnitRandom() * 42, NoitaScale.NoitaGravityToTick(-5f) * NoitaScale.Px, fade: true, collide: false);
	}

	private static void IgnitionFire(int x, int y, int count)
	{
		if (ReactionWorld is not { } world) return;
		var (colour, _, _) = Runtime.Particles.GridMaterialLook("spark");
		for (int i = 0; i < count; i++)
			world.Particles.EmitFire(new Vector2(x, y) * NoitaScale.Px, Vector2.Zero, colour);
	}

	private static bool _blobNoted, _sheetNoted, _barrelReactionNoted;


	/// <summary>
	/// Ground pixels chemistry reached this frame: each goes from its tile and the reaction's product takes its place
	/// (acid eats rock grain by grain); a burning pixel becomes a burning cell of the ground's material.
	/// </summary>
	private static bool AllowsNaturalWaterTile(int x, int y)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		return WorldGen.InWorld(tx, ty, 2) && !TerrainProtection.ProtectsMechanism(tx, ty);
	}

	private static bool AllowsNaturalWaterOutlet(int x, int y)
	{
		bool allowed = AllowsNaturalWaterTile(x, y) && ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
		return allowed;
	}

	private static string NaturalHeatBiteRejected(int x, int y, ushort expected)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 2) || !ChemistryAllowed(tx, ty) || !TerrainProtection.AllowsSource())
			return "chemistry";
		var tile = new SpellTerrain.Foreground(tx, ty);
		if (!tile.Bitable(out ushort material) || material != expected ||
			(tile.Pixels & PixelBit(x, y)) == 0 || World.Get(x, y) != 0)
			return "material-or-ownership";
		return TerrainProtection.ProtectsMechanism(tx, ty) ? "mechanism" : null;
	}

	private static ulong PixelBit(int x, int y) =>
		1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));

	private static void ApplyPixelHits()
	{
		var q = Reactions;
		var hitsByPixel = q.PixelHits;
		if (hitsByPixel.Count == 0)
			return;
		var byTile = q.ScratchByTile;
		byTile.Clear();
		Dictionary<Point, List<int>> naturalHits = null;
		for (int i = 0; i < hitsByPixel.Count; i++) {
			PixelHit hit = hitsByPixel[i];
			var p = new Point(hit.X >> WorldScale.TileBits, hit.Y >> WorldScale.TileBits);
			var (mask, wake, source) = byTile.GetValueOrDefault(p);
			if (hit.NaturalExpected != 0) {
				naturalHits ??= new();
				if (!naturalHits.TryGetValue(p, out var list)) naturalHits[p] = list = new();
				list.Add(i);
				byTile.TryAdd(p, default);
				continue;
			}
			ulong bit = PixelBit(hit.X, hit.Y);
			byTile[p] = (mask | bit, wake | (hit.InPlace ? 0 : bit), CellCastSource.Join(source, hit.Cast));
		}
		HashSet<int> admittedNatural = null;
		HashSet<(int X, int Y)> mixedIgnitions = null;
		var bites = q.ScratchBites;
		var taken = q.ScratchTaken;
		var wakeChunks = q.ScratchWakeChunks;
		bites.Clear();
		taken.Clear();
		wakeChunks.Clear();
		int detailed = 0;
		foreach (var (p, bits) in byTile) {
			var tile = new SpellTerrain.Foreground(p.X, p.Y);
			if (!tile.Bitable(out ushort mat) || !WorldGen.CanKillTile(p.X, p.Y) || !TileLoader.CanExplode(p.X, p.Y))
				continue;
			ulong mask = bits.Mask, wake = bits.Wake;
			var causes = bits.Source;
			if (naturalHits != null && naturalHits.TryGetValue(p, out var hits)) {
				foreach (int i in hits) {
					PixelHit hit = hitsByPixel[i];
					using var origin = CellOrigin.Enter(hit.Source);
					string rejected = NaturalHeatBiteRejected(hit.X, hit.Y, hit.NaturalExpected);
					if (rejected != null) continue;
					(admittedNatural ??= new()).Add(i);
					(mixedIgnitions ??= new()).Add((hit.X, hit.Y));
					ulong bit = PixelBit(hit.X, hit.Y);
					mask |= bit;
					wake |= bit;
					causes = CellCastSource.Join(causes, hit.Cast);
				}
			}
			if (mask == 0) continue;
			using var operation = SpellTerrain.Settle(World.ActiveSources(causes), p.X, p.Y, SpellTerrain.SettlementKind.PixelChemistry);
			GroundBites.Bite b = GroundBites.Take(p.X, p.Y, mask, ref detailed, wake);
			if (b.Taken == 0)
				continue;
			b.Material = mat;
			bites.Add(b);
			taken[p] = b.Taken;
			if ((b.Taken & wake) != 0)
				wakeChunks.Add(GroundBites.MatterChunkAt(p));
		}
		GroundBites.SettleTiles(taken.Keys, wakeChunks);
		for (int i = 0; i < hitsByPixel.Count; i++) {
			PixelHit hit = hitsByPixel[i];
			if (hit.NaturalExpected != 0 && admittedNatural?.Contains(i) != true) continue;
			using var origin = CellOrigin.Enter(hit.Source);
			using var cast = CellCastOrigin.Enter(World.ActiveSources(hit.Cast));
			if (!taken.TryGetValue(new Point(hit.X >> WorldScale.TileBits, hit.Y >> WorldScale.TileBits), out ulong m) ||
				(m >> ((hit.Y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (hit.X & WorldScale.TileMask)) & 1) == 0)
				continue;
			// Multiple neighbours can select the same host pixel before the batch commits.
			if ((hit.HasSpreadHeat || hit.Ignite && mixedIgnitions?.Contains((hit.X, hit.Y)) == true) && World.Get(hit.X, hit.Y) != 0)
				continue;
			if (hit.To == 0 || !World.Set(hit.X, hit.Y, hit.To, overwriteSolids: false, marks: !hit.InPlace, wake: !hit.InPlace) || !hit.Ignite)
				continue;
			if (hit.NaturalExpected == 0)
				IgniteGroundPixel(hit.X, hit.Y, hit.To, hit.SpreadHeat);
			else
				World.ApplyNaturalBoxIgnition(hit.X, hit.Y, hit.To, hit.SpreadHeatValue);
		}
		GroundBites.Scatter(bites, blasted: false);
		hitsByPixel.Clear();
		byTile.Clear();
		bites.Clear();
		taken.Clear();
		wakeChunks.Clear();
	}

	/// <summary>Tiles chemistry worked on this frame: burnable ones catch fire, others give way after enough hits.</summary>
	private static void ApplyHits()
	{
		var hits = Reactions.Whole;
		if (hits.Count == 0)
			return;
		List<Point> done = null;
		foreach (var (p, h) in hits) {
			if (World.Frame - h.LastFrame > 120) {
				(done ??= new()).Add(p);
				continue;
			}
			if (!h.Ignite && h.Count < HitsToBreak)
				continue;
			(done ??= new()).Add(p);
			BreakByChemistry(p.X, p.Y, h);
		}
		if (done != null)
			foreach (Point p in done)
				hits.Remove(p);
	}

	/// <summary>
	/// Conservation (1.5): a tile goes to exactly one form. Ores and gems drop their item and leave nothing; other
	/// tiles become matter (burning wood, molten ice → water, eaten rock → the reaction's product) and drop nothing.
	/// </summary>
	private static void BreakByChemistry(int tx, int ty, TileHits h)
	{
		using var origin = CellOrigin.Enter(h.SourceFlags);
		if (!TerrainProtection.AllowsSource()) return;
		using var settlement = SpellTerrain.Settle(World.ActiveSources(h.Cause), tx, ty, SpellTerrain.SettlementKind.WholeChemistry);
		var tile = new SpellTerrain.Foreground(tx, ty);
		ushort mat = tile.HasTile && WorldGen.InWorld(tx, ty, 2) ? tile.Material : (ushort)0;
		if (!BreakTileToMatter(tx, ty, h.Ignite ? mat : Dominant(h.Products), h.Ignite, h.SpreadHeat))
			World.RefreshSolids(tx * WorldScale.NoitaPixelsPerTile, ty * WorldScale.NoitaPixelsPerTile, tx * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask, ty * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask);
	}

	/// <summary>
	/// A tile becomes matter (chemistry, transmutation): its cells are filled with <paramref name="fill"/> (0 = gone),
	/// no item drops. Ores and gems drop their item instead and leave no cells. Only tiles with a Noita material
	/// (unprotected, vanilla) qualify. Returns false when the tile stays.
	/// </summary>
	public static bool BreakTileToMatter(int tx, int ty, ushort fill, bool ignite = false) =>
		BreakTileToMatter(tx, ty, fill, ignite, null);

	private static bool BreakTileToMatter(int tx, int ty, ushort fill, bool ignite, int? spreadHeat)
	{
		if (World == null || !WorldGen.InWorld(tx, ty, 2))
			return false;
		var tile = new SpellTerrain.Foreground(tx, ty);
		ushort mat = tile.HasTile ? tile.Material : (ushort)0;
		if (mat == 0 || !TerrainProtection.CanDamageTile(tx, ty) || !WorldGen.CanKillTile(tx, ty) || !TileLoader.CanExplode(tx, ty))
			return false;
		bool drop = FusionMap.DropsInsteadOfMatter(tile.Type);
		ulong pixels = tile.Pixels;
		if (!SpellTerrain.CutWhole(tx, ty, drop, vanillaMessage: false))
			return false;
		if (Multiplayer.TerrainPrediction.Simulating)
			World.RefreshSolids(tx << WorldScale.TileBits, ty << WorldScale.TileBits,
				((tx + 1) << WorldScale.TileBits) - 1, ((ty + 1) << WorldScale.TileBits) - 1);
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.TileChanged(tx, ty);
		// KillTile's hook refreshed the solids; now the tile's own matter takes its place
		if (drop || fill == 0)
			return true;
		for (int ly = 0; ly < WorldScale.NoitaPixelsPerTile; ly++) {
			for (int lx = 0; lx < WorldScale.NoitaPixelsPerTile; lx++) {
				if ((pixels >> (ly * WorldScale.NoitaPixelsPerTile + lx) & 1) == 0)
					continue;
				int x = tx * WorldScale.NoitaPixelsPerTile + lx, y = ty * WorldScale.NoitaPixelsPerTile + ly;
				if (World.Set(x, y, fill) && ignite)
					IgniteGroundPixel(x, y, fill, spreadHeat);
			}
		}
		return true;
	}

	private static void IgniteGroundPixel(int x, int y, ushort material, int? spreadHeat)
	{
		if (spreadHeat is int heat)
			World.ApplyCellIgnition(x, y, material, heat);
		else
			World.Ignite(x, y);
	}

	/// <summary>
	/// Terraria liquid in a tile becomes cells of <paramref name="to"/> (freezing, transmutation), bottom-up in the
	/// tile's block. Subpixel liquid remains in the host. Returns the cells made.
	/// </summary>
	public static int LiquidToMatter(int tx, int ty, ushort to)
	{
		if (World == null || !WorldGen.InWorld(tx, ty, 2) || to == 0)
			return 0;
		var liquids = SpellTerrain.Liquids;
		byte kind = liquids.LiquidAt(tx, ty, out byte amount);
		if (kind == LiquidID.Shimmer + 1 || Rules?.IsProtectedHostLiquidKind(kind) == true)
			return 0;
		int cells = amount / WorldScale.LiquidPerPixel, made = 0;
		if (cells == 0)
			return 0;
		for (int y = ty * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask; y >= ty * WorldScale.NoitaPixelsPerTile && made < cells; y--)
			for (int x = tx * WorldScale.NoitaPixelsPerTile; x < tx * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile && made < cells; x++)
				if (World.Get(x, y) == 0 && !World.IsExternalSolid(x, y) && World.Set(x, y, to))
					made++;
		int remaining = amount - made * WorldScale.LiquidPerPixel;
		liquids.SetLiquid(tx, ty, remaining == 0 ? (byte)0 : kind, (byte)remaining);
		return made;
	}

	/// <summary>Noita material a tile's Terraria liquid moves as (water, lava, Terraria's honey and shimmer), 0 for none.</summary>
	public static ushort LiquidMaterial(int tx, int ty)
	{
		if (World == null || !WorldGen.InWorld(tx, ty))
			return 0;
		byte kind = SpellTerrain.Liquids.LiquidAt(tx, ty, out _);
		return kind < Rules.LiquidMaterial.Length ? Rules.LiquidMaterial[kind] : (ushort)0;
	}

	private static ushort Dominant(Dictionary<ushort, int> products)
	{
		ushort best = 0;
		int n = -1;
		foreach (var (m, c) in products) {
			if (c > n) {
				best = m;
				n = c;
			}
		}
		return best;
	}

	private static void ApplyExplosion(CellEvent e)
	{
		float radius = BitConverter.Int32BitsToSingle(e.B);
		if (e.Kind == CellEventKind.Explode) Explode(e.X, e.Y, (ushort)e.A, radius);
		else if ((uint)e.A < (uint)World.Rules.Reactions.Length) Explode(e.X, e.Y, World.Rules.Reactions[e.A].Def.Explosion, radius);
	}

	internal static event Action<int, int, ushort, float> BurningMaterialExploded;

	/// <summary>Dispatches the installed explosion configuration with the radius computed by the material worker.</summary>
	internal static void Explode(int x, int y, ushort material, float radius)
	{
		if (material >= Rules.Defs.Count || Rules.Defs[material].Explosion is not { } config) return;
		Explode(x, y, config, radius, looseBurn: true);
		if (!Multiplayer.TerrainPrediction.Simulating) BurningMaterialExploded?.Invoke(x, y, material, radius);
	}

	private static void Explode(int x, int y, System.Xml.Linq.XElement cfg, float radius, bool looseBurn = false)
	{
		if (cfg == null || ReactionWorld is not { } tw) return;
		var comp = new NoitaComponent("ExplosionComponent");
		foreach (var a in cfg.Attributes())
			comp.SetObjectField("config_explosion", a.Name.LocalName, a.Value);
		comp.SetObjectField("config_explosion", "explosion_radius", radius.ToString(System.Globalization.CultureInfo.InvariantCulture));
		if (looseBurn) comp.SetObjectField("config_explosion", "never_cache", "0");
		Explosion.Do(tw, x, y, comp, "config_explosion", null, 1f);
	}

	// ---- tiles changed by Terraria (mining, placing, hammering, explosions): the cells' walls follow

	public static void TileChanged(int i, int j, bool wake = true)
	{
		if (World is not { } world) return;
		// Terraria can reframe the neighbouring bank when a tile is placed or removed.
		const int side = WorldScale.NoitaPixelsPerTile;
		world.RefreshSolids((i - 1) * side, (j - 1) * side, (i + 2) * side - 1, (j + 2) * side - 1, wake);
		// Removing support or reshaping the shore can open a path without changing any LiquidAmount.
		// Refresh the occupancy of the changed tile and schedule the nearby pool immediately.
		WakeLiquid(i, j);
		WakeLiquid(i, j - 1);
		WakeLiquid(i, j + 1);
		WakeLiquid(i - 1, j);
		WakeLiquid(i + 1, j);

		void WakeLiquid(int x, int y)
		{
			if (WorldGen.InWorld(x, y) && Main.tile[x, y].LiquidAmount > 0) world.Disturb(x, y);
		}
	}

	public static void TilesChanged(int i0, int j0, int i1, int j1)
	{
		if (World != null)
			World.RefreshSolids(i0 * WorldScale.NoitaPixelsPerTile, j0 * WorldScale.NoitaPixelsPerTile, i1 * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask, j1 * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask);
	}

	private static void KillTile(On_WorldGen.orig_KillTile orig, int i, int j, bool fail, bool effectOnly, bool noItem)
	{
		orig(i, j, fail, effectOnly, noItem);
		if (!fail && !effectOnly) {
			if (!Main.tile[i, j].HasTile) {
				State.MatterSupportedFallingTiles.Remove(new Point(i, j));
				TWorld.Instance?.ElectricTerminals.NativeCutTileChanged(i, j);
				GroundBites.Forget(i, j);
				CrystallizedAppearance.Forget(i, j);
			}
			TileChanged(i, j, GroundBites.WakeOnKill(i, j));
		}
	}

	private static bool PlaceTile(On_WorldGen.orig_PlaceTile orig, int i, int j, int type, bool mute, bool forced, int plr, int style)
	{
		if (LooseFootingProjectiles.FallingBlockLanding && !WorldGen.gen &&
			LooseTorchPlacement.ShouldBlockFallingLanding(i, j, type))
			return false;
		bool placed;
		if (LooseFootingProjectiles.FallingBlockLanding) {
			using var _ = LooseFootingProjectiles.PauseFallingLanding();
			placed = orig(i, j, type, mute, forced, plr, style);
		}
		else {
			placed = orig(i, j, type, mute, forced, plr, style);
		}
		if (placed) {
			if (!LooseTorchPlacement.IsFallingTile(type))
				State.MatterSupportedFallingTiles.Remove(new Point(i, j));
			TWorld.Instance?.ElectricTerminals.NativeCutTileChanged(i, j);
			GroundBites.Forget(i, j);
			CrystallizedAppearance.Forget(i, j);
			TileChanged(i, j);
		}
		return placed;
	}

	private static bool ReplaceTile(On_WorldGen.orig_ReplaceTile orig, int x, int y, ushort targetType, int targetStyle)
	{
		int ax = x, ay = y, width = 1, height = 1;
		bool wasNoita = false;
		if (WorldGen.InWorld(x, y)) {
			Tile before = Main.tile[x, y];
			if (before.HasTile) {
				ushort oldType = before.TileType;
				if (TileID.Sets.BasicChest[oldType]) {
					ax -= before.TileFrameX % 36 / 18;
					ay -= before.TileFrameY % 36 / 18;
					width = 2; height = 2;
				}
				else if (TileID.Sets.BasicDresser[oldType] || TileID.Sets.Campfire[oldType]) {
					ax -= before.TileFrameX % 54 / 18;
					ay -= before.TileFrameY % 36 / 18;
					width = 3; height = 2;
				}
				wasNoita = NW.NoitaTileKinds.IsNoitaTile(oldType);
			}
		}
		bool previousReplacing = _replacingTile;
		bool replaced;
		_replacingTile = true;
		try {
			replaced = orig(x, y, targetType, targetStyle);
		}
		finally {
			_replacingTile = previousReplacing;
		}
		if (replaced) {
			for (int ty = ay; ty < ay + height; ty++) {
				for (int tx = ax; tx < ax + width; tx++) {
					if (!WorldGen.InWorld(tx, ty))
						continue;
					if (!LooseTorchPlacement.IsFallingTile(targetType))
						State.MatterSupportedFallingTiles.Remove(new Point(tx, ty));
					TWorld.Instance?.ElectricTerminals.NativeCutTileChanged(tx, ty);
					GroundBites.Forget(tx, ty);
					CrystallizedAppearance.Forget(tx, ty);
					if (wasNoita && !NW.NoitaTileKinds.IsNoitaTile(Main.tile[tx, ty].TileType)) {
						NW.NoitaTileData.Set(tx, ty, 0, 0, NW.NoitaTileData.BiomeAt(tx, ty));
						NW.NoitaTileData.Touch(tx, ty);
						Tile tile = Main.tile[tx, ty];
						if (tile.HasTile && !TileID.Sets.Platforms[tile.TileType]) {
							tile.Slope = SlopeType.Solid;
							tile.IsHalfBlock = false;
						}
					}
				}
			}
			if (width == 1 && height == 1) {
				TileChanged(ax, ay);
				WorldGen.SquareTileFrame(ax, ay);
			}
			else
				TileAreaChanged(ax, ay, width, height);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(ax, ay, width, height);
		}
		return replaced;
	}

	private static void TileAreaChanged(int x0, int y0, int width, int height, bool wake = true)
	{
		if (World is not { } world)
			return;
		int minX = Math.Max(0, x0 - 1), minY = Math.Max(0, y0 - 1);
		int maxX = Math.Min(Main.maxTilesX - 1, x0 + width), maxY = Math.Min(Main.maxTilesY - 1, y0 + height);
		const int side = WorldScale.NoitaPixelsPerTile;
		world.RefreshSolids(minX * side, minY * side, (maxX + 1) * side - 1, (maxY + 1) * side - 1, wake);
		for (int ty = minY; ty <= maxY; ty++)
			for (int tx = minX; tx <= maxX; tx++)
				if (Main.tile[tx, ty].LiquidAmount > 0)
					world.Disturb(tx, ty);
	}

	private static bool OpenDoor(On_WorldGen.orig_OpenDoor orig, int i, int j, int direction)
	{
		bool opened = orig(i, j, direction);
		if (opened && !WorldGen.gen) {
			TileAreaChanged(i - 1, j - 2, 3, 5);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(Math.Max(0, i - 1), Math.Max(0, j - 2), 3, 5);
		}
		return opened;
	}

	private static bool CloseDoor(On_WorldGen.orig_CloseDoor orig, int i, int j, bool forced)
	{
		bool closed = orig(i, j, forced);
		if (closed && !WorldGen.gen) {
			TileAreaChanged(i - 1, j - 2, 3, 5);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(Math.Max(0, i - 1), Math.Max(0, j - 2), 3, 5);
		}
		return closed;
	}

	private static bool ShiftTrapdoor(On_WorldGen.orig_ShiftTrapdoor orig, int x, int y, bool playerAbove, int onlyCloseOrOpen)
	{
		bool shifted = orig(x, y, playerAbove, onlyCloseOrOpen);
		if (shifted && !WorldGen.gen) {
			TileAreaChanged(x - 1, y - 1, 3, 3);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(Math.Max(0, x - 1), Math.Max(0, y - 1), 3, 3);
		}
		return shifted;
	}

	private static bool ShiftTallGate(On_WorldGen.orig_ShiftTallGate orig, int x, int y, bool closing, bool forced)
	{
		bool shifted = orig(x, y, closing, forced);
		if (shifted && !WorldGen.gen) {
			TileAreaChanged(x, y - 4, 1, 9);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(Math.Max(0, x), Math.Max(0, y - 4), 1, 9);
		}
		return shifted;
	}

	private static bool PlaceTileObject(On_TileObject.orig_Place orig, TileObject toBePlaced)
	{
		bool placed = orig(toBePlaced);
		if (placed && !WorldGen.gen && toBePlaced.type >= 0 && toBePlaced.type < Main.tileSolid.Length &&
			Main.tileSolid[toBePlaced.type] && !Main.tileSolidTop[toBePlaced.type]) {
			TileObjectData data = TileObjectData.GetTileData(toBePlaced.type, toBePlaced.style, toBePlaced.alternate);
			int w = Math.Max(1, data?.Width ?? 1);
			int h = Math.Max(1, data?.Height ?? 1);
			int x0 = toBePlaced.xCoord, y0 = toBePlaced.yCoord;
			for (int ty = y0; ty < y0 + h; ty++)
				for (int tx = x0; tx < x0 + w; tx++) {
					if (!WorldGen.InWorld(tx, ty))
						continue;
					GroundBites.Forget(tx, ty);
					CrystallizedAppearance.Forget(tx, ty);
				}
			TileAreaChanged(x0, y0, w, h);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(x0, y0, w, h);
		}
		return placed;
	}

	private static bool CanPoundTile(On_WorldGen.orig_CanPoundTile orig, int x, int y)
	{
		if (!WorldGen.gen && WorldGen.InWorld(x, y) && GroundBites.IsPixelShaped(x, y))
			return false;
		return orig(x, y);
	}

	private static bool SlopeTile(On_WorldGen.orig_SlopeTile orig, int i, int j, int slope, bool noEffects)
	{
		bool changed = orig(i, j, slope, noEffects);
		if (changed) {
			GroundBites.Reshaped(i, j);
			TileChanged(i, j);
		}
		return changed;
	}

	private static bool PoundTile(On_WorldGen.orig_PoundTile orig, int i, int j)
	{
		bool changed = orig(i, j);
		if (changed) {
			GroundBites.Reshaped(i, j);
			TileChanged(i, j);
		}
		return changed;
	}

	private static bool SpawnFallingBlockProjectile(On_WorldGen.orig_SpawnFallingBlockProjectile orig,
		int i, int j, Tile tileCache, Tile tileTopCache, Tile tileBottomCache, int type)
	{
		bool spawned = orig(i, j, tileCache, tileTopCache, tileBottomCache, type);
		if (spawned) {
			State.MatterSupportedFallingTiles.Remove(new Point(i, j));
			TWorld.Instance?.ElectricTerminals.NativeCutTileChanged(i, j);
			GroundBites.Forget(i, j);
			CrystallizedAppearance.Forget(i, j);
			TileChanged(i, j, wake: true);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(i, j);
		}
		return spawned;
	}

	private static bool VanillaBlockBelowMakesSandFall(int i, int j)
	{
		bool previous = _bypassMatterSandSupport;
		_bypassMatterSandSupport = true;
		try {
			return WorldGen.BlockBelowMakesSandFall(i, j);
		}
		finally {
			_bypassMatterSandSupport = previous;
		}
	}

	private static bool BlockBelowMakesSandFall(On_WorldGen.orig_BlockBelowMakesSandFall orig, int i, int j)
	{
		if (!orig(i, j))
			return false;
		if (_bypassMatterSandSupport || WorldGen.gen || !WorldGen.InWorld(i, j + 1))
			return true;
		if (LooseFootingContacts.World is { } world) {
			Func<int, int, CellWorld> viewAt = Main.netMode == NetmodeID.MultiplayerClient &&
				Multiplayer.TerrainPrediction.PlayerMatterAt != null
				? Multiplayer.TerrainPrediction.PlayerCellWorld
				: null;
			if (LooseFooting.SupportsFallingTile(world, i, j + 1, viewAt)) {
				if (Core.Multiplayer.Authority.Write() && WorldGen.InWorld(i, j)) {
					Tile self = Main.tile[i, j];
					if (self.HasUnactuatedTile && LooseTorchPlacement.IsFallingTile(self.TileType))
						State.MatterSupportedFallingTiles.Add(new Point(i, j));
				}
				return false;
			}
		}
		return true;
	}

	internal static void NotifyMatterSupportChanged(int tx, int ty)
	{
		if (!Core.Multiplayer.Authority.Write() || WorldGen.gen || !WorldGen.InWorld(tx, ty - 1))
			return;
		int ay = ty - 1;
		Tile above = Main.tile[tx, ay];
		if (!above.HasUnactuatedTile || !LooseTorchPlacement.IsFallingTile(above.TileType))
			return;
		if (WorldGen.BlockBelowMakesSandFall(tx, ay)) {
			State.MatterSupportedFallingTiles.Remove(new Point(tx, ay));
			WorldGen.SquareTileFrame(tx, ay);
		}
	}

	private static void WakeMatterSupportedFallingTiles(long minChangedFrame)
	{
		if (!Core.Multiplayer.Authority.Write() || WorldGen.gen || World is not { } world)
			return;
		List<Point> checks = State.FallingSupportChecks;
		HashSet<Point> checkSet = State.FallingSupportCheckSet;
		checks.Clear();
		checkSet.Clear();

		if (State.MatterSupportedFallingTiles.Count > 0) {
			List<Point> stale = null;
			foreach (Point p in State.MatterSupportedFallingTiles) {
				if (!WorldGen.InWorld(p.X, p.Y)) {
					(stale ??= new()).Add(p);
					continue;
				}
				Tile t = Main.tile[p.X, p.Y];
				if (!t.HasUnactuatedTile || !LooseTorchPlacement.IsFallingTile(t.TileType)) {
					(stale ??= new()).Add(p);
					continue;
				}
				// Reclaim entries once vanilla Terraria itself supports the falling tile (e.g. crystallization or placed block).
				if (!VanillaBlockBelowMakesSandFall(p.X, p.Y)) {
					(stale ??= new()).Add(p);
					continue;
				}
				if (!LooseFooting.SupportsFallingTile(world, p.X, p.Y + 1)) {
					(stale ??= new()).Add(p);
					if (checkSet.Add(p))
						checks.Add(p);
				}
			}
			if (stale != null)
				foreach (Point p in stale)
					State.MatterSupportedFallingTiles.Remove(p);
		}

		// Also inspect every chunk whose blocks changed since the previous step (including sleeping chunks modified
		// between steps via LiftForDisplacement/ClearCell and frame-0 writes since BlockChanged initializes to -1),
		// so falling blocks resting on Noita matter after reload still wake when support is cleared.
		int threshold = (int)minChangedFrame;
		List<CellChunk> changedChunks = State.BlockChangedChunks;
		changedChunks.Clear();
		world.DrainBlockChangedChunks(changedChunks);
		for (int cIdx = 0; cIdx < changedChunks.Count; cIdx++) {
			CellChunk chunk = changedChunks[cIdx];
			int[] blockChanged = chunk.BlockChanged;
			int baseTx = chunk.CX * CellChunk.TilesPerSide;
			int baseTy = chunk.CY * CellChunk.TilesPerSide;
			for (int b = 0; b < CellChunk.TileCount; b++) {
				if (blockChanged[b] < threshold)
					continue;
				int tx = baseTx + (b & CellChunk.TileSideMask);
				int ay = baseTy + (b >> CellChunk.TileSideBits) - 1;
				if (!WorldGen.InWorld(tx, ay))
					continue;
				Tile above = Main.tile[tx, ay];
				if (!above.HasUnactuatedTile || !LooseTorchPlacement.IsFallingTile(above.TileType))
					continue;
				if (WorldGen.BlockBelowMakesSandFall(tx, ay)) {
					var pt = new Point(tx, ay);
					if (checkSet.Add(pt))
						checks.Add(pt);
				}
			}
		}
		changedChunks.Clear();

		for (int k = 0; k < checks.Count; k++) {
			Point p = checks[k];
			State.MatterSupportedFallingTiles.Remove(p);
			Tile t = Main.tile[p.X, p.Y];
			if (t.HasUnactuatedTile && LooseTorchPlacement.IsFallingTile(t.TileType))
				WorldGen.SquareTileFrame(p.X, p.Y);
		}
		checks.Clear();
		checkSet.Clear();
	}

	/// <summary>Refreshes solid chemistry materials across the 3×3 neighborhood protected by wall (i, j).</summary>
	public static void WallChanged(int i, int j)
	{
		if (World is not { } world) return;
		const int side = WorldScale.NoitaPixelsPerTile;
		const int pad = BuildingProtection.BorderTiles;
		world.RefreshSolids((i - pad) * side, (j - pad) * side, (i + pad + 1) * side - 1, (j + pad + 1) * side - 1, wake: true);
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.TileChanged(i, j);
	}

	private static void PlaceWall(On_WorldGen.orig_PlaceWall orig, int i, int j, int type, bool mute)
	{
		bool inWorld = World != null && WorldGen.InWorld(i, j) && (uint)i < Main.tile.Width && (uint)j < Main.tile.Height;
		bool hadHouseWall = inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType);
		orig(i, j, type, mute);
		if (inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType) != hadHouseWall)
			WallChanged(i, j);
	}

	private static void KillWall(On_WorldGen.orig_KillWall orig, int i, int j, bool fail)
	{
		bool inWorld = !fail && World != null && WorldGen.InWorld(i, j) && (uint)i < Main.tile.Width && (uint)j < Main.tile.Height;
		bool hadHouseWall = inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType);
		orig(i, j, fail);
		if (inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType) != hadHouseWall)
			WallChanged(i, j);
	}

	private static bool ReplaceWall(On_WorldGen.orig_ReplaceWall orig, int x, int y, ushort targetWall)
	{
		bool inWorld = World != null && WorldGen.InWorld(x, y) && (uint)x < Main.tile.Width && (uint)y < Main.tile.Height;
		bool hadHouseWall = inWorld && TerrainProtection.IsHouseWall(Main.tile[x, y].WallType);
		bool replaced = orig(x, y, targetWall);
		if (replaced && inWorld && TerrainProtection.IsHouseWall(Main.tile[x, y].WallType) != hadHouseWall)
			WallChanged(x, y);
		return replaced;
	}

	private static void ConvertWall(On_WorldGen.orig_ConvertWall orig, int i, int j, int wallType)
	{
		bool inWorld = World != null && WorldGen.InWorld(i, j) && (uint)i < Main.tile.Width && (uint)j < Main.tile.Height;
		bool hadHouseWall = inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType);
		orig(i, j, wallType);
		if (inWorld && TerrainProtection.IsHouseWall(Main.tile[i, j].WallType) != hadHouseWall)
			WallChanged(i, j);
	}

	// ---- saving: material names (ids can change between Noita versions) + run-length encoded chunks

	internal sealed record SaveCapture(List<CellChunk.SaveSnapshot> Chunks, CellWorld.PendingMatter[] Pending,
		List<TagCompound> HostLiquids, NoitaMaterials Rules, TagCompound Fungal, (int Accepted, int Wait, int Storm) Rain,
		uint FactoryRandom, CellWorld.WorkerSeedSave WorkerSeeds);
	internal static double LastSaveEncodeMs;
	internal static event Action<CellWorld> SaveRestored;
	internal static SaveCapture CaptureSaveData()
	{
		if (World is not { } world) return null;
		var snapshot = new List<CellChunk.SaveSnapshot>();
		var hostLiquids = new List<TagCompound>();
		var savedRules = world.Rules;
		var fungal = FungalShiftRuntime.Capture(Main.GameUpdateCount);
		var rain = Rain.Capture(world.Frame);
		if (world.Events.Any(e => e.NaturalBoxHeat || e.TerminalBoxHeat) || Reactions.PixelHits.Any(hit => hit.NaturalExpected != 0))
			NoitaWorldMod.Instance?.Logger.Warn("Matter: uncommitted natural heat detected during world capture; proceeding with safe snapshot.");
		var pending = world.CapturePendingMatter();
		var liquidChunks = new HashSet<Point>(State.LiquidChunks);
		foreach (CellChunk c in world.Chunks) {
			if (c.Population > 0) snapshot.Add(c.CaptureForSave());
			liquidChunks.Add(new Point(c.CX, c.CY));
		}
		// These host amounts belong to the same instant as the cells they exchanged with.
		foreach (Point c in liquidChunks) {
			var liquid = new byte[CellChunk.TileCount * 2];
			for (int b = 0; b < CellChunk.TileCount; b++) {
				int x = c.X * CellChunk.TilesPerSide + (b & CellChunk.TileSideMask);
				int y = c.Y * CellChunk.TilesPerSide + (b >> CellChunk.TileSideBits);
				if (!WorldGen.InWorld(x, y)) continue;
				Tile t = Main.tile[x, y]; liquid[b * 2] = (byte)t.LiquidType; liquid[b * 2 + 1] = t.LiquidAmount;
			}
			hostLiquids.Add(new TagCompound { ["x"] = c.X, ["y"] = c.Y, ["d"] = liquid });
		}
		return new(snapshot, pending, hostLiquids, savedRules, fungal, rain, world.FactoryRandom, world.CaptureWorkerSeeds());
	}
	public override void SaveWorldData(TagCompound tag)
	{
		SaveCapture saved = NativeGoldSaving.MatterSnapshot;
		if (saved == null) NativeGoldSaving.Capture(() => saved = CaptureSaveData());
		if (saved == null) return;
		EncodeSaveData(tag, saved);
	}
	private static byte SavedFall(CellMaterialTable table, ushort material, byte fall) =>
		table.Kind[material] == CellKind.Liquid && !table.Slime[material] ? (byte)0 : fall;

	private static bool IsSavedBarrelMaterial(NoitaMaterials rules, ushort material) =>
		material != 0 && (material == rules.Id("water") || material == rules.Id("steam") ||
			material == rules.Id("ice_static") || material == rules.Id("mud"));

	private static uint SafeUnsigned(long value, ref int repaired)
	{
		if (value is >= 0 and <= uint.MaxValue) return (uint)value;
		repaired++;
		return 0u;
	}

	private static ushort SafeUshort(int value, ref int repaired)
	{
		if (value is >= 0 and <= ushort.MaxValue) return (ushort)value;
		repaired++;
		return (ushort)Math.Clamp(value, 0, ushort.MaxValue);
	}

	private static sbyte SafeSbyte(int value, ref int repaired)
	{
		if (value is >= sbyte.MinValue and <= sbyte.MaxValue) return (sbyte)value;
		repaired++;
		return (sbyte)Math.Clamp(value, sbyte.MinValue, sbyte.MaxValue);
	}

	internal static void EncodeSaveData(TagCompound tag, SaveCapture saved)
	{
		long started = Stopwatch.GetTimestamp();
		var (snapshot, pending, hostLiquids, savedRules, fungal, rain, factoryRandom, workerSeeds) = saved;
		var names = new List<string> { "" };
		var index = new Dictionary<ushort, ushort> { [0] = 0 };
		var chunks = new List<TagCompound>();
		foreach (CellChunk.SaveSnapshot c in snapshot) {
			var (materials, life, flags, born, heat, vx, rest, fall, origins) = c.ReadCells();
			var data = new List<byte>(256);
			int i = 0;
			while (i < CellChunk.Area) {
				ushort m = materials[i];
				int run = 1;
				while (i + run < CellChunk.Area && run < ushort.MaxValue && materials[i + run] == m)
					run++;
				if (!index.TryGetValue(m, out ushort k)) {
					index[m] = k = (ushort)names.Count;
					names.Add(savedRules.Table.Name(m));
				}
				data.Add((byte)k);
				data.Add((byte)(k >> 8));
				data.Add((byte)run);
				data.Add((byte)(run >> 8));
				i += run;
			}
			var chunk = new TagCompound { ["x"] = c.X, ["y"] = c.Y, ["d"] = data.ToArray() };
			var enemies = new List<int>();
			var perkPowders = new List<int>();
			var motionCells = new List<int>();
			var motion = new List<int>();
			var motionVx = new List<int>();
			for (int s = 0; s < CellChunk.Area; s++) {
				ushort material = materials[s];
				if (material == 0) continue;
				if ((flags[s] & CellChunk.EnemyMatter) != 0) enemies.Add(s);
				if ((flags[s] & CellChunk.PerkPowder) != 0) perkPowders.Add(s);
				int state = flags[s] & SavedMotionFlags;
				CellKind kind = savedRules.Table.Kind[material];
				// A cold-loaded ordinary liquid starts with the constructor's zero fall speed.
				byte savedFall = SavedFall(savedRules.Table, material, fall[s]);
				if (!savedRules.Table.KeepsPausedFall(material) || savedFall == 0)
					state &= ~CellChunk.FallPaused;
				// An extinguished, normally burning material must also override its creation state on load.
				bool startsBurning = savedRules.OnFireByDefault[material] && kind != CellKind.Fire;
				float cellVx = float.IsFinite(vx[s]) ? vx[s] : 0f;
				if (state != 0 || heat[s] != savedRules.TemperatureOfFire[material] || cellVx != 0 || rest[s] != 0 || savedFall != 0 || startsBurning) {
					motionCells.Add(s);
					motion.Add(state | (byte)heat[s] << 8 | rest[s] << 16 | savedFall << 24);
					motionVx.Add(BitConverter.SingleToInt32Bits(cellVx));
				}
			}
			if (c.Damage != null) {
				var worn = new List<int>();
				for (int cell = 0; cell < CellChunk.Area; cell++)
					if (materials[cell] != 0 && c.Damage[cell] > 0) { worn.Add(cell); worn.Add(c.Damage[cell]); }
				if (worn.Count > 0) chunk["cellDamage"] = worn.ToArray();
			}
			if (c.BarrelWater.Length != 0) {
				var barrel = new List<int>(c.BarrelWater.Length);
				int prevBarrel = -1;
				foreach (int at in c.BarrelWater) {
					if (at <= prevBarrel || at >= CellChunk.Area || !IsSavedBarrelMaterial(savedRules, materials[at])) continue;
					barrel.Add(at);
					prevBarrel = at;
				}
				if (barrel.Count > 0) chunk["barrelWater"] = barrel.ToArray();
			}
			chunk["motionCells"] = motionCells.ToArray();
			chunk["motion"] = motion.ToArray();
			chunk["motionVx"] = motionVx.ToArray();
			if (c.VerticalSpeeds is { } speeds) {
				var vertical = new List<int>();
				for (int pixel = 0; pixel < speeds.Length; pixel++) {
					ushort material = materials[pixel];
					uint bits = speeds[pixel];
					if (bits == 0 || material == 0 || !savedRules.Table.KeepsPausedFall(material) ||
						SavedFall(savedRules.Table, material, fall[pixel]) == 0 || !CellChunk.ValidExplicitVerticalSpeed(bits))
						continue;
					vertical.Add(pixel);
					vertical.Add(unchecked((int)bits));
				}
				if (vertical.Count > 0) chunk["motionVy"] = vertical.ToArray();
			}
			if (c.NaturalHeatWords is { } words) {
				var cells = new List<int>();
				for (int word = 0; word < words.Length; word++)
					for (ulong bits = unchecked((ulong)words[word]); bits != 0; bits &= bits - 1) {
						int at = word * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits);
						ushort material = materials[at];
						if (material != 0 && (savedRules.Table.Kind[material] == CellKind.Fire ||
							material == savedRules.Id("wood_static") && (flags[at] & CellChunk.Burning) != 0))
							cells.Add(at);
					}
				if (cells.Count != 0) chunk["naturalBoxHeat"] = cells.ToArray();
			}
			if (c.TerminalHeatWords is { } terminalWords) {
				var hot = new List<int>();
				for (int word = 0; word < terminalWords.Length; word++)
					for (ulong bits = unchecked((ulong)terminalWords[word]); bits != 0; bits &= bits - 1) {
						int at = word * 64 + System.Numerics.BitOperations.TrailingZeroCount(bits);
						ushort material = materials[at];
						if (material != 0 && (savedRules.Table.Kind[material] == CellKind.Fire ||
							savedRules.Burnable[material] && (flags[at] & CellChunk.Burning) != 0)) hot.Add(at);
					}
				if (hot.Count != 0) chunk["terminalBoxHeat"] = hot.ToArray();
			}
			if (enemies.Count > 0) chunk["enemy"] = enemies.ToArray();
			if (perkPowders.Count > 0) chunk["perkPowder"] = perkPowders.ToArray();
			var gasCells = new List<int>(); var gasMoves = new List<int>();
			for (int at = 0; at < CellChunk.Area; at++)
				if (materials[at] != 0 && savedRules.Table.Kind[materials[at]] == CellKind.Gas &&
					(savedRules.Table.Lifetime[materials[at]] > 0 || life[at] != 0)) {
					gasCells.Add(at); gasMoves.Add(life[at]);
				}
			chunk["gasCells"] = gasCells.ToArray(); chunk["gasMoves"] = gasMoves.ToArray();
			var bornCells = new List<int>();
			var cellAges = new List<int>();
			for (int s = 0; s < CellChunk.Area; s++)
				if (materials[s] != 0 && (savedRules.Table.Kind[materials[s]] == CellKind.Fire || savedRules.Table.UsesBirthFrame[materials[s]])) {
					bornCells.Add(s);
					cellAges.Add(unchecked((int)(c.Frame - born[s])));
				}
			if (bornCells.Count > 0) {
				chunk["bornCells"] = bornCells.ToArray();
				chunk["cellAges"] = cellAges.ToArray();
			}
			var awake = new List<int>();
			var flashAges = new List<byte>();
			for (int s = 0; s < CellChunk.Area; s++)
				if (materials[s] != 0 && (flags[s] & CellChunk.SeaFlash) != 0) {
					awake.Add(s);
					flashAges.Add((byte)c.FlashAge(s));
				}
			if (awake.Count > 0) {
				chunk["aw"] = awake.ToArray();
				chunk["fa"] = flashAges.ToArray();
			}
			var colourCells = new List<int>(); var colourOrigins = new List<int>();
			var madeColours = new List<int>(); var stains = new List<int>();
			for (int cell = 0; cell < CellChunk.Area; cell++) {
				if (materials[cell] == 0) continue;
				uint currentOrigin = (uint)(ushort)((c.X << CellChunk.Bits) + (cell & CellChunk.Mask)) |
					(uint)(ushort)((c.Y << CellChunk.Bits) + (cell >> CellChunk.Bits)) << 16;
				uint made = c.Made?[cell] ?? 0, stain = c.Stain?[cell] ?? 0;
				if (made == 0 && stain == 0 && origins[cell] == currentOrigin) continue;
				colourCells.Add(cell); colourOrigins.Add(unchecked((int)origins[cell]));
				madeColours.Add(unchecked((int)made)); stains.Add(unchecked((int)stain));
			}
			if (colourCells.Count > 0) {
				chunk["colourCells"] = colourCells.ToArray(); chunk["colourOrigins"] = colourOrigins.ToArray();
				chunk["madeColours"] = madeColours.ToArray(); chunk["stains"] = stains.ToArray();
			}
			if (c.Fragments != null) {
				var sources = new List<int>();
				for (int cell = 0; cell < CellChunk.Area; cell++)
					if (materials[cell] != 0 && c.Fragments[cell] is { IsPresent: true } fragment) {
						sources.Add(cell); sources.Add(unchecked((int)fragment.Packed)); sources.Add(unchecked((int)(fragment.Packed >> 32)));
					}
				if (sources.Count > 0) chunk["fragmentSources"] = sources.ToArray();
			}
			if (c.GroundSprites != null) chunk["groundSprites"] = GroundSpriteCodec.EncodeSlots(c.GroundSprites);
			chunks.Add(chunk);
		}
		var loose = new List<TagCompound>();
		foreach (var cell in pending) {
			var item = new TagCompound { ["x"] = cell.X, ["y"] = cell.Y,
				["m"] = savedRules.Table.Name(cell.Material), ["f"] = cell.SourceFlags };
			if (cell.Damage != 0) {
				item["damage"] = cell.Damage; item["damageStain"] = (long)cell.DamageStain; item["damageMade"] = (long)cell.DamageMade;
			}
			if (cell.BarrelWater) item["barrelWater"] = true;
			if (cell.Emitter is { } emitter) {
				item["emitterCell"] = new TagCompound { ["age"] = (long)emitter.Age, ["life"] = (int)emitter.Life,
					["direction"] = (int)emitter.Direction, ["colour"] = (long)emitter.Colour, ["expires"] = emitter.ExpiresIfUnplaced };
				if (emitter.WaitFrames is int wait) item.GetCompound("emitterCell")["wait"] = wait;
			}
			if (cell.Fragment.IsPresent) item["fragment"] = unchecked((long)cell.Fragment.Packed);
			if (cell.TerminalBoxHeat) item["terminalBoxHeat"] = true;
			if (cell.Heat is { } heat)
				item[cell.CarriedLiquid ? "carriedLiquid" : cell.GroundSprite != null ? "groundSpriteCell" : "naturalHeat"] = new TagCompound {
					["life"] = (int)heat.Life, ["age"] = (long)heat.Age, ["temperature"] = (int)heat.Temperature,
					["drift"] = heat.Drift, ["rest"] = heat.Rest, ["fall"] = heat.Fall,
					["origin"] = (long)heat.Origin, ["stain"] = (long)heat.Stain, ["made"] = (long)heat.Made,
					["shock"] = heat.ShockAge, ["verticalSpeed"] = (long)heat.VerticalSpeedBits,
				};
			if (cell.GroundSprite is { } sprite) item["groundSprite"] = EncodeSavedGroundSprite(sprite);
			loose.Add(item);
		}
		if (fungal != null) tag["matterFungalShift"] = fungal;
		tag["matterFactoryRandom"] = (long)factoryRandom;
		tag["matterWorkerSeedNext"] = (long)workerSeeds.Next;
		tag["matterWorkerSeedIdle"] = workerSeeds.Idle;
		tag["matterWorkerSeedAssigned"] = workerSeeds.Assigned;
		if (rain.Accepted > 0) tag["matterRainAccepted"] = rain.Accepted;
		if (rain.Wait > 0) tag["matterRainWait"] = rain.Wait;
		if (rain.Storm > 0) tag["matterRainStorm"] = rain.Storm;
		if (loose.Count > 0) tag["matterPending"] = loose;
		if (hostLiquids.Count > 0) tag["matterLiquids"] = hostLiquids;
		if (chunks.Count == 0 && loose.Count == 0 && hostLiquids.Count == 0) { LastSaveEncodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds; return; }
		tag["matterNames"] = names;
		tag["matterChunks"] = chunks;
		LastSaveEncodeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
	}

	private static CellWorld.PendingNaturalHeat? ReadPendingNaturalHeat(TagCompound entry, ref int repaired)
	{
		string key = entry.ContainsKey("carriedLiquid") ? "carriedLiquid" : entry.ContainsKey("groundSprite") ? "groundSpriteCell" : "naturalHeat";
		if (!entry.ContainsKey(key)) return null;
		var heat = entry.GetCompound(key);
		float drift = heat.GetFloat("drift");
		if (!float.IsFinite(drift)) {
			drift = 0f;
			repaired++;
		}
		return new(
			SafeUshort(heat.GetInt("life"), ref repaired),
			SafeUnsigned(heat.GetLong("age"), ref repaired),
			SafeSbyte(heat.GetInt("temperature"), ref repaired),
			drift,
			heat.GetByte("rest"),
			heat.GetByte("fall"),
			SafeUnsigned(heat.GetLong("origin"), ref repaired),
			SafeUnsigned(heat.GetLong("stain"), ref repaired),
			SafeUnsigned(heat.GetLong("made"), ref repaired),
			heat.GetLong("shock"),
			SafeUnsigned(heat.GetLong("verticalSpeed"), ref repaired));
	}

	public override void LoadWorldData(TagCompound tag)
	{
		var logger = (Mod ?? NoitaWorldMod.Instance)?.Logger;
		if (World is { } world)
			Rain.Restore(world.Frame, tag.GetInt("matterRainAccepted"), tag.GetInt("matterRainWait"), tag.GetInt("matterRainStorm"));
		if (World != null && tag.ContainsKey("matterFungalShift"))
			FungalShiftRuntime.Restore(World, tag.GetCompound("matterFungalShift"), Main.GameUpdateCount);
		if (World == null) return;
		int repairedPending = 0, discardedBarrel = 0, discardedMotion = 0, discardedVertical = 0,
			discardedGas = 0, discardedBorn = 0, discardedHeat = 0, discardedColour = 0,
			discardedDamage = 0, discardedGroundSprites = 0, discardedWorkerSeeds = 0;
		uint factoryRandom = World.FactoryRandom;
		if (tag.ContainsKey("matterFactoryRandom")) {
			long rawFactory = tag.GetLong("matterFactoryRandom");
			if (rawFactory is >= 0 and <= uint.MaxValue) factoryRandom = (uint)rawFactory;
			else discardedWorkerSeeds++;
		}
		if (!tag.ContainsKey("matterChunks")) {
			World.FactoryRandom = factoryRandom;
			RestoreSavedWorkerSeeds(tag, ref discardedWorkerSeeds);
			if (discardedWorkerSeeds > 0)
				logger?.Warn($"Matter: discarded {discardedWorkerSeeds} invalid saved worker-seed or RNG entries.");
			return;
		}
		if (tag.ContainsKey("matterLiquids"))
			foreach (TagCompound ct in tag.GetList<TagCompound>("matterLiquids")) {
				int cx = ct.GetInt("x"), cy = ct.GetInt("y"); byte[] liquid = ct.GetByteArray("d");
				State.LiquidChunks.Add(new Point(cx, cy));
				if (liquid.Length != CellChunk.TileCount * 2) continue;
				State.SavedLiquidsRestored = true;
				for (int b = 0; b < CellChunk.TileCount; b++) {
					int x = cx * CellChunk.TilesPerSide + (b & CellChunk.TileSideMask);
					int y = cy * CellChunk.TilesPerSide + (b >> CellChunk.TileSideBits);
					if (!WorldGen.InWorld(x, y)) continue;
					Tile t = Main.tile[x, y]; t.LiquidType = liquid[b * 2]; t.LiquidAmount = liquid[b * 2 + 1];
				}
			}
		IList<string> names = tag.GetList<string>("matterNames");
		var ids = new ushort[names.Count];
		for (int k = 0; k < names.Count; k++)
			ids[k] = names[k].Length == 0 ? (ushort)0 : Rules.Id(names[k]); // unknown (newer Noita?) → empty
		if (tag.ContainsKey("matterPending"))
			foreach (TagCompound pending in tag.GetList<TagCompound>("matterPending")) {
				int px = pending.GetInt("x"), py = pending.GetInt("y");
				ushort material = Rules.Id(pending.GetString("m"));
				bool barrel = pending.GetBool("barrelWater");
				if (barrel && (!World.InBounds(px, py) || !World.IsBarrelMaterial(material))) {
					barrel = false;
					repairedPending++;
				}
				CellWorld.PendingEmitterCell? birth = null;
				if (pending.ContainsKey("emitterCell")) {
					var e = pending.GetCompound("emitterCell");
					birth = new(
						SafeUnsigned(e.GetLong("age"), ref repairedPending),
						SafeUshort(e.GetInt("life"), ref repairedPending),
						SafeSbyte(e.GetInt("direction"), ref repairedPending),
						SafeUnsigned(e.GetLong("colour"), ref repairedPending),
						e.GetBool("expires"),
						e.ContainsKey("wait") ? e.GetInt("wait") : null);
				}
				int damage = pending.GetInt("damage");
				if (damage < 0) {
					damage = 0;
					repairedPending++;
				}
				World.RestorePendingMatter(new(px, py, material, pending.GetByte("f"),
					new(unchecked((ulong)pending.GetLong("fragment"))), Heat: ReadPendingNaturalHeat(pending, ref repairedPending),
					TerminalBoxHeat: pending.GetBool("terminalBoxHeat"), BarrelWater: barrel, CarriedLiquid: pending.ContainsKey("carriedLiquid"),
					Damage: damage,
					DamageStain: SafeUnsigned(pending.GetLong("damageStain"), ref repairedPending),
					DamageMade: SafeUnsigned(pending.GetLong("damageMade"), ref repairedPending),
					Emitter: birth) {
					GroundSprite = ReadSavedGroundSprite(pending, ref discardedGroundSprites),
				}, out int pendingRepairs);
				repairedPending += pendingRepairs;
			}
		int cells = 0;
		foreach (TagCompound ct in tag.GetList<TagCompound>("matterChunks")) {
			int cx = ct.GetInt("x"), cy = ct.GetInt("y");
			byte[] d = ct.GetByteArray("d");
			int i = 0;
			for (int p = 0; p + 3 < d.Length; p += 4) {
				int k = d[p] | d[p + 1] << 8, run = d[p + 2] | d[p + 3] << 8;
				ushort m = k < ids.Length ? ids[k] : (ushort)0;
				for (int r = 0; r < run && i < CellChunk.Area; r++, i++) {
					if (m == 0)
						continue;
					int x = (cx << CellChunk.Bits) + (i & CellChunk.Mask), y = (cy << CellChunk.Bits) + (i >> CellChunk.Bits);
					// as saved: the walls of tiles whose Noita pixels and bites load after this system are read again
					// before the first update (a bitten tile reads as whole until then), and what then overlaps a wall moves out
					if (World.Set(x, y, m, overwriteSolids: true, marks: true, allowTextureHoles: true))
						cells++;
				}
			}
			CellChunk chunk = World.GetChunk(cx, cy);
			if (ct.ContainsKey("barrelWater")) {
				int[] tagged = ct.GetIntArray("barrelWater");
				if (chunk == null) {
					discardedBarrel += tagged.Length;
				}
				else {
					var seen = new HashSet<int>();
					foreach (int at in tagged) {
						if (at is < 0 or >= CellChunk.Area || !seen.Add(at) || !World.IsBarrelMaterial(chunk.ReadMaterial(at))) {
							discardedBarrel++;
							continue;
						}
						chunk.SetBarrelWater(at, true);
					}
				}
			}
			int[] motionCells = ct.GetIntArray("motionCells"), motion = ct.GetIntArray("motion");
			int[] motionVx = ct.GetIntArray("motionVx");
			int motionCount = Math.Min(motionCells.Length, Math.Min(motion.Length, motionVx.Length));
			int motionMax = Math.Max(motionCells.Length, Math.Max(motion.Length, motionVx.Length));
			if (motionMax != motionCount) discardedMotion += motionMax - motionCount;
			if (motionCount > 0) {
				if (chunk == null) {
					discardedMotion += motionCount;
				}
				else {
					for (int s = 0; s < motionCount; s++) {
						int at = motionCells[s], state = motion[s];
						float vx = BitConverter.Int32BitsToSingle(motionVx[s]);
						if (at is < 0 or >= CellChunk.Area || chunk.Mat[at] == 0) {
							discardedMotion++;
							continue;
						}
						if ((state & 0xFF & ~SavedMotionFlags) != 0) discardedMotion++;
						if (!float.IsFinite(vx)) {
							vx = 0f;
							discardedMotion++;
						}
						byte restoredFall = (byte)(state >> 24);
						byte restoredFlags = (byte)(state & SavedMotionFlags);
						if ((restoredFlags & CellChunk.FallPaused) != 0 &&
							(restoredFall == 0 || !Rules.Table.KeepsPausedFall(chunk.Mat[at]))) {
							restoredFlags &= unchecked((byte)~CellChunk.FallPaused);
							discardedMotion++;
						}
						chunk.Flags[at] = (byte)((chunk.Flags[at] & ~SavedMotionFlags) | restoredFlags);
						chunk.Heat[at] = unchecked((sbyte)(state >> 8));
						chunk.Vx[at] = vx;
						chunk.Rest[at] = (byte)(state >> 16);
						chunk.Fall[at] = restoredFall;
					}
				}
			}
			int[] vertical = ct.GetIntArray("motionVy");
			if (vertical.Length > 0) {
				if (chunk == null) {
					discardedVertical += (vertical.Length + 1) / 2;
				}
				else {
					if (vertical.Length % 2 != 0) discardedVertical++;
					int limit = vertical.Length - (vertical.Length % 2);
					int previous = -1;
					for (int s = 0; s < limit; s += 2) {
						int at = vertical[s];
						uint bits = unchecked((uint)vertical[s + 1]);
						if (at <= previous || at >= CellChunk.Area) {
							discardedVertical++;
							continue;
						}
						previous = at;
						// Prior saves (e.g. v0.7.0) could retain stale/invalid explicit vertical speed on resting,
						// non-paused-fall, or unknown-material cells; strip and preserve the cell itself.
						if (chunk.Mat[at] == 0 || !Rules.Table.KeepsPausedFall(chunk.Mat[at]) ||
							chunk.Fall[at] == 0 || !CellChunk.ValidExplicitVerticalSpeed(bits)) {
							discardedVertical++;
							continue;
						}
						chunk.SetVerticalSpeedBits(at, bits);
					}
				}
			}
			if (ct.ContainsKey("gasCells") || ct.ContainsKey("gasMoves")) {
				int[] gasCells = ct.GetIntArray("gasCells"), gasMoves = ct.GetIntArray("gasMoves");
				int gasCount = Math.Min(gasCells.Length, gasMoves.Length);
				int gasMax = Math.Max(gasCells.Length, gasMoves.Length);
				if (gasMax != gasCount) discardedGas += gasMax - gasCount;
				if (gasCount > 0) {
					if (chunk == null) {
						discardedGas += gasCount;
					}
					else {
						int previous = -1;
						for (int at = 0; at < gasCount; at++) {
							int index = gasCells[at], moves = gasMoves[at];
							if (index <= previous || index >= CellChunk.Area) {
								discardedGas++;
								continue;
							}
							previous = index;
							if (moves is < 0 or > ushort.MaxValue || Rules.Table.Kind[chunk.Mat[index]] != CellKind.Gas) {
								discardedGas++;
								continue;
							}
							chunk.Life[index] = (ushort)moves;
						}
					}
				}
			}
			if (ct.ContainsKey("enemy") && chunk != null)
				foreach (int s in ct.GetIntArray("enemy"))
					if (s is >= 0 and < CellChunk.Area && chunk.Mat[s] != 0) chunk.Flags[s] |= CellChunk.EnemyMatter;
			if (ct.ContainsKey("bornCells") || ct.ContainsKey("cellAges")) {
				int[] at = ct.GetIntArray("bornCells"), ages = ct.GetIntArray("cellAges");
				int bornCount = Math.Min(at.Length, ages.Length);
				int bornMax = Math.Max(at.Length, ages.Length);
				if (bornMax != bornCount) discardedBorn += bornMax - bornCount;
				if (bornCount > 0) {
					if (chunk == null) {
						discardedBorn += bornCount;
					}
					else {
						for (int s = 0; s < bornCount; s++) {
							int index = at[s];
							if (index is < 0 or >= CellChunk.Area ||
								(Rules.Table.Kind[chunk.Mat[index]] != CellKind.Fire && !Rules.Table.UsesBirthFrame[chunk.Mat[index]])) {
								discardedBorn++;
								continue;
							}
							chunk.Born[index] = unchecked((uint)World.Frame - (uint)ages[s]);
						}
					}
				}
			}
			if (ct.ContainsKey("naturalBoxHeat")) {
				int[] indices = ct.GetIntArray("naturalBoxHeat");
				if (indices.Length == 0 || indices.Length > CellChunk.Area || chunk == null) {
					discardedHeat += Math.Max(1, indices.Length);
				}
				else {
					int previous = -1;
					foreach (int at in indices) {
						if (at <= previous || at >= CellChunk.Area) {
							discardedHeat++;
							continue;
						}
						previous = at;
						ushort material = chunk.Mat[at];
						if (material == 0 || (Rules.Table.Kind[material] != CellKind.Fire &&
							(material != Rules.Id("wood_static") || (chunk.Flags[at] & CellChunk.Burning) == 0))) {
							discardedHeat++;
							continue;
						}
						chunk.SetNaturalBoxHeat(at, true);
					}
				}
			}
			if (ct.ContainsKey("terminalBoxHeat")) {
				int[] indices = ct.GetIntArray("terminalBoxHeat");
				if (indices.Length == 0 || indices.Length > CellChunk.Area || chunk == null) {
					discardedHeat += Math.Max(1, indices.Length);
				}
				else {
					int previous = -1;
					foreach (int at in indices) {
						if (at <= previous || at >= CellChunk.Area) {
							discardedHeat++;
							continue;
						}
						previous = at;
						ushort m = chunk.Mat[at];
						if (m == 0 || (Rules.Table.Kind[m] != CellKind.Fire &&
							(!Rules.Burnable[m] || (chunk.Flags[at] & CellChunk.Burning) == 0))) {
							discardedHeat++;
							continue;
						}
						chunk.SetTerminalBoxHeat(at, true);
					}
				}
			}
			if (ct.ContainsKey("perkPowder") && chunk != null)
				foreach (int s in ct.GetIntArray("perkPowder"))
					if (s is >= 0 and < CellChunk.Area && chunk.Mat[s] != 0) chunk.Flags[s] |= CellChunk.PerkPowder;
			if (ct.ContainsKey("aw") && chunk != null) {
				int[] at = ct.GetIntArray("aw");
				byte[] ages = ct.GetByteArray("fa");
				for (int s = 0; s < at.Length && s < ages.Length; s++)
					if (at[s] is >= 0 and < CellChunk.Area && chunk.Mat[at[s]] != 0) {
						chunk.Flags[at[s]] |= CellChunk.SeaFlash;
						chunk.SetFlashStart(at[s], (uint)World.Frame - (uint)Math.Min(21, (int)ages[s]));
					}
			}
			if (ct.ContainsKey("colourCells")) {
				int[] at = ct.GetIntArray("colourCells"), origins = ct.GetIntArray("colourOrigins");
				int[] made = ct.GetIntArray("madeColours"), stains = ct.GetIntArray("stains");
				int colourCount = Math.Min(Math.Min(at.Length, origins.Length), Math.Min(made.Length, stains.Length));
				int colourMax = Math.Max(Math.Max(at.Length, origins.Length), Math.Max(made.Length, stains.Length));
				if (colourMax != colourCount) discardedColour += colourMax - colourCount;
				if (colourCount > 0) {
					if (chunk == null) {
						discardedColour += colourCount;
					}
					else {
						int previous = -1;
						for (int cell = 0; cell < colourCount; cell++) {
							int index = at[cell];
							if (index <= previous || index >= CellChunk.Area) {
								discardedColour++;
								continue;
							}
							previous = index;
							if (chunk.Mat[index] == 0) {
								discardedColour++;
								continue;
							}
							chunk.Origin[index] = unchecked((uint)origins[cell]);
							chunk.SetMade(index, unchecked((uint)made[cell]));
							chunk.SetStain(index, unchecked((uint)stains[cell]));
						}
					}
				}
			}
			if (ct.ContainsKey("cellDamage")) {
				var worn = ct.GetIntArray("cellDamage");
				if (chunk == null) {
					discardedDamage += (worn.Length + 1) / 2;
				}
				else {
					if (worn.Length % 2 != 0) discardedDamage++;
					int limit = worn.Length - (worn.Length % 2);
					int previous = -1;
					for (int n = 0; n < limit; n += 2) {
						int cell = worn[n], amount = worn[n + 1];
						if (cell <= previous || cell >= CellChunk.Area) {
							discardedDamage++;
							continue;
						}
						previous = cell;
						if (chunk.Mat[cell] == 0 || amount <= 0) {
							discardedDamage++;
							continue;
						}
						chunk.SetDamage(cell, amount);
					}
				}
			}
			if (ct.ContainsKey("fragmentSources") && chunk != null) {
				int[] sources = ct.GetIntArray("fragmentSources");
				for (int j = 0; j + 2 < sources.Length; j += 3) {
					int cell = sources[j];
					var fragment = new TileFragmentLook((uint)sources[j + 1] | (ulong)(uint)sources[j + 2] << 32);
					if ((uint)cell < CellChunk.Area && chunk.Mat[cell] != 0 && fragment.IsValid)
						chunk.SetFragment(cell, fragment);
				}
			}
			if (ct.ContainsKey("groundSprites")) RestoreGroundSprites(World, cx, cy, ct.GetByteArray("groundSprites"), ref discardedGroundSprites);
			// Distant saved matter keeps its exact state without retaining all ten simulation arrays. Array access
			// restores it, including when the first solid refresh has to move cells out of a newly loaded tile.
			if (Main.dedServ) chunk?.CompactCells();
		}
		World.FactoryRandom = factoryRandom;
		RestoreSavedWorkerSeeds(tag, ref discardedWorkerSeeds);
		SaveRestored?.Invoke(World);
		int totalRepairs = repairedPending + discardedBarrel + discardedMotion + discardedVertical + discardedGas +
			discardedBorn + discardedHeat + discardedColour + discardedDamage + discardedGroundSprites + discardedWorkerSeeds;
		if (totalRepairs > 0) {
			var parts = new List<string>(11);
			if (repairedPending > 0) parts.Add($"pending={repairedPending}");
			if (discardedBarrel > 0) parts.Add($"barrel={discardedBarrel}");
			if (discardedMotion > 0) parts.Add($"motion={discardedMotion}");
			if (discardedVertical > 0) parts.Add($"motionVy={discardedVertical}");
			if (discardedGas > 0) parts.Add($"gas={discardedGas}");
			if (discardedBorn > 0) parts.Add($"born={discardedBorn}");
			if (discardedHeat > 0) parts.Add($"heat={discardedHeat}");
			if (discardedColour > 0) parts.Add($"colour={discardedColour}");
			if (discardedDamage > 0) parts.Add($"damage={discardedDamage}");
			if (discardedGroundSprites > 0) parts.Add($"groundSprites={discardedGroundSprites}");
			if (discardedWorkerSeeds > 0) parts.Add($"workerSeeds={discardedWorkerSeeds}");
			logger?.Warn($"Matter: repaired/discarded {totalRepairs} invalid saved auxiliary entries ({string.Join(", ", parts)}).");
		}
		logger?.Info($"Matter: loaded {cells} cells in {World.ChunkCount} chunks; " +
			$"{World.Chunks.Count(c => c.IsCompacted)} compacted, {World.Chunks.Sum(c => (long)c.CompactedBytes)} compressed cell bytes");
		State.SolidsStale = true;
	}


	private static void RestoreSavedWorkerSeeds(TagCompound tag, ref int discarded)
	{
		if (!tag.ContainsKey("matterWorkerSeedNext")) return;
		long rawNext = tag.GetLong("matterWorkerSeedNext");
		uint next = rawNext is >= 0 and <= uint.MaxValue ? (uint)rawNext : 1u;
		if (rawNext is < 0 or > uint.MaxValue) discarded++;
		World.RestoreWorkerSeeds(new(next,
			tag.GetIntArray("matterWorkerSeedIdle"), tag.GetIntArray("matterWorkerSeedAssigned")), out int seedDiscarded);
		discarded += seedDiscarded;
	}

	/// <summary>Tests: a 6-cell-thick layer of oil between two world points (left to right, at their height).</summary>
	public static int FillOil(Vector2 from, Vector2 to)
	{
		if (World == null || Rules.Id("oil") is not (var m and > 0))
			return 0;
		int n = 0, y1 = (int)(from.Y / (float)WorldScale.WorldPixelsPerNoitaPixel);
		for (int x = (int)(from.X / (float)WorldScale.WorldPixelsPerNoitaPixel); x <= (int)(to.X / (float)WorldScale.WorldPixelsPerNoitaPixel); x++)
			for (int y = y1 - 6; y < y1; y++)
				if (World.Get(x, y) == 0 && World.Set(x, y, m))
					n++;
		return n;
	}

	/// <summary>Fills a disc of cells with a material (spells, tests). Returns the cells placed.</summary>
	public static int SpawnDisc(Vector2 worldCenter, float radiusCells, string material)
	{
		if (World == null || Rules.Id(material) is not (var m and > 0))
			return 0;
		int cx = (int)(worldCenter.X / (float)WorldScale.WorldPixelsPerNoitaPixel), cy = (int)(worldCenter.Y / (float)WorldScale.WorldPixelsPerNoitaPixel), r = (int)Math.Ceiling(radiusCells), n = 0;
		for (int y = cy - r; y <= cy + r; y++)
			for (int x = cx - r; x <= cx + r; x++)
				if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= radiusCells * radiusCells && World.Get(x, y) == 0 && World.Set(x, y, m))
					n++;
		return n;
	}
}
