using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.WorldGen;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Persistent snapshots of runtime entities, their inventories, and rigid-body fragments.</summary>
public sealed class NoitaSpawns : ModSystem
{
	public struct Stored
	{
		public Guid Identity;
		public ushort Biome, Function;
		public int X, Y, Dx, Dy;
		public bool Open, Done;
		public int Size;
		/// <summary>A stash call's bodies as they were (<see cref="Runtime.BodyKeep.Capture"/>), or null.</summary>
		public TagCompound Body;
		/// <summary>The stashed creature's sprite pixels, saved by material name.</summary>
		public TagCompound Stains;
		/// <summary>The actual inventory and its item/component references, before activation.</summary>
		public TagCompound Inventory;
		/// <summary>The vital and material state of a living environmental prop.</summary>
		public TagCompound Prop;
		/// <summary>CameraBound's file-only record; separate from a retained entity's body/inventory.</summary>
		public TagCompound Camera;

		/// <summary>Where the call lands in this world, in tiles.</summary>
		public readonly int TileX => (X + Dx) >> WorldScale.TileBits;
		public readonly int TileY => (Y + Dy) >> WorldScale.TileBits;
	}

	public static readonly List<Stored> Calls = new();
	/// <summary>Biome files and function names, by index.</summary>
	public static readonly List<string> Names = new();
	private static readonly Dictionary<string, ushort> NameIndex = new();
	private static TagCompound _loadedNaturalBlasts;
	private static IList<TagCompound> _loadedNaturalSpills;
	private static bool _processedInitialSpills;

	public static new string Name(ushort k) => k < Names.Count ? Names[k] : "";

	private static ushort Intern(string s)
	{
		if (!NameIndex.TryGetValue(s, out ushort k)) {
			k = (ushort)Names.Count;
			Names.Add(s);
			NameIndex[s] = k;
		}
		return k;
	}

	/// <summary>
	/// The biome name of stash calls: Function is an entity file, X/Y this world's Noita point, Size the coins (copper) a
	/// creature carried (<see cref="NoitaPersistence"/>).
	/// </summary>
	public const string StashBiome = "@stash";
	private const string CaveLampBiome = "@cave_lamp";
	private const string SnowTankBiome = "@snow_tank";
	private const string CaveCrateBiome = "@cave_crate";
	private const string ExplosiveCrateBiome = "@cave_explosive_crate";
	private const string NaturalPropBiome = "@natural_prop";

	public static Stored StashCall(string file, int x, int y, int money = 0, TagCompound body = null, TagCompound stains = null, TagCompound inventory = null, TagCompound camera = null, Guid identity = default, TagCompound prop = null) =>
		new() { Identity = identity == Guid.Empty ? Guid.NewGuid() : identity, Biome = Intern(StashBiome), Function = Intern(file), X = x, Y = y, Size = money, Body = body, Stains = stains, Inventory = inventory, Camera = camera, Prop = prop };

	public static void AddStash(string file, int x, int y, int money = 0, TagCompound body = null, TagCompound stains = null, TagCompound inventory = null, TagCompound camera = null, Guid identity = default, TagCompound prop = null)
	{
		Calls.Add(StashCall(file, x, y, money, body, stains, inventory, camera, identity, prop));
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	public static bool IsStash(in Stored s) => Name(s.Biome) == StashBiome;
	internal static bool IsWarmBarrel(in Stored s) => Name(s.Biome) == WarmBarrelSites.Kind;
	internal static void AddWarmBarrel(int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(WarmBarrelSites.Kind),
			Function = Intern(WarmBarrelSites.File), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static bool IsCaveLamp(in Stored s) => Name(s.Biome) == CaveLampBiome;
	internal static void AddCaveLamp(string file, int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(CaveLampBiome), Function = Intern(file), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static bool IsCavePotion(in Stored row) => Name(row.Biome) == NaturalCavePotions.Kind;
	internal static void AddCavePotion(int x, int y, Guid identity, int material)
	{
		Calls.Add(new Stored {
			Identity = identity, Biome = Intern(NaturalCavePotions.Kind), Function = Intern(NaturalCavePotions.Bottle),
			X = x, Y = y, Size = material,
		});
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static bool IsSnowTank(in Stored s) => Name(s.Biome) == SnowTankBiome;
	internal static bool IsElectricBoxRegistration(in Stored s) => Name(s.Biome) == ElectricBoxSites.Kind;
	internal static bool IsElectricBox(in Stored s) => IsElectricBoxRegistration(s) &&
		Name(s.Function) == ElectricBoxSites.File;
	internal static bool HasCompletedElectricBox(Guid identity) => identity != Guid.Empty &&
		Calls.Any(s => s.Identity == identity && s.Done && IsElectricBox(s));

	internal static void AddElectricBox(int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(ElectricBoxSites.Kind),
			Function = Intern(ElectricBoxSites.File), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static bool IsCaveCrate(in Stored s) => Name(s.Biome) == CaveCrateBiome;
	internal static bool IsExplosiveCrateRegistration(in Stored s) => Name(s.Biome) == ExplosiveCrateBiome;
	internal static bool IsNaturalExplosiveCrate(in Stored s) => IsExplosiveCrateRegistration(s) &&
		Name(s.Function) == BodyDamage.ExplosiveCrateFile;
	internal static bool HasCompletedExplosiveCrate(Guid id) => id != Guid.Empty &&
		Calls.Any(s => s.Identity == id && s.Done && IsNaturalExplosiveCrate(s));

	internal static void AddCaveCrate(int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(CaveCrateBiome), Function = Intern(NaturalPropState.CratePath), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static void AddNaturalExplosiveCrate(int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(ExplosiveCrateBiome),
			Function = Intern(BodyDamage.ExplosiveCrateFile), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}
	internal static void AddSnowTank(string file, int x, int y, Guid identity)
	{
		Calls.Add(new Stored { Identity = identity, Biome = Intern(SnowTankBiome), Function = Intern(file), X = x, Y = y });
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	internal static bool IsNaturalProp(in Stored s) => Name(s.Biome) == NaturalPropBiome;
	internal static void AddNaturalProp(string file, int x, int y, Guid identity, int anchorMode)
	{
		Calls.Add(new Stored {
			Identity = identity,
			Biome = Intern(NaturalPropBiome),
			Function = Intern(file),
			X = x,
			Y = y,
			Size = anchorMode,
		});
		NoitaSpawnReplay.Bucket(Calls.Count - 1);
	}

	public static void Add(SpawnCall c, int dx, int dy) =>
		Calls.Add(new Stored { Identity = Guid.NewGuid(), Biome = Intern(c.Biome), Function = Intern(c.Function), X = c.X, Y = c.Y, Dx = dx, Dy = dy, Open = c.OpenPath, Size = c.Size });

	public override void ClearWorld() => Clear();

	public override void OnWorldUnload() => Clear();

	private static void Clear()
	{
		ElectricBoxSites.Clear();
		ElectricBoxLive.Clear();
		NaturalPotionClaims.Clear();
		WorldPotionCustody.Clear();
		PotionThrowWorldEscrow.Clear();
		NoitaPersistence.Clear();
		GroundWandClaims.Clear();
		Calls.Clear();
		Names.Clear();
		NameIndex.Clear();
		_loadedNaturalBlasts = null;
		_loadedNaturalSpills = null;
		_processedInitialSpills = false;
	}

	internal static void RestoreNaturalBlasts(TWorld world)
	{
		if (world != TWorld.Instance || _loadedNaturalBlasts is not { } pending) return;
		Explosion.RestoreNaturalBlasts(world, pending);
		_loadedNaturalBlasts = null;
	}

	internal static bool HasPendingSpill(Guid source) =>
		_loadedNaturalSpills?.Any(row => Guid.TryParse(row.GetString("id"), out Guid id) && id == source) == true;

	internal static void RestoreNaturalSpills()
	{
		if (_processedInitialSpills || _loadedNaturalSpills is not { } spills || !Cells.Matter.Active) return;
		_processedInitialSpills = true;
		var deferred = new List<TagCompound>();
		foreach (var spill in spills) {
			if (Guid.TryParse(spill.GetString("id"), out Guid source) && WorldPotionCustody.Suppresses(source)) {
				deferred.Add(spill);
				continue;
			}
			NaturalPropState.RestoreDeathSpill(spill);
			PotionThrowWorldEscrow.MarkPendingRestored(spill);
		}
		_loadedNaturalSpills = deferred.Count == 0 ? null : deferred;
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<NoitaSpawns>(tag)) return;
		// The dedicated server saves its new world on the loading worker, before any game update can run.
		Runtime.NativeGoldSaving.Capture(() => WriteWorldData(tag));
	}

	private static void WriteWorldData(TagCompound tag)
	{
		if (Main.ActiveWorldFileData is { } world)
			ElectricBoxSites.CommitFirstCapture(world.UniqueId);
		// spent stash calls are dropped; what is live near the players goes in as stash calls (it comes back on load)
		var (live, items, pieces, naturalSpills) = NoitaPersistence.Snapshot();
		var all = Calls.Where(c => !(c.Done && IsStash(c))).Concat(live).ToList();
		NaturalPotionClaims.Save(tag, Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty, all);
		int n = all.Count;
		var data = new int[n * 7];
		var bodies = new List<TagCompound>();
		for (int i = 0; i < n; i++) {
			Stored s = all[i];
			if (s.Body != null || s.Stains != null || s.Inventory != null || s.Camera != null || s.Prop != null) {
				var entry = new TagCompound { ["call"] = i };
				if (s.Body != null) entry["body"] = s.Body;
				if (s.Stains != null) entry["stains"] = s.Stains;
				if (s.Inventory != null) entry["inventory"] = s.Inventory;
				if (s.Prop != null) entry["tank"] = s.Prop;
				if (s.Camera != null) {
					var camera=new TagCompound {
						["x"]=s.Camera.GetFloat("x"),["y"]=s.Camera.GetFloat("y"),
						["radiusSquared"]=s.Camera.GetFloat("radiusSquared"),["maxCount"]=s.Camera.GetInt("maxCount"),
					};
					if (s.Camera.ContainsKey("ordinal")) camera["ordinal"]=s.Camera.GetInt("ordinal");
					entry["camera"]=camera;
				}
				bodies.Add(entry);
			}
			data[i * 7] = s.Biome | s.Function << 16;
			data[i * 7 + 1] = s.X;
			data[i * 7 + 2] = s.Y;
			data[i * 7 + 3] = s.Dx;
			data[i * 7 + 4] = s.Dy;
			data[i * 7 + 5] = (s.Open ? 1 : 0) | (s.Done ? 2 : 0);
			data[i * 7 + 6] = s.Size;
		}
		tag["names"] = new List<string>(Names);
		tag["calls"] = data;
		if (WorldPotionCustody.Required || all.Any(row => IsCavePotion(row))) tag[WorldPotionCustody.RequiredField] = true;
		tag["identities"] = all.SelectMany(s => s.Identity.ToByteArray()).ToArray();
		tag["items"] = items;
		GroundWandClaims.Save(tag);
		tag["bodies"] = bodies;
		tag["pieces"] = pieces;
		if ((_loadedNaturalBlasts ?? Explosion.CaptureNaturalBlasts(TWorld.Instance)) is { } naturalBlasts)
			tag["naturalBlasts"] = naturalBlasts;
		if (_loadedNaturalSpills != null) naturalSpills.InsertRange(0, _loadedNaturalSpills);
		if (naturalSpills.Count > 0) tag["naturalSpills"] = naturalSpills;
		PotionThrowWorldEscrow.Save(tag, Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty, all, naturalSpills);
		tag["entityFrame"] = (long)Main.GameUpdateCount;
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Clear();
		if (!tag.ContainsKey("calls"))
			return;
		foreach (string s in tag.GetList<string>("names"))
			Intern(s);
		int[] data = tag.GetIntArray("calls");
		byte[] identities = tag.GetByteArray("identities");
		int callCount = data.Length / 7;
		if (data.Length % 7 != 0 || identities.Length != callCount * 16)
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"NoitaSpawns: saved calls/identities length mismatch (callsInts={data.Length}, identityBytes={identities.Length}); recovering {callCount} spawn rows.");
		for (int i = 0; i + 6 < data.Length; i += 7) {
			int idOffset = i / 7 * 16;
			Guid identity = idOffset + 16 <= identities.Length ? new Guid(identities.AsSpan(idOffset, 16)) : Guid.NewGuid();
			Calls.Add(new Stored {
				Identity = identity,
				Biome = (ushort)(data[i] & 0xFFFF), Function = (ushort)((uint)data[i] >> 16),
				X = data[i + 1], Y = data[i + 2], Dx = data[i + 3], Dy = data[i + 4],
				Open = (data[i + 5] & 1) != 0, Done = (data[i + 5] & 2) != 0, Size = data[i + 6],
			});
		}
		foreach (TagCompound b in tag.GetList<TagCompound>("bodies"))
			if (b.GetInt("call") is int k && k >= 0 && k < Calls.Count)
				Calls[k] = Calls[k] with {
					Body = b.ContainsKey("body") ? b.GetCompound("body") : null,
					Stains = b.ContainsKey("stains") ? b.GetCompound("stains") : null,
					Inventory = b.ContainsKey("inventory") ? b.GetCompound("inventory") : null,
					Prop = b.ContainsKey("tank") ? b.GetCompound("tank") : null,
					Camera = b.ContainsKey("camera") ? b.GetCompound("camera") : null,
				};
		if (tag.ContainsKey("entityFrame")) {
			long delta = (long)Main.GameUpdateCount - tag.GetLong("entityFrame");
			foreach (var s in Calls) InventoryKeep.Rebase(s.Inventory, delta);
		}
		PotionThrowWorldEscrow.Load(tag, Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty);
		NaturalPotionClaims.Load(tag, Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty, Calls);
		PotionThrowWorldEscrow.ValidateReturnedClaims();
		if (tag.ContainsKey("naturalSpills")) _loadedNaturalSpills = tag.GetList<TagCompound>("naturalSpills");
		WorldPotionCustody.Loaded(Main.ActiveWorldFileData, tag.GetBool(WorldPotionCustody.RequiredField) ||
			Calls.Any(row => IsCavePotion(row)) || PotionThrowWorldEscrow.HasTrackedActions);
		NoitaPersistence.LoadItems(tag.GetList<TagCompound>("items"));
		GroundWandClaims.Load(tag, Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty);
		NoitaPersistence.LoadPieces(tag.GetList<TagCompound>("pieces"));
		if (tag.ContainsKey("naturalBlasts")) _loadedNaturalBlasts = tag.GetCompound("naturalBlasts");
	}
}
