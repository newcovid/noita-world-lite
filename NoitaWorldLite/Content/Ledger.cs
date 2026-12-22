using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.GameContent.ItemDropRules;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// The one way this mod's code brings items into the world, or takes them back. Every item made by Noita's side — a
/// spell card, a wand, a Noita thing picked up, a heart or gold nugget turned into Terraria's, Noita ground broken,
/// a spell taken out of a wand — passes here with the rule it came by; spells going into a wand are taken back here
/// too. <c>/noita ledger</c> lists this session's flows, the economy tests read them, and a source test fails when
/// code creates items any other way.
/// </summary>
public static class Ledger
{
	private static int CoinType(long denomination) => denomination switch {
		Core.Lite.GoldEconomy.Platinum => ItemID.PlatinumCoin,
		Core.Lite.GoldEconomy.Gold => ItemID.GoldCoin,
		Core.Lite.GoldEconomy.Silver => ItemID.SilverCoin,
		_ => ItemID.CopperCoin,
	};

	internal static IEnumerable<Item> CoinStacks(long copper) =>
		Core.Lite.GoldEconomy.Split(copper, Item.CommonMaxStack)
			.Select(stack => new Item(CoinType(stack.Denomination), stack.Count));

	/// <summary>Check capacity before a payment is materialized; this check alone does not reserve slots.</summary>
	internal static bool CanPayCoins(long copper)
	{
		if (copper < 0) return false;
		return HasRoomForDrops(Core.Lite.GoldEconomy.StackCount(copper, Item.CommonMaxStack, Main.maxItems + 1));
	}

	internal static bool HasRoomForDrops(int required)
	{
		for (int i = 0; i < Main.maxItems && required > 0; i++)
			if (!Main.item[i].active && Main.timeItemSlotCannotBeReusedFor[i] <= 0) required--;
		return required == 0;
	}

	/// <summary>One authoritative gold redemption, delivered through Terraria's own coin pickup model.</summary>
	internal static void PayCoins(string source, Player player, long copper)
	{
		foreach (Item item in CoinStacks(copper)) {
			World.NoitaPersistence.MarkLoot(item);
			Perks.CombatCoinMarker.Reserve(item, player);
			if (Main.netMode == NetmodeID.Server)
				Spawn(source, new EntitySource_Misc(source), player.Center, item, player.whoAmI, still: true);
			else
				Give(source, player, item, GetItemSettings.PickupItemFromWorld);
		}
	}

	public sealed class Line
	{
		public string Source;
		public int Type;
		public long In, Out, Value;
	}

	private static readonly Dictionary<(string, int), Line> Lines = new();

	public static IEnumerable<Line> All => Lines.Values;

	public static void Reset() => Lines.Clear();

	private static Line Of(string source, int type)
	{
		if (!Lines.TryGetValue((source, type), out Line l))
			Lines[(source, type)] = l = new Line { Source = source, Type = type };
		return l;
	}

	/// <summary>An item came into being by <paramref name="source"/>'s rule (not yet placed anywhere).</summary>
	public static Item Note(string source, Item item, int? units = null)
	{
		if (item != null && !item.IsAir) {
			Line l = Of(source, item.type);
			int count = units ?? item.stack;
			l.In += count;
			l.Value += (long)item.value * count;
		}
		return item;
	}

	/// <summary>An item was used up into something of Noita's (a spell card into a wand slot).</summary>
	public static void Retire(string source, int type, int stack = 1)
	{
		Line l = Of(source, type);
		l.Out += stack;
	}

	/// <summary>Publish or restore a character's cursor during a move whose accounting is on the server.</summary>
	internal static void SetCursor(Item item) => Main.mouseItem = item;

	/// <summary>Publish the exact accepted chest slot of a custody move. The move already owns the item and adds no new inventory.</summary>
	internal static void SetCustodySlot(Chest chest, int slot, Item item)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient)
			throw new InvalidOperationException("A client cannot change the authoritative chest slot.");
		chest.item[slot] = item;
	}

	/// <summary>Place an already owned item in the role carrier verified by a custody move.</summary>
	internal static void SetCustodySlot(Player player, int slot, Item item)
	{
		if (!PotionStorageCarrier.IsValid(slot)) throw new ArgumentOutOfRangeException(nameof(slot));
		if (slot == PotionStorageCarrier.Cursor) SetCursor(item);
		else PotionStorageCarrier.Items(player, slot)[PotionStorageCarrier.Index(slot)] = item;
	}

	/// <summary>Clear the source slot of an existing item's custody transfer.</summary>
	internal static void ClearCustodySlot(Item[] items, int slot) => items[slot] = new Item();

	/// <summary>
	/// Drops an item instance (keeping its per-item data) into the world; on a server, <paramref name="reservedFor"/> ≥ 0
	/// keeps it for that player (only that player's client picks it up). <paramref name="still"/> puts it down without
	/// Terraria's random toss (an item a Noita script places: a holy mountain's wares, a wand on its altar).
	/// Returns the active world item placed in <see cref="Main.item"/>, or null if suppressed or consumed in <c>OnSpawn</c>.
	/// </summary>
	public static Item Spawn(string source, IEntitySource entitySource, Vector2 center, Item item, int reservedFor = -1, bool still = false)
		=> PlaceOnGround(source, entitySource, center, item, reservedFor, still);

	internal static Item ReturnToGround(IEntitySource entitySource, Vector2 center, Item item, bool still = true) =>
		PlaceOnGround(null, entitySource, center, item, -1, still);

	private static bool SpawnSuppressed(int itemType) =>
		WorldGen.gen || NPCLoader.blockLoot.Contains(itemType);

	private static Item PlaceOnGround(string source, IEntitySource entitySource, Vector2 center, Item item, int reservedFor, bool still)
	{
		if (item == null || item.IsAir || Main.netMode == NetmodeID.MultiplayerClient || SpawnSuppressed(item.type))
			return null;
		bool mayEvictOnServer = Main.netMode == NetmodeID.Server && !HasRoomForDrops(1);
		int before = Item.numberOfNewItems;
		int idx = Item.NewItem(entitySource, center, Vector2.Zero, item, noBroadcast: true);
		if (Item.numberOfNewItems == before || (uint)idx >= (uint)Main.item.Length)
			return null;
		Item placed = Main.item[idx];
		if (idx >= Main.maxItems) {
			bool consumed = !placed.active || placed.IsAir;
			placed.TurnToAir();
			if (consumed && source != null)
				Note(source, item);
			return null;
		}
		if (source != null)
			Note(source, item);
		if (!placed.active || placed.IsAir) {
			placed.TurnToAir();
			if (mayEvictOnServer)
				NetMessage.SendData(MessageID.SyncItem, -1, -1, null, idx);
			return null;
		}
		placed.whoAmI = idx;
		if (still)
			placed.velocity = Vector2.Zero;
		GroundWandSlots.Place(placed);
		if (Main.netMode != NetmodeID.Server)
			return placed;
		if (reservedFor >= 0) {
			// Terraria leaves an item with its reserved player while keepTime runs (Item.FindOwner); then anyone near takes it
			placed.playerIndexTheItemIsReservedFor = reservedFor;
			placed.keepTime = 600;
		}
		NetMessage.SendData(MessageID.SyncItem, -1, -1, null, idx);
		if (reservedFor >= 0)
			NetMessage.SendData(MessageID.ItemOwner, -1, -1, null, idx);
		return placed;
	}

	private static void SpawnAtPlayer(string source, Player player, IEntitySource entitySource, Item item)
	{
		if (player == null || item == null || item.IsAir || SpawnSuppressed(item.type))
			return;
		int before = Item.numberOfNewItems;
		int idx = Item.NewItem(entitySource, player.getRect(), item);
		if (Item.numberOfNewItems == before)
			return;
		if (FinalizePlayerSpawn(idx) && source != null)
			Note(source, item);
	}

	private static void SpawnAtPlayer(string source, Player player, IEntitySource entitySource, int itemType, int stack = 1)
	{
		if (player == null || itemType <= 0 || itemType >= ItemLoader.ItemCount || stack <= 0 || SpawnSuppressed(itemType))
			return;
		int cachedBefore = Item.cachedItemSpawnsByType[itemType];
		int before = Item.numberOfNewItems;
		int idx = Item.NewItem(entitySource, player.getRect(), itemType, stack, noBroadcast: false, prefixGiven: -1);
		if (Item.numberOfNewItems == before) {
			if (cachedBefore != -1 && Item.cachedItemSpawnsByType[itemType] > cachedBefore && source != null)
				Note(source, new Item(itemType, stack));
			return;
		}
		if (FinalizePlayerSpawn(idx) && source != null)
			Note(source, new Item(itemType, stack));
	}

	private static bool FinalizePlayerSpawn(int idx)
	{
		if ((uint)idx >= (uint)Main.item.Length)
			return false;
		Item spawned = Main.item[idx];
		if (Main.netMode != NetmodeID.MultiplayerClient && idx >= Main.maxItems) {
			bool consumed = !spawned.active || spawned.IsAir;
			spawned.TurnToAir();
			return consumed;
		}
		if (!spawned.active || spawned.IsAir) {
			spawned.TurnToAir();
			return true;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient)
			NetMessage.SendData(MessageID.SyncItem, -1, -1, null, idx, 1f);
		else
			spawned.whoAmI = idx;
		return true;
	}

	/// <summary>Deliver an existing item through native pickup without counting a second source. Returns the native remainder.</summary>
	internal static Item PickUpExisting(Player player, Item item, GetItemSettings settings) =>
		player.GetItem(player.whoAmI, item, settings);

	/// <summary>Into the player's inventory as if picked up (what does not fit falls at their feet, or stays out when <paramref name="dropRest"/> is false). Returns what was left over.</summary>
	public static Item Give(string source, Player player, Item item, GetItemSettings settings, bool dropRest = true)
	{
		if (item == null || item.IsAir)
			return new Item();
		if (Main.netMode == NetmodeID.Server) {
			// the inventory is the client's: the item drops at the player, kept for its client to pick up
			Spawn(source, new EntitySource_Misc(source), player.Center, item, player.whoAmI);
			return new Item();
		}
		int stack = item.stack;
		Item left = player.GetItem(player.whoAmI, item, settings);
		int given = stack - (left.IsAir ? 0 : left.stack);
		if (given > 0) {
			Line l = Of(source, item.type);
			l.In += given;
			l.Value += (long)item.value * given;
		}
		if (dropRest && !left.IsAir) {
			SpawnAtPlayer(source, player, new EntitySource_Misc(source), left);
			return new Item();
		}
		return left;
	}

	/// <summary>Into the first free slot of a chest; false when it is full (nothing is noted then).</summary>
	public static bool PutInChest(string source, Chest chest, Item item)
	{
		if (item == null || item.IsAir)
			return false;
		for (int i = 0; i < Chest.maxItems; i++) {
			if (chest.item[i] == null || chest.item[i].IsAir) {
				chest.item[i] = Note(source, item);
				return true;
			}
		}
		return false;
	}

	/// <summary>Native bag/crate loot runs only for the opening local player; Terraria spawns and syncs the reward instance.</summary>
	public static void ContainerDrop(string source, DropAttemptInfo info, Item item)
	{
		if (item == null || item.IsAir || info.IsInSimulation || Main.netMode == NetmodeID.Server || info.player == null || info.player.whoAmI != Main.myPlayer)
			return;
		SpawnAtPlayer(source, info.player, info.player.GetSource_OpenItem(info.item), item);
	}

	public static void ContainerDrop(string source, DropAttemptInfo info, int itemType)
	{
		if (itemType <= 0 || itemType >= ItemLoader.ItemCount || info.IsInSimulation || Main.netMode == NetmodeID.Server || info.player == null || info.player.whoAmI != Main.myPlayer)
			return;
		SpawnAtPlayer(source, info.player, info.player.GetSource_OpenItem(info.item), itemType);
	}

	/// <summary>One line per source and item: in, out, value (copper), most valuable first.</summary>
	public static IEnumerable<string> Report() => Lines.Values.OrderByDescending(l => l.Value).ThenByDescending(l => l.In)
		.Select(l => Language.GetTextValue(ModIdentity.LocalizationPrefix + "Fusion.Cmd.LedgerLine", l.Source, Lang.GetItemNameValue(l.Type), l.In, l.Out, (l.Value / 100.0).ToString("0.##")));
}
