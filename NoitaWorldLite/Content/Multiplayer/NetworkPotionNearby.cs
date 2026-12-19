using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Wire = NoitaWorld.Content.Multiplayer.PotionStorageWire;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Match each actual native nearby source acknowledgement before offering the next managed source.</summary>
internal static class NetworkPotionNearby
{
	private const int Lifetime = 12_000;
	private const int NoSource = PotionStorageCarrier.InventorySlots + Chest.maxItems;
	private sealed class LocalSegment(NetworkPeer peer, Player player, Wire.NearbySegment plan, int named, Item item)
	{
		internal readonly NetworkPeer Peer = peer;
		internal readonly Player Player = player;
		internal readonly Guid Role = player.GetModPlayer<PerkCharacterIdentity>().Id;
		internal readonly Wire.NearbySegment Plan = plan;
		internal readonly int Named = named;
		internal readonly TagCompound Item = PotionStorageExchange.Snapshot(item);
		internal readonly string[] Native = new string[plan.Prefix.Length];
		internal int Dispatched, Applied;
		internal bool Paused, Finished;
		internal Wire.NearbyFence Fence;
		internal Guid Group;
		internal long Expires = Environment.TickCount64 + Lifetime;
	}
	internal sealed class ServerSegment(NetworkPeer peer, Wire.NearbySegment plan, Vector2 origin)
	{
		internal readonly NetworkPeer Peer = peer;
		internal readonly Guid Role = peer.PerkCharacter;
		internal readonly Vector2 Origin = origin;
		internal readonly Wire.NearbySegment Plan = plan;
		internal readonly string[] Results = new string[plan.Prefix.Length];
		internal long Expires = Environment.TickCount64 + Lifetime;
		internal int Applied;
		internal bool Mirrored;
		internal bool Selected;
		internal bool Done => Applied == Plan.Prefix.Length;
	}
	internal readonly record struct Equipment(int Who, int Slot, Item Before);
	private static readonly ConcurrentDictionary<int, ServerSegment> Segments = new();
	private static LocalSegment _local;
	[ThreadStatic] private static (int Actor, int NativeSlot)? _stockRequest;

	internal static void DispatchNative(On_MessageBuffer.orig_GetData original, MessageBuffer buffer, int start, int length,
		out int messageType)
	{
		var previous = _stockRequest;
		_stockRequest = Main.netMode == NetmodeID.Server && length >= 3 &&
			buffer.readBuffer[start] == MessageID.QuickStackChests
			? (buffer.whoAmI, BinaryPrimitives.ReadInt16LittleEndian(buffer.readBuffer.AsSpan(start + 1, 2))) : null;
		try {
			Equipment? watched = Before(buffer, start, length);
			original(buffer, start, length, out messageType);
			After(watched);
		}
		finally { _stockRequest = previous; }
	}

	internal static void Clear()
	{
		_local = null;
		Segments.Clear();
	}

		internal static int Start(Player player, int resume, Guid action, ushort sequence)
	{
		if (_local != null) return NoSource;
		if (!NetworkSession.Ready || Main.ServerSideCharacter || player.chest != -1 || player.dead ||
			!ReferenceEquals(player, Main.LocalPlayer))
			return resume;

		var prefix = new List<byte>();
		int limit = player.useVoidBag() ? NoSource : PotionStorageCarrier.InventorySlots;
		for (int slot = resume; slot < limit; slot++) {
			Item item = PotionStorageCarrier.Read(player, slot);
			if (!Eligible(item)) continue;
			if (!PotionStorageExchange.IsManaged(item)) {
				prefix.Add((byte)slot);
				continue;
			}
			var plan = new Wire.NearbySegment(action == Guid.Empty ? Guid.NewGuid() : action, sequence, prefix.ToArray());
			var state = new LocalSegment(NetworkSession.Client, player, plan, slot, item);
			_local = state;
			NetworkPotionStorage.Send(state.Peer, plan);
			break;
		}
		return resume;
	}

	internal static bool SuppressVoid => _local is { Paused: true };

	internal static bool MayDispatch(Player player, int source, bool managed)
	{
		if (_local is not { } state || !ReferenceEquals(player, state.Player)) return !managed;
		if (!managed && state.Dispatched < state.Plan.Prefix.Length && state.Plan.Prefix[state.Dispatched] == source)
			return true;
		state.Paused = true;
		if (state.Dispatched != state.Plan.Prefix.Length || source != state.Named || !managed)
			_local = null;
		return false;
	}

	internal static bool HasLocalSegment => _local != null;

	internal static void Dispatched(int slot)
	{
		if (_local is { } state && state.Dispatched < state.Plan.Prefix.Length && state.Plan.Prefix[state.Dispatched] == slot)
			state.Dispatched++;
	}

	internal static (Guid Action, ushort Sequence, int Start)? Advance()
	{
		if (_local is not { } state) return null;
		if (!CurrentClient(state)) {
			_local = null;
			return null;
		}
		if (state.Group != Guid.Empty) {
			if (NetworkPotionStorage.WaitingFor(state.Group)) return null;
			_local = null;
			return (state.Plan.Batch, checked((ushort)(state.Plan.Sequence + 1)), state.Named + 1);
		}
		if (!state.Paused || state.Applied != state.Plan.Prefix.Length || state.Player.HasLockedInventory() ||
			state.Fence == null || !state.Fence.Results.SequenceEqual(state.Native))
			return null;
		Item actual = PotionStorageCarrier.Read(state.Player, state.Named);
		if (!Eligible(actual) || !PotionStorageExchange.IsManaged(actual) ||
			PotionStorageLedger.Digest(state.Item) != Digest(actual) ||
			PotionStorageCarrier.IsVoid(state.Named) && !state.Player.useVoidBag())
		{
			_local = null;
			return (state.Plan.Batch, checked((ushort)(state.Plan.Sequence + 1)), state.Named + 1);
		}
		state.Group = Guid.NewGuid();
		state.Expires = Environment.TickCount64 + Lifetime;
		NetworkPotionStorage.Send(state.Peer, new Wire.NearbyRequest(state.Plan.Batch, state.Plan.Sequence, state.Group,
			state.Named, state.Item));
		return null;
	}

	internal static bool AuthorizeRole(PotionStorageLedger transfer)
	{
		if (_local is not { } state || !CurrentClient(state) || state.Group != transfer.Exchange.Action ||
			state.Named != transfer.RoleSlot || transfer.Exchange.Store == null || transfer.Exchange.Receive != null ||
			PotionStorageLedger.Digest(state.Item) != PotionStorageLedger.Digest(transfer.Exchange.RoleBefore))
			return false;
		var source = PotionStorageCarrier.Read(state.Player, state.Named);
		return Eligible(source) && Digest(source) == PotionStorageLedger.Digest(state.Item) &&
			(!PotionStorageCarrier.IsVoid(state.Named) || state.Player.useVoidBag());
	}

	internal static bool Waiting(Guid group) =>
		_local is { Group: var actual } state && actual == group && !state.Finished && CurrentClient(state);

	internal static void Finish(Guid group)
	{
		if (_local is { Group: var actual } state && actual == group)
			state.Finished = true;
	}

	private static bool CurrentClient(LocalSegment state) => Main.netMode == NetmodeID.MultiplayerClient &&
		!Main.gameMenu && NetworkSession.Ready && ReferenceEquals(NetworkSession.Client, state.Peer) &&
		ReferenceEquals(Main.LocalPlayer, state.Player) && state.Player.active && !state.Player.dead && state.Player.chest == -1 &&
		state.Player.GetModPlayer<PerkCharacterIdentity>().Id == state.Role && state.Expires > Environment.TickCount64;

	internal static void Fence(NetworkPeer peer, Wire.NearbyFence fence)
	{
		if (_local is { } state && CurrentClient(state) && ReferenceEquals(state.Peer, peer) &&
			fence.Batch == state.Plan.Batch && fence.Sequence == state.Plan.Sequence && fence.Results.Length == state.Plan.Prefix.Length)
			state.Fence ??= fence;
	}

	internal static void Register(NetworkPeer peer, Wire.NearbySegment plan)
	{
		int sender = peer.Guard.Sender;
		if (peer.PerkCharacter == Guid.Empty || Main.player[sender] is not { active: true, dead: false, chest: -1 } player)
			return;
		if (Segments.TryGetValue(sender, out var before) && ReferenceEquals(peer, before.Peer)) {
			if (before.Plan.Batch == plan.Batch && (!before.Done || plan.Sequence != before.Plan.Sequence + 1))
				return;
			if (!before.Done && before.Expires > Environment.TickCount64)
				return;
		}
		var state = new ServerSegment(peer, plan, player.Center);
		Segments[sender] = state;
		if (state.Done) SendFence(state);
	}

	private static Equipment? Before(MessageBuffer buffer, int start, int length)
	{
		if (length < 4 || buffer.readBuffer[start] != MessageID.SyncEquipment) return null;
		int source = Carrier(BinaryPrimitives.ReadInt16LittleEndian(buffer.readBuffer.AsSpan(start + 2, 2)));
		if (source < 0) return null;
		if (Main.netMode == NetmodeID.MultiplayerClient && buffer.whoAmI == 256 &&
			_local is { } state && CurrentClient(state) && buffer.readBuffer[start + 1] == state.Player.whoAmI &&
			state.Applied < state.Dispatched && state.Plan.Prefix[state.Applied] == source &&
			state.Player.HasLockedInventory() && (PotionStorageCarrier.IsVoid(source)
				? state.Player.disableVoidBag >= 0 : state.Player.inventoryChestStack[source]))
			return new(state.Player.whoAmI, source, PotionStorageCarrier.Read(state.Player, source));
		if (Main.netMode == NetmodeID.Server && Segments.TryGetValue(buffer.whoAmI, out var segment) &&
			CurrentServer(segment) && !segment.Done && segment.Plan.Prefix[segment.Applied] == source && !segment.Mirrored)
			return new(buffer.whoAmI, source, PotionStorageCarrier.Read(Main.player[buffer.whoAmI], source));
		return null;
	}

	private static void After(Equipment? native)
	{
		if (native is not { } update) return;
		var actual = PotionStorageCarrier.Read(Main.player[update.Who], update.Slot);
		if (ReferenceEquals(actual, update.Before) || PotionStorageExchange.IsManaged(actual))
			return;

		// Installed case5 replaces the real source Item even when the server returned the same native remainder.
		if (Main.netMode == NetmodeID.MultiplayerClient && _local is { } state && CurrentClient(state) &&
			state.Applied < state.Dispatched && state.Plan.Prefix[state.Applied] == update.Slot) {
			bool applied = PotionStorageCarrier.IsVoid(update.Slot) ?
				(state.Applied != state.Plan.Prefix.Length - 1 || state.Player.disableVoidBag == -1) :
				!state.Player.inventoryChestStack[update.Slot];
			if (applied) state.Native[state.Applied++] = Digest(actual);
		}
		else if (Main.netMode == NetmodeID.Server && Segments.TryGetValue(update.Who, out var segment) &&
			CurrentServer(segment) && !segment.Done && segment.Plan.Prefix[segment.Applied] == update.Slot)
			segment.Mirrored = Eligible(actual);
	}

	internal static void FinishStock(int player, int nativeSlot)
	{
		int source = Carrier(nativeSlot);
		if (_stockRequest != (player, nativeSlot) || source < 0 || !Segments.TryGetValue(player, out var segment) || !CurrentServer(segment) ||
			segment.Done || !segment.Mirrored || segment.Plan.Prefix[segment.Applied] != source)
			return;
		segment.Results[segment.Applied++] = Digest(PotionStorageCarrier.Read(Main.player[player], source));
		segment.Mirrored = false;
		if (segment.Done) SendFence(segment);
	}

	private static void SendFence(ServerSegment segment) =>
		NetworkPotionStorage.Send(segment.Peer, new Wire.NearbyFence(segment.Plan.Batch, segment.Plan.Sequence, segment.Results));

	internal static ServerSegment Authorize(NetworkPeer peer, Wire.NearbyRequest request)
	{
		if (Segments.TryGetValue(peer.Guard.Sender, out var segment) && ReferenceEquals(segment.Peer, peer) &&
			CurrentServer(segment) && segment.Done && !segment.Selected && request.Batch == segment.Plan.Batch &&
			request.Sequence == segment.Plan.Sequence &&
			(segment.Plan.Prefix.Length == 0 || request.RoleSlot > segment.Plan.Prefix[^1])) {
			segment.Selected = true;
			return segment;
		}
		return null;
	}

	internal static bool CurrentServer(ServerSegment segment) => segment.Expires > Environment.TickCount64 &&
		segment.Peer.Guard.Ready && ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(segment.Peer.Guard.Sender), segment.Peer) &&
		segment.Peer.Guard.World == NetworkSession.Identity && segment.Peer.PerkCharacter == segment.Role &&
		Main.player[segment.Peer.Guard.Sender] is { active: true, dead: false, chest: -1 };

	internal static bool Eligible(Item item) => !item.IsAir && !item.favorited && !item.IsACoin;
	private static string Digest(Item item) => PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(item));

	private static int Carrier(int nativeSlot)
	{
		int bank = nativeSlot - PlayerItemSlotID.Bank4_0;
		if ((uint)bank < Chest.maxItems) return PotionStorageCarrier.Void(bank);
		int inventory = nativeSlot - PlayerItemSlotID.Inventory0;
		return inventory is >= 10 and < PotionStorageCarrier.InventorySlots ? inventory : -1;
	}
}
