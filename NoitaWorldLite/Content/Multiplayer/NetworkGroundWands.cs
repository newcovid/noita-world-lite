using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.UI;

namespace NoitaWorld.Content.Multiplayer;

public sealed class NetworkGroundWands : ModSystem
{
	private enum ToServer : byte { Claim, Receipt }
	private enum ToClient : byte { Offer, Settled }
	private ILHook _nativePickup;
	private static readonly bool[] ClientManaged = new bool[Main.maxItems];
	private static readonly ConcurrentDictionary<GroundWandCarry, byte> Released = new();
	private static GroundWandKey _lastRequest;
	private static long _tryAfter;

	public override void Load()
	{
		On_NetMessage.SendData += SendVanilla;
		if (Main.dedServ) return;
		_nativePickup = new ILHook(typeof(Player).GetMethod("GrabItems", BindingFlags.Instance | BindingFlags.NonPublic), ClaimBeforePickup);
		On_ItemSlot.LeftClick_ItemArray_int_int += KeepLeft;
		On_ItemSlot.RightClick_ItemArray_int_int += KeepRight;
		On_Player.DropSelectedItem += KeepSelected;
		On_Player.DropItems += KeepOnDeath;
	}

	public override void Unload()
	{
		On_NetMessage.SendData -= SendVanilla;
		_nativePickup?.Dispose();
		On_ItemSlot.LeftClick_ItemArray_int_int -= KeepLeft;
		On_ItemSlot.RightClick_ItemArray_int_int -= KeepRight;
		On_Player.DropSelectedItem -= KeepSelected;
		On_Player.DropItems -= KeepOnDeath;
		Clear();
	}

	private static void ClaimBeforePickup(ILContext il)
	{
		var cursor = new ILCursor(il);
		int slot = -1;
		if (!cursor.TryGotoNext(MoveType.Before, i => i.MatchLdsfld<Main>(nameof(Main.item)), i => i.MatchLdloc(out slot),
			i => i.OpCode == OpCodes.Ldelem_Ref, i => i.MatchLdarg(0), i => i.MatchCall(typeof(CombinedHooks), nameof(CombinedHooks.OnPickup))))
			throw new InvalidOperationException("Ground wand pickup contact was not found.");
		int contact = cursor.Index;
		var labels = il.GetIncomingLabels(cursor.Next).ToArray();
		if (!cursor.TryGotoNext(MoveType.After, i => i.MatchCall<Player>("PickupItem"), i => i.MatchStloc(out _)) ||
			cursor.Next.Operand is not ILLabel next || cursor.Next.OpCode.FlowControl != FlowControl.Branch)
			throw new InvalidOperationException("Ground wand pickup continuation was not found.");
		cursor.Index = contact;
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[slot]);
		cursor.EmitDelegate<Func<Player, int, bool>>(RequestNativeContact);
		cursor.Emit(OpCodes.Brtrue, next);
		foreach (ILLabel label in labels) label.Target = il.Body.Instructions[contact];
	}

	private static bool RequestNativeContact(Player player, int slot)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || (uint)slot >= Main.maxItems) return false;
		if (!GroundWandSlots.Managed(Main.item[slot])) return ClientManaged[slot];
		if (!NetworkSession.Ready || !SpellMoveCheckpoint.Available(player) || !player.ItemSpace(Main.item[slot]).CanTakeItem) return true;
		var key = GroundWandSlots.Key(slot, (NoitaWand)Main.item[slot].ModItem);
		if (_lastRequest != key || NoitaWand.Frame >= _tryAfter) {
			_lastRequest = key;
			_tryAfter = NoitaWand.Frame + 60;
			NetworkSession.Send(NetworkSession.Client, PacketKind.GroundWandToServer, w => { w.Write((byte)ToServer.Claim); key.Write(w); });
		}
		return true;
	}

	private static void KeepLeft(On_ItemSlot.orig_LeftClick_ItemArray_int_int orig, Item[] items, int context, int slot)
	{
		if (!GroundWandRole.Locked(items[slot]) && !GroundWandRole.Locked(Main.mouseItem)) orig(items, context, slot);
	}

	private static void KeepRight(On_ItemSlot.orig_RightClick_ItemArray_int_int orig, Item[] items, int context, int slot)
	{
		if (!GroundWandRole.Locked(items[slot]) && !GroundWandRole.Locked(Main.mouseItem)) orig(items, context, slot);
	}

	private static void KeepSelected(On_Player.orig_DropSelectedItem orig, Player player)
	{
		if (GroundWandRole.Locked(player.HeldItem) || GroundWandRole.Locked(Main.mouseItem)) return;
		int slot = Main.mouseItem.IsAir ? player.selectedItem : 58;
		Item dropping = slot == 58 ? Main.mouseItem : player.inventory[slot];
		bool managed = player.whoAmI == Main.myPlayer && dropping.ModItem is NoitaWand { GroundWandFile: not null };
		if (managed && Main.netMode == NetmodeID.MultiplayerClient) {
			if (slot == 58) player.inventory[slot] = dropping.Clone();
			NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, slot);
		}
		orig(player);
		if (managed && Main.netMode == NetmodeID.SinglePlayer) {
			int ground = Array.IndexOf(Main.item, dropping, 0, Main.maxItems);
			if (ground < 0) return;
			dropping.whoAmI = ground;
			GroundWandSlots.Place(NoitaPersistence.MarkLoot(dropping));
		}
	}

	private static void KeepOnDeath(On_Player.orig_DropItems orig, Player player)
	{
		if (player.whoAmI != Main.myPlayer || !player.inventory.Any(GroundWandRole.Locked)) { orig(player); return; }
		var held = player.inventory.Select((item, slot) => (item, slot)).Where(row => GroundWandRole.Locked(row.item)).ToArray();
		foreach (var (_, slot) in held) player.inventory[slot] = new Item();
		try { orig(player); }
		finally { foreach (var (item, slot) in held) player.inventory[slot] = item; }
	}

	private static bool GroundPacket(int type) => type is MessageID.SyncItem or MessageID.InstancedItem or
		MessageID.SyncItemsWithShimmer or MessageID.SyncItemCannotBeTakenByEnemies;

	private static void SendVanilla(On_NetMessage.orig_SendData orig, int type, int remote, int ignore, NetworkText text,
		int number, float n2, float n3, float n4, int n5, int n6, int n7)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if ((GroundPacket(type) || type == MessageID.ItemOwner) && (uint)number < Main.maxItems &&
				(ClientManaged[number] || GroundWandSlots.Managed(Main.item[number]))) return;
			if (type == MessageID.SyncEquipment && number == Main.myPlayer && GroundWandRole.ValidSlot((int)n2) &&
				GroundWandRole.Locked(GroundWandRole.At(Main.LocalPlayer, (int)n2))) return;
		}
		orig(type, remote, ignore, text, number, n2, n3, n4, n5, n6, n7);
	}

	internal static void ObserveWorldItem(MessageBuffer buffer, int start, int length)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || buffer.whoAmI != 256 || length < 3 || !GroundPacket(buffer.readBuffer[start])) return;
		int slot = BitConverter.ToInt16(buffer.readBuffer, start + 1);
		if ((uint)slot < Main.maxItems) ClientManaged[slot] = GroundWandSlots.Managed(Main.item[slot]);
	}

	internal static bool InterceptVanilla(MessageBuffer buffer, int start, int length)
	{
		if (length < 3) return false;
		int type = buffer.readBuffer[start];
		if (type == MessageID.SyncEquipment) return BlockDraftEquipment(buffer, start, length);
		if (!GroundPacket(type) && type != MessageID.ItemOwner) return false;
		int slot = BitConverter.ToInt16(buffer.readBuffer, start + 1);
		if ((uint)slot < Main.maxItems && GroundWandSlots.Managed(Main.item[slot])) return true;
		if (type == MessageID.ItemOwner || length < 24) return false;
		// Decode only the wand payload. A delayed positive write can still carry its mark after its slot has been reused.
		using var stream = new MemoryStream(buffer.readBuffer, start + 3, length - 3, writable: false);
		using var r = new BinaryReader(stream);
		Vector2 position = new(r.ReadSingle(), r.ReadSingle());
		Vector2 velocity = new(r.ReadSingle(), r.ReadSingle());
		int stack = r.Read7BitEncodedInt(), prefix = r.Read7BitEncodedInt();
		byte reserved = r.ReadByte();
		if (r.ReadInt16() != ModContent.ItemType<NoitaWand>()) return false;
		if (type == MessageID.SyncItemsWithShimmer) { r.ReadBoolean(); r.ReadSingle(); }
		if (type == MessageID.SyncItemCannotBeTakenByEnemies) r.ReadByte();
		var item = new Item(ModContent.ItemType<NoitaWand>());
		item.Prefix(prefix);
		item.stack = stack;
		ItemIO.ReceiveModData(item, r);
		if (item.ModItem is not NoitaWand wand || wand.GroundWandFile == null) return false;
		var carry = new GroundWandCarry(wand.NetworkId, wand.GroundCarryId);
		if (slot == Main.maxItems && stack == 1 && wand.GroundDropId == Guid.Empty && wand.GroundDeliveryId == Guid.Empty &&
			!Released.ContainsKey(carry) && NetworkSession.Peers.TryGetValue(buffer.whoAmI, out var peer) &&
			peer.PerkCharacter != Guid.Empty && HeldForDrop(Main.player[buffer.whoAmI], carry) is { } held)
			NetworkSession.QueuePeerAction(peer, () => DropFromRole(peer, carry, held, position, velocity, reserved));
		return true;
	}

	private static bool BlockDraftEquipment(MessageBuffer buffer, int start, int length)
	{
		if (length < 6) return false;
		using var stream = new MemoryStream(buffer.readBuffer, start + 4, length - 4, writable: false);
		using var r = new BinaryReader(stream);
		if (r.Read7BitEncodedInt() != ModContent.ItemType<NoitaWand>()) return false;
		stream.Position = 0;
		Item item = ItemIO.Receive(r, readStack: true);
		return item.ModItem is NoitaWand wand && (wand.GroundDeliveryId != Guid.Empty || wand.GroundDropId != Guid.Empty ||
			Released.ContainsKey(new(wand.NetworkId, wand.GroundCarryId)));
	}

	private static bool IsHeld(Item item, GroundWandCarry carry) => item.ModItem is NoitaWand wand &&
		wand.GroundDropId == Guid.Empty && wand.GroundDeliveryId == Guid.Empty && carry.Matches(wand.NetworkId, wand.GroundCarryId);

	private static Item HeldForDrop(Player player, GroundWandCarry carry)
	{
		lock (player)
			return player.inventory.Concat(player.bank4.item).FirstOrDefault(item => IsHeld(item, carry))?.Clone();
	}

	private static void DropFromRole(NetworkPeer peer, GroundWandCarry carry, Item item, Vector2 position, Vector2 velocity, byte reserved)
	{
		int sender = peer.Guard.Sender;
		Player player = Main.player[sender];
		if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) ||
			!player.active || Vector2.DistanceSquared(position, player.Center) > 192 * 192 || GroundWandClaims.Owns(carry.Wand)) return;
		foreach (Item existing in Main.ActiveItems)
			if (GroundWandSlots.Managed(existing) && ((NoitaWand)existing.ModItem).NetworkId == carry.Wand) return;
		if (!Released.TryAdd(carry, 0)) return;
		var cleared = new List<int>();
		lock (player) {
			for (int slot = 0; slot < player.inventory.Length; slot++) {
				if (!IsHeld(player.inventory[slot], carry)) continue;
				Ledger.ClearCustodySlot(player.inventory, slot);
				cleared.Add(slot);
			}
			for (int slot = 0; slot < player.bank4.item.Length; slot++) {
				if (!IsHeld(player.bank4.item[slot], carry)) continue;
				Ledger.ClearCustodySlot(player.bank4.item, slot);
				cleared.Add(PlayerItemSlotID.Bank4_0 + slot);
			}
		}
		foreach (int slot in cleared) NetMessage.SendData(MessageID.SyncEquipment, -1, sender, null, sender, slot);
		GroundWandSlots.Place(item);
		item.favorited = false;
		NoitaPersistence.MarkLoot(item);
		if (!Ledger.HasRoomForDrops(1)) {
			NoitaPersistence.GroundItems.Add((position + item.Size * .5f, ItemIO.Save(item)));
			return;
		}
		if (Ledger.ReturnToGround(new EntitySource_Sync(), position + item.Size * .5f, item) is not { } placed)
			return;
		placed.velocity = velocity;
		if (reserved == 0) { placed.ownIgnore = sender; placed.ownTime = 100; }
		NetMessage.SendData(MessageID.SyncItem, -1, -1, null, placed.whoAmI);
		placed.FindOwner(placed.whoAmI);
	}

	internal static void ReceiveServer(NetworkPeer peer, BinaryReader r)
	{
		var message = (ToServer)r.ReadByte();
		var key = GroundWandKey.Read(r);
		if (key.Slot >= Main.maxItems) throw new InvalidDataException("ground wand slot");
		if (message == ToServer.Claim) {
			Protocol.End(r);
			GroundWandClaims.Begin(peer, key);
		} else if (message == ToServer.Receipt) {
			GroundWandReceipt receipt = ReadReceipt(r);
			Protocol.End(r);
			GroundWandClaims.ReceiveReceipt(peer, key, receipt);
		} else throw new InvalidDataException("ground wand request kind");
	}

	internal static void ReceiveClient(NetworkPeer peer, BinaryReader r)
	{
		var message = (ToClient)r.ReadByte();
		var key = GroundWandKey.Read(r);
		if (key.Slot >= Main.maxItems) throw new InvalidDataException("ground wand slot");
		var role = Main.LocalPlayer.GetModPlayer<GroundWandRole>();
		if (message == ToClient.Offer) {
			int count = r.ReadUInt16();
			if (count > GroundWandClaims.MaxPayload) throw new InvalidDataException("ground wand payload limit");
			byte[] payload = Protocol.Bytes(r, count);
			Protocol.End(r);
			role.Offer(peer, key, payload);
		} else if (message == ToClient.Settled) {
			GroundWandReceipt receipt = ReadReceipt(r);
			Protocol.End(r);
			role.Settle(peer, key, receipt);
		} else throw new InvalidDataException("ground wand result kind");
	}

	private static GroundWandReceipt ReadReceipt(BinaryReader r)
	{
		int slot = r.ReadInt16();
		if (slot != GroundWandReceipt.Declined && !GroundWandRole.ValidSlot(slot)) throw new InvalidDataException("ground wand role slot");
		return new(slot);
	}

	internal static void Offer(NetworkPeer peer, GroundWandKey key, byte[] payload) =>
		NetworkSession.Send(peer, PacketKind.GroundWandToClient, w => {
			w.Write((byte)ToClient.Offer); key.Write(w); w.Write((ushort)payload.Length); w.Write(payload);
		});

	internal static void Settle(NetworkPeer peer, GroundWandKey key, GroundWandReceipt receipt) =>
		NetworkSession.Send(peer, PacketKind.GroundWandToClient, w => {
			w.Write((byte)ToClient.Settled); key.Write(w); w.Write((short)receipt.Slot);
		});

	internal static void Acknowledge(NetworkPeer peer, GroundWandKey key, GroundWandReceipt receipt) =>
		NetworkSession.Send(peer, PacketKind.GroundWandToServer, w => {
			w.Write((byte)ToServer.Receipt); key.Write(w); w.Write((short)receipt.Slot);
		});

	internal static void Clear()
	{
		Array.Clear(ClientManaged);
		Released.Clear();
		_lastRequest = default;
		_tryAfter = 0;
	}
	public override void OnWorldUnload() => Clear();
}
