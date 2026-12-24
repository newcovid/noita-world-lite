using NoitaWorld.Content.World;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Picking up Noita's items in the world. Pointing at one within reach shows its name; the right button picks
/// it up (things with auto_pickup are picked up on touch). Picking up runs the item's own pickup scripts, which decide
/// what it means: an orb of knowledge gives its spell (a heart once the orb was found before) and is gone, a chest
/// opens, an essence goes into the player. What the scripts leave becomes a <see cref="NoitaThing"/> in the inventory.
/// In multiplayer the server picks up for the client that asks (<see cref="Multiplayer.NetworkStory"/>).
/// </summary>
public sealed class Pickups : ModPlayer
{
	/// <summary>How near (Terraria px) the player must be, and how near the pointer (10 Noita px).</summary>
	public const float Reach = 6 * 16, Pointer = 10 * NoitaScale.Px;

	/// <summary>The item under the pointer this frame (for the hint).</summary>
	public static NoitaEntity Hover;

	/// <summary>Pickups done (tests).</summary>
	public static int Count;
	private HeldThingInput _heldInput;
	private ulong _nextTabletThrow, _nextTabletCapNotice;
	internal NoitaEntity PotionSprayEmitter { get; set; }

	public override void Initialize()
	{
		_nextTabletThrow = 0;
		_nextTabletCapNotice = 0;
	}

	public override void OnEnterWorld()
	{
		_nextTabletThrow = 0;
		_nextTabletCapNotice = 0;
	}

	public override void PostUpdate()
	{
		if (Player.whoAmI != Main.myPlayer || Player.dead)
			return;
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			PointAtRemote();
			_heldInput.Update(Player);
			return;
		}
		if (Main.netMode != NetmodeID.SinglePlayer || TWorld.Instance == null)
			return;
		Hover = Scan(Player, Main.MouseWorld);
		if (Hover != null && !Player.mouseInterface) {
			Player.cursorItemIconEnabled = true;
			Player.cursorItemIconID = PickupIcon(Hover.FilePath);
			Player.cursorItemIconText = NameOf(Hover);
			if (Main.mouseRight && Main.mouseRightRelease) {
				Main.mouseRightRelease = false;
				Pickup(Hover, Player);
				Hover = null;
			}
		}
		_heldInput.Update(Player);
	}

	/// <summary>Multiplayer client: the item under the pointer among those the server says lie near; the right button asks for it.</summary>
	private void PointAtRemote()
	{
		if (Multiplayer.NetworkStory.Hover(Player, Main.MouseWorld) is not { } hint || Player.mouseInterface)
			return;
		Player.cursorItemIconEnabled = true;
		Player.cursorItemIconID = PickupIcon(hint.File);
		Player.cursorItemIconText = NoitaRuntime.T(hint.Name);
		if (Main.mouseRight && Main.mouseRightRelease) {
			Main.mouseRightRelease = false;
			Multiplayer.NetworkStory.RequestPickup(hint.Id);
		}
	}

	private static readonly List<NoitaEntity> Near = new();

	private static int PickupIcon(string file) => file == PerkArtifact.StoneFile ? PerkArtifact.ItemType :
		NoitaThing.ItemTypeForEntity(file) is > 0 and var type ? type : ItemID.None;

	/// <summary>
	/// The item within the player's reach nearest the pointer (at most <see cref="Pointer"/> px from it), or null.
	/// Things that are picked up on touch (auto_pickup) and touch the player are picked up on the way.
	/// </summary>
	public static NoitaEntity Scan(Player player, Vector2 pointer)
	{
		if (TWorld.Instance is not { } world)
			return null;
		NoitaEntity hover = null;
		float best = Pointer;
		Near.Clear();
		foreach (NoitaEntity e in world.ItemEntities)
			if (e.Alive && e.Parent == null && Vector2.DistanceSquared(NoitaScale.ToWorld(e), player.Center) < Reach * Reach && PickupItem(e) != null)
				Near.Add(e);
		foreach (NoitaEntity e in Near) {
			Vector2 at = NoitaScale.ToWorld(e);
			if (e.First("ItemComponent").B("auto_pickup") && player.Hitbox.Intersects(new Rectangle((int)(at.X - 4 * NoitaScale.Px), (int)(at.Y - 4 * NoitaScale.Px), (int)(8 * NoitaScale.Px), (int)(8 * NoitaScale.Px)))) {
				Pickup(e, player);
				continue;
			}
			float d = Vector2.Distance(at, pointer);
			if (d < best) {
				best = d;
				hover = e;
			}
		}
		return hover;
	}

	/// <summary>
	/// The ItemComponent of a Noita item lying in the world that picking up means something for: it becomes a thing
	/// item, or it has a pickup script (a chest, an essence), or it is an orb.
	/// </summary>
	public static NoitaComponent PickupItem(NoitaEntity e)
	{
		if (NativeGold.IsNugget(e)) return null; // NativeGold checks physical contact, ownership and settlement together.
		if (!LiteRuntimePolicy.AllowsEntity(e.FilePath) || e is PlayerProxy or NpcProxy || e.HasTag("card_action") || e.First("ItemComponent") is not { } item)
			return null;
		if (e.World.Frame <= item.I("next_frame_pickable", -1)) return null;
		if (e.FilePath == PerkArtifact.StoneFile || NoitaThing.ItemTypeForEntity(e.FilePath) > 0 || e.First("OrbComponent") != null || IsWand(e))
			return item;
		foreach (NoitaComponent c in e.Components)
			if (c is LuaScriptComponent lua && lua.S("script_item_picked_up").Length > 0)
				return item;
		return null;
	}

	/// <summary>A Noita wand: an item whose AbilityComponent runs the gun (spell cards and wands are not things).</summary>
	public static bool IsWand(NoitaEntity e) => e.First("AbilityComponent", includeDisabled: true)?.B("use_gun_script") == true;

	public static string NameOf(NoitaEntity e)
	{
		NoitaComponent item = e.First("ItemComponent", includeDisabled: true);
		string key = item?.S("item_name") is { Length: > 0 } n ? n : e.First("UIInfoComponent", includeDisabled: true)?.S("name") ?? e.Name;
		return NoitaRuntime.T(key);
	}

	/// <summary>
	/// Picks an item up: its pickup scripts first (an orb is noted as found after its script, which asks whether it was
	/// found before), then, if it is still there, into the inventory as a thing. Returns the thing item made, or null.
	/// </summary>
	public static Item Pickup(NoitaEntity e, Player player)
	{
		if (TWorld.Instance is not { } world || !e.Alive || !LiteRuntimePolicy.AllowsEntity(e.FilePath))
			return null;
		if (NaturalPotionHandoff.OwnsSource(e)) {
			if (Main.netMode == NetmodeID.SinglePlayer) LocalPotionCustody.Pickup(e, player);
			else if (Main.netMode == NetmodeID.Server) Multiplayer.NetworkPotionDelivery.Offer(e, player);
			return null;
		}
		if (NativeGold.IsNugget(e)) { NativeGold.TryPickup(e, player); return null; }
		Count++;
		if (e.FilePath == PerkArtifact.StoneFile)
			return PerkArtifact.Pickup(e, player);
		// a heart takes effect on touch: Noita's max life on the character (NoitaHearts)
		if (NoitaHearts.IsHeart(e.FilePath)) {
			NoitaHearts.PickUp(world, e, player);
			return null;
		}
		NoitaComponent item = e.First("ItemComponent", includeDisabled: true);
		string itemName = item?.S("item_name") ?? "";
		PlayerProxy who = world.PlayerEntity(player);
		bool scriptsRan = true;
		NoitaLore.Picker = player;
		try {
			foreach (LuaScriptComponent lua in e.Components.OfType<LuaScriptComponent>().ToArray())
				if (e.Alive)
					scriptsRan &= lua.ItemPickedUp(who.Id, itemName);
			// Noita's engine notes the orb (enable_orb_hacks); its script asked first whether it was found before
			if (e.First("OrbComponent", includeDisabled: true) is { } orb) {
				NoitaLore.TakeOrb(player, orb.I("orb_id"));
				if (e.Alive)
					world.Kill(e);
			}
		}
		finally {
			NoitaLore.Picker = null;
		}
		if (!e.Alive)
			return null;
		// a wand that lies as an entity (one a script loaded where the world's loot did not make it an item): the wand it
		// is now, its spells and mana, as a wand item
		if (IsWand(e)) {
			if (!scriptsRan || Core.Wand.WandGenerator.Read(e, live: true) is not { } wand)
				return null;
			Item w = LiteAcquisition.NativeWand(wand, e);
			if (w == null) { world.Kill(e); return null; }
			LiteAcquisition.RecordNativeBossDelivery(e, wand: true);
			world.Kill(e);
			Ledger.Give("noita pickup", player, w.Clone(), GetItemSettings.PickupItemFromWorld);
			return w;
		}
		int type = NoitaThing.ItemTypeForEntity(e.FilePath);
		// not one of ours (a file outside data/entities/items), or its script failed half way (an essence that did not
		// finish going into the player must not become an item): it stays where it is
		if (type == 0 || !scriptsRan)
			return null;
		var it = new Item(type);
		if (it.ModItem is NoitaThing thing) {
			if (e.First("MaterialInventoryComponent", includeDisabled: true) is { } inv &&
				inv.Objects.TryGetValue("count_per_material_type", out var counts)) {
				float remaining = thing.Info.PotionCapacity > 0 ? thing.Info.PotionCapacity : float.PositiveInfinity;
				foreach (var (m, n) in counts)
					if (float.TryParse(Convert.ToString(n, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out float amount) && amount > 0 && remaining > 0) {
						float take = MathF.Min(amount, remaining);
						thing.Contents[m] = take;
						remaining -= take;
					}
			}
			thing.RefreshContainerName();
		}
		// Moving a container or Evil Eye into inventory preserves its state and bypasses death/break side effects.
		if (it.ModItem is NoitaThing { IsContainer: true } or NoitaThing { IsEvilEye: true })
			world.Unload(e);
		else
			world.Kill(e);
		// into the inventory as picked up from the ground; what does not fit falls at the player's feet
		Ledger.Give("noita pickup", player, it.Clone(), GetItemSettings.PickupItemFromWorld);
		return it;
	}

	public static bool CanThrow(Player player) => TWorld.Instance != null && Main.netMode == NetmodeID.SinglePlayer ||
		Main.netMode == NetmodeID.MultiplayerClient && Multiplayer.NetworkSession.Ready;

	internal static int ActiveThrownTabletCount(Player player)
	{
		if (TWorld.Instance is not { } world || player == null || !player.active) return 0;
		if (world.PlayerEntityIfAny(player) is not { } owner) return 0;
		int count = 0;
		foreach (NoitaEntity e in world.Live)
			if (e.Alive && e.HasTag("lite_thrown_tablet") && e.First<ProjectileBehaviour>()?.Shooter == owner)
				count++;
		return count;
	}

	internal static bool CanThrowTablet(Player player, bool notify = false)
	{
		if (!CanThrow(player) || player == null) return false;
		var pickups = player.GetModPlayer<Pickups>();
		int active = Main.netMode == NetmodeID.SinglePlayer ? ActiveThrownTabletCount(player) : 0;
		var block = Core.Lite.TabletThrowRules.Evaluate(Main.GameUpdateCount, pickups._nextTabletThrow, active);
		if (block == Core.Lite.TabletThrowBlock.None) return true;
		if (notify && block == Core.Lite.TabletThrowBlock.ActiveLimit)
			NotifyTabletActiveLimit(player);
		return false;
	}

	internal static void NotifyTabletActiveLimit(Player player)
	{
		if (player == null || player.whoAmI != Main.myPlayer) return;
		var pickups = player.GetModPlayer<Pickups>();
		if (Main.GameUpdateCount < pickups._nextTabletCapNotice) return;
		pickups._nextTabletCapNotice = Main.GameUpdateCount + Core.Lite.TabletThrowRules.ThrowCooldownFrames;
		Main.NewText(Language.GetTextValue("Mods.NoitaWorldLite.Fusion.Tablet.ActiveLimit",
			Core.Lite.TabletThrowRules.MaxActivePerPlayer), 255, 220, 120);
	}

	internal static void NoteTabletThrown(Player player)
	{
		if (player == null) return;
		player.GetModPlayer<Pickups>()._nextTabletThrow = Core.Lite.TabletThrowRules.NextAllowedFrame(Main.GameUpdateCount);
	}

	/// <summary>Throws a thing towards the pointer.</summary>
	public static NoitaEntity Throw(Player player, NoitaThing thing) => Throw(player, thing, Main.MouseWorld);

	/// <summary>Throws a thing: the entity it was, at the player's hand, flying towards <paramref name="aim"/>; its matter back in it.</summary>
	public static NoitaEntity Throw(Player player, NoitaThing thing, Vector2 aim)
	{
		if (TWorld.Instance is not { } world || thing.IsSunSeed && Main.netMode != NetmodeID.SinglePlayer)
			return null;
		Vector2 at = ThrowOrigin(player, aim, out Vector2 dir);
		return ThrowFrom(world, player, thing, at, dir);
	}

	internal static bool ThrowCommittedSunSeed(Player player, NoitaThing seed, Vector2 aim)
	{
		if (Main.netMode != NetmodeID.Server || TWorld.Instance is not { } world || !seed.IsSunSeed) return false;
		Vector2 at = ThrowOrigin(player, aim, out Vector2 direction);
		return ThrowFrom(world, player, seed, at, direction) != null;
	}

	internal static NoitaEntity ThrowFromEscrow(TWorld world, NoitaThing thing, Vector2 at, Vector2 dir) =>
		thing.IsPotion ? ThrowFrom(world, null, thing, at, dir) : null;

	private static NoitaEntity ThrowFrom(TWorld world, Player player, NoitaThing thing, Vector2 at, Vector2 dir)
	{
		NoitaEntity e = thing.IsSunSeed ? SpawnSunSeed(world, at) : world.Spawn(thing.Info.File, at.X, at.Y);
		if (e == null)
			return null;
		if (thing.Info.Carries && e.First("MaterialInventoryComponent", includeDisabled: true) is { } inv) {
			// its own random filling out, what it carried in
			if (thing.IsContainer && inv is MaterialInventoryBehaviour potionInventory)
				potionInventory.ThrownFromPlayerInventory = true;
			if (inv.Objects.TryGetValue("count_per_material_type", out var counts))
				counts.Clear();
			foreach (var (m, n) in thing.Contents)
				inv.SetObjectField("count_per_material_type", m, NoitaThing.Num(n));
		}
		if (player != null) {
			Damage.SetDpsOwner(e, player);
			if (!thing.IsTablet)
				e.Tags.Add("lite_thrown_thing");
		}
		if (thing.IsTablet && e.First<ProjectileBehaviour>() is { } tablet) {
			// Attribution follows the actual carried object; picking it up removes this entity before the next throw.
			tablet.Set("mWhoShot", world.PlayerEntity(player).Id);
			tablet.Initialized = true;
			e.Tags.Add("lite_thrown_tablet");
		}
		if (thing.IsEvilEye) {
			// Once carried in hand, Noita's evil_eye_beam.lua adds enabled_in_world so the thrown eye keeps beaming.
			float angle = MathF.Atan2(dir.Y, dir.X);
			e.Rotation = angle;
			if (e.Children.Count > 0) e.Children[0].Rotation = angle;
			foreach (LuaScriptComponent lua in e.Components.OfType<LuaScriptComponent>()) {
				if (lua.S("script_source_file") != "data/scripts/items/evil_eye_beam.lua") continue;
				lua.Tags.Add("enabled_in_world");
				lua.Enabled = true;
			}
		}
		LaunchThrown(e, at, dir);
		return e;
	}

	internal static Vector2 ThrowOrigin(Player player, Vector2 aim, out Vector2 direction)
	{
		Vector2 from = player.Center + new Vector2(player.direction * 12, -8);
		Vector2 delta = aim - from;
		direction = delta == Vector2.Zero ? new Vector2(player.direction, 0) : Vector2.Normalize(delta);
		return NoitaScale.FromWorld(from);
	}

	internal static void LaunchThrown(NoitaEntity e, Vector2 at, Vector2 dir)
	{
		NoitaComponent throwable = e.First("PhysicsThrowableComponent");
		float speed = Math.Min(260f * (throwable?.F("throw_force_coeff", 1) ?? 1), throwable?.F("max_throw_speed", 260) ?? 260);
		if (e.First<VelocityBehaviour>() is { } v)
			v.Velocity = new Vector2(dir.X, dir.Y) * speed;
		foreach (LuaScriptComponent lua in e.Components.OfType<LuaScriptComponent>().ToArray()) {
			// A carried item's one-shot pickup already ran before it became a NoitaThing.
			if (lua.B("remove_after_executed")) lua.Set("script_item_picked_up", "");
			lua.Thrown(at.X, at.Y, at.X + dir.X * 100, at.Y + dir.Y * 100);
		}
	}

	private static NoitaEntity SpawnSunSeed(TWorld world, Vector2 at)
	{
		// The supported Sun Seed comes from the Bridge Boss. Carrying it preserves its terrain protection.
		using var source = CellOrigin.Enter((byte)(CellOrigin.Flags | CellChunk.EnemyMatter));
		return world.Spawn(NoitaThing.SunSeedFile, at.X, at.Y);
	}

	internal static bool RestoreDroppedSunSeed(TWorld world, int slot, Item drop, NoitaThing thing)
	{
		int sender = drop.ownIgnore;
		if ((uint)sender >= Main.maxPlayers || !NetworkSession.Peers.TryGetValue(sender, out var peer) ||
			!WorldReplication.InteractionReady(peer) ||
			Main.player[sender] is not { active: true, dead: false } player)
			return false;

		Vector2 position = drop.Center, launch = drop.velocity;
		float speed = launch.Length();
		if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(speed) ||
			!WorldGen.InWorld((int)(position.X / WorldScale.TileWorldPixels), (int)(position.Y / WorldScale.TileWorldPixels)) ||
			!(Vector2.DistanceSquared(position, player.Center) <= Reach * Reach))
			return false;

		NoitaEntity e = SpawnSunSeed(world, NoitaScale.FromWorld(position));
		if (e == null) return false;

		// The host can remove a ground item while the server is handling another client's pickup.
		if (!drop.active || drop.stack != 1 || drop.ownTime <= 0 || drop.ownIgnore != sender || !ReferenceEquals(drop.ModItem, thing) ||
			!ReferenceEquals(Interlocked.CompareExchange(ref Main.item[slot], new Item(), drop), drop)) {
			world.Unload(e);
			return false;
		}
		if (speed > 0f && e.First<VelocityBehaviour>() is { } velocity) {
			float limit = e.First("PhysicsThrowableComponent")?.F("max_throw_speed", 260f) ?? 260f;
			velocity.Velocity = launch * (Math.Min(speed / (NoitaScale.Px * NoitaScale.Dt), limit) / speed);
		}
		Ledger.Retire("sun seed returned", thing.Type);
		NetMessage.SendData(MessageID.SyncItem, -1, -1, null, slot);
		return true;
	}
}

/// <summary>Converts Terraria's accepted dedicated-server drop of one carried seed back to its ground entity.</summary>
public sealed class SunSeedGroundReturn : ModSystem
{
	public override void PostUpdateItems()
	{
		if (Main.netMode != NetmodeID.Server || TWorld.Instance is not { } world) return;
		for (int i = 0; i < Main.maxItems; i++) {
			// Vanilla's new-world-item message records the dropping connection in ownIgnore/ownTime.
			// The reserved item delivery from Ledger does not have these fields.
			if (Main.item[i] is { active: true, stack: 1, ownTime: > 0, ModItem: NoitaThing { IsSunSeed: true } thing } drop)
				Pickups.RestoreDroppedSunSeed(world, i, drop, thing);
		}
	}
}

/// <summary>
/// Noita's lore progress: the orbs of knowledge taken in this world (Noita's "this run") and, per player, all
/// time (Noita's persistent count, which decides whether an orb gives its spell or a heart), and the player's
/// persistent flags.
/// </summary>
public sealed class NoitaLore : ModSystem
{
	public static readonly RunOrbSet OrbsHere = new();

	/// <summary>The player picking something up (whose all-time counts the scripts see); else the local player.</summary>
	public static Player Picker;

	public static LorePlayer Of(Player p) => p.GetModPlayer<LorePlayer>();

	public static LorePlayer Current => Of(Picker ?? Main.LocalPlayer);

	public static void TakeOrb(Player p, int id)
	{
		if (id < 0)
			return;
		OrbsHere.Take(World.SubworldTravel.Index, id);
		if (Of(p).Orbs.Add(id))
			Multiplayer.NetworkStory.Receipt(p)?.Orbs.Add(id);
	}

	/// <summary>A persistent flag for a player's character (on a server it goes to that client too).</summary>
	public static void AddFlag(Player p, string flag)
	{
		if (!Of(p).Flags.Add(flag) || Multiplayer.NetworkStory.Receipt(p) is not { } receipt)
			return;
		if (Core.Multiplayer.LoreState.Fits(flag))
			receipt.Flags.Add(flag);
		else if (LongFlags.Add(flag))
			NoitaWorldMod.Instance.Logger.Warn($"Lore: the flag \"{flag[..Math.Min(flag.Length, 64)]}…\" is longer than {Core.Multiplayer.LoreState.MaxFlag} bytes; the server keeps it, the client is not told");
	}

	/// <summary>Persistent flags too long for the lore messages, each logged once.</summary>
	private static readonly HashSet<string> LongFlags = new(StringComparer.Ordinal);

	/// <summary>
	/// The players a script's all-time progress belongs to: the one picking something up, else the local player; on a
	/// server with no one picking up, everyone in this world (a flag one of them has counts, a flag set goes to all).
	/// </summary>
	private static IEnumerable<Player> Readers()
	{
		if (Picker != null)
			return new[] { Picker };
		if (Main.netMode != NetmodeID.Server)
			return new[] { Main.LocalPlayer };
		return Main.player.Where(p => p.active);
	}

	public static bool HasFlag(string flag) => Readers().Any(p => Of(p).Flags.Contains(flag));
	internal static IEnumerable<string> ReadableFlags() => Readers().SelectMany(p => Of(p).Flags).Distinct(StringComparer.Ordinal);

	/// <summary>GameGetOrbCountAllTime: the reader's discoveries (<see cref="RunOrbSet.Discoveries"/>).</summary>
	public static int OrbCount => Readers().Select(p => RunOrbSet.Discoveries(Of(p).Orbs)).DefaultIfEmpty(0).Max();

	public static bool HasOrb(int id) => Readers().Any(p => Of(p).Orbs.Contains(id));

	public static void AddFlag(string flag)
	{
		foreach (Player p in Readers())
			AddFlag(p, flag);
	}

	public override void ClearWorld() => OrbsHere.Clear();
	public override void OnWorldUnload()
	{
		OrbsHere.Clear();
		Picker = null;
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<NoitaLore>(tag)) return;
		NativeGoldSaving.Capture(() => tag["runOrbs"] = OrbsHere.Save());
	}

	public override void LoadWorldData(TagCompound tag)
	{
		OrbsHere.Clear();
		if (tag.ContainsKey("runOrbs"))
			OrbsHere.Load(tag.GetIntArray("runOrbs"));
	}
}

/// <summary>A player's Noita progress across worlds: orbs found, persistent flags.</summary>
public sealed class LorePlayer : ModPlayer
{
	public HashSet<int> Orbs { get; } = new();
	public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

	public override void SaveData(TagCompound tag)
	{
		tag["orbs"] = Orbs.ToArray();
		tag["flags"] = Flags.ToList();
	}

	public override void LoadData(TagCompound tag)
	{
		Orbs.Clear();
		Flags.Clear();
		if (tag.ContainsKey("orbs"))
			Orbs.UnionWith(tag.GetIntArray("orbs"));
		if (tag.ContainsKey("flags"))
			Flags.UnionWith(tag.GetList<string>("flags"));
	}
}
