using System;
using System.IO;
using System.Threading;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>
/// Server-authoritative emerald tablet throws in multiplayer. The client locks its pending slot and keeps the item
/// until the server validates cooldown and active-tablet cap, spawns the world entity, clears the slot, and syncs it back.
/// </summary>
internal static class NetworkTabletThrow
{
	private static int _pendingSlot = -1;

	internal static bool Busy => Volatile.Read(ref _pendingSlot) >= 0;
	internal static void Clear() => Volatile.Write(ref _pendingSlot, -1);

	internal static bool AcceptsEquipmentSlot(int slot)
	{
		int pending = Volatile.Read(ref _pendingSlot);
		return pending >= 0 && slot == pending;
	}

	internal static bool CanBegin(Player player) =>
		!Busy && player != null && !player.shimmering && !Main.playerInventory && player.chest < 0 && player.selectedItem is >= 0 and < 10;

	internal static void Request(Player player, byte slot, int itemType, Vector2 aim)
	{
		if (Busy || player == null || player.whoAmI != Main.myPlayer) return;
		if (!NetworkSession.Ready || Main.playerInventory || player.chest >= 0 || slot >= 10 ||
			!float.IsFinite(aim.X) || !float.IsFinite(aim.Y))
			return;
		Volatile.Write(ref _pendingSlot, slot);
		NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
		NetworkSession.Send(NetworkSession.Client, PacketKind.TabletThrowToServer, writer => {
			writer.Write(slot);
			writer.Write(itemType);
			writer.Write(aim.X);
			writer.Write(aim.Y);
		});
	}

	internal static void KeepPendingTablet(On_Player.orig_DropSelectedItem orig, Player player)
	{
		int pending = Volatile.Read(ref _pendingSlot);
		if (pending >= 0 && Main.netMode == NetmodeID.MultiplayerClient && player.whoAmI == Main.myPlayer && player.selectedItem == pending)
			return;
		orig(player);
	}

	internal static void KeepPendingInventory(On_Player.orig_ToggleInv orig, Player player)
	{
		if (Busy && Main.netMode == NetmodeID.MultiplayerClient && player.whoAmI == Main.myPlayer && !Main.playerInventory)
			return;
		orig(player);
	}

	internal static void ReceiveServer(NetworkPeer peer, BinaryReader reader)
	{
		byte slot = reader.ReadByte();
		int itemType = reader.ReadInt32();
		var aim = new Vector2(Protocol.Finite(reader), Protocol.Finite(reader));
		Protocol.End(reader);
		Player player = Main.player[peer.Guard.Sender];
		bool accepted = false;
		TabletThrowBlock block = TabletThrowBlock.None;
		// The native equipment receiver takes the same lock when replacing an inventory slot.
		lock (player) {
			if (!peer.Guard.Ready || !WorldReplication.InteractionReady(peer) || slot >= 50 || !player.active || player.dead || player.shimmering ||
				player.inventory[slot] is not { stack: > 0, ModItem: NoitaThing { IsTablet: true } tablet } item || item.type != itemType) {
				NetworkStory.NoteThrowRefused();
			}
			else {
				uint now = Main.GameUpdateCount;
				if (!NetworkStory.TabletCooldownReady(player, now)) {
					block = TabletThrowBlock.Cooldown;
					NetworkStory.NoteThrowRefused();
				}
				else if (Pickups.ActiveThrownTabletCount(player) >= TabletThrowRules.MaxActivePerPlayer) {
					block = TabletThrowBlock.ActiveLimit;
					NetworkStory.NoteThrowRefused();
				}
				else if (Pickups.Throw(player, tablet, aim) != null) {
					NetworkStory.NoteThrowAttempt(player);
					NetworkStory.NoteTabletThrownOnServer(player, now);
					Ledger.Retire("tablet thrown", tablet.Type);
					if (item.stack <= 1) Ledger.ClearCustodySlot(player.inventory, slot);
					else item.stack--;
					NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, slot);
					NetworkStory.NoteThrown();
					accepted = true;
				}
				else {
					NetworkStory.NoteThrowRefused();
				}
			}
		}
		NetworkSession.Send(peer, PacketKind.TabletThrowToClient, writer => {
			writer.Write(accepted);
			writer.Write((byte)block);
		});
	}

	internal static void ReceiveClient(NetworkPeer peer, BinaryReader reader)
	{
		bool accepted = reader.ReadBoolean();
		var block = (TabletThrowBlock)reader.ReadByte();
		Protocol.End(reader);
		if (!Enum.IsDefined(block) || accepted && block != TabletThrowBlock.None)
			throw new InvalidDataException("tablet throw result");
		if (!Busy) return;
		Clear();
		if (accepted) Pickups.NoteTabletThrown(Main.LocalPlayer);
		else if (block == TabletThrowBlock.ActiveLimit) Pickups.NotifyTabletActiveLimit(Main.LocalPlayer);
	}
}
