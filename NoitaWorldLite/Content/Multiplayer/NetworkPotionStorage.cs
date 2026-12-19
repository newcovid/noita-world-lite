using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.UI;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;
using Wire = NoitaWorld.Content.Multiplayer.PotionStorageWire;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Carry a native chest transaction between its active world and the authenticated portable role.</summary>
public sealed class NetworkPotionStorage : ModSystem
{
	private const long SaveRetryBaseMs = 2_000;
	private const long SaveMaxRetryMs = 30_000;
	private enum Phase { BeforeRead, Offered, PreparingFast, WaitingForSaveEnd, CommittingFast, CancelingFast, Saving, Staged }
	private sealed class Move(PotionChestOpening.Open open, NetworkPeer peer, WorldFileData file, TWorld world,
		PotionStorageLedger transfer, Wire.OpenBatch? batch = null, NetworkPotionNearby.ServerSegment nearby = null,
		bool virtualRecovery = false)
	{
		internal readonly PotionChestOpening.Open Open = open;
		internal NetworkPeer Peer = peer;
		internal readonly WorldFileData File = file;
		internal readonly TWorld World = world;
		internal readonly PotionStorageLedger Transfer = transfer;
		internal readonly Wire.OpenBatch? Batch = batch;
		internal readonly NetworkPotionNearby.ServerSegment Nearby = nearby;
		internal readonly bool VirtualRecovery = virtualRecovery;
		internal PotionChestDisk.Receipt Before, After;
		internal Phase State;
		internal bool Reading;
		internal int SaveFailures;
		internal long RetryAfter;
		internal long Expires = Environment.TickCount64 + 12_000;
	}
	private readonly record struct ServerPrepareResult(bool Ok, bool AlreadyCommitted, bool AlreadyCanceled);
	private sealed record Selection(Wire.Opened Chest, Guid Group, int Slot, int RoleSlot, long Expires,
		Wire.OpenBatch? Batch);
	private static Wire.Opened _opened;
	private static Selection _selected;
	private static readonly ConcurrentDictionary<Guid, Move> Moves = new();
	private static readonly ConcurrentDictionary<Guid, PotionChestOpening.Open> Sorts = new();
	private static readonly LeafTaskTracker Leaves = new();

	public override void OnWorldUnload()
	{
		Leaves.AdvanceSession();
		Leaves.Drain(TimeSpan.FromSeconds(5));
		PotionStorageRole.DrainInFlight(TimeSpan.FromSeconds(5));
		Clear();
	}

	public override void Unload()
	{
		Leaves.AdvanceSession();
		Leaves.Drain(TimeSpan.FromSeconds(5));
		Clear();
	}

	internal static void Clear()
	{
		Leaves.AdvanceSession();
		_opened = null;
		_selected = null;
		Moves.Clear();
		Sorts.Clear();
		NetworkPotionNearby.Clear();
	}

	internal static bool IsPeerOrContainerBusy(Guid role, Guid container) =>
		Moves.Values.Any(move => move.Transfer.Exchange.Role == role ||
			move.Transfer.Exchange.Store?.Container == container ||
			move.Transfer.Exchange.Receive?.Container == container);

	internal static void OfferVirtualRecovery(NetworkPeer peer, WorldFileData file, TWorld world, PotionStorageLedger transfer)
	{
		if (Main.netMode != NetmodeID.Server) return;
		var move = new Move(open: null, peer, file, world, transfer, virtualRecovery: true) {
			State = Phase.Offered,
		};
		if (Moves.TryAdd(transfer.Exchange.Action, move))
			Send(peer, new Wire.Prepare(transfer.Save()));
	}

	internal static void NotifyOpen(PotionChestOpening.Open open) =>
		Send(open.Peer, new Wire.Opened(open.File.UniqueId, open.Generation, open.X, open.Y));

	internal static bool LockNativeSlot(int x, int y, int? slot) => Moves.Values.Any(move =>
		!move.VirtualRecovery && move.Transfer.Kind == PotionStorageLedger.StorageKind.NativeChest &&
		move.Transfer.X == x && move.Transfer.Y == y && (slot == null || move.Transfer.Slot == slot));

	internal static bool RequestSort(Player player, Chest chest)
	{
		if (!NetworkSession.Ready || _opened is not { } open || !ClientChest(player, open, out var actual) ||
			!ReferenceEquals(chest, actual))
			return false;
		var held = player.GetModPlayer<PotionStorageRole>().Pending;
		if (!chest.item.Any(PotionStorageExchange.IsManaged) && _selected?.Chest.Open != open.Open &&
			(held == null || held.X != open.X || held.Y != open.Y))
			return false;
		Send(NetworkSession.Client, new Wire.Sort(open.Open));
		return true;
	}

	internal static bool Click(Item[] inventory, int context, int slot)
	{
		if (!NetworkSession.Ready || Main.gameMenu)
			return false;
		var player = Main.LocalPlayer;
		if (player.GetModPlayer<PotionStorageRole>().Waiting ||
			_selected is { } selection && selection.Expires > Environment.TickCount64)
			return true;
		if (context != ItemSlot.Context.ChestItem || (uint)slot >= inventory.Length ||
			!PotionStorageExchange.IsManaged(inventory[slot]) && !PotionStorageExchange.IsManaged(Main.mouseItem))
			return false;
		if (_opened is not { } open || !ClientChest(player, open, out var chest) || !ReferenceEquals(inventory, chest.item))
			return true;
		return Submit(player, chest, slot, -1);
	}

	internal static bool Submit(Player player, Chest chest, int slot, int roleSlot)
	{
		SubmitSlot(player, chest, slot, roleSlot, null);
		return true;
	}

	internal static Guid SubmitSlot(Player player, Chest chest, int slot, int roleSlot, Wire.OpenBatch? batch)
	{
		if (!NetworkSession.Ready || player.GetModPlayer<PotionStorageRole>().Waiting ||
			_selected is { Expires: var deadline } && deadline > Environment.TickCount64 ||
			_opened is not { } open || !ClientChest(player, open, out var actual) || !ReferenceEquals(actual, chest))
			return Guid.Empty;
		var group = Guid.NewGuid();
		try {
			Item source = PotionStorageCarrier.Read(player, roleSlot);
			Send(NetworkSession.Client, new Wire.Request(open.Open, group, (byte)slot,
				PotionStorageExchange.Snapshot(source), roleSlot, batch));
			_selected = new(open, group, slot, roleSlot, Environment.TickCount64 + 12_000, batch);
			return group;
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			NoitaWorldMod.Instance.Logger.Warn("The current chest item cannot be represented in one shared potion request.", error);
			return Guid.Empty;
		}
	}

	internal static bool WaitingFor(Guid group) =>
		Main.LocalPlayer.GetModPlayer<PotionStorageRole>().Pending?.Exchange.Action == group ||
		NetworkPotionNearby.Waiting(group) || _selected is { } selection && selection.Group == group && selection.Expires > Environment.TickCount64;

	internal static void Receive(NetworkPeer peer, BinaryReader body)
	{
		byte[] bytes = Protocol.Bytes(body, (int)(body.BaseStream.Length - body.BaseStream.Position));
		if (Main.netMode == NetmodeID.Server) {
			var command = Wire.DecodeToServer(bytes);
			if (command is Wire.NearbySegment registration) NetworkPotionNearby.Register(peer, registration);
			else NetworkSession.QueuePeerAction(peer, () => Server(peer, command));
		}
		else {
			var notice = Wire.DecodeToClient(bytes);
			NetworkSession.QueueClientAction(peer, () => Client(peer, notice));
		}
	}

	private static void Server(NetworkPeer peer, Wire.ServerInput input)
	{
		if (ModContent.GetInstance<PotionMagicStorageCustody>().HandleServer(peer, input)) return;
		if (input is Wire.Request request) {
			Begin(peer, request);
			return;
		}
		if (input is Wire.NearbyRequest nearby) {
			BeginNearby(peer, nearby);
			return;
		}
		if (input is Wire.Sort sort) {
			if (PotionChestOpening.Find(peer, sort.Open) is { } open) {
				if (!PotionStorageChest.ApplyServerSort(open))
					Sorts[sort.Open] = open;
			}
			return;
		}
		Guid group = input is Wire.Resume retry ? retry.Group : ((Wire.Receipt)input).Group;
		if (!Moves.TryGetValue(group, out var current)) {
			if (input is Wire.Resume) Recover(peer, group);
			return;
		}
		if (current.Transfer.Exchange.Role != peer.PerkCharacter)
			return;
		if (!ReferenceEquals(current.Peer, peer)) {
			if (input is not Wire.Resume) return;
			current.Peer = peer;
		}
		if (input is Wire.Prepared && current.State == Phase.Offered) {
			if (!current.Transfer.Exchange.HasOrdinaryCompanion) {
				current.State = Phase.PreparingFast;
				PrepareFastServerAsync(current);
				return;
			}
			if (!Current(current) || current.Batch is { } batch && !PotionStorageChestBatch.AuthorizeWorld(current.Open.Chest, current.Transfer.Slot,
					current.Transfer.Exchange.RoleBefore == null ? new Item() : ItemIO.Load(current.Transfer.Exchange.RoleBefore),
					current.Transfer.RoleSlot, batch)) {
				if (PotionStorageChest.CancelServer(current.Open, current.Transfer, current.Before)) {
					Moves.TryRemove(group, out _);
					Send(peer, new Wire.Decline(group));
				}
				return;
			}
			if (!PotionStorageChest.PrepareServer(current.Open, current.Transfer, current.Before))
				return;
			current.State = Phase.Saving;
			_ = ReadSlot(current, after: true);
		}
		else if (input is Wire.Staged && current.State == Phase.Staged) {
			if (!PotionStorageChest.CommitServer(current.Open, current.Transfer, current.Before, current.After))
				return;
			if (PotionChestOpening.Find(peer, current.Open.Generation) != null)
				NetMessage.SendData(MessageID.SyncChestItem, peer.Guard.Sender, -1, null, current.Open.Index, current.Transfer.Slot);
			Moves.TryRemove(group, out _);
			Send(peer, new Wire.Publish(current.Transfer.Save()));
		}
		else if (input is Wire.Resume)
			SwitchStage(current);
	}

	private static void PrepareFastServerAsync(Move move)
	{
		if (move.Reading) return;
		var transfer = move.Transfer;
		if (!move.VirtualRecovery && (!Current(move) || move.Batch is { } batch && !PotionStorageChestBatch.AuthorizeWorld(
				move.Open.Chest, transfer.Slot,
				transfer.Exchange.RoleBefore == null ? new Item() : ItemIO.Load(transfer.Exchange.RoleBefore),
				transfer.RoleSlot, batch))) {
			move.State = Phase.CancelingFast;
			CancelFastServerAsync(move);
			return;
		}

		move.Reading = true;
		long session = Leaves.Generation;
		Leaves.RunLeaf<ServerPrepareResult>(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return default;
				var expected = transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, new("", ""));
				var existing = expected.Select(r => log.Snapshot.Find(r.Action)).ToArray();
				if (existing.All(r => r != null)) {
					if (existing.All(r => r.Stage == Journal.Stage.WorldStorageCommitted)) return new(true, true, false);
					if (existing.All(r => r.Stage == Journal.Stage.WorldStorageCanceled)) return new(true, false, true);
					if (existing.All(r => r.Stage == Journal.Stage.WorldStoragePrepared && PotionStorageLedger.Read(r, out _).Same(transfer)))
						return new(true, false, false);
					return default;
				}
				if (existing.Any(r => r != null)) return default;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, evidence));
				return new(res.State == Journal.ReadState.Valid, false, false);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared chest could not prepare its server journal.", error);
				return default;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Reading = false;
			Guid group = transfer.Exchange.Action;
			if (!Leaves.IsCurrent(session) || !Moves.TryGetValue(group, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result.Ok) {
				RecordFastRetry(move);
				return;
			}
			if (task.Result.AlreadyCommitted) {
				FinishFastServerOnMain(move);
				return;
			}
			if (task.Result.AlreadyCanceled) {
				Moves.TryRemove(group, out _);
				Send(move.Peer, new Wire.Decline(group));
				return;
			}
			move.State = Phase.WaitingForSaveEnd;
			TryApplyFastServer(move);
		}), TaskScheduler.Default);
	}

	private static void TryApplyFastServer(Move move)
	{
		if (move.Reading) return;
		if (NativeGoldSaving.Active) {
			move.State = Phase.WaitingForSaveEnd;
			return;
		}
		var transfer = move.Transfer;
		if (!move.VirtualRecovery) {
			if (move.Open == null || !PotionStorageChest.ContinuePreparedServer(move.Open, transfer)) {
				move.State = Phase.CancelingFast;
				CancelFastServerAsync(move);
				return;
			}
		}
		move.State = Phase.CommittingFast;
		CommitFastServerAsync(move);
	}

	private static void CommitFastServerAsync(Move move)
	{
		if (move.Reading) return;
		var transfer = move.Transfer;
		move.Reading = true;
		long session = Leaves.Generation;
		Leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared chest could not commit its server journal.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Reading = false;
			Guid group = transfer.Exchange.Action;
			if (!Leaves.IsCurrent(session) || !Moves.TryGetValue(group, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				RecordFastRetry(move);
				return;
			}
			move.SaveFailures = 0;
			move.RetryAfter = 0;
			FinishFastServerOnMain(move);
		}), TaskScheduler.Default);
	}

	private static void FinishFastServerOnMain(Move move)
	{
		Guid group = move.Transfer.Exchange.Action;
		if (move.VirtualRecovery && move.Transfer.Exchange.Receive is { } rec)
			PotionStorageChest.RemovePendingRecovery(rec.Container, rec.Before);
		else if (move.Open != null && PotionChestOpening.Find(move.Peer, move.Open.Generation) != null)
			NetMessage.SendData(MessageID.SyncChestItem, move.Peer.Guard.Sender, -1, null, move.Open.Index, move.Transfer.Slot);
		Moves.TryRemove(group, out _);
		Send(move.Peer, new Wire.Publish(move.Transfer.Save()));
	}

	private static void CancelFastServerAsync(Move move)
	{
		if (move.Reading) return;
		var transfer = move.Transfer;
		move.Reading = true;
		long session = Leaves.Generation;
		Leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) { return false; }
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Reading = false;
			Guid group = transfer.Exchange.Action;
			if (!Leaves.IsCurrent(session) || !Moves.TryGetValue(group, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				RecordFastRetry(move);
				return;
			}
			Moves.TryRemove(group, out _);
			PotionStorageChest.InvalidateReconciled();
			if (IsConnected(move.Peer)) Send(move.Peer, new Wire.Decline(group));
		}), TaskScheduler.Default);
	}

	private static void RecordFastRetry(Move move)
	{
		move.SaveFailures++;
		move.RetryAfter = Environment.TickCount64 + Math.Min(SaveRetryBaseMs << Math.Min(move.SaveFailures - 1, 4), SaveMaxRetryMs);
	}

	private static void Recover(NetworkPeer peer, Guid group)
	{
		try {
			if (PotionStorageChest.FindRecoverable(peer, group) is not { } recovery) {
				// Crash Point 2 recovery: only decline when .world is explicitly verified Missing (while !Required) or Valid with zero rows for group.
				if (WorldPotionCustody.IsExplicitlyAbsentFromWorld(group))
					Send(peer, new Wire.Decline(group));
				return;
			}
			if (recovery.State == Journal.Stage.WorldStorageCanceled) {
				Moves.TryRemove(group, out _);
				Send(peer, new Wire.Decline(group));
				return;
			}
			if (recovery.State == Journal.Stage.WorldStorageCommitted) {
				Moves.TryRemove(group, out _);
				Send(peer, new Wire.Publish(recovery.Transfer.Save()));
				return;
			}
			if (!PotionStorageChest.CanInspectContainerKind(recovery.Transfer.Kind))
				return;
			var file = Main.ActiveWorldFileData;
			var world = TWorld.Instance;
			if (recovery.Open == null) {
				// Rolled-back container for WorldStoragePrepared: pure Receive with no live copy commits; Store/Swap cancels.
				bool commitReceive = recovery.Transfer.Exchange.Store == null &&
					recovery.Transfer.Exchange.Receive is { } rec &&
					!recovery.Transfer.Exchange.HasOrdinaryCompanion &&
					!PotionStorageChest.HasLiveContainerAnywhere(rec.Container);
				var headless = new Move(null, peer, file, world, recovery.Transfer, virtualRecovery: commitReceive) {
					Before = recovery.Before,
					State = commitReceive ? Phase.CommittingFast : Phase.CancelingFast,
				};
				Moves[group] = headless;
				SwitchStage(headless);
				return;
			}

			if (!recovery.Transfer.Exchange.HasOrdinaryCompanion) {
				// Full-chest virtual PendingRecovery crash at WorldStoragePrepared: slot holds an unrelated item while bottle is absent from world.
				if (recovery.Transfer.Exchange.Store == null && recovery.Transfer.Exchange.Receive is { } rec &&
					!PotionStorageChest.ActualSlot(recovery.Open, recovery.Transfer, after: false) &&
					!PotionStorageChest.ActualSlot(recovery.Open, recovery.Transfer, after: true) &&
					!PotionStorageChest.HasLiveContainerAnywhere(rec.Container)) {
					var virtualMove = new Move(null, peer, file, world, recovery.Transfer, virtualRecovery: true) {
						Before = recovery.Before,
						State = Phase.CommittingFast,
					};
					Moves[group] = virtualMove;
					SwitchStage(virtualMove);
					return;
				}
				var fast = new Move(recovery.Open, peer, file, world, recovery.Transfer) {
					Before = recovery.Before,
					State = Phase.WaitingForSaveEnd,
				};
				Moves[group] = fast;
				SwitchStage(fast);
				return;
			}

			if (!PotionStorageChest.ContinuePreparedServer(recovery.Open, recovery.Transfer)) return;
			var move = new Move(recovery.Open, peer, file, world, recovery.Transfer) {
				Before = recovery.Before,
				State = Phase.Saving,
			};
			Moves[group] = move;
			SwitchStage(move);
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			NoitaWorldMod.Instance.Logger.Warn("The shared potion operation could not re-bind its native files.", error);
		}
	}

	private static void Begin(NetworkPeer peer, Wire.Request request)
	{
		if (Moves.TryGetValue(request.Group, out var existing)) {
			if (ReferenceEquals(existing.Peer, peer)) SwitchStage(existing);
			return;
		}
		if (PotionChestOpening.Find(peer, request.Open) is not { } open ||
			LockNativeSlot(open.X, open.Y, request.Slot) ||
			Moves.Values.Any(move => move.Transfer.Exchange.Role == peer.PerkCharacter)) {
			Send(peer, new Wire.Decline(request.Group));
			return;
		}
		try {
			Item cursor = request.ActualCursor == null ? new Item() : ItemIO.Load(request.ActualCursor);
			var transfer = request.Batch is { } batch && !PotionStorageChestBatch.AuthorizeWorld(open.Chest, request.Slot, cursor,
				request.RoleSlot, batch) ? null : PotionStorageChest.PlanServer(open, request.Group, request.Slot, cursor, request.RoleSlot);
			if (transfer == null || PotionStorageLedger.Digest(request.ActualCursor) !=
				PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(cursor))) {
				Send(peer, new Wire.Decline(request.Group));
				return;
			}
			Wire.Encode(new Wire.Prepare(transfer.Save()));
			var move = new Move(open, peer, open.File, open.World, transfer, request.Batch) {
				State = transfer.Exchange.HasOrdinaryCompanion ? Phase.BeforeRead : Phase.Offered,
			};
			if (Moves.TryAdd(request.Group, move)) {
				if (move.State == Phase.BeforeRead) _ = ReadSlot(move, after: false);
				else SwitchStage(move);
			}
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Send(peer, new Wire.Decline(request.Group));
		}
	}

	private static void BeginNearby(NetworkPeer peer, Wire.NearbyRequest request)
	{
		if (Moves.TryGetValue(request.Group, out var existing)) {
			if (ReferenceEquals(existing.Peer, peer)) SwitchStage(existing);
			return;
		}
		var segment = NetworkPotionNearby.Authorize(peer, request);
		if (segment == null || Moves.Values.Any(move => move.Transfer.Exchange.Role == peer.PerkCharacter) ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } world) {
			Send(peer, new Wire.Decline(request.Group));
			return;
		}
		try {
			Item item = ItemIO.Load(request.Item);
			var player = Main.player[peer.Guard.Sender];
			if (!NetworkPotionNearby.Eligible(item) || !PotionStorageExchange.IsManaged(item) ||
				PotionStorageLedger.Digest(request.Item) != PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(item)) ||
				!PotionStorageNearby.TryFindNear(player.Center, item, out var chest, out int index, out int slot) ||
				Vector2.Distance(segment.Origin, PotionStorageNearby.NativeCenter(chest)) >= 600f ||
				LockNativeSlot(chest.x, chest.y, slot)) {
				Send(peer, new Wire.Decline(request.Group));
				return;
			}
			Tile tile = Main.tile[chest.x, chest.y];
			var open = new PotionChestOpening.Open(peer, player, file, world, chest, index, chest.x, chest.y,
				tile.TileType, tile.TileFrameX, tile.TileFrameY, Guid.Empty);
			var transfer = PotionStorageChest.PlanServer(open, request.Group, slot, item, request.RoleSlot);
			if (transfer is not { Exchange.Store: not null, Exchange.Receive: null }) {
				Send(peer, new Wire.Decline(request.Group));
				return;
			}
			Wire.Encode(new Wire.Prepare(transfer.Save()));
			var move = new Move(open, peer, file, world, transfer, nearby: segment) {
				State = Phase.Offered,
			};
			if (Current(move) && Moves.TryAdd(request.Group, move)) SwitchStage(move);
			else Send(peer, new Wire.Decline(request.Group));
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Send(peer, new Wire.Decline(request.Group));
		}
	}

	private static bool Current(Move move)
	{
		if (move.VirtualRecovery) return ReferenceEquals(Main.ActiveWorldFileData, move.File) && ReferenceEquals(TWorld.Instance, move.World);
		var open = move.Open;
		if (open == null) return false;
		if (move.Nearby is not { } segment) return PotionChestOpening.Find(open.Peer, open.Generation) != null;
		if (!NetworkPotionNearby.CurrentServer(segment) || !ReferenceEquals(Main.ActiveWorldFileData, open.File) ||
			!ReferenceEquals(TWorld.Instance, open.World) || !ReferenceEquals(Main.player[open.Peer.Guard.Sender], open.Player))
			return false;
		Tile tile = Main.tile[open.X, open.Y];
		return tile.HasTile && tile.TileType == open.Type && tile.TileFrameX == open.FrameX && tile.TileFrameY == open.FrameY &&
			PotionStorageNearby.TryFindNear(open.Player.Center, ItemIO.Load(move.Transfer.Exchange.RoleBefore),
				out var chest, out int index, out int slot) && ReferenceEquals(open.Chest, chest) && open.Index == index &&
			move.Transfer.Slot == slot;
	}

	private static async Task ReadSlot(Move move, bool after)
	{
		if (move.Reading || after && Environment.TickCount64 < move.RetryAfter) return;
		move.Reading = true;
		var proof = await PotionStorageChest.CheckServerSlot(move.Open, move.Transfer, after).ConfigureAwait(false);
		Main.QueueMainThreadAction(() => {
			move.Reading = false;
			Guid group = move.Transfer.Exchange.Action;
			if (!Moves.TryGetValue(group, out var current) || !ReferenceEquals(move, current)) return;
			if (after) {
				if (proof == null) {
					RecordFastRetry(move);
					return;
				}
				move.SaveFailures = 0;
				move.RetryAfter = 0;
				move.After = proof;
				move.State = Phase.Staged;
			}
			else {
				if (proof == null || !Current(move)) {
					Moves.TryRemove(group, out _);
					Send(move.Peer, new Wire.Decline(group));
					return;
				}
				move.Before = proof;
				move.State = Phase.Offered;
				move.Expires = Environment.TickCount64 + 12_000;
			}
			SwitchStage(move);
		});
	}

	private static void SwitchStage(Move move)
	{
		var peer = move.Peer;
		if (move.State is Phase.PreparingFast or Phase.WaitingForSaveEnd or Phase.CommittingFast or Phase.CancelingFast) {
			switch (move.State) {
				case Phase.PreparingFast: PrepareFastServerAsync(move); break;
				case Phase.WaitingForSaveEnd: TryApplyFastServer(move); break;
				case Phase.CommittingFast: CommitFastServerAsync(move); break;
				case Phase.CancelingFast: CancelFastServerAsync(move); break;
			}
			return;
		}
		if (!IsConnected(peer))
			return;
		switch (move.State) {
			case Phase.Offered: Send(peer, new Wire.Prepare(move.Transfer.Save())); break;
			case Phase.Saving: _ = ReadSlot(move, after: true); break;
			case Phase.Staged: Send(peer, new Wire.Stage(move.Transfer.Save())); break;
		}
	}

	private static bool IsConnected(NetworkPeer peer) =>
		peer != null && (Main.netMode == NetmodeID.MultiplayerClient
			? NetworkSession.Ready && ReferenceEquals(NetworkSession.Client, peer)
			: NetworkSession.Peers.TryGetValue(peer.Guard.Sender, out var actual) &&
				ReferenceEquals(actual, peer) && peer.Guard.Ready);

	private static bool HasManagedContainer(Player player, Guid container)
	{
		if (container == Guid.Empty) return false;
		if (Main.mouseItem?.ModItem is NoitaThing { IsPotion: true } cur && cur.ContainerIdentity == container)
			return true;
		for (int i = 0; i < PotionStorageCarrier.InventorySlots; i++)
			if (player.inventory[i]?.ModItem is NoitaThing { IsPotion: true } p && p.ContainerIdentity == container)
				return true;
		for (int i = 0; i < Chest.maxItems; i++)
			if (player.bank4.item[i]?.ModItem is NoitaThing { IsPotion: true } v && v.ContainerIdentity == container)
				return true;
		return false;
	}

	private static void Client(NetworkPeer peer, Wire.ClientInput input)
	{
		if (input is Wire.Opened opened) {
			if (opened.World == NetworkSession.Identity.Key.MainWorld)
				_opened = opened;
			return;
		}
		if (input is Wire.NearbyFence fence) {
			NetworkPotionNearby.Fence(peer, fence);
			return;
		}
		if (input is Wire.Decline decline) {
			var held = Main.LocalPlayer.GetModPlayer<PotionStorageRole>();
			if (held.InFlight) return;
			if (held.Pending is { } pending && pending.Exchange.Action == decline.Group) {
				held.CancelAsync(pending, _ => {
					if (_selected?.Group == decline.Group) _selected = null;
					ModContent.GetInstance<PotionMagicStorageCustody>().CloseClient(decline.Group);
					NetworkPotionNearby.Finish(decline.Group);
				});
				return;
			}
			if (_selected?.Group == decline.Group) _selected = null;
			ModContent.GetInstance<PotionMagicStorageCustody>().CloseClient(decline.Group);
			NetworkPotionNearby.Finish(decline.Group);
			return;
		}
		TagCompound raw = input switch {
			Wire.Prepare prepare => prepare.Ledger,
			Wire.Stage stage => stage.Ledger,
			Wire.Publish publish => publish.Ledger,
			_ => throw new InvalidDataException("Unknown shared inventory phase."),
		};
		var transfer = PotionStorageLedger.Read(raw);
		var player = Main.LocalPlayer;
		var role = player.GetModPlayer<PotionStorageRole>();
		if (transfer.Exchange.World != NetworkSession.Identity.Key.MainWorld ||
			transfer.Exchange.Role != player.GetModPlayer<PerkCharacterIdentity>().Id ||
			role.InFlight)
			return;
		switch (input) {
			case Wire.Prepare:
				bool offered = transfer.Kind == PotionStorageLedger.StorageKind.MagicStorage
					? ModContent.GetInstance<PotionMagicStorageCustody>().AcceptOffer(transfer)
					: NetworkPotionNearby.AuthorizeRole(transfer) ||
						_selected is { } current && current.Group == transfer.Exchange.Action &&
							current.Expires > Environment.TickCount64 && current.Slot == transfer.Slot &&
							current.RoleSlot == transfer.RoleSlot && current.Chest.X == transfer.X && current.Chest.Y == transfer.Y &&
							ClientChest(player, current.Chest, out var chest) &&
							(current.Batch == null || PotionStorageChestBatch.AuthorizeLocal(player, chest, current.Slot,
								current.RoleSlot, current.Batch.Value)) &&
							PotionStorageLedger.Digest(transfer.Exchange.ChestBefore) ==
								PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(chest.item[current.Slot]));
				bool virtualRecoveryOffer = !offered && transfer.Exchange.Store == null &&
					transfer.Exchange.Receive is { } rec && !transfer.Exchange.HasOrdinaryCompanion &&
					transfer.RoleSlot is >= 0 and < PotionStorageCarrier.InventorySlots &&
					player.inventory[transfer.RoleSlot].IsAir && !HasManagedContainer(player, rec.Container);
				if (role.Pending?.Same(transfer) != true && !offered && !virtualRecoveryOffer)
					return;
				role.PrepareAsync(transfer, prepared => {
					if (prepared != null && IsConnected(peer))
						Send(peer, new Wire.Prepared(prepared.Action, prepared.Native, prepared.Sidecar, prepared.RoleJournal));
				});
				break;
			case Wire.Stage:
				role.StageIncomingAsync(transfer, staged => {
					if (staged != null && IsConnected(peer))
						Send(peer, new Wire.Staged(staged.Action, staged.Native, staged.Sidecar, staged.RoleJournal));
				});
				break;
			case Wire.Publish:
				role.PublishAsync(transfer, published => {
					if (published != null) {
						_selected = null;
						ModContent.GetInstance<PotionMagicStorageCustody>().CloseClient(published.Action);
						NetworkPotionNearby.Finish(published.Action);
						Recipe.FindRecipes();
						if (IsConnected(peer))
							Send(peer, new Wire.Published(published.Action, published.Native, published.Sidecar, published.RoleJournal));
					}
				});
				break;
		}
	}

	private static bool ClientChest(Player player, Wire.Opened open, out Chest chest)
	{
		chest = player.chest >= 0 && player.chest < Main.chest.Length ? Main.chest[player.chest] : null;
		return chest != null && open.World == NetworkSession.Identity.Key.MainWorld && chest.x == open.X && chest.y == open.Y;
	}

	public override void PostUpdateEverything()
	{
		if (Main.gameMenu) return;
		if (Main.netMode == NetmodeID.Server) {
			if (!NativeGoldSaving.Active) {
				long now = Environment.TickCount64;
				foreach (var move in Moves.Values) {
					if (move.Reading || now < move.RetryAfter) continue;
					if (move.State is Phase.WaitingForSaveEnd or Phase.CommittingFast or Phase.CancelingFast)
						SwitchStage(move);
				}
			}
			if (Main.GameUpdateCount % 120 != 0) return;
			ReclaimStaleOffers();
			foreach (var (generation, open) in Sorts)
				if (PotionChestOpening.Find(open.Peer, generation) == null || PotionStorageChest.ApplyServerSort(open))
					Sorts.TryRemove(generation, out _);
			return;
		}
		if (Main.GameUpdateCount % 120 != 0) return;
		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkSession.Ready) return;
		var role = Main.LocalPlayer.GetModPlayer<PotionStorageRole>();
		if (!role.InFlight && role.Pending is { } pending &&
			pending.Exchange.World == NetworkSession.Identity.Key.MainWorld)
			Send(NetworkSession.Client, new Wire.Resume(pending.Exchange.Action));
	}

	private static void ReclaimStaleOffers()
	{
		long now = Environment.TickCount64;
		foreach (var (group, move) in Moves) {
			if (move.Reading) continue;
			var peer = move.Peer;
			bool connected = IsConnected(peer);
			if (move.State == Phase.Offered && (!connected || move.Expires <= now)) {
				if (move.VirtualRecovery) {
					// Virtual recovery never wrote WorldStoragePrepared before Wire.Prepared; simply drop offer without spamming WorldStorageCanceled.
					Moves.TryRemove(group, out _);
					continue;
				}
				if (!move.Transfer.Exchange.HasOrdinaryCompanion) {
					move.State = Phase.CancelingFast;
					CancelFastServerAsync(move);
					continue;
				}
				try {
					if (!PotionStorageChest.CancelServer(move.Open, move.Transfer, move.Before))
						continue;
					Moves.TryRemove(group, out _);
					if (connected) Send(peer, new Wire.Decline(group));
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("A shared potion offer still retains an unverifiable native endpoint.", error);
				}
			}
			else if (!connected && move.State is Phase.BeforeRead or Phase.Offered)
				Moves.TryRemove(group, out _);
		}
	}

	internal static void Send(NetworkPeer peer, Wire.ServerInput input)
	{
		var body = Wire.Encode(input);
		NetworkSession.Send(peer, PacketKind.PotionStorageToServer, writer => writer.Write(body));
	}

	internal static void Send(NetworkPeer peer, Wire.ClientInput input)
	{
		var body = Wire.Encode(input);
		NetworkSession.Send(peer, PacketKind.PotionStorageToClient, writer => writer.Write(body));
	}
}
