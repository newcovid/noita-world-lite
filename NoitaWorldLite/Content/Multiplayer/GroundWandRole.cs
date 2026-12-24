using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.Utilities;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Records the real native inventory or void-vault result in the same role snapshot.</summary>
public sealed class GroundWandRole : ModPlayer
{
	private const int BackpackSlots = 50;
	private const int VaultSlots = 40;
	private readonly Dictionary<Guid, Delivery> _deliveries = new();
	private readonly HashSet<Guid> _verified = new();
	private readonly List<TagCompound> _quarantined = new();
	private readonly HashSet<Guid> _quarantinedWands = new();
	private readonly HashSet<Guid> _quarantinedDrops = new();
	private bool _hasUnattributedQuarantine;
	internal int QuarantinedCount => _quarantined.Count;
	internal bool IsQuarantined(Guid wand, Guid drop) => _hasUnattributedQuarantine ||
		(wand != Guid.Empty && _quarantinedWands.Contains(wand)) ||
		(drop != Guid.Empty && _quarantinedDrops.Contains(drop));
	private long _retry;
	private sealed record Delivery(Guid World, Guid Owner, GroundWandKey Key, GroundWandReceipt Receipt, bool FirstPickup, bool Favorite);

	internal static bool ValidSlot(int slot) => slot is >= 0 and < BackpackSlots ||
		slot >= PlayerItemSlotID.Bank4_0 && slot < PlayerItemSlotID.Bank4_0 + VaultSlots;

	internal static Item At(Player player, int slot) => slot >= PlayerItemSlotID.Bank4_0
		? player.bank4.item[slot - PlayerItemSlotID.Bank4_0] : player.inventory[slot];

	internal static bool Locked(Item item) => item?.ModItem is NoitaWand wand && wand.GroundDeliveryId != Guid.Empty;

	private IEnumerable<(int Slot, Item Item)> PickupSlots()
	{
		for (int i = 0; i < BackpackSlots; i++) yield return (i, Player.inventory[i]);
		for (int i = 0; i < VaultSlots; i++) yield return (PlayerItemSlotID.Bank4_0 + i, Player.bank4.item[i]);
	}

	private bool HasWand(Guid id) => Player.inventory.Concat(Player.bank.item).Concat(Player.bank2.item).Concat(Player.bank3.item)
		.Concat(Player.bank4.item).Append(Main.mouseItem).Append(Player.trashItem)
		.Any(item => item?.ModItem is NoitaWand wand && wand.NetworkId == id);

	internal void Offer(NetworkPeer peer, GroundWandKey key, byte[] payload)
	{
		Guid world = peer.Guard.World.Key.MainWorld;
		Guid owner = Player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (!Available(out PlayerFileData file) || owner == Guid.Empty || world == Guid.Empty || IsQuarantined(key.Wand, key.Drop)) return;
		if (!_deliveries.TryGetValue(key.Drop, out Delivery delivery)) {
			if (Player.dead || Player.ghost || HasWand(key.Wand)) return;
			Item incoming = GroundWandClaims.DecodeItem(payload, key);
			var wand = (NoitaWand)incoming.ModItem;
			bool first = wand.GroundPickupNoticePending;
			wand.GroundPickupNoticePending = false;
			wand.GroundDropId = Guid.Empty;
			wand.GroundDeliveryId = key.Drop;
			wand.GroundCarryId = key.Drop;
			wand.GroundWandTemplate = null;
			incoming.noGrabDelay = 0;
			Item remainder = incoming;
			if (Player.CanAcceptItemIntoInventory(incoming) && CombinedHooks.OnPickup(incoming, Player))
				remainder = Ledger.PickUpExisting(Player, incoming, GetItemSettings.PickupItemFromWorld);
			var placed = PickupSlots().Where(row => Matches(row.Item, key)).ToArray();
			int slot;
			bool favorite = false;
			if (remainder.IsAir && placed is [var accepted]) {
				slot = accepted.Slot;
				favorite = accepted.Item.favorited;
				// Native quick transfers already leave favorites alone. The marker guards direct clicks and use.
				accepted.Item.favorited = true;
			} else if (!remainder.IsAir && placed.Length == 0 && !HasWand(key.Wand)) slot = GroundWandReceipt.Declined;
			else return;
			delivery = new(world, owner, key, new(slot), first, favorite);
			_deliveries.Add(key.Drop, delivery);
			RuntimeDiagnostics.Observer?.Event("ground_wand_native_role", new { key.Wand, key.Drop, slot });
			TrySave(file);
		}
		if (delivery.World == world && delivery.Owner == owner && delivery.Key == key && Verify(file, delivery))
			NetworkGroundWands.Acknowledge(peer, key, delivery.Receipt);
	}

	internal void Settle(NetworkPeer peer, GroundWandKey key, GroundWandReceipt receipt)
	{
		if (IsQuarantined(key.Wand, key.Drop)) return;
		if (!_deliveries.TryGetValue(key.Drop, out Delivery delivery) || delivery.Key != key || delivery.Receipt != receipt ||
			delivery.World != peer.Guard.World.Key.MainWorld || !_verified.Contains(key.Drop)) return;
		if (receipt.Accepted) {
			Item item = At(Player, receipt.Slot);
			if (!Matches(item, key)) return;
			var wand = (NoitaWand)item.ModItem;
			wand.GroundDeliveryId = Guid.Empty;
			item.favorited = delivery.Favorite;
			_deliveries.Remove(key.Drop);
			// A crash after the first effect must not restore a receipt that can play it again.
			if (delivery.FirstPickup && !SaveReleased(delivery)) {
				_deliveries.Add(key.Drop, delivery);
				wand.GroundDeliveryId = key.Drop;
				item.favorited = true;
				return;
			}
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, Player.whoAmI, receipt.Slot);
			if (delivery.FirstPickup) WandPickupVisuals.PlayClaim(Player);
		} else _deliveries.Remove(key.Drop);
		_verified.Remove(key.Drop);
	}

	internal void Retry(NetworkPeer peer)
	{
		if (_deliveries.Count == 0 || NoitaWand.Frame < _retry || !Available(out var file)) return;
		_retry = NoitaWand.Frame + 120;
		Guid owner = Player.GetModPlayer<PerkCharacterIdentity>().Id;
		foreach (Delivery delivery in _deliveries.Values) {
			if (IsQuarantined(delivery.Key.Wand, delivery.Key.Drop)) continue;
			if (delivery.World != peer.Guard.World.Key.MainWorld || delivery.Owner != owner) continue;
			if (!Verify(file, delivery)) TrySave(file);
			if (Verify(file, delivery)) NetworkGroundWands.Acknowledge(peer, delivery.Key, delivery.Receipt);
		}
	}

	private bool Available(out PlayerFileData file)
	{
		file = Main.ActivePlayerFileData;
		return !Main.gameMenu && ReferenceEquals(Main.LocalPlayer, Player) && SpellMoveCheckpoint.Available(Player);
	}

	private static bool Matches(Item item, GroundWandKey key) => item?.ModItem is NoitaWand wand &&
		wand.NetworkId == key.Wand && wand.GroundDeliveryId == key.Drop;

	private bool Verify(PlayerFileData file, Delivery delivery)
	{
		bool accepted = delivery.Receipt.Accepted;
		if (accepted ? !Matches(At(Player, delivery.Receipt.Slot), delivery.Key) : HasWand(delivery.Key.Wand)) return false;
		if (_verified.Contains(delivery.Key.Drop)) return true;
		try {
			TagCompound role = ReadSidecar(file, delivery.Owner);
			if (!DiskReceipts(role).Contains(delivery)) return false;
			var matches = SavedWandSlots(role, delivery.Key.Wand);
			bool correct = accepted ? matches is [var only] && only.Slot == delivery.Receipt.Slot &&
				only.Data.GetString("groundDelivery") == delivery.Key.Drop.ToString("N") : matches.Length == 0;
			return correct && _verified.Add(delivery.Key.Drop);
		}
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
			NoitaWorldMod.Instance.Logger.Warn("Could not verify the ground-wand role checkpoint.", ex);
			return false;
		}
	}

	private bool SaveReleased(Delivery delivery)
	{
		if (!Available(out PlayerFileData file)) return false;
		TrySave(file);
		try {
			TagCompound role = ReadSidecar(file, delivery.Owner);
			return !DiskReceipts(role).Contains(delivery) && SavedWandSlots(role, delivery.Key.Wand) is [var item] &&
				item.Slot == delivery.Receipt.Slot && item.Data.GetString("groundCarry") == delivery.Key.Drop.ToString("N") &&
				!item.Data.ContainsKey("groundDelivery");
		}
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
			NoitaWorldMod.Instance.Logger.Warn("Could not verify the released ground-wand role slot.", ex);
			return false;
		}
	}

	private static TagCompound ReadSidecar(PlayerFileData file, Guid owner)
	{
		string path = Path.ChangeExtension(file.Path, ".tplr");
		using var stream = new MemoryStream(FileUtilities.ReadAllBytes(path, file.IsCloudSave), writable: false);
		TagCompound role = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
		if (NaturalPotionRoleCheckpoint.ReadIdentity(role) != owner) throw new InvalidDataException("ground wand role identity");
		return role;
	}

	private static IEnumerable<Delivery> DiskReceipts(TagCompound role) =>
		Read(NaturalPotionRoleCheckpoint.FindModRecord(role, nameof(GroundWandRole), required: false));

	private static (int Slot, TagCompound Data)[] SavedWandSlots(TagCompound role, Guid wand)
	{
		var bag = role.GetList<TagCompound>("inventory").Select(row => (Slot: (int)row.GetShort("slot"), Row: row));
		var vault = role.GetList<TagCompound>("bank4").Select(row => (Slot: PlayerItemSlotID.Bank4_0 + row.GetShort("slot"), Row: row));
		return bag.Concat(vault).Where(row => GroundWandClaims.ItemId(row.Row) == wand)
			.Select(row => (row.Slot, row.Row.GetCompound("data"))).ToArray();
	}

	private static void TrySave(PlayerFileData file)
	{
		try { SpellMoveCheckpoint.SavePotionRole(file); }
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) {
			NoitaWorldMod.Instance.Logger.Warn("Ground-wand role save did not return cleanly.", ex);
		}
	}

	public override void SaveData(TagCompound tag)
	{
		if (_deliveries.Count == 0 && _quarantined.Count == 0) return;
		tag["receipts"] = _deliveries.Values.Select(d => new TagCompound {
			["world"] = d.World.ToString("N"), ["owner"] = d.Owner.ToString("N"), ["groundSlot"] = (int)d.Key.Slot,
			["wand"] = d.Key.Wand.ToString("N"), ["drop"] = d.Key.Drop.ToString("N"), ["roleSlot"] = d.Receipt.Slot,
			["first"] = d.FirstPickup, ["favorite"] = d.Favorite,
		}).Concat(_quarantined).ToList();
	}

	public override void LoadData(TagCompound tag)
	{
		_deliveries.Clear(); _verified.Clear(); _quarantined.Clear(); _quarantinedWands.Clear(); _quarantinedDrops.Clear(); _hasUnattributedQuarantine = false; _retry = 0;
		if (tag == null) return;
		int quarantined = 0;
		foreach (TagCompound row in tag.GetList<TagCompound>("receipts")) {
			bool parsed = TryReadRow(row, out Delivery delivery, out Guid wand, out Guid drop);
			if (!parsed) {
				quarantined++;
				_quarantined.Add(row);
				if (wand != Guid.Empty) _quarantinedWands.Add(wand);
				if (drop != Guid.Empty) _quarantinedDrops.Add(drop);
				if (wand == Guid.Empty && drop == Guid.Empty) _hasUnattributedQuarantine = true;
				continue;
			}
			if (!_deliveries.TryAdd(delivery.Key.Drop, delivery)) {
				quarantined++;
				_quarantined.Add(row);
				_quarantinedDrops.Add(delivery.Key.Drop);
				_quarantinedWands.Add(delivery.Key.Wand);
				if (_deliveries.TryGetValue(delivery.Key.Drop, out Delivery existing))
					_quarantinedWands.Add(existing.Key.Wand);
			}
		}
		if (quarantined > 0)
			NoitaWorldMod.Instance?.Logger.Warn($"GroundWandRole: quarantined {quarantined} unreadable or duplicate saved ground-wand role receipts.");
	}

	private static bool TryReadRow(TagCompound row, out Delivery delivery, out Guid wand, out Guid drop)
	{
		delivery = null;
		wand = Guid.Empty;
		drop = Guid.Empty;
		if (row == null) return false;
		bool hasWand = false, hasDrop = false;
		try { hasWand = Guid.TryParseExact(row.GetString("wand"), "N", out wand); }
		catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
		try { hasDrop = Guid.TryParseExact(row.GetString("drop"), "N", out drop); }
		catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) { }
		try {
			bool hasWorld = Guid.TryParseExact(row.GetString("world"), "N", out Guid world);
			bool hasOwner = Guid.TryParseExact(row.GetString("owner"), "N", out Guid owner);
			int groundSlot = row.GetInt("groundSlot"), roleSlot = row.GetInt("roleSlot");
			if (!hasWorld || !hasOwner || !hasWand || !hasDrop ||
				world == Guid.Empty || owner == Guid.Empty || wand == Guid.Empty || drop == Guid.Empty ||
				(uint)groundSlot >= Main.maxItems || (roleSlot != GroundWandReceipt.Declined && !ValidSlot(roleSlot)))
				return false;
			delivery = new(world, owner, new((ushort)groundSlot, wand, drop), new(roleSlot), row.GetBool("first"), row.GetBool("favorite"));
			return true;
		}
		catch (Exception ex) when (ex is IOException or FormatException or ArgumentException or InvalidOperationException) {
			return false;
		}
	}

	private static IEnumerable<Delivery> Read(TagCompound tag)
	{
		if (tag == null) yield break;
		foreach (TagCompound row in tag.GetList<TagCompound>("receipts")) {
			if (TryReadRow(row, out Delivery delivery, out _, out _))
				yield return delivery;
		}
	}
}
