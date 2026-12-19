using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Perks;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.UI;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// Server-authoritative Holy Mountain Perk Pouch multiplayer transactions supporting both portable
/// characters (local <see cref="SpellMoveCheckpoint"/>) and SSC (<c>Main.ServerSideCharacter</c>),
/// slot locking across <see cref="NetworkWands.InterceptSlot"/>, and <see cref="ModAccessorySlot"/> sync.
/// </summary>
internal sealed class NetworkPerkPouch : ModSystem
{
	internal enum ActionKind : byte
	{
		Ack = 0,
		QuickInsert = 1,
		CursorClickSlot = 2,
		WithdrawToInventory = 3,
		ToggleSuspend = 4,
	}

	private sealed class PendingRequest
	{
		public long Number;
		public Guid PouchId;
		public ActionKind Kind;
		public int PouchEquipmentSlot;
		public int TouchedEquipmentSlot;
		public int RetiredPerkType;
		public long SentAtMs;
	}

	internal const long PendingTimeoutMs = 10_000;

	private static PendingRequest _pending;
	private static long _issued;

	private static PendingRequest ActivePending()
	{
		PendingRequest pending = Volatile.Read(ref _pending);
		if (pending == null)
			return null;
		if (unchecked(Environment.TickCount64 - pending.SentAtMs) >= PendingTimeoutMs) {
			Interlocked.CompareExchange(ref _pending, null, pending);
			return null;
		}
		return pending;
	}

	internal static bool Busy => ActivePending() != null;

	internal static void Clear()
	{
		Volatile.Write(ref _pending, null);
		_issued = 0;
	}

	public override void Load()
	{
		if (Main.dedServ)
			return;
		On_ItemSlot.LeftClick_ItemArray_int_int += GuardLeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int += GuardRightClick;
		On_Player.DropSelectedItem += GuardDropSelected;
		On_Player.ToggleInv += GuardToggleInv;
		On_Player.QuickStackAllChests += GuardQuickStackAllChests;
		On_Player.TrySwitchingLoadout += GuardTrySwitchingLoadout;
		On_ChestUI.DepositAll += GuardDepositAll;
		On_ChestUI.QuickStack += GuardQuickStack;
		On_ChestUI.Restock += GuardRestock;
	}

	public override void Unload()
	{
		if (!Main.dedServ) {
			On_ItemSlot.LeftClick_ItemArray_int_int -= GuardLeftClick;
			On_ItemSlot.RightClick_ItemArray_int_int -= GuardRightClick;
			On_Player.DropSelectedItem -= GuardDropSelected;
			On_Player.ToggleInv -= GuardToggleInv;
			On_Player.QuickStackAllChests -= GuardQuickStackAllChests;
			On_Player.TrySwitchingLoadout -= GuardTrySwitchingLoadout;
			On_ChestUI.DepositAll -= GuardDepositAll;
			On_ChestUI.QuickStack -= GuardQuickStack;
			On_ChestUI.Restock -= GuardRestock;
		}
		Clear();
	}

	public override void PostUpdateEverything() => ActivePending();

	private static void GuardLeftClick(On_ItemSlot.orig_LeftClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (Busy)
			return;
		orig(inv, context, slot);
	}

	private static void GuardRightClick(On_ItemSlot.orig_RightClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (Busy)
			return;
		orig(inv, context, slot);
	}

	private static void GuardDropSelected(On_Player.orig_DropSelectedItem orig, Player self)
	{
		if (Busy && ReferenceEquals(self, Main.LocalPlayer))
			return;
		orig(self);
	}

	private static void GuardToggleInv(On_Player.orig_ToggleInv orig, Player self)
	{
		if (Busy && ReferenceEquals(self, Main.LocalPlayer))
			return;
		orig(self);
	}

	private static void GuardQuickStackAllChests(On_Player.orig_QuickStackAllChests orig, Player self)
	{
		if (Busy && ReferenceEquals(self, Main.LocalPlayer))
			return;
		orig(self);
	}

	private static void GuardTrySwitchingLoadout(On_Player.orig_TrySwitchingLoadout orig, Player self, int loadoutIndex)
	{
		if (Busy && self?.whoAmI == Main.myPlayer)
			return;
		orig(self, loadoutIndex);
	}

	private static void GuardDepositAll(On_ChestUI.orig_DepositAll orig, ContainerTransferContext context)
	{
		if (Busy)
			return;
		orig(context);
	}

	private static void GuardQuickStack(On_ChestUI.orig_QuickStack orig, ContainerTransferContext context, bool voidStack)
	{
		if (Busy)
			return;
		orig(context, voidStack);
	}

	private static void GuardRestock(On_ChestUI.orig_Restock orig)
	{
		if (Busy)
			return;
		orig();
	}

	internal static bool AcceptsEquipmentSlot(int slot)
	{
		PendingRequest pending = ActivePending();
		if (pending == null || slot < 0)
			return false;
		if (slot == pending.PouchEquipmentSlot || slot == pending.TouchedEquipmentSlot || slot == SpellMove.Mouse)
			return true;
		return pending.Kind == ActionKind.WithdrawToInventory && slot < 50;
	}

	private static bool HasActiveServerLock(int sender, out NetworkPeer peer)
	{
		if (!NetworkSession.Peers.TryGetValue(sender, out peer) || peer.PerkPouchLockedSlots.Count == 0)
			return false;
		if (Environment.TickCount64 >= peer.PerkPouchLockUntil) {
			peer.PerkPouchLockedSlots.Clear();
			peer.PerkPouchLockUntil = 0;
			return false;
		}
		return true;
	}

	internal static bool Locked(int sender, int slot) =>
		HasActiveServerLock(sender, out NetworkPeer peer) && peer.PerkPouchLockedSlots.Contains(slot);

	internal static bool RejectVanillaWhileLocked(MessageBuffer buffer, int start, int length, out int messageType)
	{
		messageType = 0;
		if (Main.netMode != NetmodeID.Server || length < 1 || !HasActiveServerLock(buffer.whoAmI, out NetworkPeer peer))
			return false;
		byte kind = buffer.readBuffer[start];
		switch (kind) {
			case MessageID.SyncEquipment: {
				messageType = MessageID.SyncEquipment;
				if (length >= 4) {
					int slot = BitConverter.ToInt16(buffer.readBuffer, start + 2);
					if (slot >= 0 && !peer.PerkPouchLockedSlots.Contains(slot))
						NetMessage.SendData(MessageID.SyncEquipment, buffer.whoAmI, -1, null, buffer.whoAmI, slot);
				}
				ResyncLockedSlots(peer);
				return true;
			}
			case MessageID.SyncChestItem: {
				messageType = MessageID.SyncChestItem;
				if (length >= 4) {
					int chestIndex = BitConverter.ToInt16(buffer.readBuffer, start + 1);
					int slot = buffer.readBuffer[start + 3];
					if ((uint)chestIndex < (uint)Main.chest.Length && Main.chest[chestIndex] != null && slot < Chest.maxItems)
						NetMessage.SendData(MessageID.SyncChestItem, buffer.whoAmI, -1, null, chestIndex, slot);
				}
				ResyncLockedSlots(peer);
				return true;
			}
			case MessageID.QuickStackChests:
				messageType = MessageID.QuickStackChests;
				ResyncLockedSlots(peer);
				return true;
			case MessageID.SyncLoadout: {
				messageType = MessageID.SyncLoadout;
				Player player = Main.player[buffer.whoAmI];
				if (player != null) {
					ushort packedHide = 0;
					for (int i = 0; i < player.hideVisibleAccessory.Length && i < 16; i++) {
						if (player.hideVisibleAccessory[i])
							packedHide |= (ushort)(1 << i);
					}
					NetMessage.SendData(MessageID.SyncLoadout, buffer.whoAmI, -1, null, buffer.whoAmI, player.CurrentLoadoutIndex, packedHide);
				}
				ResyncLockedSlots(peer);
				return true;
			}
			default:
				return false;
		}
	}

	private static void ResyncLockedSlots(NetworkPeer peer)
	{
		foreach (int lockedSlot in peer.PerkPouchLockedSlots)
			NetMessage.SendData(MessageID.SyncEquipment, peer.Guard.Sender, -1, null, peer.Guard.Sender, lockedSlot);
	}

	internal static bool RequestQuickInsert(Player player, PerkPouchItem pouch, byte invSlot, string perkId, byte prefix)
	{
		int retiredType = player.inventory[invSlot]?.type ?? 0;
		return SendAction(player, pouch, ActionKind.QuickInsert, 0, invSlot, perkId, prefix, retiredType);
	}

	internal static bool RequestCursorClick(Player player, PerkPouchItem pouch, byte pouchSlot, string perkId, byte prefix)
	{
		int retiredType = string.IsNullOrEmpty(perkId) ? 0 : Main.mouseItem?.type ?? 0;
		return SendAction(player, pouch, ActionKind.CursorClickSlot, pouchSlot, SpellMove.Mouse, perkId, prefix, retiredType);
	}

	internal static bool RequestWithdraw(Player player, PerkPouchItem pouch, byte pouchSlot) =>
		SendAction(player, pouch, ActionKind.WithdrawToInventory, pouchSlot, byte.MaxValue, "", 0, 0);

	internal static bool RequestToggleSuspend(Player player, PerkPouchItem pouch, byte pouchSlot) =>
		SendAction(player, pouch, ActionKind.ToggleSuspend, pouchSlot, byte.MaxValue, "", 0, 0);

	private static bool SendAction(
		Player player,
		PerkPouchItem pouch,
		ActionKind kind,
		byte pouchSlot,
		byte inventorySlot,
		string expectedPerkId,
		byte expectedPrefix,
		int retiredPerkType)
	{
		if (Busy || !NetworkSession.Ready || Main.gameMenu || player == null || player.dead ||
			player.whoAmI != Main.myPlayer || pouch == null || NetworkSpellMoves.Busy || NetworkPerkActions.Busy)
			return false;

		pouch.EnsureIdentity();
		if (!PerkPouchSystem.TryLocateOwnedPouch(player, pouch.PouchId, out PouchLocationKind locKind, out int locSlot, out _, includeCursor: false))
			return false;

		int pouchEquipSlot = ToEquipmentSlot(locKind, locSlot);
		int touchedEquipSlot = inventorySlot == SpellMove.Mouse
			? SpellMove.Mouse
			: inventorySlot < 50 ? inventorySlot : -1;

		long number = checked(++_issued);
		var req = new PendingRequest {
			Number = number,
			PouchId = pouch.PouchId,
			Kind = kind,
			PouchEquipmentSlot = pouchEquipSlot,
			TouchedEquipmentSlot = touchedEquipSlot,
			RetiredPerkType = retiredPerkType,
			SentAtMs = Environment.TickCount64,
		};
		Volatile.Write(ref _pending, req);

		if (pouchEquipSlot >= 0) {
			if (pouchEquipSlot == SpellMove.Mouse)
				player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, pouchEquipSlot);
		}
		if (touchedEquipSlot >= 0 && touchedEquipSlot != pouchEquipSlot) {
			if (touchedEquipSlot == SpellMove.Mouse)
				player.inventory[SpellMove.Mouse] = Main.mouseItem.Clone();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, touchedEquipSlot);
		}

		NetworkSession.Send(NetworkSession.Client, PacketKind.PerkPouchAction, w => {
			w.Write((byte)kind);
			w.Write(number);
			Protocol.WriteGuid(w, pouch.PouchId);
			w.Write(pouchSlot);
			w.Write(inventorySlot);
			Protocol.Text(w, expectedPerkId ?? "", 128);
			w.Write(expectedPrefix);
		});
		return true;
	}

	private static int ToEquipmentSlot(PouchLocationKind kind, int slot) => kind switch {
		PouchLocationKind.Inventory when slot is >= 0 and < 50 => slot,
		PouchLocationKind.Cursor => SpellMove.Mouse,
		PouchLocationKind.Armor when slot is >= 3 and <= 9 => PlayerItemSlotID.Armor0 + slot,
		_ => -1,
	};

	internal static void ReceiveAction(NetworkPeer peer, BinaryReader reader)
	{
		var kind = (ActionKind)reader.ReadByte();
		long number = reader.ReadInt64();
		if (kind == ActionKind.Ack) {
			Protocol.End(reader);
			peer.PerkPouchLockedSlots.Clear();
			peer.PerkPouchLockUntil = 0;
			return;
		}
		if (!Enum.IsDefined(kind))
			throw new InvalidDataException("perk pouch action kind");
		Guid pouchId = Protocol.Guid(reader);
		byte pouchSlot = reader.ReadByte();
		byte inventorySlot = reader.ReadByte();
		string expectedPerkId = Protocol.Text(reader, 128);
		byte expectedPrefix = reader.ReadByte();
		Protocol.End(reader);

		if (number <= 0 || pouchId == Guid.Empty || pouchSlot >= PerkPouchRules.MaxSlots)
			throw new InvalidDataException("perk pouch action payload");

		Player player = Main.player[peer.Guard.Sender];
		if (number <= peer.PerkPouchSeen) {
			SendResult(peer, (byte)player.whoAmI, number, accepted: false, pouchId, PouchLocationKind.None, 0,
				PerkPouchRules.CreateEmpty(), byte.MaxValue, "", 0, resetOath: false);
			return;
		}
		peer.PerkPouchSeen = number;

		bool accepted = false;
		bool resetOath = false;
		PouchLocationKind locKind = PouchLocationKind.None;
		int locSlot = 0;
		PerkPouchSlot[] resultSlots = PerkPouchRules.CreateEmpty();
		byte updatedSlot = byte.MaxValue;
		string updatedPerkId = "";
		byte updatedPrefix = 0;

		lock (player) {
			if (peer.Guard.Ready && player.active && !player.dead && WorldReplication.InteractionReady(peer) &&
				PerkPouchSystem.CountPouchCopies(pouchId) == 1 &&
				PerkPouchSystem.TryLocateOwnedPouch(player, pouchId, out locKind, out locSlot, out PerkPouchItem pouch, includeCursor: true)) {
				int tier = Progression.Tier();
				switch (kind) {
					case ActionKind.QuickInsert:
						if (inventorySlot < 50 &&
							player.inventory[inventorySlot] is { IsAir: false, ModItem: LitePerkItem quickPerk } quickItem &&
							PerkPouchRules.IsEligibleCarrier(quickPerk.Route.Carrier) &&
							string.Equals(quickPerk.Definition.Id, expectedPerkId, StringComparison.Ordinal) &&
							(byte)Math.Clamp(quickItem.prefix, 0, byte.MaxValue) == expectedPrefix &&
							PerkPouchRules.TryQuickInsert(pouch.Slots, tier, quickPerk.Definition.Id, expectedPrefix, quickPerk.Route.Carrier, out _)) {
							Ledger.Retire("perk into pouch", quickPerk.Type, 1);
							if (quickItem.stack <= 1)
								Ledger.ClearCustodySlot(player.inventory, inventorySlot);
							else
								quickItem.stack--;
							updatedSlot = inventorySlot;
							updatedPerkId = "";
							updatedPrefix = 0;
							accepted = true;
						}
						break;

					case ActionKind.CursorClickSlot: {
						Item cursor = player.inventory[SpellMove.Mouse];
						if (cursor.IsAir) {
							if (string.IsNullOrEmpty(expectedPerkId) &&
								PerkPouchRules.TryTake(pouch.Slots, pouchSlot, out PerkPouchSlot taken)) {
								Item extracted = PerkPouchSystem.MaterializePerk(taken);
								player.inventory[SpellMove.Mouse] = Ledger.Note("perk out of pouch", extracted);
								resetOath = PerkPouchRules.ResetsWandOathOnRemoval(taken);
								updatedSlot = SpellMove.Mouse;
								updatedPerkId = taken.PerkId;
								updatedPrefix = taken.Prefix;
								accepted = true;
							}
						}
						else if (cursor.ModItem is LitePerkItem cursorPerk &&
							PerkPouchRules.IsEligibleCarrier(cursorPerk.Route.Carrier) &&
							string.Equals(cursorPerk.Definition.Id, expectedPerkId, StringComparison.Ordinal) &&
							(byte)Math.Clamp(cursor.prefix, 0, byte.MaxValue) == expectedPrefix) {
							if (pouch.Slots[pouchSlot].IsEmpty) {
								if (PerkPouchRules.TryInsert(pouch.Slots, pouchSlot, tier, cursorPerk.Definition.Id, expectedPrefix, cursorPerk.Route.Carrier)) {
									Ledger.Retire("perk into pouch", cursorPerk.Type, 1);
									if (cursor.stack <= 1)
										Ledger.ClearCustodySlot(player.inventory, SpellMove.Mouse);
									else
										cursor.stack--;
									updatedSlot = SpellMove.Mouse;
									updatedPerkId = "";
									updatedPrefix = 0;
									accepted = true;
								}
							}
							else if (PerkPouchRules.TrySwap(pouch.Slots, pouchSlot, tier, cursorPerk.Definition.Id, expectedPrefix, cursorPerk.Route.Carrier, out PerkPouchSlot prev)) {
								Ledger.Retire("perk into pouch", cursorPerk.Type, 1);
								Item extracted = PerkPouchSystem.MaterializePerk(prev);
								player.inventory[SpellMove.Mouse] = Ledger.Note("perk out of pouch", extracted);
								resetOath = PerkPouchRules.ResetsWandOathOnRemoval(prev) &&
									!string.Equals(cursorPerk.Definition.Id, PerkPouchRules.WandOathPerkId, StringComparison.Ordinal);
								updatedSlot = SpellMove.Mouse;
								updatedPerkId = prev.PerkId;
								updatedPrefix = prev.Prefix;
								accepted = true;
							}
						}
						break;
					}

					case ActionKind.WithdrawToInventory: {
						int freeSlot = Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);
						if (freeSlot >= 0 && PerkPouchRules.TryTake(pouch.Slots, pouchSlot, out PerkPouchSlot taken)) {
							Item extracted = PerkPouchSystem.MaterializePerk(taken);
							Ledger.SetCustodySlot(player, freeSlot, Ledger.Note("perk out of pouch", extracted));
							resetOath = PerkPouchRules.ResetsWandOathOnRemoval(taken);
							updatedSlot = (byte)freeSlot;
							updatedPerkId = taken.PerkId;
							updatedPrefix = taken.Prefix;
							accepted = true;
						}
						break;
					}

					case ActionKind.ToggleSuspend: {
						PerkPouchSlot before = pouch.Slots[pouchSlot];
						if (PerkPouchRules.TryToggleSuspended(pouch.Slots, pouchSlot, tier, out _)) {
							resetOath = PerkPouchRules.ResetsWandOathOnSuspendToggle(before, pouch.Slots[pouchSlot]);
							accepted = true;
						}
						break;
					}
				}

				resultSlots = PerkPouchRules.NormalizeSlots(pouch.Slots);
				if (accepted) {
					if (resetOath)
						player.GetModPlayer<LitePerkOath>().ResetCommitment();

					peer.PerkPouchLockedSlots.Clear();
					int pouchEquipSlot = ToEquipmentSlot(locKind, locSlot);
					if (pouchEquipSlot >= 0) {
						peer.PerkPouchLockedSlots.Add(pouchEquipSlot);
						NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, pouchEquipSlot);
					}
					if (updatedSlot < 50 || updatedSlot == SpellMove.Mouse) {
						peer.PerkPouchLockedSlots.Add(updatedSlot);
						NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, updatedSlot);
					}
					peer.PerkPouchLockUntil = peer.PerkPouchLockedSlots.Count > 0 ? Environment.TickCount64 + 10_000 : 0;
				}
			}
		}

		SendResult(peer, (byte)player.whoAmI, number, accepted, pouchId, locKind, (byte)Math.Clamp(locSlot, 0, byte.MaxValue),
			resultSlots, updatedSlot, updatedPerkId, updatedPrefix, resetOath);

		if (accepted) {
			foreach (NetworkPeer other in NetworkSession.Peers.Values) {
				if (other == peer || !other.Guard.Ready)
					continue;
				SendResult(other, (byte)player.whoAmI, 0, accepted: true, pouchId, locKind,
					(byte)Math.Clamp(locSlot, 0, byte.MaxValue), resultSlots, byte.MaxValue, "", 0, resetOath);
			}
		}
	}

	private static void SendResult(
		NetworkPeer peer,
		byte playerIndex,
		long number,
		bool accepted,
		Guid pouchId,
		PouchLocationKind locKind,
		byte locSlot,
		PerkPouchSlot[] slots,
		byte updatedSlot,
		string updatedPerkId,
		byte updatedPrefix,
		bool resetOath)
	{
		NetworkSession.Send(peer, PacketKind.PerkPouchResult, w => {
			w.Write(playerIndex);
			w.Write(number);
			w.Write(accepted);
			Protocol.WriteGuid(w, pouchId);
			w.Write((byte)locKind);
			w.Write(locSlot);
			for (int i = 0; i < PerkPouchRules.MaxSlots; i++) {
				PerkPouchSlot slot = i < slots.Length ? slots[i] : PerkPouchSlot.Empty;
				Protocol.Text(w, slot.IsEmpty ? "" : slot.PerkId, 128);
				if (!slot.IsEmpty) {
					w.Write(slot.Prefix);
					w.Write(slot.Suspended);
				}
			}
			w.Write(updatedSlot);
			Protocol.Text(w, updatedPerkId ?? "", 128);
			w.Write(updatedPrefix);
			w.Write(resetOath);
		});
	}

	internal static void ReceiveResult(NetworkPeer peer, BinaryReader reader)
	{
		byte playerIndex = reader.ReadByte();
		long number = reader.ReadInt64();
		bool accepted = reader.ReadBoolean();
		Guid pouchId = Protocol.Guid(reader);
		var locKind = (PouchLocationKind)reader.ReadByte();
		byte locSlot = reader.ReadByte();
		PerkPouchSlot[] slots = PerkPouchRules.CreateEmpty();
		for (int i = 0; i < PerkPouchRules.MaxSlots; i++) {
			string perkId = Protocol.Text(reader, 128);
			if (string.IsNullOrEmpty(perkId))
				continue;
			byte prefix = reader.ReadByte();
			bool suspended = reader.ReadBoolean();
			slots[i] = new PerkPouchSlot(perkId, prefix, suspended);
		}
		slots = PerkPouchRules.NormalizeSlots(slots);
		byte updatedSlot = reader.ReadByte();
		string updatedPerkId = Protocol.Text(reader, 128);
		byte updatedPrefix = reader.ReadByte();
		bool resetOath = reader.ReadBoolean();
		Protocol.End(reader);

		if (playerIndex >= Main.maxPlayers || !Enum.IsDefined(locKind))
			throw new InvalidDataException("perk pouch result");

		Player target = Main.player[playerIndex];
		if (target is { active: true })
			ApplyPouchSlotsToPlayer(target, pouchId, locKind, locSlot, slots);

		if (playerIndex != Main.myPlayer) {
			if (resetOath && target is { active: true })
				target.GetModPlayer<LitePerkOath>().ResetCommitment();
			return;
		}

		PendingRequest pending = ActivePending();
		if (pending != null && pending.Number == number)
			Interlocked.CompareExchange(ref _pending, null, pending);

		Player local = Main.LocalPlayer;
		if (accepted && local is { active: true }) {
			if (updatedSlot == SpellMove.Mouse) {
				if (string.IsNullOrEmpty(updatedPerkId)) {
					Ledger.SetCursor(new Item());
					local.inventory[SpellMove.Mouse] = new Item();
				}
				else {
					Item item = PerkPouchSystem.MaterializePerk(new PerkPouchSlot(updatedPerkId, updatedPrefix, false));
					Item noted = Ledger.Note("perk out of pouch", item);
					Ledger.SetCursor(noted);
					local.inventory[SpellMove.Mouse] = noted.Clone();
				}
			}
			else if (updatedSlot < 50) {
				if (string.IsNullOrEmpty(updatedPerkId)) {
					Ledger.ClearCustodySlot(local.inventory, updatedSlot);
				}
				else {
					Item item = PerkPouchSystem.MaterializePerk(new PerkPouchSlot(updatedPerkId, updatedPrefix, false));
					Ledger.SetCustodySlot(local, updatedSlot, Ledger.Note("perk out of pouch", item));
				}
			}

			if (pending?.RetiredPerkType > 0)
				Ledger.Retire("perk into pouch", pending.RetiredPerkType, 1);
			if (resetOath)
				local.GetModPlayer<LitePerkOath>().ResetCommitment();

			Recipe.FindRecipes(canDelayCheck: true);
			if (!Main.ServerSideCharacter && Main.ActivePlayerFileData is { ServerSideCharacter: false } &&
				SpellMoveCheckpoint.Available(local)) {
				SpellMoveCheckpoint.Save();
			}
			SoundEngine.PlaySound(pending?.Kind == ActionKind.ToggleSuspend ? SoundID.MenuTick : SoundID.Grab);
		}

		if (number > 0 && NetworkSession.Ready && !Main.gameMenu) {
			NetworkSession.Send(NetworkSession.Client, PacketKind.PerkPouchAction, w => {
				w.Write((byte)ActionKind.Ack);
				w.Write(number);
			});
		}
	}

	private static void ApplyPouchSlotsToPlayer(Player player, Guid pouchId, PouchLocationKind locKind, byte locSlot, PerkPouchSlot[] slots)
	{
		if (PerkPouchSystem.TryLocateOwnedPouch(player, pouchId, out _, out _, out PerkPouchItem existing, includeCursor: true)) {
			existing.SetState(pouchId, slots);
			return;
		}
		PerkPouchItem located = locKind switch {
			PouchLocationKind.Inventory when locSlot < 50 => player.inventory[locSlot]?.ModItem as PerkPouchItem,
			PouchLocationKind.Cursor => (ReferenceEquals(player, Main.LocalPlayer) ? Main.mouseItem : player.inventory[SpellMove.Mouse])?.ModItem as PerkPouchItem,
			PouchLocationKind.Armor when locSlot is >= 3 and <= 9 => player.armor[locSlot]?.ModItem as PerkPouchItem,
			PouchLocationKind.ModAccessory => GetModAccessoryPouch(player, locSlot),
			_ => null,
		};
		located?.SetState(pouchId, slots);
	}

	private static PerkPouchItem GetModAccessoryPouch(Player player, int slot)
	{
		if (!player.TryGetModPlayer(out ModAccessorySlotPlayer modPlayer))
			return null;
		var loader = LoaderManager.Get<AccessorySlotLoader>();
		int count = modPlayer.SlotCount;
		if (slot < 0 || slot >= count)
			return null;
		using var _ = new Main.CurrentPlayerOverride(player);
		return loader.Get(slot, player).FunctionalItem?.ModItem as PerkPouchItem;
	}
}
