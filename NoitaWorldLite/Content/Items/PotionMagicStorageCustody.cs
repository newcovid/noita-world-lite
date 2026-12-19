using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;
using Reconciler = NoitaWorld.Core.Lite.PotionStorageReconciler;

namespace NoitaWorld.Content.Items;

/// <summary>Bind the original Magic Storage operation to the real role and world custody journal without blocking world saves.</summary>
public sealed partial class PotionMagicStorageCustody : ModSystem
{
	internal const string Generations = "magicStorageGenerations";
	private readonly Dictionary<Point16, Guid> _generations = [];
	private readonly LeafTaskTracker _leaves = new();
	private MethodInfo _getHeart;
	private MethodInfo _getUnits;
	private MethodInfo _getUnitItems;
	private MethodInfo _unitWithdraw;
	private MethodInfo _tryDeposit;
	private MethodInfo _depositItem;
	private MethodInfo _tryWithdraw;
	private PropertyInfo _unitInactive;
	private PropertyInfo _unitCapacity;
	private PropertyInfo _unitNumItems;
	private Action<bool> _setRefresh;
	private MagicStoragePotionQueue _nativeQueue;
	private MagicStoragePotionReplication _replication;
	private Type _heartType;
	private Type _unitType;
	private LocalMove _localMove;
	private bool _recoveryBusy;
	private const uint RecoveryBaseFrames = 60;
	private const uint MaxRecoveryRetryFrames = 1800;
	private Guid _recoveryAction;
	private int _recoveryFailures;
	private uint _nextRecoveryCheck;
	private string _lastRecoveryWarning;

	private readonly record struct WorldReadResult(Journal.Binding Binding, Journal.Result Log, Exception Error);

	private sealed class LocalMove(WorldFileData file, TWorld live, TileEntity heart, PotionStorageLedger transfer, bool keepOne)
	{
		internal readonly WorldFileData File = file;
		internal readonly TWorld Live = live;
		internal readonly TileEntity Heart = heart;
		internal readonly PotionStorageLedger Transfer = transfer;
		internal readonly bool KeepOne = keepOne;
		internal bool WaitingForSaveEnd;
	}

	internal void Bind(Assembly storage)
	{
		Type gui = storage.GetType("MagicStorage.StorageGUI", true);
		Type magicUi = storage.GetType("MagicStorage.Common.Systems.MagicUI", true);
		_heartType = storage.GetType("MagicStorage.Components.TEStorageHeart", true);
		_unitType = storage.GetType("MagicStorage.Components.TEStorageUnit", true);
		_getHeart = Require(gui, "GetHeart");
		_getUnits = Require(_heartType, "GetStorageUnits");
		_getUnitItems = Require(_unitType, "GetItems");
		_unitWithdraw = Require(_unitType, "TryWithdraw", typeof(Item), typeof(bool), typeof(bool));
		_tryDeposit = Require(_heartType, "TryDeposit", typeof(Item), typeof(Player));
		_depositItem = Require(_heartType, "DepositItem", typeof(Item));
		_tryWithdraw = Require(_heartType, "TryWithdraw", typeof(Item), typeof(bool), typeof(Player), typeof(bool));
		_unitInactive = _unitType.GetProperty("Inactive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
		_unitCapacity = _unitType.GetProperty("Capacity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
		_unitNumItems = _unitType.GetProperty("NumItems", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
		_setRefresh = Require(magicUi, "SetRefresh", typeof(bool)).CreateDelegate<Action<bool>>();
		_nativeQueue = new(storage, this);
		_replication = new(storage);
		ModContent.GetInstance<MagicStoragePotionCarrierGuards>().BindPotionTopology(NeedsTopology, RetireHeart);
		PotionStorageChest.BindMagicStorage(new(CollectLiveForReconcile, AdoptReconciledGeneration, MaterializeReconciled, IsServerPeerOrContainerBusy));
	}

	internal void Unbind()
	{
		PotionStorageChest.BindMagicStorage(null);
		ModContent.GetInstance<MagicStoragePotionCarrierGuards>().BindPotionTopology(null, null);
		_replication?.Dispose();
		_replication = null;
		_nativeQueue?.Dispose();
		_nativeQueue = null;
		_getHeart = _getUnits = _getUnitItems = _tryDeposit = _depositItem = _tryWithdraw = _unitWithdraw = null;
		_unitInactive = _unitCapacity = _unitNumItems = null;
		_setRefresh = null;
		_heartType = _unitType = null;
	}

	private static MethodInfo Require(Type type, string method, params Type[] arguments) =>
		type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
			null, arguments, null) ?? throw new MissingMethodException(type.FullName, method);

	public override void OnWorldLoad()
	{
		if (Main.netMode != NetmodeID.MultiplayerClient)
			WorldPotionCustody.EnsureLoaded(Main.ActiveWorldFileData);
	}

	public override void ClearWorld()
	{
		_leaves.AdvanceSession();
		ClearTransfers();
		_generations.Clear();
		_topologyPending.Clear();
		_localMove = null;
		_recoveryBusy = false;
		ResetRecoveryRetry();
	}

	public override void OnWorldUnload()
	{
		_leaves.AdvanceSession();
		_leaves.Drain(TimeSpan.FromSeconds(5));
		PotionStorageRole.DrainInFlight(TimeSpan.FromSeconds(5));
		ClearWorld();
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (NativeGoldSaving.CopySnapshot<PotionMagicStorageCustody>(tag) || _generations.Count == 0) return;
		tag[Generations] = _generations.OrderBy(row => row.Key.Y).ThenBy(row => row.Key.X).Select(row =>
			new TagCompound { ["x"] = (int)row.Key.X, ["y"] = (int)row.Key.Y, ["id"] = row.Value.ToString("N") }).ToList();
	}

	public override void LoadWorldData(TagCompound tag)
	{
		foreach (var row in tag.GetList<TagCompound>(Generations))
			if (Guid.TryParseExact(row.GetString("id"), "N", out Guid id) && id != Guid.Empty)
				_generations.TryAdd(new(row.GetInt("x"), row.GetInt("y")), id);
		RestorePendingTopology();
	}

	private void CollectLiveForReconcile(List<Reconciler.LiveItem> liveItems, Dictionary<int, Action> purgers,
		List<Reconciler.ContainerState> containers, ref int nextToken)
	{
		if (_unitType == null || _heartType == null) return;
		var unitToHeart = new Dictionary<TileEntity, Point16>();
		foreach (var entity in TileEntity.ByPosition.Values) {
			if (!_heartType.IsInstanceOfType(entity)) continue;
			int freeSlots = 0;
			foreach (var unit in Units(entity)) {
				unitToHeart[unit] = entity.Position;
				bool inactive = _unitInactive != null && (bool)_unitInactive.GetValue(unit);
				if (!inactive && _unitCapacity != null && _unitNumItems != null) {
					int cap = (int)_unitCapacity.GetValue(unit);
					int used = (int)_unitNumItems.GetValue(unit);
					if (cap > used) freeSlots += cap - used;
				}
			}
			containers.Add(new(
				Reconciler.ContainerKind.MagicStorage,
				entity.Position.X,
				entity.Position.Y,
				Exists: true,
				SavedEndpoint: _generations.GetValueOrDefault(entity.Position),
				ChestSlotCount: 0,
				ChestSlotOccupied: null,
				MagicFreeSlots: freeSlots));
		}

		// Pass 1 scans ALL TEStorageUnit entities globally (including detached units).
		foreach (var entity in TileEntity.ByPosition.Values) {
			if (entity.GetType() != _unitType) continue;
			bool attached = unitToHeart.TryGetValue(entity, out var hp);
			var heartPos = attached ? hp : entity.Position;
			bool freesCapacity = attached && !(_unitInactive != null && (bool)_unitInactive.GetValue(entity));
			var items = ((IEnumerable<Item>)_getUnitItems.Invoke(entity, null)).ToArray();
			foreach (var item in items) {
				if (item?.ModItem is not NoitaThing { IsPotion: true } potion || potion.ContainerIdentity == Guid.Empty)
					continue;
				int token = nextToken++;
				TileEntity capturedUnit = entity;
				Guid container = potion.ContainerIdentity;
				Guid epoch = potion.OwnershipEpoch;
				liveItems.Add(new(token, container, epoch, Reconciler.ContainerKind.MagicStorage, heartPos.X, heartPos.Y, -1, freesCapacity));
				purgers[token] = () => PurgeUnitItem(capturedUnit, container, epoch);
			}
		}
	}

	private void PurgeUnitItem(TileEntity unit, Guid container, Guid epoch)
	{
		if (!TileEntity.ByPosition.TryGetValue(unit.Position, out var current) || !ReferenceEquals(current, unit))
			return;
		var match = ((IEnumerable<Item>)_getUnitItems.Invoke(unit, null))
			.FirstOrDefault(item => item?.ModItem is NoitaThing { IsPotion: true } potion &&
				potion.ContainerIdentity == container && potion.OwnershipEpoch == epoch);
		if (match == null) return;
		Item exact = match.Clone();
		((NoitaThing)exact.ModItem).StorageSelection = true;
		_unitWithdraw.Invoke(unit, [exact, true, false]);
	}

	private void AdoptReconciledGeneration(int x, int y, Guid endpoint)
	{
		if (endpoint != Guid.Empty)
			_generations.TryAdd(new(x, y), endpoint);
	}

	private bool MaterializeReconciled(int x, int y, TagCompound committedItem)
	{
		if (_depositItem == null || _heartType == null || committedItem == null) return false;
		var point = new Point16(x, y);
		if (!TileEntity.ByPosition.TryGetValue(point, out var heart) || !_heartType.IsInstanceOfType(heart))
			return false;
		Item item = ItemIO.Load(committedItem);
		if (!PotionStorageExchange.IsManaged(item)) return false;
		// Direct DepositItem runs in system context (no player AccessContext), respecting private security networks safely.
		_depositItem.Invoke(heart, [item]);
		if (item.IsAir) {
			if (Main.netMode == NetmodeID.SinglePlayer && ReferenceEquals(_getHeart?.Invoke(null, null), heart))
				_setRefresh?.Invoke(true);
			return true;
		}
		return false;
	}

	public override void PostUpdateEverything()
	{
		if (_nativeQueue == null) return;
		if (Main.netMode != NetmodeID.MultiplayerClient && TWorld.Instance is { } actual)
			PotionStorageChest.EnsureReconciled(actual);

		if (Main.netMode == NetmodeID.Server) {
			ProcessDeferredServerApplies();
			if (Main.GameUpdateCount % 120 == 0) ReclaimOffers();
			return;
		}

		if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu)
			return;

		if (_localMove is { WaitingForSaveEnd: true } deferred && !NativeGoldSaving.Active) {
			deferred.WaitingForSaveEnd = false;
			TryApplyLocalMove(deferred, _leaves.Generation);
			return;
		}

		if (_localMove != null || _recoveryBusy || Main.GameUpdateCount % 60 != 0 ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } live ||
			Main.LocalPlayer.GetModPlayer<PotionStorageRole>() is not { Pending: { } pending, InFlight: false } role ||
			pending.Kind != PotionStorageLedger.StorageKind.MagicStorage || pending.Exchange.World != file.UniqueId)
			return;

		if (pending.Exchange.Action == _recoveryAction && Main.GameUpdateCount < _nextRecoveryCheck) return;
		if (!PotionStorageChest.EnsureReconciled(live)) return;
		BeginLocalRecovery(pending, role);
	}

	private void BeginLocalRecovery(PotionStorageLedger pending, PotionStorageRole role)
	{
		_recoveryBusy = true;
		long session = _leaves.Generation;
		// Always read .world journal FIRST without requiring live Heart or _generations (prevents deadlock when a new Heart rolled back).
		_leaves.RunLeaf<WorldReadResult>(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log, bypassCache: true))
					return default;
				return new(binding, log, null);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				return new(null, null, error);
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || task.Result.Binding == null || task.Result.Log == null) {
				_recoveryBusy = false;
				if (task.IsCompletedSuccessfully && task.Result.Error is { } error)
					LogRecoveryWarning(pending.Exchange.Action, error);
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			var binding = task.Result.Binding;
			var log = task.Result.Log;
			var leg = pending.Exchange.Store ?? pending.Exchange.Receive;
			var saved = log.Snapshot.Find(leg.Action);
			if (saved == null) {
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
				return;
			}
			if (saved.Stage == Journal.Stage.WorldStorageCanceled) {
				FinishLocalRecoveryRole(pending, role, publish: false, session);
				return;
			}
			if (saved.Stage == Journal.Stage.WorldStorageCommitted) {
				FinishLocalRecoveryRole(pending, role, publish: true, session);
				return;
			}
			if (saved.Stage != Journal.Stage.WorldStoragePrepared || !PotionStorageLedger.Read(saved, out _).Same(pending)) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}

			// WorldStoragePrepared: inspect live Heart if present; otherwise resolve safely without soft-locking.
			var point = new Point16(pending.X, pending.Y);
			TileEntity heart = TileEntity.ByPosition.TryGetValue(point, out var entity) &&
				_heartType?.IsInstanceOfType(entity) == true ? entity : null;
			bool generationOk = heart != null && (!_generations.TryGetValue(point, out Guid gen) || gen == pending.Endpoint);

			if (heart != null && generationOk) {
				if (!_generations.ContainsKey(point)) _generations[point] = pending.Endpoint;
				if (WorldMatches(heart, leg.Container, pending.Exchange.ChestAfter)) {
					CommitLocalRecoveryWorld(binding, log, pending, role, session);
					return;
				}
				if (WorldMatches(heart, leg.Container, pending.Exchange.ChestBefore)) {
					if (NativeGoldSaving.Active) {
						_recoveryBusy = false;
						return;
					}
					if (ApplyHost(heart, Main.LocalPlayer, pending.Exchange, keepOne: false) &&
						WorldMatches(heart, leg.Container, pending.Exchange.ChestAfter)) {
						CommitLocalRecoveryWorld(binding, log, pending, role, session);
						return;
					}
					if (!WorldMatches(heart, leg.Container, pending.Exchange.ChestBefore)) {
						_recoveryBusy = false;
						RecordRecoveryFailure(pending.Exchange.Action);
						return;
					}
				}
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
				return;
			}

			// Heart missing or generation mismatched after rollback:
			// For pure Receive (e.g. PendingRecovery or withdrawal from unsaved Heart), commit & deliver; for Store, cancel & return flask.
			if (pending.Exchange.Store == null && pending.Exchange.Receive != null &&
				!PotionStorageChest.HasLiveContainerAnywhere(leg.Container))
				CommitLocalRecoveryWorld(binding, log, pending, role, session);
			else
				CommitLocalRecoveryCancel(binding, log, pending, role, session);
		}), TaskScheduler.Default);
	}

	private void CommitLocalRecoveryWorld(Journal.Binding binding, Journal.Result log, PotionStorageLedger pending,
		PotionStorageRole role, long session)
	{
		_leaves.RunLeaf(() => {
			var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
			var committed = Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
			return committed.State == Journal.ReadState.Valid;
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			_topologyPending.Remove(pending.Exchange.Action);
			FinishLocalRecoveryRole(pending, role, publish: true, session);
		}), TaskScheduler.Default);
	}

	private void CommitLocalRecoveryCancel(Journal.Binding binding, Journal.Result log, PotionStorageLedger pending,
		PotionStorageRole role, long session)
	{
		_leaves.RunLeaf(() => {
			var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
			var canceled = Journal.CommitBatch(binding, log, pending.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence));
			return canceled.State == Journal.ReadState.Valid;
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordRecoveryFailure(pending.Exchange.Action);
				return;
			}
			_topologyPending.Remove(pending.Exchange.Action);
			PotionStorageChest.InvalidateReconciled();
			FinishLocalRecoveryRole(pending, role, publish: false, session);
		}), TaskScheduler.Default);
	}

	private void FinishLocalRecoveryRole(PotionStorageLedger pending, PotionStorageRole role, bool publish, long session)
	{
		Action<PotionStorageRole.Receipt> done = receipt => {
			if (!_leaves.IsCurrent(session)) return;
			_recoveryBusy = false;
			if (receipt != null && !ReferenceEquals(role.Pending, pending)) {
				ResetRecoveryRetry();
				_setRefresh?.Invoke(false);
			}
			else RecordRecoveryFailure(pending.Exchange.Action);
		};
		if (publish) role.PublishAsync(pending, done);
		else role.CancelAsync(pending, done);
	}

	private void LogRecoveryWarning(Guid action, Exception error)
	{
		string warning = $"{action}:{error.GetType().Name}:{error.Message}";
		if (_lastRecoveryWarning != warning) {
			_lastRecoveryWarning = warning;
			Mod.Logger.Warn("The Magic Storage potion still needs its exact recovery receipt.", error);
		}
	}

	private void ResetRecoveryRetry()
	{
		_recoveryAction = Guid.Empty;
		_recoveryFailures = 0;
		_nextRecoveryCheck = 0;
		_lastRecoveryWarning = null;
	}

	private void RecordRecoveryFailure(Guid action)
	{
		bool same = _recoveryAction == action;
		_recoveryFailures = same ? _recoveryFailures + 1 : 1;
		_recoveryAction = action;
		uint delay = Math.Min(RecoveryBaseFrames << Math.Min(_recoveryFailures - 1, 5), MaxRecoveryRetryFrames);
		_nextRecoveryCheck = Main.GameUpdateCount + delay;
	}

	internal bool Deposit(Item source, int roleSlot) =>
		Move(source, roleSlot, store: true, keepOne: false);

	internal Item Withdraw(Item item, bool inventory, bool keepOne)
	{
		var player = Main.LocalPlayer;
		int roleSlot = inventory ? PotionStorageChest.PickupSlot(player, item) : -1;
		if (roleSlot >= 0 || Main.mouseItem.IsAir)
			Move(item, roleSlot, store: false, keepOne);
		// Async withdrawal publishes the bottle to cursor/inventory upon completion, matching multiplayer behavior.
		return new Item();
	}

	private bool Move(Item requested, int roleSlot, bool store, bool keepOne)
	{
		if (_localMove != null || _recoveryBusy || _getHeart?.Invoke(null, null) is not TileEntity heart ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } live ||
			!Current(file, live, heart) || NativeGoldSaving.Active)
			return false;
		if (!PotionStorageChest.EnsureReconciled(live))
			return false;

		Player player = Main.LocalPlayer;
		var role = player.GetModPlayer<PotionStorageRole>();
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (role.Waiting || owner == Guid.Empty)
			return false;
		if (!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(file))
			return false;

		Item carrier = roleSlot < 0 ? Main.mouseItem : player.inventory[roleSlot];
		if (store ? !ReferenceEquals(carrier, requested) : !carrier.IsAir)
			return false;
		var exchange = store
			? PotionStorageExchange.Plan(Guid.NewGuid(), file.UniqueId, owner, new Item(), requested)
			: PotionStorageExchange.Plan(Guid.NewGuid(), file.UniqueId, owner, requested, carrier);
		if (exchange == null) return false;

		var leg = exchange.Store ?? exchange.Receive;
		if (WorldPotionCustody.IsContainerPaused(leg.Container))
			return false;

		var point = heart.Position;
		if (!_generations.TryGetValue(point, out Guid generation)) {
			if (!store) return false;
			_generations.Add(point, generation = Guid.NewGuid());
		}
		var transfer = new PotionStorageLedger(exchange, point.X, point.Y, -1, generation, roleSlot,
			PotionStorageLedger.StorageKind.MagicStorage);

		if (!WorldMatches(heart, leg.Container, exchange.ChestBefore) ||
			!WorldPotionCustody.TryRead(out _, out var log))
			return false;
		if (exchange.Receive != null && !PotionStorageLedger.IsStoredAt(log.Snapshot, leg.Container,
			leg.Before, point.X, point.Y, generation, transfer.Kind))
			return false;

		var move = new LocalMove(file, live, heart, transfer, keepOne);
		_localMove = move;
		HoldTopology(heart, transfer);
		long session = _leaves.Generation;

		role.PrepareAsync(transfer, receipt => {
			if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (receipt == null) {
				FinishLocalMove(move, succeeded: false);
				return;
			}
			CommitLocalWorldPrepared(move, role, session);
		});
		return true;
	}

	private void CommitLocalWorldPrepared(LocalMove move, PotionStorageRole role, long session)
	{
		_leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log))
					return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256);
				var res = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStoragePrepared, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("The Magic Storage potion could not prepare its world custody record.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				CancelLocalMove(move, role, session);
				return;
			}
			TryApplyLocalMove(move, session);
		}), TaskScheduler.Default);
	}

	private void TryApplyLocalMove(LocalMove move, long session)
	{
		if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
		var role = Main.LocalPlayer.GetModPlayer<PotionStorageRole>();
		if (NativeGoldSaving.Active) {
			move.WaitingForSaveEnd = true;
			return;
		}
		var exchange = move.Transfer.Exchange;
		var leg = exchange.Store ?? exchange.Receive;
		if (!Current(move.File, move.Live, move.Heart) ||
			!WorldMatches(move.Heart, leg.Container, exchange.ChestBefore)) {
			CancelLocalMove(move, role, session);
			return;
		}
		bool applied = ApplyHost(move.Heart, Main.LocalPlayer, exchange, move.KeepOne);
		if (!applied || !WorldMatches(move.Heart, leg.Container, exchange.ChestAfter)) {
			// Only cancel & return flask to player when the Heart is proven still untouched at ChestBefore.
			if (Current(move.File, move.Live, move.Heart) && WorldMatches(move.Heart, leg.Container, exchange.ChestBefore))
				CancelLocalMove(move, role, session);
			else
				FinishLocalMove(move, succeeded: false, releaseTopology: false);
			return;
		}

		// Commit WorldStorageCommitted on a pure-I/O leaf task without blocking full world saves.
		_leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log))
					return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var committed = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStorageCommitted, evidence));
				return committed.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("The Magic Storage potion could not commit its world custody record.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				FinishLocalMove(move, succeeded: false, releaseTopology: false);
				return;
			}
			_topologyPending.Remove(exchange.Action);
			_setRefresh?.Invoke(false);
			role.PublishAsync(move.Transfer, receipt => {
				if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
				if (receipt != null) _setRefresh?.Invoke(false);
				FinishLocalMove(move, succeeded: receipt != null);
			});
		}), TaskScheduler.Default);
	}

	private void CancelLocalMove(LocalMove move, PotionStorageRole role, long session)
	{
		// Always commit WorldStorageCanceled before canceling the role so an ambiguous prepared write never orphans WorldStoragePrepared.
		_leaves.RunLeaf(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log))
					return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, move.Transfer.WorldRecords(Journal.Stage.WorldStorageCanceled, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session) || !ReferenceEquals(_localMove, move)) return;
			if (task.IsCompletedSuccessfully && task.Result) {
				_topologyPending.Remove(move.Transfer.Exchange.Action);
				PotionStorageChest.InvalidateReconciled();
				role.CancelAsync(move.Transfer, _ => {
					if (_leaves.IsCurrent(session) && ReferenceEquals(_localMove, move))
						FinishLocalMove(move, succeeded: false);
				});
			}
			else {
				FinishLocalMove(move, succeeded: false, releaseTopology: false);
			}
		}), TaskScheduler.Default);
	}

	private void FinishLocalMove(LocalMove move, bool succeeded, bool releaseTopology = true)
	{
		if (!ReferenceEquals(_localMove, move)) return;
		if (releaseTopology) _topologyPending.Remove(move.Transfer.Exchange.Action);
		_localMove = null;
		CompleteLocalBatchStep(succeeded);
	}

	private bool ApplyHost(TileEntity heart, Player actor, PotionStorageExchange exchange, bool keepOne)
	{
		if (exchange.Store is { } put) {
			Item item = ItemIO.Load(put.CommittedItem);
			_tryDeposit.Invoke(heart, [item, actor]);
			return item.IsAir;
		}
		Item query = ItemIO.Load(exchange.ChestBefore);
		var potion = (NoitaThing)query.ModItem;
		potion.StorageSelection = true;
		try {
			var removed = (Item)_tryWithdraw.Invoke(heart, [query, keepOne, actor, false]);
			return PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(removed)) ==
				PotionStorageLedger.Digest(exchange.ChestBefore);
		}
		finally { potion.StorageSelection = false; }
	}

	private bool WorldMatches(TileEntity heart, Guid container, TagCompound expected)
	{
		var rows = Units(heart).SelectMany(unit => (IEnumerable<Item>)_getUnitItems.Invoke(unit, null))
			.Where(item => item.ModItem is NoitaThing { IsPotion: true } potion && potion.ContainerIdentity == container)
			.Take(2).ToArray();
		return expected == null ? rows.Length == 0 : rows.Length == 1 &&
			PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(rows[0])) == PotionStorageLedger.Digest(expected);
	}

	private IEnumerable<TileEntity> Units(TileEntity heart) =>
		((IEnumerable)_getUnits.Invoke(heart, null)).Cast<TileEntity>().Where(unit => unit.GetType() == _unitType).Distinct();

	private static bool Current(WorldFileData file, TWorld live, TileEntity heart) =>
		ReferenceEquals(Main.ActiveWorldFileData, file) && ReferenceEquals(TWorld.Instance, live) &&
		TileEntity.ByPosition.TryGetValue(heart.Position, out var actual) && ReferenceEquals(actual, heart);
}
