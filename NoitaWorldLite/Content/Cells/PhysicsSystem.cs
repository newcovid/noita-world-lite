using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Rigid bodies: one Box2D world per Terraria world, over the matter layer's solids, stepped before the Noita
/// entities update so they read fresh positions. Exists wherever the matter layer does.
/// </summary>
public sealed class PhysicsSystem : ModSystem
{
	private static PhysicsWorld _official;
	public static PhysicsWorld World => Runtime.OwnerBodies.Current?.Physics ?? _official;
	public static double LastStepMs { get; private set; }
	internal static bool SteppedThisUpdate { get; private set; }
	private static readonly System.Diagnostics.Stopwatch Watch = new();

	public override void PreUpdateEntities() => SteppedThisUpdate = false;

	public override void OnWorldUnload()
	{
		Runtime.BodyDamage.ClearGridCuts();
		Runtime.TWorld.Instance?.PendingGunBodies.Clear();
		BodyCells.ClearGridTargets();
		_official = null;
		StaticMatterBody.Barriers.Clear();
	}

	/// <summary>A fresh physics world over the current matter layer (world load, tests).</summary>
	public static void Reset()
	{
		Runtime.BodyDamage.ClearGridCuts();
		Runtime.TWorld.Instance?.PendingGunBodies.Clear();
		BodyCells.ClearGridTargets();
		_official = Authority.IsOwner && MatterSystem.World is { } cells ? new PhysicsWorld(cells) : null;
		if (_official != null) {
			_official.FreezeStuckBodies = true;
			_official.CanFreezeStuck = CanFreezeStuckBody;
			if (Main.netMode == NetmodeID.Server) {
				_official.ForceApplied += Multiplayer.CastIslandReplica.FormalForce;
				_official.AngularApplied += (body, _, torque) => Multiplayer.CastIslandReplica.Mutation(_official, body, torque ? 4u : 5u);
			}
		}
		SteppedThisUpdate = false;
	}

	private static bool CanFreezeStuckBody(Box2D.NetStandard.Dynamics.Bodies.Body body)
	{
		if (body == null || body.GetJointList() != null)
			return false;
		if (Perks.LitePerkMovement.IsBodyHeldByAnyPlayer(body))
			return false;
		if (body.UserData is not Core.Entities.NoitaEntity { Alive: true, Host: null } entity)
			return false;
		if (entity is Runtime.PlayerProxy or Runtime.NpcProxy)
			return false;
		if (entity.First("ItemComponent", includeDisabled: true) != null)
			return false;
		return true;
	}

	public override void PreUpdateProjectiles()
	{
		if (Authority.Write()) BodyCells.DispatchCleaned();
		if (World != null && Authority.Write()) Runtime.PhysicsBodyBehaviour.DispatchContacts();
		// Body1 is built before stepping; Body2 initializes in its later component update.
		Runtime.BodyDamage.ApplyGridCuts();
		Content.World.ElectricBoxLive.PrepareBeforeBuild();
		Multiplayer.NetworkPotionThrow.StartBuilds();
		Content.World.PotionThrowWorldEscrow.StartBuild();
		Runtime.PhysicsBodyBehaviour.BuildNew(beforeStep: true);
		Content.World.ElectricBoxLive.CommitAfterBuild();
		Multiplayer.NetworkPotionThrow.FinishBuilds();
		Content.World.PotionThrowWorldEscrow.FinishBuild();
		if (World == null || !Authority.Write())
			return;
		BodyCells.CaptureGridTargets(World);
		BodyCells.Stamp(MatterSystem.World, newBody1Only: true);
		BodyCells.Unstamp();
		var tracked = Content.World.NaturalWaterBarrel.GroundContactBodies();
		World.WatchGroundContacts(tracked);
		Watch.Restart();
		World.Step();
		LastStepMs = Watch.Elapsed.TotalMilliseconds;
		SteppedThisUpdate = true;
		Runtime.PhysicsBodyBehaviour.FinishGunBirths(Runtime.TWorld.Instance);
		Content.World.NaturalBarrelGround.Observe(World, tracked);
		Runtime.TWorld.Instance?.PlayBodyImpacts(World);
		// crackable bodies that hit something hard start crack walkers; bodies that explode on a hit go off
		Runtime.Cracks.AfterStep(World);
		Runtime.BodyBlasts.AfterStep(World);
		BodyCells.MaterialImpacts(World, MatterSystem.World);
	}

	// barrier tiles outlive nothing: Noita entities aren't saved, so the ones left in a saved world are removed on load
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<PhysicsSystem>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			if (StaticMatterBody.Barriers.Count == 0)
				return;
			var list = new List<Point16Pair>(StaticMatterBody.Barriers.Count);
			foreach (Point p in StaticMatterBody.Barriers)
				list.Add(new Point16Pair(p.X, p.Y));
			tag["barriers"] = list.ConvertAll(p => p.Packed);
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		if (!Authority.Write()) return;
		StaticMatterBody.Barriers.Clear();
		if (!tag.ContainsKey("barriers"))
			return;
		foreach (long packed in tag.GetList<long>("barriers")) {
			int x = (int)(packed >> 32), y = (int)packed;
			if (WorldGen.InWorld(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == ModContent.TileType<BarrierTile>())
				Main.tile[x, y].ClearTile();
		}
	}

	private readonly record struct Point16Pair(int X, int Y)
	{
		public long Packed => (long)X << 32 | (uint)Y;
	}
}

/// <summary>
/// A static Noita body (temporary wall / platform) as matter: its image's pixels become solid cells of its material
/// (projectiles stop, explosions and acid break them, other bodies rest on them), and tiles mostly covered get an
/// invisible <see cref="BarrierTile"/> so Terraria's players and creatures are stopped too. Removed when the entity dies.
/// </summary>
public sealed class StaticMatterBody
{
	public static readonly HashSet<Point> Barriers = new();

	/// <summary>Materials whose cells their body draws (from its image, as Noita draws physics bodies); the matter
	/// renderer skips them.</summary>
	public static readonly bool[] OwnerDrawn = new bool[ushort.MaxValue + 1];

	private readonly List<(int x, int y, int ix, int iy)> _cells = new();
	private readonly List<Point> _barriers = new();
	private ushort _material;
	private CellWorld _world; // the matter layer it was stamped into; a reset one isn't touched

	public static StaticMatterBody Stamp(bool[,] mask, float ox, float oy, float xPx, float yPx, string material)
	{
		CellWorld w = MatterSystem.World;
		var b = new StaticMatterBody { _material = Matter.Id(material), _world = w };
		if (w == null || b._material == 0)
			return b;
		OwnerDrawn[b._material] = true;
		int x0 = (int)(xPx - ox), y0 = (int)(yPx - oy);
		var perTile = new Dictionary<Point, int>();
		for (int y = 0; y < mask.GetLength(1); y++) {
			for (int x = 0; x < mask.GetLength(0); x++) {
				if (!mask[x, y])
					continue;
				int cx = x0 + x, cy = y0 + y;
				if (w.Get(cx, cy) != 0 || w.IsExternalSolid(cx, cy) || !w.Set(cx, cy, b._material))
					continue;
				b._cells.Add((cx, cy, x, y));
				var t = new Point(cx >> WorldScale.TileBits, cy >> WorldScale.TileBits);
				perTile[t] = perTile.GetValueOrDefault(t) + 1;
			}
		}
		ushort barrier = (ushort)ModContent.TileType<BarrierTile>();
		foreach (var (t, n) in perTile) {
			if (n < WorldScale.TileArea / 2 || !WorldGen.InWorld(t.X, t.Y, 2) || Main.tile[t.X, t.Y].HasTile || Occupied(t))
				continue;
			Tile tile = Main.tile[t.X, t.Y];
			tile.HasTile = true;
			tile.TileType = barrier;
			b._barriers.Add(t);
			Barriers.Add(t);
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(t.X, t.Y);
		}
		Matter.CellsTouched += b._cells.Count;
		return b;
	}

	/// <summary>The image pixels whose cells are still the body's (cell x, y; image x, y).</summary>
	public IEnumerable<(int x, int y, int ix, int iy)> IntactPixels()
	{
		CellWorld w = _world;
		if (w == null || w != MatterSystem.World)
			yield break;
		foreach (var p in _cells)
			if (w.Get(p.x, p.y) == _material)
				yield return p;
	}

	/// <summary>Never put a barrier inside a player or a creature (it would trap them).</summary>
	private static bool Occupied(Point t)
	{
		var box = new Rectangle(t.X * 16, t.Y * 16, 16, 16);
		foreach (Player p in Main.ActivePlayers)
			if (p.Hitbox.Intersects(box))
				return true;
		foreach (NPC n in Main.ActiveNPCs)
			if (!n.noTileCollide && n.Hitbox.Intersects(box))
				return true;
		return false;
	}

	/// <summary>Barriers whose cells were blown or eaten away (less than a quarter tile left) go too.</summary>
	public void Tick()
	{
		CellWorld w = _world;
		if (w == null || w != MatterSystem.World || _barriers.Count == 0)
			return;
		for (int k = _barriers.Count - 1; k >= 0; k--) {
			Point t = _barriers[k];
			int n = 0;
			for (int y = t.Y * WorldScale.NoitaPixelsPerTile; y < t.Y * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile; y++)
				for (int x = t.X * WorldScale.NoitaPixelsPerTile; x < t.X * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile; x++)
					if (w.Get(x, y) == _material)
						n++;
			if (n >= WorldScale.TileArea / 4)
				continue;
			ClearBarrier(t);
			_barriers.RemoveAt(k);
		}
	}

	private static void ClearBarrier(Point t)
	{
		Barriers.Remove(t);
		Tile tile = Main.tile[t.X, t.Y];
		if (tile.HasTile && tile.TileType == ModContent.TileType<BarrierTile>()) {
			tile.ClearTile();
			if (Main.netMode == NetmodeID.Server)
				Multiplayer.WorldReplication.TileChanged(t.X, t.Y);
		}
	}

	public void Remove()
	{
		CellWorld w = _world;
		foreach (Point t in _barriers)
			ClearBarrier(t);
		if (w != null && w == MatterSystem.World) {
			// cells still of the body's material go; what chemistry changed stays changed
			foreach (var (x, y, _, _) in _cells)
				if (w.Get(x, y) == _material)
					w.Set(x, y, 0);
			foreach (Point t in _barriers)
				w.RefreshSolids(t.X * WorldScale.NoitaPixelsPerTile, t.Y * WorldScale.NoitaPixelsPerTile, t.X * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask, t.Y * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask);
		}
		_cells.Clear();
		_barriers.Clear();
	}
}

/// <summary>
/// Invisible solid tile under static Noita bodies so Terraria's collision sees them. Not mineable, not explodable,
/// never drawn (the matter layer draws the body), inert to chemistry.
/// </summary>
public sealed class BarrierTile : ModTile
{
	public override string Texture => "Terraria/Images/Tiles_" + TileID.Stone;

	public override void SetStaticDefaults()
	{
		Main.tileSolid[Type] = true;
		Main.tileBlockLight[Type] = false;
		Main.tileNoFail[Type] = true;
		DustType = -1;
		HitSound = null;
	}

	public override bool PreDraw(int i, int j, SpriteBatch spriteBatch) => false;

	public override bool CanKillTile(int i, int j, ref bool blockDamaged) => false;

	public override bool CanExplode(int i, int j) => false;

	public override bool CanReplace(int i, int j, int tileTypeBeingPlaced) => false;
}
