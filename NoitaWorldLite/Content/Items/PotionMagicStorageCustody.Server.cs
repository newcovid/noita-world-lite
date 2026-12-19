using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;
using Wire = NoitaWorld.Content.Multiplayer.PotionStorageWire;

namespace NoitaWorld.Content.Items;

public sealed partial class PotionMagicStorageCustody
{
	private const long ServerSaveRetryBaseMs = 2_000;
	private const long ServerSaveMaxRetryMs = 30_000;
	private enum Phase { Offered, PreparingWorld, WaitingForSaveEnd, CommittingWorld, CancelingWorld }
	private readonly record struct ServerPrepareResult(bool Ok, bool AlreadyCommitted, bool AlreadyCanceled);

	private sealed record ClientMove(TileEntity Heart, Guid Action, int RoleSlot, string Requested, bool Store, long Deadline);
	private sealed record LocalBatchRow(TileEntity Heart, int Slot, string Digest);
	private sealed class ServerMove(NetworkPeer owner, TileEntity heart, WorldFileData file, TWorld live, int network, PotionStorageLedger transfer)
	{
		internal NetworkPeer Owner = owner;
		internal readonly TileEntity Heart = heart;
		internal readonly WorldFileData File = file;
		internal readonly TWorld Live = live;
		internal readonly int Network = network;
		internal readonly PotionStorageLedger Transfer = transfer;
		internal Phase Phase = Phase.Offered;
		internal long Deadline = Environment.TickCount64 + 12_000;
		internal bool Busy;
		internal int SaveFailures;
		internal long RetryAfter;
	}

	private readonly Dictionary<Guid, ClientMove> _clientMoves = [];
	private readonly ConcurrentDictionary<Guid, ServerMove> _serverMoves = new();
	private readonly SequentialBatchQueue<LocalBatchRow> _localBatch = new();

	private void ClearTransfers()
	{
		_clientMoves.Clear();
		_serverMoves.Clear();
		_localBatch.Clear();
		_nativeQueue?.Reset();
		_replication?.Reset();
	}

	internal bool Submit(Item requested, int roleSlot, bool store, bool inventory = false)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || !NetworkSession.Ready ||
			Main.LocalPlayer.GetModPlayer<PotionStorageRole>().Waiting ||
			_clientMoves.Values.Any(move => move.Deadline > Environment.TickCount64) ||
			_getHeart?.Invoke(null, null) is not TileEntity heart || requested.ModItem is not NoitaThing { IsPotion: true } potion)
			return false;
		if (!store && PlayerHoldsContainerAnywhere(Main.LocalPlayer, potion.ContainerIdentity)) {
			WarnWithdrawBlocked($"mp-player-holds-copy:{potion.ContainerIdentity:N}",
				$"Managed potion {potion.ContainerIdentity:N} cannot be withdrawn while the character already holds a copy.");
			return false;
		}
		Item query = RememberClient(heart, requested, roleSlot, store, 12_000);
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_submitted", new {
			action = ((NoitaThing)query.ModItem).StorageAction, store, roleSlot, inventory, heart.Position.X, heart.Position.Y,
		});
		if (store) _tryDeposit.Invoke(heart, [query, Main.LocalPlayer]);
		else _tryWithdraw.Invoke(heart, [query, false, Main.LocalPlayer, inventory]);
		return true;
	}

	private Item RememberClient(TileEntity heart, Item requested, int roleSlot, bool store, long timeout)
	{
		var action = Guid.NewGuid();
		Item query = requested.Clone();
		var potion = (NoitaThing)query.ModItem;
		potion.StorageSelection = !store;
		potion.StorageAction = action;
		potion.StorageRoleSlot = roleSlot;
		_clientMoves.Add(action, new(heart, action, roleSlot, PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(requested)),
			store, Environment.TickCount64 + timeout));
		return query;
	}

	internal bool AcceptOffer(PotionStorageLedger transfer) =>
		_clientMoves.TryGetValue(transfer.Exchange.Action, out var move) && move.RoleSlot == transfer.RoleSlot &&
		move.Heart.Position.X == transfer.X && move.Heart.Position.Y == transfer.Y && move.Deadline > Environment.TickCount64 &&
		ReferenceEquals(_getHeart?.Invoke(null, null), move.Heart) && (transfer.Exchange.Store != null) == move.Store &&
		PotionStorageLedger.Digest(move.Store ? transfer.Exchange.RoleBefore : transfer.Exchange.ChestBefore) == move.Requested;

	internal void CloseClient(Guid action) => _clientMoves.Remove(action);

	internal List<Item> PlanClientBatch(TileEntity heart, List<Item> original)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || !original.Any(PotionStorageExchange.IsManaged))
			return original;
		var player = Main.LocalPlayer;
		bool ready = NetworkSession.Ready && !player.GetModPlayer<PotionStorageRole>().Waiting &&
			ReferenceEquals(_getHeart?.Invoke(null, null), heart);
		foreach (Guid old in _clientMoves.Values.Where(move => move.Deadline <= Environment.TickCount64)
			.Select(move => move.Action).ToArray()) _clientMoves.Remove(old);
		if (_clientMoves.Count != 0) ready = false;
		var wireRows = new List<Item>(original.Count);
		foreach (var item in original) {
			if (!PotionStorageExchange.IsManaged(item)) {
				wireRows.Add(item);
				continue;
			}
			int slot = Array.FindIndex(player.inventory, 0, 50, current => ReferenceEquals(current, item));
			if (ready && slot >= 0)
				wireRows.Add(RememberClient(heart, item, slot, store: true, timeout: 180_000));
		}
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_batch", new {
			ready, selected = original.Count(PotionStorageExchange.IsManaged),
			queued = wireRows.Count(PotionStorageExchange.IsManaged), heart.Position.X, heart.Position.Y,
		});
		return wireRows;
	}

	internal bool StoreLocalBatchRow(TileEntity heart, Item item)
	{
		if (Main.netMode != NetmodeID.SinglePlayer || !PotionStorageExchange.IsManaged(item))
			return false;
		var player = Main.LocalPlayer;
		int slot = Array.FindIndex(player.inventory, 0, 50, current => ReferenceEquals(current, item));
		if (slot >= 0 && ReferenceEquals(_getHeart?.Invoke(null, null), heart)) {
			// Leave the item untouched in inventory until its async turn begins (re-verified by digest on dequeue).
			string digest = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(item));
			_localBatch.Enqueue(new(heart, slot, digest));
			DrainLocalBatch();
		}
		return true;
	}

	private void CompleteLocalBatchStep(bool succeeded)
	{
		if (!_localBatch.Active) return;
		_localBatch.CompleteCurrent();
		if (!succeeded) {
			_localBatch.Clear();
			return;
		}
		DrainLocalBatch();
	}

	private void DrainLocalBatch()
	{
		if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || _localMove != null || _recoveryBusy)
			return;
		var player = Main.LocalPlayer;
		if (player.GetModPlayer<PotionStorageRole>().Waiting)
			return;
		while (_localBatch.TryBeginNext(out var next)) {
			if (!ReferenceEquals(_getHeart?.Invoke(null, null), next.Heart) ||
				(uint)next.Slot >= 50) {
				_localBatch.Clear();
				return;
			}
			Item candidate = player.inventory[next.Slot];
			if (!PotionStorageExchange.IsManaged(candidate) ||
				PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(candidate)) != next.Digest) {
				_localBatch.CompleteCurrent();
				continue;
			}
			if (Deposit(candidate, next.Slot))
				return;
			_localBatch.Clear();
			return;
		}
	}

	internal bool IsServerPeerOrContainerBusy(Guid role, Guid container) =>
		_serverMoves.Values.Any(move => move.Transfer.Exchange.Role == role ||
			(move.Transfer.Exchange.Store ?? move.Transfer.Exchange.Receive).Container == container);

	internal bool IsVerifiedStorageItem(TileEntity heart, Item item) =>
		item.ModItem is NoitaThing { IsPotion: true } potion && potion.ContainerIdentity != Guid.Empty;

	private bool Current(ServerMove move) => Current(move.File, move.Live, move.Heart) &&
		_generations.TryGetValue(move.Heart.Position, out Guid generation) && generation == move.Transfer.Endpoint;

	private bool Access(ServerMove move) => Current(move) && _nativeQueue.Access(move.Heart, move.Owner, out int network) &&
		network == move.Network;

	internal void BeginServer(TileEntity heart, NetworkPeer owner, Guid action, int roleSlot, int network, Item item, bool store)
	{
		try {
			if (_serverMoves.TryGetValue(action, out var pending)) {
				if (ReferenceEquals(pending.Owner, owner) && ReferenceEquals(pending.Heart, heart)) Advance(pending);
				return;
			}
			var potion = (NoitaThing)item.ModItem;
			if (Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } live ||
				!PotionStorageChest.EnsureReconciled(live) ||
				WorldPotionCustody.IsContainerPaused(potion.ContainerIdentity) ||
				!Current(file, live, heart) || !_nativeQueue.Access(heart, owner, out int actualNetwork) || actualNetwork != network ||
				_serverMoves.Values.Any(move => move.Transfer.Exchange.Role == owner.PerkCharacter ||
					ReferenceEquals(move.File, file) && (move.Transfer.Exchange.Store ?? move.Transfer.Exchange.Receive).Container ==
						potion.ContainerIdentity) ||
				!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(file) ||
				!WorldPotionCustody.TryRead(out _, out var log)) {
				Decline(heart, owner, action, "scope");
				return;
			}
			if (!store && PlayerHoldsContainerAnywhere(Main.player[owner.Guard.Sender], potion.ContainerIdentity)) {
				Decline(heart, owner, action, "duplicate-carrier");
				return;
			}
			var exchange = store
				? PotionStorageExchange.Plan(action, file.UniqueId, owner.PerkCharacter, new Item(), item)
				: PotionStorageExchange.Plan(action, file.UniqueId, owner.PerkCharacter, item, new Item());
			var leg = exchange.Store ?? exchange.Receive;
			if (!WorldMatches(heart, leg.Container, exchange.ChestBefore)) {
				Decline(heart, owner, action, "source");
				return;
			}
			bool hasGeneration = _generations.TryGetValue(heart.Position, out Guid id);
			if (store) {
				if (!hasGeneration)
					_generations.Add(heart.Position, id = Guid.NewGuid());
			}
			else {
				bool normalOk = hasGeneration && PotionStorageLedger.IsStoredAt(log.Snapshot, leg.Container, leg.Before,
					heart.Position.X, heart.Position.Y, id, PotionStorageLedger.StorageKind.MagicStorage);
				if (!normalOk) {
					var metas = PotionStorageLedger.CollectWorldEntries(log.Snapshot, leg.Container,
						heart.Position.X, heart.Position.Y, id, PotionStorageLedger.StorageKind.MagicStorage);
					int liveCopies = PotionStorageChest.CountLiveCopiesAnywhere(leg.Container);
					var auth = MagicStorageWithdrawRescue.EvaluateMagicWithdraw(
						leg.Container, leg.Before, owner.PerkCharacter, isMultiplayerServer: true, hasGeneration,
						liveCopies, playerHoldsContainerAnywhere: false, roleOwnsEpoch: false, metas);
					if (auth == MagicStorageWithdrawRescue.WithdrawAuthorization.Denied) {
						Decline(heart, owner, action, hasGeneration ? "source" : "generation");
						return;
					}
					if (!hasGeneration)
						_generations.Add(heart.Position, id = Guid.NewGuid());
					Mod.Logger.Info($"Server rescuing Magic Storage potion {leg.Container:N} via {auth}.");
				}
			}
			var transfer = new PotionStorageLedger(exchange, heart.Position.X, heart.Position.Y, -1, id, roleSlot,
				PotionStorageLedger.StorageKind.MagicStorage);
			Wire.Encode(new Wire.Prepare(transfer.Save()));
			var move = new ServerMove(owner, heart, file, live, network, transfer) { Phase = Phase.Offered };
			if (_serverMoves.TryAdd(action, move)) Advance(move);
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Mod.Logger.Warn("The dedicated Heart action could not verify its native scope.", error);
			Decline(heart, owner, action, "checkpoint");
		}
	}

	private void Decline(TileEntity heart, NetworkPeer owner, Guid action, string reason)
	{
		NetworkPotionStorage.Send(owner, new Wire.Decline(action));
		if (heart != null) _nativeQueue.ResumeBatch(heart, action);
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_declined", new {
			action, reason, X = heart?.Position.X ?? -1, Y = heart?.Position.Y ?? -1,
		});
	}

	private void Advance(ServerMove move)
	{
		if (move.Busy) return;
		switch (move.Phase) {
			case Phase.Offered:
				NetworkPotionStorage.Send(move.Owner, new Wire.Prepare(move.Transfer.Save()));
				break;
			case Phase.PreparingWorld:
				PrepareServerWorldAsync(move);
				break;
			case Phase.WaitingForSaveEnd:
				TryApplyServerHeart(move);
				break;
			case Phase.CommittingWorld:
				CommitServerWorldAsync(move);
				break;
			case Phase.CancelingWorld:
				CancelServerAsync(move);
				break;
		}
	}

	private void ProcessDeferredServerApplies()
	{
		if (NativeGoldSaving.Active) return;
		long now = Environment.TickCount64;
		foreach (var move in _serverMoves.Values) {
			if (move.Busy || now < move.RetryAfter) continue;
			if (move.Phase is Phase.WaitingForSaveEnd or Phase.CommittingWorld or Phase.CancelingWorld)
				Advance(move);
		}
	}

	internal bool HandleServer(NetworkPeer owner, Wire.ServerInput message)
	{
		if (_nativeQueue == null) return false;
		Guid action = message is Wire.Receipt receipt ? receipt.Group : message is Wire.Resume resume ? resume.Group : Guid.Empty;
		if (action == Guid.Empty) return false;
		if (!_serverMoves.TryGetValue(action, out var move)) {
			if (message is Wire.Resume) return RecoverServer(owner, action);
			return false;
		}
		if (move.Transfer.Exchange.Role != owner.PerkCharacter) return true;
		if (!ReferenceEquals(move.Owner, owner)) {
			if (message is not Wire.Resume) return true;
			move.Owner = owner;
		}
		try {
			switch (message) {
				case Wire.Prepared when move.Phase == Phase.Offered:
					move.Phase = Phase.PreparingWorld;
					PrepareServerWorldAsync(move);
					break;
				case Wire.Staged when move.Phase == Phase.CommittingWorld:
					Advance(move);
					break;
				case Wire.Resume:
					Advance(move);
					break;
			}
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			Mod.Logger.Warn("The dedicated Heart still needs its exact role receipt.", error);
		}
		return true;
	}

	private void PrepareServerWorldAsync(ServerMove move)
	{
		if (move.Busy || !Current(move)) return;
		var transfer = move.Transfer;
		var leg = transfer.Exchange.Store ?? transfer.Exchange.Receive;
		if (!Access(move)) {
			move.Phase = Phase.CancelingWorld;
			CancelServerAsync(move);
			return;
		}

		move.Busy = true;
		long session = _leaves.Generation;
		_leaves.RunLeaf<ServerPrepareResult>(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return default;
				var prior = log.Snapshot.Find(leg.Action);
				if (prior != null) {
					if (prior.Stage == Journal.Stage.WorldStorageCommitted) return new(true, true, false);
					if (prior.Stage == Journal.Stage.WorldStorageCanceled) return new(true, false, true);
					if (prior.Stage == Journal.Stage.WorldStoragePrepared && PotionStorageLedger.Read(prior, out _).Same(transfer))
						return new(true, false, false);
					return default;
				}
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, evidence));
				return new(res.State == Journal.ReadState.Valid, false, false);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("The dedicated Heart could not prepare its world journal.", error);
				return default;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Busy = false;
			if (!_leaves.IsCurrent(session) || !_serverMoves.TryGetValue(transfer.Exchange.Action, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result.Ok) {
				RecordServerRetry(move);
				return;
			}
			if (task.Result.AlreadyCommitted) {
				FinishServerOnMain(move);
				return;
			}
			if (task.Result.AlreadyCanceled) {
				AbortServerOnMain(move, "canceled");
				return;
			}
			move.Phase = Phase.WaitingForSaveEnd;
			TryApplyServerHeart(move);
		}), TaskScheduler.Default);
	}

	private void TryApplyServerHeart(ServerMove move)
	{
		if (move.Busy || !Current(move)) return;
		if (NativeGoldSaving.Active) {
			move.Phase = Phase.WaitingForSaveEnd;
			return;
		}
		var transfer = move.Transfer;
		var exchange = transfer.Exchange;
		var leg = exchange.Store ?? exchange.Receive;
		bool after = WorldMatches(move.Heart, leg.Container, exchange.ChestAfter);
		bool before = !after && WorldMatches(move.Heart, leg.Container, exchange.ChestBefore);
		if (!after && !before) {
			move.Phase = Phase.CancelingWorld;
			CancelServerAsync(move);
			return;
		}
		if (!after && !Access(move)) {
			move.Phase = Phase.CancelingWorld;
			CancelServerAsync(move);
			return;
		}

		HoldTopology(move.Heart, transfer);
		if (!after) {
			bool applied = ApplyPrivate(move, () => ApplyHost(move.Heart, Main.player[move.Owner.Guard.Sender], exchange, keepOne: false));
			if (!applied || !WorldMatches(move.Heart, leg.Container, exchange.ChestAfter)) {
				// Only cancel & return flask to client if the Heart is proven untouched at ChestBefore.
				if (WorldMatches(move.Heart, leg.Container, exchange.ChestBefore)) {
					move.Phase = Phase.CancelingWorld;
					CancelServerAsync(move);
				}
				else {
					RecordServerRetry(move);
				}
				return;
			}
		}
		move.Phase = Phase.CommittingWorld;
		CommitServerWorldAsync(move);
	}

	private void CommitServerWorldAsync(ServerMove move)
	{
		if (move.Busy) return;
		var transfer = move.Transfer;
		move.Busy = true;
		long session = _leaves.Generation;
		_leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("The dedicated Heart could not commit its world journal.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Busy = false;
			if (!_leaves.IsCurrent(session) || !_serverMoves.TryGetValue(transfer.Exchange.Action, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				RecordServerRetry(move);
				return;
			}
			move.SaveFailures = 0;
			move.RetryAfter = 0;
			FinishServerOnMain(move);
		}), TaskScheduler.Default);
	}

	private void FinishServerOnMain(ServerMove move)
	{
		var transfer = move.Transfer;
		var exchange = transfer.Exchange;
		var leg = exchange.Store ?? exchange.Receive;
		_topologyPending.Remove(exchange.Action);
		_replication.Clear(exchange.Action, replay: true);
		_serverMoves.TryRemove(exchange.Action, out _);
		NetworkPotionStorage.Send(move.Owner, new Wire.Publish(transfer.Save()));
		if (move.Heart != null) _nativeQueue.ResumeBatch(move.Heart, exchange.Action);
		RuntimeDiagnostics.Observer?.Event("magic_storage_potion_committed", new {
			exchange.Action, leg.Container, leg.Before, leg.After,
			X = move.Heart?.Position.X ?? transfer.X, Y = move.Heart?.Position.Y ?? transfer.Y,
		});
	}

	private void CancelServerAsync(ServerMove move)
	{
		if (move.Busy) return;
		var transfer = move.Transfer;
		move.Busy = true;
		long session = _leaves.Generation;
		_leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log)) return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			move.Busy = false;
			if (!_leaves.IsCurrent(session) || !_serverMoves.TryGetValue(transfer.Exchange.Action, out var actual) || !ReferenceEquals(actual, move))
				return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				RecordServerRetry(move);
				return;
			}
			AbortServerOnMain(move, "canceled");
		}), TaskScheduler.Default);
	}

	private void AbortServerOnMain(ServerMove move, string reason)
	{
		var action = move.Transfer.Exchange.Action;
		_topologyPending.Remove(action);
		_replication.Clear(action, replay: false);
		_serverMoves.TryRemove(action, out _);
		PotionStorageChest.InvalidateReconciled();
		Decline(move.Heart, move.Owner, action, reason);
	}

	private static void RecordServerRetry(ServerMove move)
	{
		move.SaveFailures++;
		move.RetryAfter = Environment.TickCount64 +
			Math.Min(ServerSaveRetryBaseMs << Math.Min(move.SaveFailures - 1, 4), ServerSaveMaxRetryMs);
	}

	private bool ApplyPrivate(ServerMove move, Func<bool> action) =>
		_replication.Apply(move.Transfer, Units(move.Heart).ToArray(), action);

	private bool RecoverServer(NetworkPeer owner, Guid action)
	{
		// Read .world journal FIRST without requiring live Heart or _generations (prevents soft-lock on rolled-back new Heart).
		if (!WorldPotionCustody.TryRead(out _, out var log, bypassCache: true)) return false;
		var record = log.Snapshot.Entries.FirstOrDefault(row => row.Owner == owner.PerkCharacter &&
			row.Stage is Journal.Stage.WorldStoragePrepared or Journal.Stage.WorldStorageCommitted or Journal.Stage.WorldStorageCanceled &&
			row.Active?.GetCompound("transaction").GetCompound("exchange").GetString("action") == action.ToString("N"));
		if (record == null) return false;
		var transfer = PotionStorageLedger.Read(record, out var leg);
		if (transfer.Kind != PotionStorageLedger.StorageKind.MagicStorage) return false;
		if (record.Stage == Journal.Stage.WorldStorageCommitted) {
			NetworkPotionStorage.Send(owner, new Wire.Publish(transfer.Save()));
			return true;
		}
		if (record.Stage == Journal.Stage.WorldStorageCanceled) {
			NetworkPotionStorage.Send(owner, new Wire.Decline(action));
			return true;
		}
		if (Main.ActiveWorldFileData is not { IsCloudSave: false } file || file.UniqueId != transfer.Exchange.World ||
			TWorld.Instance is not { } live)
			return true;

		var point = new Point16(transfer.X, transfer.Y);
		TileEntity heart = TileEntity.ByPosition.TryGetValue(point, out var entity) &&
			_heartType?.IsInstanceOfType(entity) == true ? entity : null;
		bool generationOk = heart != null && (!_generations.TryGetValue(point, out Guid endpoint) || endpoint == transfer.Endpoint);

		if (heart != null && generationOk && Current(file, live, heart)) {
			if (!_generations.ContainsKey(point)) _generations[point] = transfer.Endpoint;
			_nativeQueue.Access(heart, owner, out int network, requireOpen: false);
			var move = new ServerMove(owner, heart, file, live, network, transfer) {
				Phase = Phase.WaitingForSaveEnd,
			};
			if (_serverMoves.TryAdd(action, move)) Advance(move);
			return true;
		}

		// Rolled-back Heart or generation mismatch:
		// Pure Receive with no live copy commits & delivers; Store cancels & returns flask.
		bool commitReceive = transfer.Exchange.Store == null && transfer.Exchange.Receive != null &&
			!PotionStorageChest.HasLiveContainerAnywhere(leg.Container);
		var headlessMove = new ServerMove(owner, null, file, live, -1, transfer) {
			Phase = commitReceive ? Phase.CommittingWorld : Phase.CancelingWorld,
		};
		if (_serverMoves.TryAdd(action, headlessMove)) Advance(headlessMove);
		return true;
	}

	private void ReclaimOffers()
	{
		if (NativeGoldSaving.Active) return;
		foreach (var (action, move) in _serverMoves) {
			if (move.Busy || move.Phase != Phase.Offered) continue;
			if (move.Deadline > Environment.TickCount64 && Access(move)) continue;
			if (!Current(move)) {
				_serverMoves.TryRemove(action, out _);
				continue;
			}
			move.Phase = Phase.CancelingWorld;
			CancelServerAsync(move);
		}
	}
}
