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
	internal const long PendingTimeoutMs = 10_000;
	private sealed class PendingRequest(int slot, long startedTick)
	{
		internal readonly int Slot = slot;
		internal readonly long StartedTick = startedTick;
	}

	private static PendingRequest _pending;
	[ThreadStatic] private static bool _receivingEquipment;

	private static PendingRequest ActivePending()
	{
		PendingRequest pending = Volatile.Read(ref _pending);
		if (pending == null) return null;
		if (unchecked(Environment.TickCount64 - pending.StartedTick) >= PendingTimeoutMs) {
			Interlocked.CompareExchange(ref _pending, null, pending);
			return null;
		}
		return pending;
	}

	internal static bool Busy => ActivePending() != null;
	internal static void Clear() => Volatile.Write(ref _pending, null);

	internal static void Request(Player player, byte slot, int itemType)
	{
		if (Busy || player.whoAmI != Main.myPlayer) return;
		if (!NetworkSession.Ready || slot >= 50) {
			LiteBossSummons.ShowFailure(nameof(Result.Unavailable));
			return;
		}
		Volatile.Write(ref _pending, new PendingRequest(slot, Environment.TickCount64));
		NetworkSession.Send(NetworkSession.Client, PacketKind.BossSummonToServer, writer => {
			writer.Write(slot);
			writer.Write(itemType);
		});
	}

	internal static void DispatchEquipment(On_MessageBuffer.orig_GetData orig, MessageBuffer buffer, int start, int length, out int messageType)
	{
		bool previous = _receivingEquipment;
		PendingRequest pending = ActivePending();
		int slot = length >= 4 && buffer.readBuffer[start] == MessageID.SyncEquipment ? BitConverter.ToInt16(buffer.readBuffer, start + 2) : -1;
		// tML skips the local player's own SyncEquipment in a client-owned character unless the inventory is locked.
		_receivingEquipment = Main.netMode == NetmodeID.MultiplayerClient && buffer.whoAmI == 256 && slot >= 0 &&
			buffer.readBuffer[start + 1] == Main.myPlayer &&
			(pending != null && slot == pending.Slot || NetworkTabletThrow.AcceptsEquipmentSlot(slot) || NetworkPerkPouch.AcceptsEquipmentSlot(slot));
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
		try {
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
		}
		catch (Exception error) when (error is not OutOfMemoryException) {
			NoitaWorldMod.Instance?.Logger.Error($"Boss summon request failed for item type {itemType}.", error);
			result = Result.Unavailable;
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
		if (ActivePending() is not { } pending) return;
		Interlocked.CompareExchange(ref _pending, null, pending);
		if (!accepted) LiteBossSummons.ShowFailure(result.ToString());
	}
}
