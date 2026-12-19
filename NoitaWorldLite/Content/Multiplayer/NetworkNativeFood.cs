using System;
using System.IO;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Pairs a local native food use with the owner's corresponding Terraria inventory update.</summary>
internal static class NetworkNativeFood
{
	internal sealed record Debit(long Number, short Slot, int Type, int Prefix, int Before);
	internal sealed record Pending(Debit Debit, int Strength, Player Player, object Life, long Expires);
	internal sealed record Equipment(NetworkPeer Peer, Pending Pending);
	private static long _sent;

	internal static Item At(Player player, int slot) => slot >= PlayerItemSlotID.Bank4_0
		? player.bank4.item[slot - PlayerItemSlotID.Bank4_0]
		: player.inventory[slot];

	private static bool ValidSlot(int slot) => slot is >= 0 and <= 58 ||
		slot >= PlayerItemSlotID.Bank4_0 && slot < PlayerItemSlotID.Bank4_0 + Chest.maxItems;

	private static bool Matches(Item item, int type, int prefix, int stack) =>
		item.type == type && item.prefix == prefix && item.stack == stack;

	internal static bool IsRemainder(Item item, int type, int prefix, int before) =>
		before == 1 ? item.IsAir : Matches(item, type, prefix, before - 1);

	internal static void Send(Player player, NetworkPeer peer, short slot, int type, int prefix, int before)
	{
		NetworkSession.Send(peer, PacketKind.NativeFood, writer => {
			writer.Write(++_sent);
			writer.Write(slot);
			writer.Write(type);
			writer.Write(prefix);
			writer.Write(before);
		});
		NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var debit = new Debit(reader.ReadInt64(), reader.ReadInt16(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
		Protocol.End(reader);
		if (debit.Number <= 0 || !ValidSlot(debit.Slot) || debit.Type <= 0 || debit.Prefix is < 0 or > byte.MaxValue || debit.Before <= 0)
			throw new InvalidDataException("Invalid native food debit.");
		var player = Main.player[peer.Guard.Sender];
		lock (player) {
			if (debit.Number <= peer.NativeFoodSeen) return;
			peer.NativeFoodSeen = debit.Number;
			peer.NativeFoodPending = null;
			var before = At(player, debit.Slot);
			if (peer.PerkCharacter == Guid.Empty || !player.active || player.dead || player.ghost ||
				!Matches(before, debit.Type, debit.Prefix, debit.Before) || LitePerkDiet.FoodStrength(before) is not (> 0 and var strength))
				return;
			peer.NativeFoodPending = new(debit, strength, player, player.GetModPlayer<MatterContactPlayer>().Life,
				Environment.TickCount64 + 2000);
		}
	}

	internal static Equipment BeforeEquipment(int sender, short slot)
	{
		if (!NetworkSession.Peers.TryGetValue(sender, out var peer) || peer.NativeFoodPending is not { } pending ||
			pending.Debit.Slot != slot || pending.Expires < Environment.TickCount64 ||
			!ReferenceEquals(Main.player[sender], pending.Player))
			return null;
		var debit = pending.Debit;
		return Matches(At(pending.Player, slot), debit.Type, debit.Prefix, debit.Before) ? new(peer, pending) : null;
	}

	internal static void AfterEquipment(Equipment observed)
	{
		if (observed == null) return;
		var (peer, pending) = observed;
		var debit = pending.Debit;
		var player = pending.Player;
		lock (player) {
			if (!ReferenceEquals(peer.NativeFoodPending, pending)) return;
			Item after = At(player, debit.Slot);
			if (Matches(after, debit.Type, debit.Prefix, debit.Before)) return;
			peer.NativeFoodPending = null;
			if (!IsRemainder(after, debit.Type, debit.Prefix, debit.Before)) return;
		}
		NetworkSession.QueuePeerAction(peer, () => {
			if (ReferenceEquals(Main.player[peer.Guard.Sender], player) && player.active && !player.dead &&
				ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, pending.Life))
				player.GetModPlayer<LitePerkDiet>().RecordNativeFood(debit.Type, pending.Strength);
		});
	}
}
