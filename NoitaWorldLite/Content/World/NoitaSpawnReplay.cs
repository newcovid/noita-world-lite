using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Restores saved runtime entities and rigid-body fragments near active players.</summary>
public sealed class NoitaSpawnReplay : ModSystem
{
	public static bool Enabled = true;
	public static int Replayed, Failed;
	/// <summary>Creatures the world's spawn calls held back this session (journey's spawn slider off, <see cref="Difficulty.CreatureSpawnsOff"/>).</summary>
	public static int Held;
	/// <summary>Above zero while a saved entity is being restored.</summary>
	public static int Loading;
	/// <summary>Restoration budget per 15 ticks.</summary>
	public const int RangeX = 110, RangeY = 70, PerTick = 96;

	private static readonly HashSet<string> Logged = new();
	private static Dictionary<long, List<int>> _buckets;
	private static int _bucketed = -1;
	private int _tick;
	private static Guid _origin;
	private static readonly Dictionary<(string File, float X, float Y), int> LoadOrdinals = new();
	internal static Guid NextIdentity(string file, float x, float y)
	{
		if (_origin == Guid.Empty) return Guid.NewGuid();
		var key = (Core.Data.WakArchive.Normalize(file.Trim()), x, y);
		int ordinal = LoadOrdinals.GetValueOrDefault(key); LoadOrdinals[key] = ordinal + 1;
		return SpawnIdentity.Derive(_origin, key.Item1, x, y, ordinal);
	}

	public override void OnWorldUnload()
	{
		NaturalFloorProps.Clear();
		Logged.Clear();
		_tick = 0;
		LastMs = 0;
		_buckets = null;
		_bucketed = -1;
		Replayed = Failed = Held = 0;
	}
	public override void ClearWorld() => OnWorldUnload();

	private static long Key(int cx, int cy) => (long)cy << 32 | (uint)cx;

	private static void EnsureBuckets()
	{
		if (_buckets != null && _bucketed == NoitaSpawns.Calls.Count)
			return;
		_buckets = new Dictionary<long, List<int>>();
		for (int i = 0; i < NoitaSpawns.Calls.Count; i++) {
			NoitaSpawns.Stored s = NoitaSpawns.Calls[i];
			if (s.Camera != null) continue; // CameraBodies owns its native off-screen restore ring.
			if (s.Done || NaturalPotionClaims.Find(s.Identity) != null)
				continue;
			long k = Key(s.TileX >> 6, s.TileY >> 6);
			if (!_buckets.TryGetValue(k, out var list))
				_buckets[k] = list = new List<int>();
			list.Add(i);
		}
		_bucketed = NoitaSpawns.Calls.Count;
	}

	/// <summary>The last frame's replay and stash work (ms; zero on frames with none).</summary>
	public static double LastMs;

	public override void PostUpdateWorld()
	{
		long started = System.Diagnostics.Stopwatch.GetTimestamp();
		try {
			Update();
		}
		finally {
			LastMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
		}
	}

	private void Update()
	{
		if (!Enabled || Main.netMode == NetmodeID.MultiplayerClient || TWorld.Instance == null)
			return;
		if (++_tick % 60 == 0)
			NoitaPersistence.Sweep();
		if (_tick % 15 != 0)
			return;
		EnsureBuckets();
		int budget = PerTick;
		foreach (Player p in Main.ActivePlayers) {
			int px = (int)(p.Center.X / 16), py = (int)(p.Center.Y / 16);
			ReplayAround(px, py, ref budget);
			if (budget <= 0)
				return;
		}
	}

	/// <summary>Replays the calls within range of a tile (tests call it directly). Returns how many ran.</summary>
	public static int ReplayAround(int px, int py, ref int budget)
	{
		if (!Core.Multiplayer.Authority.Write()) return 0;
		EnsureBuckets();
		int ran = 0;
		for (int cy = (py - RangeY) >> 6; cy <= (py + RangeY) >> 6; cy++) {
			for (int cx = (px - RangeX) >> 6; cx <= (px + RangeX) >> 6; cx++) {
				if (!_buckets.TryGetValue(Key(cx, cy), out var list))
					continue;
				for (int k = list.Count - 1; k >= 0 && budget > 0; k--) {
					int i = list[k];
					NoitaSpawns.Stored s = NoitaSpawns.Calls[i];
					if (WorldPotionCustody.Suppresses(s.Identity))
						continue;
					if (NaturalPotionClaims.Find(s.Identity) != null) {
						list.RemoveAt(k);
						continue;
					}
					if (Math.Abs(s.TileX - px) > RangeX || Math.Abs(s.TileY - py) > RangeY)
						continue;
					if (NoitaSpawns.IsElectricBoxRegistration(s) || ElectricBoxState.IsDormantBox(s)) {
						if (s.Done)
							list.RemoveAt(k);
						else if (ElectricBoxLive.Enabled)
							ElectricBoxLive.Queue(i, ref budget);
						continue;
					}
					if (NoitaSpawns.IsSnowTank(s) || NoitaSpawns.IsCaveCrate(s) || NoitaSpawns.IsExplosiveCrateRegistration(s) ||
						NoitaSpawns.IsCavePotion(s) || NoitaSpawns.IsWarmBarrel(s) || NaturalWaterBarrel.HandlesStash(s) ||
						NoitaSpawns.IsNaturalProp(s)) {
						if (s.Done)
							list.RemoveAt(k);
						else
							NaturalFloorProps.Queue(i, s.Identity, ref budget);
						continue;
					}
					if (NoitaSpawns.IsCaveLamp(s) && !NaturalCaveLamps.Ready)
						continue;
					// a held creature stays pending in its bucket until the nearest player's spawns are on again, a stashed one
					// while every NPC slot is taken (it could not come back now)
					if (!s.Done && NoitaSpawns.IsStash(s) && (HeldBack(NoitaSpawns.Name(s.Function), s.X + s.Dx, s.Y + s.Dy) || NoRoom(NoitaSpawns.Name(s.Function))))
						continue;
					list.RemoveAt(k);
					if (s.Done)
						continue;
					s.Done = true;
					NoitaSpawns.Calls[i] = s with { Body = null, Stains = null, Inventory = null, Prop = null };
					budget -= NoitaSpawns.IsStash(s) ? 1 : 4;
					Run(s);
					ran++;
				}
			}
		}
		return ran;
	}

	/// <summary>A call added after the buckets were built (a stash): into its bucket, without rebuilding them all.</summary>
	public static void Bucket(int i)
	{
		if (_buckets == null || _bucketed != i)
			return;
		NoitaSpawns.Stored s = NoitaSpawns.Calls[i];
		if (s.Camera != null || NaturalPotionClaims.Find(s.Identity) != null) { _bucketed = NoitaSpawns.Calls.Count; return; }
		long k = Key(s.TileX >> 6, s.TileY >> 6);
		if (!_buckets.TryGetValue(k, out var list))
			_buckets[k] = list = new List<int>();
		list.Add(i);
		_bucketed = NoitaSpawns.Calls.Count;
	}

	private static void Run(NoitaSpawns.Stored s)
	{
		_origin = s.Identity; LoadOrdinals.Clear();
		try { RunCall(s); }
		finally { _origin = Guid.Empty; LoadOrdinals.Clear(); }
	}
	private static void RunCall(NoitaSpawns.Stored s)
	{
		string biome = NoitaSpawns.Name(s.Biome), fn = NoitaSpawns.Name(s.Function);
		if (NoitaSpawns.IsCaveLamp(s)) {
			if (NaturalCaveLamps.Activate(s) != null) Replayed++;
			return;
		}
		if (biome == NoitaSpawns.StashBiome) {
			TWorld.Instance.Random.WorldSeed = NoitaWorldGen.Seed;
			WorldLoot.Placing = true;
			try {
				if (LoadWorldThing(fn, s.X, s.Y, s.Size, s.Body, s.Stains, s.Inventory, s.Identity, s.Prop) != null)
					NoitaPersistence.RestoredEntities++;
			}
			finally {
				WorldLoot.Placing = false;
			}
			Replayed++;
			return;
		}
	}

	/// <summary>
	/// An EntityLoad by the world (replay or stash): loot becomes items, the rest a live entity the stash keeps. A creature
	/// whose nearest player has journey's enemy spawns off, or with no NPC slot free, becomes a stash call instead, and
	/// comes in once spawns are on and a slot is free. <paramref name="money"/>: the coins (copper) a stashed creature
	/// carried, back with it; <paramref name="body"/>: its bodies as they were (<see cref="BodyKeep"/>).
	/// </summary>
	internal static NoitaEntity LoadWorldThing(string file, float x, float y, int money = 0, TagCompound body = null, TagCompound stains = null, TagCompound inventory = null, Guid identity = default, TagCompound prop = null, bool markWorldBorn = true, Action<NoitaEntity> prepare = null, Body2StashPose? precisePose = null)
	{
		file = Core.Data.WakArchive.Normalize(file.Trim());
		if (!LiteRuntimePolicy.AllowsEntity(file)) return null;
		if (identity == Guid.Empty) identity = NextIdentity(file, x, y);
		if (WorldLoot.IsWandFile(file) && TWorld.Instance is { } runtime) {
			runtime.Spawn(file, x, y);
			return null;
		}
		if (WorldLoot.TryConvert(file, x, y))
			return null;
		bool held = HeldBack(file, x, y);
		if (held || NoRoom(file)) {
			NoitaSpawns.AddStash(file, (int)MathF.Round(x), (int)MathF.Round(y), money, body, stains, inventory, identity: identity, prop: prop);
			if (held)
				Held++;
			return null;
		}
		Loading++;
		NoitaEntity e;
		try {
			e = TWorld.Instance?.SpawnRestored(file, x, y, restored => {
				Assign(restored, identity);
				if (markWorldBorn && restored is NpcProxy npc) npc.SpawnOrigin = NpcSpawnOrigin.WorldPersistent;
				prepare?.Invoke(restored);
				InventoryKeep.Restore(restored, inventory);
				BodyKeep.PrepareRestoredBodies(restored, body);
				if (body != null) {
					// Saved chains/joints are restored by BodyKeep; do not re-generate a fresh ceiling chain on reload.
					foreach (NoitaComponent lua in restored.ComponentsOf("LuaComponent"))
						if (lua.S("script_source_file") == "data/scripts/props/chain_to_ceiling.lua")
							lua.Enabled = false;
				}
				if (precisePose is { } pose && restored.First<PhysicsBodyBehaviour>() is { TypeName: "PhysicsBody2Component" } single)
					single.StashPose = pose;
			});
		}
		finally {
			Loading--;
		}
		NaturalPropState.Restore(e, prop);
		if (markWorldBorn && !Runtime.NativeGold.IsNugget(e)) {
			NoitaPersistence.MarkWorldBorn(e);
			if (NaturalPropState.IsWorldOwned(e))
				TerrainProtection.MarkEnvironment(e);
		}
		NoitaPersistence.GiveBack(e, money);
		BodyKeep.RestoreSprites(e, body);
		Cells.Stains.Restore(e, stains);
		return e;

		void Assign(NoitaEntity root, Guid id) {
			root.PersistentId = id;
			for (int i = 0; i < root.Children.Count; i++) Assign(root.Children[i], SpawnIdentity.Derive(id, "child", occurrence: i));
		}
	}

	internal static bool CanLoadWorldThing(string file,float x,float y) =>
		LiteRuntimePolicy.AllowsEntity(file) && !HeldBack(file,x,y) && !NoRoom(file);

	/// <summary>A creature with no free NPC slot to come back in (Terraria's 200 are all taken): it waits in the stash.</summary>
	private static bool NoRoom(string file)
	{
		string f = Core.Data.WakArchive.Normalize(file.Trim());
		if (!Runtime.Creatures.IsCreature(f) && !Runtime.Creatures.IsPhysicsCreature(f))
			return false;
		for (int i = 0; i < Main.maxNPCs; i++)
			if (!Main.npc[i].active)
				return false;
		return true;
	}

	/// <summary>A world creature (not a boss: Terraria's slider stops no boss either) at a spot whose nearest player has spawns off.</summary>
	private static bool HeldBack(string file, float x, float y)
	{
		if (!Difficulty.CreatureSpawnsOff(NoitaScale.ToWorld(x, y)) || file.Contains("/boss_", StringComparison.Ordinal))
			return false;
		string f = Core.Data.WakArchive.Normalize(file.Trim());
		return Runtime.Creatures.IsCreature(f) || Runtime.Creatures.IsPhysicsCreature(f);
	}

	private static readonly Dictionary<string, string> Names = new(StringComparer.Ordinal);

	/// <summary>A Noita biome file's name key ($biome_…), "" when it has none.</summary>
	public static string NameOf(string biomeFile)
	{
		if (!Names.TryGetValue(biomeFile, out string n)) {
			try {
				n = BiomeDef.Parse(biomeFile, NoitaRuntime.Vfs.ReadText(biomeFile)).Name;
			}
			catch (Exception) {
				n = "";
			}
			Names[biomeFile] = n;
		}
		return n;
	}
}

/// <summary>Noita loot found in the world, as Terraria items (both games' things stay usable).</summary>
public static class WorldLoot
{
	// wands, and the instruments that are wands (the kantele in the tree, the ocarina in its room, the forge's kantele)
	private static readonly Regex Wand = new(@"^data/entities/items/(wand_|.*_wand|wands/level_\d+/wand_|kantele|flute|leukaluu_kantele)[\w]*\.xml$", RegexOptions.Compiled);
	public static int Wands, Spells, Hearts, Coins;

	/// <summary>Items put on the ground as world loot, all told (tests count new drops with it).</summary>
	public static int ItemsDropped;

	public static bool IsWandFile(string file) => Wand.IsMatch(Core.Data.WakArchive.Normalize(file.Trim()));

	/// <summary>Converts an EntityLoad of loot at a Noita point of this world into dropped items; false = not loot.</summary>
	public static bool TryConvert(string file, float x, float y)
	{
		if (!Core.Multiplayer.Authority.Write()) return false;
		file = Core.Data.WakArchive.Normalize(file.Trim());
		if (Wand.IsMatch(file) && NoitaRuntime.Generator != null) {
			GeneratedWand g = NoitaRuntime.Generator.Generate(file, x, y);
			if (g == null)
				return false;
			Item loot = Items.NoitaWand.Create(g, Progression.Tier(), id => LiteAcquisition.NativeAllowed(id));
			((Items.NoitaWand)loot.ModItem).GroundPickupNoticePending = true;
			Drop(loot, x, y);
			Wands++;
			return true;
		}
		// a heart stays Noita's heart, which takes effect on touch (Runtime.NoitaHearts): no item
		if (Runtime.NoitaHearts.IsHeart(file)) {
			Hearts++;
			return false;
		}
		return false;
	}

	/// <summary>A spell card a script makes (CreateItemActionEntity: a chest, an orb, a creature's drop) as a spell item.</summary>
	public static bool DropSpell(string actionId, float noitaX, float noitaY, NoitaEntity entity = null)
	{
		// Installed loose-card scripts can pass lowercase IDs; the acquisition and item catalogs use uppercase IDs.
		actionId = actionId?.ToUpperInvariant();
		if (!LiteAcquisition.NativeAllowed(actionId, entity)) return true; // consume this new native drop without creating a card
		if (Progression.SpellItemFor(actionId) is not { IsAir: false } item)
			return false;
		if (LiteAcquisition.NativeSource(entity) is { } source) {
			ItemsDropped++;
			Progression.Drop(new EntitySource_WorldGen(), new Vector2(noitaX, noitaY) * NoitaScale.Px,
				NoitaPersistence.MarkLoot(item), "native:" + source, still: Placing);
		}
		else Drop(item, noitaX, noitaY);
		LiteAcquisition.RecordNativeBossDelivery(entity, card: true);
		Spells++;
		return true;
	}

	/// <summary>
	/// While the world's spawn functions run (<see cref="NoitaSpawnReplay"/>): loot is placed by a script at its spot (the
	/// holy mountain's rows of wares, temple_altar.lua), so it is put down there without Terraria's toss.
	/// </summary>
	public static bool Placing;

	public static void Drop(Item item, float noitaX, float noitaY) => DropLoot(item, noitaX, noitaY, Placing);

	internal static Item DropLoot(Item item, float noitaX, float noitaY, bool still)
	{
		if (item == null)
			return null;
		ItemsDropped++;
		return Progression.Drop(new EntitySource_WorldGen(), new Vector2(noitaX, noitaY) * NoitaScale.Px, NoitaPersistence.MarkLoot(item), "noita loot", still: still);
	}

	private static readonly int[] CoinTypes = { ItemID.CopperCoin, ItemID.SilverCoin, ItemID.GoldCoin, ItemID.PlatinumCoin };

	/// <summary>
	/// A dying Noita creature's coins: what it carries (NPC.extraValue: in Expert and Master Terraria's enemies take
	/// the coins they touch off the ground) drops whole, as Terraria drops an enemy's, in Terraria's coins. A world
	/// creature's coins are the world's, as the gold its own death script drops: world loot, kept by the stash and the
	/// save; another's are ordinary coins.
	/// </summary>
	public static void DropCarried(NPC npc, NoitaEntity creature)
	{
		if (npc.extraValue <= 0 || !Core.Multiplayer.Authority.Write())
			return;
		int[] split = Utils.CoinsSplit(npc.extraValue); // copper, silver, gold, platinum
		npc.extraValue = 0;
		bool world = NoitaPersistence.IsWorldBorn(creature);
		for (int k = CoinTypes.Length - 1; k >= 0; k--) {
			if (split[k] <= 0)
				continue;
			var coins = new Item(CoinTypes[k], split[k]);
			if (world) {
				NoitaPersistence.MarkLoot(coins);
				ItemsDropped++;
			}
			Ledger.Spawn("carried coins", npc.GetSource_Loot(), npc.Center, coins);
		}
	}
}
