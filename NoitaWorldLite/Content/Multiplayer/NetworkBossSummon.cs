using System;
using System.IO;
using System.Threading;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

internal static class NetworkBossSummon
{
	private enum Result : byte { Success, Unavailable, StageLocked, BossActive, WrongLocation, WrongTime, WrongWater, NoSpace }
	private static int _pendingSlot = -1;
	[ThreadStatic] private static bool _receivingEquipment;
	internal static bool Busy => Volatile.Read(ref _pendingSlot) >= 0;
	internal static void Clear() => Volatile.Write(ref _pendingSlot, -1);

	internal static void Request(Player player, byte slot, int itemType)
	{
		if (Busy || player.whoAmI != Main.myPlayer) return;
		if (!NetworkSession.Ready || slot >= 50) {
			LiteBossSummons.ShowFailure(nameof(Result.Unavailable));
			return;
		}
		Volatile.Write(ref _pendingSlot, slot);
		NetworkSession.Send(NetworkSession.Client, PacketKind.BossSummonToServer, writer => {
			writer.Write(slot);
			writer.Write(itemType);
		});
	}

	internal static void DispatchEquipment(On_MessageBuffer.orig_GetData orig, MessageBuffer buffer, int start, int length, out int messageType)
	{
		bool previous = _receivingEquipment;
		int pending = Volatile.Read(ref _pendingSlot);
		int slot = length >= 4 && buffer.readBuffer[start] == MessageID.SyncEquipment ? BitConverter.ToInt16(buffer.readBuffer, start + 2) : -1;
		// tML skips the local player's own SyncEquipment in a client-owned character unless the inventory is locked.
		_receivingEquipment = Main.netMode == NetmodeID.MultiplayerClient && buffer.whoAmI == 256 && slot >= 0 &&
			buffer.readBuffer[start + 1] == Main.myPlayer &&
			(pending >= 0 && slot == pending || NetworkTabletThrow.AcceptsEquipmentSlot(slot));
		try { NetworkPotionNearby.DispatchNative(orig, buffer, start, length, out messageType); }
		finally { _receivingEquipment = previous; }
	}

	internal static bool ReceiveLockedInventory(On_Player.orig_HasLockedInventory orig, Player player) =>
		_receivingEquipment && player.whoAmI == Main.myPlayer || orig(player);

	internal static void ReceiveServer(NetworkPeer peer, BinaryReader reader)
	{
		byte slot = reader.ReadByte();
		int itemType = reader.ReadInt32();
		Protocol.End(reader);
		Player player = Main.player[peer.Guard.Sender];
		Result result = Result.Unavailable;
		// The native equipment receiver takes the same lock when replacing an inventory slot.
		lock (player) {
			if (peer.Guard.Ready && slot < 50 && player.active && !player.dead &&
				player.inventory[slot] is { stack: > 0, ModItem: LiteBossSummonItem summon } item && item.type == itemType) {
				if (LiteNaturalSpawns.TrySummonBossEncounter(player, summon.Entry.BossEncounter, out string failKey)) {
					LiteBossSummons.Consume(item);
					NetMessage.SendData(MessageID.SyncEquipment, -1, -1, null, player.whoAmI, slot);
					result = Result.Success;
				}
				else if (Enum.TryParse(failKey, out Result failure)) result = failure;
			}
		}
		NetworkSession.Send(peer, PacketKind.BossSummonToClient, writer => {
			writer.Write(result == Result.Success);
			writer.Write((byte)result);
		});
	}

	internal static void ReceiveClient(NetworkPeer peer, BinaryReader reader)
	{
		bool accepted = reader.ReadBoolean();
		var result = (Result)reader.ReadByte();
		Protocol.End(reader);
		if (!Enum.IsDefined(result) || accepted != (result == Result.Success)) throw new InvalidDataException("boss summon result");
		if (!Busy) return;
		Clear();
		if (!accepted) LiteBossSummons.ShowFailure(result.ToString());
	}
}
