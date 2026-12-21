using System;
using System.Collections.Generic;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Perks;
using Terraria;
using Terraria.Audio;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.UI;

namespace NoitaWorld.Content.Perks;

internal enum PouchLocationKind : byte
{
	None = 0,
	Inventory = 1,
	Cursor = 2,
	Armor = 3,
	ModAccessory = 4,
}

/// <summary>
/// Manages local Perk Pouch UI binding, strict ownership validation on right-click and Shift+LMB quick-insert,
/// auto-close when the bound pouch leaves the local player, and singleplayer/multiplayer dispatch.
/// </summary>
public sealed class PerkPouchSystem : ModSystem
{
	internal static Guid OpenPouchId { get; private set; }
	public static bool IsOpen => OpenPouchId != Guid.Empty;

	public override void Load()
	{
		if (Main.dedServ)
			return;
		On_ItemSlot.RightClick_ItemArray_int_int += RightClickSlot;
	}

	public override void Unload()
	{
		if (!Main.dedServ)
			On_ItemSlot.RightClick_ItemArray_int_int -= RightClickSlot;
		OpenPouchId = Guid.Empty;
		PerkPouchUI.ResetState();
	}

	public override void OnWorldUnload()
	{
		OpenPouchId = Guid.Empty;
		PerkPouchUI.ResetState();
	}

	public override void PostUpdateEverything()
	{
		if (Main.dedServ)
			return;
		ValidateOpenBinding();
	}

	internal static void Close()
	{
		OpenPouchId = Guid.Empty;
		PerkPouchUI.ResetDrag();
	}

	internal static void ValidateOpenBinding()
	{
		if (OpenPouchId == Guid.Empty)
			return;
		if (Main.gameMenu || !Main.playerInventory ||
			Main.LocalPlayer is not { active: true, dead: false, ghost: false } player ||
			!TryLocateOwnedPouch(player, OpenPouchId, out _, out _, out _, includeCursor: false)) {
			Close();
		}
	}

	private static void RightClickSlot(On_ItemSlot.orig_RightClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (TryToggleFromSlot(Main.LocalPlayer, inv, context, slot))
			return;
		orig(inv, context, slot);
	}

	internal static bool TryToggleFromSlot(Player player, Item[] inv, int context, int slot)
	{
		if (Main.gameMenu || Main.blockMouse || PlayerInput.IgnoreMouseInterface ||
			player is not { active: true, dead: false, ghost: false } ||
			!ReferenceEquals(player, Main.LocalPlayer) ||
			!Main.playerInventory || !Main.mouseRight || !Main.mouseRightRelease || !Main.mouseItem.IsAir ||
			inv == null || (uint)slot >= (uint)inv.Length)
			return false;

		PerkPouchItem pouch = null;
		if (context == ItemSlot.Context.InventoryItem) {
			if (ReferenceEquals(inv, player.inventory) && slot is >= 0 and < 50)
				pouch = inv[slot]?.ModItem as PerkPouchItem;
		}
		else if (Math.Abs(context) == ItemSlot.Context.EquipAccessory) {
			if (ReferenceEquals(inv, player.armor) && slot is >= 3 and <= 9 && player.IsItemSlotUnlockedAndUsable(slot))
				pouch = inv[slot]?.ModItem as PerkPouchItem;
			else
				TryGetOwnedModdedFunctionalPouch(player, inv, slot, out pouch);
		}
		else {
			return false;
		}

		if (pouch == null)
			return false;

		pouch.EnsureIdentity();
		Main.mouseRightRelease = false;
		player.mouseInterface = true;
		if (OpenPouchId == pouch.PouchId) {
			Close();
			SoundEngine.PlaySound(SoundID.MenuClose);
		}
		else {
			OpenPouchId = pouch.PouchId;
			SoundEngine.PlaySound(SoundID.MenuOpen);
		}
		return true;
	}

	private static bool TryGetOwnedModdedFunctionalPouch(Player player, Item[] inv, int slot, out PerkPouchItem pouch)
	{
		pouch = null;
		if (player == null || inv == null || !player.TryGetModPlayer(out ModAccessorySlotPlayer modPlayer))
			return false;
		var loader = LoaderManager.Get<AccessorySlotLoader>();
		int count = modPlayer.SlotCount;
		if (slot < 0 || slot >= count)
			return false;
		using var _ = new Main.CurrentPlayerOverride(player);
		ModAccessorySlot modSlot = loader.Get(slot, player);
		Item functional = modSlot.FunctionalItem;
		if (functional is { IsAir: false, ModItem: PerkPouchItem candidate } &&
			ReferenceEquals(inv[slot], functional) &&
			loader.ModdedIsSpecificItemSlotUnlockedAndUsable(slot, player, vanity: false)) {
			pouch = candidate;
			return true;
		}
		return false;
	}

	internal static bool TryLocateOwnedPouch(
		Player player,
		Guid pouchId,
		out PouchLocationKind kind,
		out int slot,
		out PerkPouchItem pouch,
		bool includeCursor = true)
	{
		kind = PouchLocationKind.None;
		slot = -1;
		pouch = null;
		if (player == null || pouchId == Guid.Empty)
			return false;

		for (int i = 0; i < 50; i++) {
			if (player.inventory[i] is { IsAir: false, ModItem: PerkPouchItem candidate } && candidate.PouchId == pouchId) {
				kind = PouchLocationKind.Inventory;
				slot = i;
				pouch = candidate;
				return true;
			}
		}

		if (includeCursor) {
			Item cursor = Main.netMode == NetmodeID.Server || !ReferenceEquals(player, Main.LocalPlayer)
				? player.inventory[SpellMove.Mouse]
				: Main.mouseItem;
			if (cursor is { IsAir: false, ModItem: PerkPouchItem cursorPouch } && cursorPouch.PouchId == pouchId) {
				kind = PouchLocationKind.Cursor;
				slot = SpellMove.Mouse;
				pouch = cursorPouch;
				return true;
			}
		}

		for (int i = 3; i < 10; i++) {
			if (player.IsItemSlotUnlockedAndUsable(i) &&
				player.armor[i] is { IsAir: false, ModItem: PerkPouchItem armorPouch } &&
				armorPouch.PouchId == pouchId) {
				kind = PouchLocationKind.Armor;
				slot = i;
				pouch = armorPouch;
				return true;
			}
		}

		if (player.TryGetModPlayer(out ModAccessorySlotPlayer modPlayer) && modPlayer.SlotCount > 0) {
			var loader = LoaderManager.Get<AccessorySlotLoader>();
			int count = modPlayer.SlotCount;
			using var _ = new Main.CurrentPlayerOverride(player);
			for (int i = 0; i < count; i++) {
				if (!loader.ModdedIsSpecificItemSlotUnlockedAndUsable(i, player, vanity: false))
					continue;
				ModAccessorySlot modSlot = loader.Get(i, player);
				if (modSlot.FunctionalItem is { IsAir: false, ModItem: PerkPouchItem modPouch } && modPouch.PouchId == pouchId) {
					kind = PouchLocationKind.ModAccessory;
					slot = i;
					pouch = modPouch;
					return true;
				}
			}
		}

		return false;
	}

	internal static int CountPouchCopies(Guid pouchId)
	{
		if (pouchId == Guid.Empty)
			return 0;
		int copies = 0;
		for (int p = 0; p < Main.maxPlayers; p++) {
			Player player = Main.player[p];
			if (player is not { active: true })
				continue;
			for (int i = 0; i < 50; i++) {
				if (player.inventory[i]?.ModItem is PerkPouchItem pouch && pouch.PouchId == pouchId)
					copies++;
			}
			Item cursor = Main.netMode == NetmodeID.Server || !ReferenceEquals(player, Main.LocalPlayer)
				? player.inventory[SpellMove.Mouse]
				: Main.mouseItem;
			if (cursor?.ModItem is PerkPouchItem cp && cp.PouchId == pouchId)
				copies++;
			for (int i = 3; i < 20; i++) {
				if (player.armor[i]?.ModItem is PerkPouchItem ap && ap.PouchId == pouchId)
					copies++;
			}
			if (player.TryGetModPlayer(out ModAccessorySlotPlayer modPlayer) && modPlayer.SlotCount > 0) {
				var loader = LoaderManager.Get<AccessorySlotLoader>();
				int count = modPlayer.SlotCount;
				using var _ = new Main.CurrentPlayerOverride(player);
				for (int i = 0; i < count; i++) {
					ModAccessorySlot modSlot = loader.Get(i, player);
					if (modSlot.FunctionalItem?.ModItem is PerkPouchItem fp && fp.PouchId == pouchId)
						copies++;
					if (modSlot.VanityItem?.ModItem is PerkPouchItem vp && vp.PouchId == pouchId)
						copies++;
				}
			}
		}
		return copies;
	}

	internal static Item MaterializePerk(PerkPouchSlot slot)
	{
		if (slot.IsEmpty)
			return new Item();
		if (!ModContent.TryFind(NoitaWorldMod.Instance.Name, "Perk_" + slot.PerkId, out ModItem modItem))
			throw new InvalidOperationException("Unknown perk item ID: " + slot.PerkId);
		var item = new Item(modItem.Type);
		if (slot.Prefix > 0)
			item.Prefix(slot.Prefix);
		item.NetStateChanged();
		return item;
	}

	internal static bool TryQuickInsertFromInventory(Player player, int invSlot)
	{
		if (player == null || OpenPouchId == Guid.Empty || invSlot is < 0 or >= 50)
			return false;
		if (player.chest != -1 || Main.npcShop != 0)
			return false;
		if (player.inventory[invSlot] is not { IsAir: false, ModItem: LitePerkItem perk } item ||
			!PerkPouchRules.IsEligibleCarrier(perk.Route.Carrier))
			return false;
		if (!TryLocateOwnedPouch(player, OpenPouchId, out _, out _, out PerkPouchItem pouch, includeCursor: false))
			return false;

		int tier = Progression.Tier();
		byte prefix = (byte)Math.Clamp(item.prefix, 0, byte.MaxValue);
		if (PerkPouchRules.FindFirstEmptyActiveSlot(pouch.Slots, tier) < 0 ||
			PerkPouchRules.ContainsPerk(pouch.Slots, perk.Definition.Id)) {
			SoundEngine.PlaySound(SoundID.MenuTick);
			return false;
		}

		if (Main.netMode == NetmodeID.MultiplayerClient) {
			return NetworkPerkPouch.RequestQuickInsert(player, pouch, (byte)invSlot, perk.Definition.Id, prefix);
		}

		if (!PerkPouchRules.TryQuickInsert(pouch.Slots, tier, perk.Definition.Id, prefix, perk.Route.Carrier, out _))
			return false;
		Ledger.Retire("perk into pouch", perk.Type, 1);
		if (item.stack <= 1)
			Ledger.ClearCustodySlot(player.inventory, invSlot);
		else
			item.stack--;
		Recipe.FindRecipes(canDelayCheck: true);
		SoundEngine.PlaySound(SoundID.Grab);
		return true;
	}

	internal static bool TryCursorClickSlot(Player player, PerkPouchItem pouch, int pouchSlot)
	{
		if (player == null || pouch == null || pouchSlot is < 0 or >= PerkPouchRules.MaxSlots)
			return false;
		int tier = Progression.Tier();
		Item cursor = Main.mouseItem;

		if (cursor.IsAir) {
			if (!PerkPouchRules.CanTakeFrom(pouch.Slots, pouchSlot))
				return false;
			if (Main.netMode == NetmodeID.MultiplayerClient)
				return NetworkPerkPouch.RequestCursorClick(player, pouch, (byte)pouchSlot, "", 0);
			if (!PerkPouchRules.TryTake(pouch.Slots, pouchSlot, out PerkPouchSlot taken))
				return false;
			Item extracted = MaterializePerk(taken);
			Ledger.SetCursor(Ledger.Note("perk out of pouch", extracted));
			if (PerkPouchRules.ResetsWandOathOnRemoval(taken))
				player.GetModPlayer<LitePerkOath>().ResetCommitment();
			Recipe.FindRecipes(canDelayCheck: true);
			SoundEngine.PlaySound(SoundID.Grab);
			return true;
		}

		if (cursor.ModItem is not LitePerkItem perk || !PerkPouchRules.IsEligibleCarrier(perk.Route.Carrier))
			return false;

		byte prefix = (byte)Math.Clamp(cursor.prefix, 0, byte.MaxValue);
		bool isEmptySlot = pouch.Slots[pouchSlot].IsEmpty;
		bool valid = isEmptySlot
			? PerkPouchRules.CanInsertAt(pouch.Slots, pouchSlot, tier, perk.Definition.Id, perk.Route.Carrier)
			: PerkPouchRules.CanSwapAt(pouch.Slots, pouchSlot, tier, perk.Definition.Id, perk.Route.Carrier);
		if (!valid)
			return false;

		if (Main.netMode == NetmodeID.MultiplayerClient)
			return NetworkPerkPouch.RequestCursorClick(player, pouch, (byte)pouchSlot, perk.Definition.Id, prefix);

		if (isEmptySlot) {
			if (!PerkPouchRules.TryInsert(pouch.Slots, pouchSlot, tier, perk.Definition.Id, prefix, perk.Route.Carrier))
				return false;
			Ledger.Retire("perk into pouch", perk.Type, 1);
			if (cursor.stack <= 1)
				Ledger.SetCursor(new Item());
			else
				cursor.stack--;
		}
		else {
			if (!PerkPouchRules.TrySwap(pouch.Slots, pouchSlot, tier, perk.Definition.Id, prefix, perk.Route.Carrier, out PerkPouchSlot prev))
				return false;
			Ledger.Retire("perk into pouch", perk.Type, 1);
			Item extracted = MaterializePerk(prev);
			Ledger.SetCursor(Ledger.Note("perk out of pouch", extracted));
			if (PerkPouchRules.ResetsWandOathOnRemoval(prev) &&
				!string.Equals(perk.Definition.Id, PerkPouchRules.WandOathPerkId, StringComparison.Ordinal))
				player.GetModPlayer<LitePerkOath>().ResetCommitment();
		}
		Recipe.FindRecipes(canDelayCheck: true);
		SoundEngine.PlaySound(SoundID.Grab);
		return true;
	}

	internal static bool TryWithdrawSlot(Player player, PerkPouchItem pouch, int pouchSlot)
	{
		if (player == null || pouch == null || !PerkPouchRules.CanTakeFrom(pouch.Slots, pouchSlot))
			return false;
		int freeSlot = Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);
		if (freeSlot < 0) {
			Main.NewText(Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.InventoryFull"), new Microsoft.Xna.Framework.Color(240, 170, 90));
			return false;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return NetworkPerkPouch.RequestWithdraw(player, pouch, (byte)pouchSlot);

		if (!PerkPouchRules.TryTake(pouch.Slots, pouchSlot, out PerkPouchSlot taken))
			return false;
		Item extracted = MaterializePerk(taken);
		player.inventory[freeSlot] = Ledger.Note("perk out of pouch", extracted);
		if (PerkPouchRules.ResetsWandOathOnRemoval(taken))
			player.GetModPlayer<LitePerkOath>().ResetCommitment();
		Recipe.FindRecipes(canDelayCheck: true);
		SoundEngine.PlaySound(SoundID.Grab);
		return true;
	}

	internal static bool TryToggleSuspendSlot(Player player, PerkPouchItem pouch, int pouchSlot)
	{
		if (player == null || pouch == null)
			return false;
		int tier = Progression.Tier();
		if (!PerkPouchRules.CanToggleSuspended(pouch.Slots, pouchSlot, tier))
			return false;
		if (Main.netMode == NetmodeID.MultiplayerClient)
			return NetworkPerkPouch.RequestToggleSuspend(player, pouch, (byte)pouchSlot);

		PerkPouchSlot before = pouch.Slots[pouchSlot];
		if (!PerkPouchRules.TryToggleSuspended(pouch.Slots, pouchSlot, tier, out _))
			return false;
		if (PerkPouchRules.ResetsWandOathOnSuspendToggle(before, pouch.Slots[pouchSlot]))
			player.GetModPlayer<LitePerkOath>().ResetCommitment();
		SoundEngine.PlaySound(SoundID.MenuTick);
		return true;
	}
}

public sealed class PerkPouchPlayer : ModPlayer
{
	public override bool HoverSlot(Item[] inventory, int context, int slot)
	{
		if (Main.dedServ || !ReferenceEquals(Player, Main.LocalPlayer))
			return false;
		if (Math.Abs(context) == ItemSlot.Context.EquipAccessory && PerkPouchSystem.TryToggleFromSlot(Player, inventory, context, slot))
			return true;
		return false;
	}

	public override bool ShiftClickSlot(Item[] inventory, int context, int slot)
	{
		if (Main.dedServ || !ReferenceEquals(Player, Main.LocalPlayer) || PerkPouchSystem.OpenPouchId == Guid.Empty)
			return false;
		if (NetworkPerkPouch.Busy)
			return true;
		if (Player.chest != -1 || Main.npcShop != 0 || context != ItemSlot.Context.InventoryItem ||
			!ReferenceEquals(inventory, Player.inventory) || slot is < 0 or >= 50)
			return false;
		if (inventory[slot] is { IsAir: false, ModItem: LitePerkItem perk } &&
			PerkPouchRules.IsEligibleCarrier(perk.Route.Carrier)) {
			PerkPouchSystem.TryQuickInsertFromInventory(Player, slot);
			Main.mouseLeftRelease = false;
			return true;
		}
		return false;
	}
}
