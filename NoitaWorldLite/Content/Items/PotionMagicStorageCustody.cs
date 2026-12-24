using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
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
	[ThreadStatic] private static int _authorizedDepositDepth;
	private Guid _recoveryAction;
	private int _recoveryFailures;
	private uint _nextRecoveryCheck;
	private string _lastRecoveryWarning;
	private TWorld _orphansCheckedWorld;
	private Guid _orphanAction;
	private int _orphanFailures;
	private uint _nextOrphanCheck;
	private readonly HashSet<Guid> _deferredOrphanActions = [];
	private readonly HashSet<string> _warnedWithdrawKeys = [];

	private readonly record struct WorldReadResult(Journal.Binding Binding, Journal.Result Log, Exception Error);
	private readonly record struct OrphanRoleReadResult(bool Ok, MagicStorageWithdrawRescue.RoleActionState State, Exception Error);

	internal bool BlocksDirectDeposit(Item item) =>
		PotionStorageExchange.IsManaged(item) && _authorizedDepositDepth <= 0;

	internal bool BlocksClientDirectTryDeposit(Item item) =>
		Main.netMode == NetmodeID.MultiplayerClient &&
		item?.ModItem is NoitaThing { IsPotion: true } potion &&
		potion.ContainerIdentity != Guid.Empty &&
		potion.StorageAction == Guid.Empty;

	internal static bool PlayerHoldsContainerAnywhere(Player player, Guid container)
	{
		if (player == null || container == Guid.Empty) return false;
		static bool Matches(Item item, Guid id) =>
			item is { IsAir: false, ModItem: NoitaThing { IsPotion: true } p } && p.ContainerIdentity == id;
		static bool AnyIn(Item[] items, Guid id)
		{
			if (items == null) return false;
			for (int i = 0; i < items.Length; i++)
				if (Matches(items[i], id)) return true;
			return false;
		}
		if (ReferenceEquals(player, Main.LocalPlayer)) {
			if (Matches(Main.mouseItem, container) || Matches(Main.guideItem, container) || Matches(Main.reforgeItem, container))
				return true;
		}
		if (Matches(player.trashItem, container) ||
			AnyIn(player.inventory, container) || AnyIn(player.bank?.item, container) ||
			AnyIn(player.bank2?.item, container) || AnyIn(player.bank3?.item, container) ||
			AnyIn(player.bank4?.item, container))
			return true;
		if (player.TryGetModPlayer<PotionThrowRoleEscrow>(out var escrow) &&
			(escrow.Current?.Container == container || escrow.LoadedHold?.Container == container))
			return true;
		if (player.TryGetModPlayer<PotionIncomingRole>(out var incoming) && incoming.Awaiting?.Claim.ContainerKey == container)
			return true;
		return false;
	}

	private void WarnWithdrawBlocked(string key, string message)
	{
		if (_warnedWithdrawKeys.Add(key))
			Mod.Logger.Warn(message);
	}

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
		_orphansCheckedWorld = null;
		_deferredOrphanActions.Clear();
		_warnedWithdrawKeys.Clear();
		ResetRecoveryRetry();
		ResetOrphanRetry();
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
		if (NativeGoldSaving.CopySnapshot<PotionMagicStorageCustody>(tag)) return;
		NativeGoldSaving.Capture(() => {
			if (_generations.Count == 0) return;
			tag[Generations] = _generations.OrderBy(row => row.Key.Y).ThenBy(row => row.Key.X).Select(row =>
				new TagCompound { ["x"] = (int)row.Key.X, ["y"] = (int)row.Key.Y, ["id"] = row.Value.ToString("N") }).ToList();
		});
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
		_authorizedDepositDepth++;
		try { _depositItem.Invoke(heart, [item]); }
		finally { _authorizedDepositDepth--; }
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
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } live)
			return;

		var role = Main.LocalPlayer.GetModPlayer<PotionStorageRole>();
		if (role.InFlight) return;
		if (role.Pending is { } pending) {
			if (pending.Kind != PotionStorageLedger.StorageKind.MagicStorage || pending.Exchange.World != file.UniqueId)
				return;
			if (pending.Exchange.Action == _recoveryAction && Main.GameUpdateCount < _nextRecoveryCheck) return;
			if (!PotionStorageChest.EnsureReconciled(live)) return;
			BeginLocalRecovery(pending, role);
			return;
		}

		if (!role.Waiting && !NativeGoldSaving.Active && !ReferenceEquals(_orphansCheckedWorld, live) &&
			Main.GameUpdateCount >= _nextOrphanCheck && PotionStorageChest.EnsureReconciled(live))
			TryBeginOrphanedPreparedRecovery(file, live, role);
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

	private void ResetOrphanRetry()
	{
		_orphanAction = Guid.Empty;
		_orphanFailures = 0;
		_nextOrphanCheck = 0;
	}

	private void RecordOrphanFailure(Guid action)
	{
		bool same = _orphanAction == action;
		_orphanFailures = same ? _orphanFailures + 1 : 1;
		_orphanAction = action;
		uint delay = Math.Min(RecoveryBaseFrames << Math.Min(_orphanFailures - 1, 5), MaxRecoveryRetryFrames);
		_nextOrphanCheck = Main.GameUpdateCount + delay;
	}

	private void TryBeginOrphanedPreparedRecovery(WorldFileData file, TWorld live, PotionStorageRole role)
	{
		if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || _localMove != null || _recoveryBusy ||
			role.Waiting || NativeGoldSaving.Active)
			return;
		var player = Main.LocalPlayer;
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (owner == Guid.Empty ||
			Main.ActivePlayerFileData is not { IsCloudSave: false, ServerSideCharacter: false } roleFile ||
			!Path.IsPathFullyQualified(roleFile.Path ?? ""))
			return;
		if (!WorldPotionCustody.TryRead(out _, out var worldLog))
			return;

		PotionStorageLedger candidate = null;
		PotionStorageExchange.Leg candidateLeg = null;
		foreach (var row in worldLog.Snapshot.Entries) {
			if (row.Stage != Journal.Stage.WorldStoragePrepared || row.Owner != owner || row.Active == null)
				continue;
			if (WorldPotionCustody.IsContainerPaused(row.Container) || _deferredOrphanActions.Contains(row.Action))
				continue;
			try {
				var transfer = PotionStorageLedger.Read(row, out var leg);
				if (transfer.Kind != PotionStorageLedger.StorageKind.MagicStorage || transfer.Exchange.World != file.UniqueId)
					continue;
				candidate = transfer;
				candidateLeg = leg;
				break;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				WorldPotionCustody.PauseContainer(row.Container);
			}
		}

		if (candidate == null || candidateLeg == null) {
			_orphansCheckedWorld = live;
			ResetOrphanRetry();
			return;
		}

		_recoveryBusy = true;
		long session = _leaves.Generation;
		var roleBinding = PotionIncomingRole.RoleBinding(roleFile, owner);
		SpellMoveCheckpoint.RunRoleIoLeaf<OrphanRoleReadResult>(() => {
			try {
				var roleLog = Journal.Read(roleBinding, bypassCache: true);
				if (roleLog.State == Journal.ReadState.Missing)
					return new(true, MagicStorageWithdrawRescue.RoleActionState.Absent, null);
				if (roleLog.State != Journal.ReadState.Valid || roleLog.Snapshot == null)
					return new(false, MagicStorageWithdrawRescue.RoleActionState.Absent, null);
				var roleRow = roleLog.Snapshot.Find(candidateLeg.Action);
				var state = roleRow?.Stage switch {
					null => MagicStorageWithdrawRescue.RoleActionState.Absent,
					Journal.Stage.RoleStoragePrepared or Journal.Stage.RoleStorageStaged => MagicStorageWithdrawRescue.RoleActionState.PreparedOrStaged,
					Journal.Stage.RoleStoragePublished => MagicStorageWithdrawRescue.RoleActionState.Published,
					Journal.Stage.RoleStorageSettled => MagicStorageWithdrawRescue.RoleActionState.Settled,
					Journal.Stage.RoleStorageReturned or Journal.Stage.RoleStorageAbandoned => MagicStorageWithdrawRescue.RoleActionState.ReturnedOrAbandoned,
					_ => MagicStorageWithdrawRescue.RoleActionState.Absent,
				};
				return new(true, state, null);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				return new(false, MagicStorageWithdrawRescue.RoleActionState.Absent, error);
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result.Ok || _localMove != null || role.Waiting ||
				NativeGoldSaving.Active || !ReferenceEquals(Main.ActiveWorldFileData, file) || !ReferenceEquals(TWorld.Instance, live)) {
				_recoveryBusy = false;
				if (task.IsCompletedSuccessfully && task.Result.Error is { } error)
					LogRecoveryWarning(candidate.Exchange.Action, error);
				RecordOrphanFailure(candidate.Exchange.Action);
				return;
			}

			var point = new Point16(candidate.X, candidate.Y);
			TileEntity heart = TileEntity.ByPosition.TryGetValue(point, out var entity) &&
				_heartType?.IsInstanceOfType(entity) == true ? entity : null;
			bool heartMatchesBefore = heart != null && WorldMatches(heart, candidateLeg.Container, candidate.Exchange.ChestBefore);
			bool heartMatchesAfter = heart != null && WorldMatches(heart, candidateLeg.Container, candidate.Exchange.ChestAfter);
			bool hasLiveAnywhere = PotionStorageChest.HasLiveContainerAnywhere(candidateLeg.Container);

			var decision = MagicStorageWithdrawRescue.EvaluateOrphanedPrepared(
				isStore: candidate.Exchange.Store != null,
				isReceive: candidate.Exchange.Receive != null,
				heartMatchesBefore,
				heartMatchesAfter,
				hasLiveAnywhere,
				task.Result.State);

			switch (decision) {
				case MagicStorageWithdrawRescue.OrphanedPreparedAction.PauseContainer:
					WorldPotionCustody.PauseContainer(candidateLeg.Container);
					_recoveryBusy = false;
					RecordOrphanFailure(candidate.Exchange.Action);
					return;
				case MagicStorageWithdrawRescue.OrphanedPreparedAction.Wait:
					_deferredOrphanActions.Add(candidateLeg.Action);
					_recoveryBusy = false;
					RecordOrphanFailure(candidate.Exchange.Action);
					return;
				case MagicStorageWithdrawRescue.OrphanedPreparedAction.CommitWorld:
					ResolveOrphanedPreparedWorldAsync(live, candidate, candidateLeg, commit: true, session);
					return;
				case MagicStorageWithdrawRescue.OrphanedPreparedAction.CancelWorld:
					ResolveOrphanedPreparedWorldAsync(live, candidate, candidateLeg, commit: false, session);
					return;
				case MagicStorageWithdrawRescue.OrphanedPreparedAction.CancelWorldAndAbandonRole:
					// Abandon .role FIRST so a transient .role I/O failure keeps WorldStoragePrepared intact for automatic retry.
					AbandonOrphanedRoleThenCancelWorldAsync(live, candidate, candidateLeg, roleBinding, session);
					return;
			}
		}), TaskScheduler.Default);
	}

	private void AbandonOrphanedRoleThenCancelWorldAsync(TWorld live, PotionStorageLedger transfer, PotionStorageExchange.Leg leg,
		Journal.Binding roleBinding, long session)
	{
		SpellMoveCheckpoint.RunRoleIoLeaf<bool>(() => {
			try {
				var roleLog = Journal.Read(roleBinding, bypassCache: true);
				if (roleLog.State == Journal.ReadState.Missing) return true;
				if (roleLog.State != Journal.ReadState.Valid || roleLog.Snapshot == null) return false;
				var existing = roleLog.Snapshot.Find(leg.Action);
				if (existing == null || existing.Stage is Journal.Stage.RoleStorageAbandoned or Journal.Stage.RoleStorageReturned)
					return true;
				if (existing.Stage is not (Journal.Stage.RoleStoragePrepared or Journal.Stage.RoleStorageStaged))
					return false;
				var evidence = PotionStorageLedger.JournalEvidence(roleLog.Sha256, roleLog.Sha256);
				var rows = transfer.RoleRecords(Journal.Stage.RoleStorageReturned, Journal.Stage.RoleStorageAbandoned, evidence);
				return Journal.CommitBatch(roleBinding, roleLog, rows).State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("Could not abandon an orphaned Magic Storage role preparation.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordOrphanFailure(transfer.Exchange.Action);
				return;
			}
			ResolveOrphanedPreparedWorldAsync(live, transfer, leg, commit: false, session);
		}), TaskScheduler.Default);
	}

	private void ResolveOrphanedPreparedWorldAsync(TWorld live, PotionStorageLedger transfer, PotionStorageExchange.Leg leg,
		bool commit, long session)
	{
		_leaves.RunLeaf<bool>(() => {
			try {
				if (!WorldPotionCustody.TryRead(out var binding, out var log, bypassCache: true))
					return false;
				var saved = log.Snapshot.Find(leg.Action);
				if (saved == null) return !commit;
				var targetStage = commit ? Journal.Stage.WorldStorageCommitted : Journal.Stage.WorldStorageCanceled;
				if (saved.Stage == targetStage) return true;
				if (saved.Stage != Journal.Stage.WorldStoragePrepared || !PotionStorageLedger.Read(saved, out _).Same(transfer))
					return false;
				var evidence = PotionStorageLedger.JournalEvidence(log.Sha256, log.Sha256);
				var res = Journal.CommitBatch(binding, log, transfer.WorldRecords(targetStage, evidence));
				return res.State == Journal.ReadState.Valid;
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				Mod.Logger.Warn("Could not resolve an orphaned Magic Storage prepared custody record.", error);
				return false;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!_leaves.IsCurrent(session)) return;
			if (!task.IsCompletedSuccessfully || !task.Result) {
				_recoveryBusy = false;
				RecordOrphanFailure(transfer.Exchange.Action);
				return;
			}
			FinishOrphanedPrepared(live, transfer, commit);
		}), TaskScheduler.Default);
	}

	private void FinishOrphanedPrepared(TWorld live, PotionStorageLedger transfer, bool commit)
	{
		_topologyPending.Remove(transfer.Exchange.Action);
		PotionStorageChest.InvalidateReconciled();
		if (ReferenceEquals(TWorld.Instance, live) && !NativeGoldSaving.Active)
			PotionStorageChest.EnsureReconciled(live);
		_setRefresh?.Invoke(false);
		_recoveryBusy = false;
		ResetOrphanRetry();
		Mod.Logger.Info($"Resolved orphaned Magic Storage custody record {transfer.Exchange.Action:N} ({(commit ? "committed" : "canceled")}).");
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
			TWorld.Instance is not { } live || NativeGoldSaving.Active)
			return false;
		if (Main.ActiveWorldFileData is not { IsCloudSave: false } file) {
			if (!store && Main.ActiveWorldFileData is { IsCloudSave: true })
				WarnWithdrawBlocked("cloud-save", "Managed potion withdrawal from Magic Storage is unavailable while the world is on Steam Cloud.");
			return false;
		}
		if (!Current(file, live, heart))
			return false;
		if (!PotionStorageChest.EnsureReconciled(live)) {
			if (!store && WorldPotionCustody.Paused)
				WarnWithdrawBlocked("world-paused", "Managed potion withdrawal from Magic Storage is paused because world potion custody is unavailable.");
			return false;
		}

		Player player = Main.LocalPlayer;
		var role = player.GetModPlayer<PotionStorageRole>();
		Guid owner = player.GetModPlayer<PerkCharacterIdentity>().Id;
		if (role.Waiting || owner == Guid.Empty) {
			if (!store && role.Waiting) {
				if (role.Pending is { } pending && pending.Exchange.World != file.UniqueId)
					WarnWithdrawBlocked($"role-waiting-other-world:{pending.Exchange.World:N}",
						"Managed potion withdrawal is blocked by an unfinished custody transfer from another world.");
				else if (!role.InFlight)
					WarnWithdrawBlocked($"role-waiting:{role.Pending?.Exchange.Action:N}",
						"Managed potion withdrawal is waiting for an unfinished character custody transfer.");
			}
			return false;
		}
		if (!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(file)) {
			if (!store)
				WarnWithdrawBlocked("world-unreadable", "Managed potion withdrawal from Magic Storage is paused because the world custody journal is unavailable.");
			return false;
		}

		Item carrier = roleSlot < 0 ? Main.mouseItem : player.inventory[roleSlot];
		if (store ? !ReferenceEquals(carrier, requested) : !carrier.IsAir)
			return false;
		var exchange = store
			? PotionStorageExchange.Plan(Guid.NewGuid(), file.UniqueId, owner, new Item(), requested)
			: PotionStorageExchange.Plan(Guid.NewGuid(), file.UniqueId, owner, requested, carrier);
		if (exchange == null) return false;

		var leg = exchange.Store ?? exchange.Receive;
		if (WorldPotionCustody.IsContainerPaused(leg.Container)) {
			if (!store)
				WarnWithdrawBlocked($"container-paused:{leg.Container:N}",
					$"Managed potion {leg.Container:N} is paused in custody reconciliation and cannot be withdrawn.");
			return false;
		}
		if (!store && PlayerHoldsContainerAnywhere(player, leg.Container)) {
			WarnWithdrawBlocked($"player-holds-copy:{leg.Container:N}",
				$"Managed potion {leg.Container:N} cannot be withdrawn while the character already holds a copy.");
			return false;
		}

		var point = heart.Position;
		if (!WorldMatches(heart, leg.Container, exchange.ChestBefore) ||
			!WorldPotionCustody.TryRead(out _, out var log))
			return false;

		bool hasGeneration = _generations.TryGetValue(point, out Guid generation);
		if (store) {
			if (!hasGeneration)
				_generations.Add(point, generation = Guid.NewGuid());
		}
		else {
			bool normalOk = hasGeneration && PotionStorageLedger.IsStoredAt(log.Snapshot, leg.Container,
				leg.Before, point.X, point.Y, generation, PotionStorageLedger.StorageKind.MagicStorage);
			if (!normalOk) {
				var metas = PotionStorageLedger.CollectWorldEntries(log.Snapshot, leg.Container, point.X, point.Y,
					generation, PotionStorageLedger.StorageKind.MagicStorage);
				int liveCopies = PotionStorageChest.CountLiveCopiesAnywhere(leg.Container);
				bool roleOwns = false;
				if (liveCopies == 1 && !player.GetModPlayer<PotionRoleCustodyLoad>().HasUnprovedData &&
					Main.ActivePlayerFileData is { IsCloudSave: false, ServerSideCharacter: false } roleFile &&
					Path.IsPathFullyQualified(roleFile.Path ?? "")) {
					var roleRead = Journal.Read(PotionIncomingRole.RoleBinding(roleFile, owner));
					roleOwns = roleRead.State == Journal.ReadState.Valid &&
						PotionOutboundRole.OwnsEpoch(roleRead.Snapshot, leg.Container, leg.Before);
				}
				var auth = MagicStorageWithdrawRescue.EvaluateMagicWithdraw(
					leg.Container, leg.Before, owner, isMultiplayerServer: false, hasGeneration,
					liveCopies, playerHoldsContainerAnywhere: false, roleOwns, metas);
				if (auth == MagicStorageWithdrawRescue.WithdrawAuthorization.Denied) {
					if (metas.Any(m => m.IsWorldStoragePrepared && m.Owner == owner)) {
						foreach (var m in metas)
							if (m.IsWorldStoragePrepared && m.Owner == owner)
								_deferredOrphanActions.Remove(m.Action);
						_orphansCheckedWorld = null;
						ResetOrphanRetry();
						TryBeginOrphanedPreparedRecovery(file, live, role);
					}
					WarnWithdrawBlocked($"withdraw-denied:{leg.Container:N}:{leg.Before:N}",
						$"Managed potion {leg.Container:N} could not be withdrawn from Magic Storage (missing or conflicting custody record).");
					return false;
				}
				if (!hasGeneration)
					_generations.Add(point, generation = Guid.NewGuid());
				Mod.Logger.Info($"Rescuing Magic Storage potion {leg.Container:N} via {auth}.");
			}
		}

		var transfer = new PotionStorageLedger(exchange, point.X, point.Y, -1, generation, roleSlot,
			PotionStorageLedger.StorageKind.MagicStorage);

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
			_authorizedDepositDepth++;
			try { _tryDeposit.Invoke(heart, [item, actor]); }
			finally { _authorizedDepositDepth--; }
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
