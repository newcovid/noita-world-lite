using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.UI;
using Journal = NoitaWorld.Content.Runtime.PotionCustodyJournal;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Keep the role's real cursor and next receipt out of circulation during a shared operation.</summary>
public sealed class PotionStorageRole : ModPlayer
{
	private sealed record Pair(string Native, string Sidecar, TagCompound Tags);
	private sealed record Projection(PlayerFileData File, PotionStorageLedger Transfer, string Original, TagCompound Item);
	private enum Phase : byte { Preparing = 1, Staged, Publishing, Returning }
	private sealed record Held(PotionStorageLedger Transfer, string NativeBefore, string SidecarBefore, Phase State);
	internal sealed record Receipt(Guid Action, string Native, string Sidecar, string RoleJournal);
	private readonly record struct PrepareCheckResult(Receipt Receipt, bool Ok);
	private readonly record struct WarmReadResult(Journal.Result Log, string Native, string Sidecar);
	private readonly record struct WritePrepareResult(Receipt Receipt, bool DiskWritten);
	private readonly record struct CompleteRoleResult(Receipt Receipt, TagCompound Delivered);

	private static readonly LeafTaskTracker Leaves = new();
	[ThreadStatic] private static Projection _writing;
	private Held _held;
	private TagCompound _unreadable;
	private PotionStorageLedger _pendingStart;
	private TagCompound _escrowedCarrier;
	private bool _pendingLocalRollback;
	private bool _inFlight;

	internal bool Waiting => _held != null || _unreadable != null || _pendingStart != null || _inFlight;
	internal bool HasUnreadableData => _unreadable != null;
	internal bool InFlight => _inFlight;
	internal PotionStorageLedger Pending => _pendingLocalRollback ? null : _held?.Transfer ?? _pendingStart;

	internal static void DrainInFlight(TimeSpan? timeout = null)
	{
		Leaves.AdvanceSession();
		Leaves.Drain(timeout ?? TimeSpan.FromSeconds(5));
		SpellMoveCheckpoint.DrainRoleWrites(timeout ?? TimeSpan.FromSeconds(5));
		if (!Main.dedServ && Main.LocalPlayer is { active: true } local &&
			local.TryGetModPlayer<PotionStorageRole>(out var role))
			role.ResetTransientState();
	}

	private void ResetTransientState()
	{
		_inFlight = false;
		_pendingStart = null;
		_escrowedCarrier = null;
		_pendingLocalRollback = false;
	}

	public override void PostUpdate()
	{
		if (!_pendingLocalRollback || _inFlight || _escrowedCarrier == null || !ReferenceEquals(Player, Main.LocalPlayer))
			return;
		if (TryRestoreEscrowedCarrier(Player, _held?.Transfer.RoleSlot ?? -1, _escrowedCarrier)) {
			_held = null;
			_escrowedCarrier = null;
			_pendingLocalRollback = false;
		}
	}

	private static bool TryRestoreEscrowedCarrier(Player player, int roleSlot, TagCompound escrowed)
	{
		if (escrowed == null) return true;
		if (EnsureCarrierFreeForRestore(player, roleSlot)) {
			Ledger.SetCustodySlot(player, roleSlot, ItemIO.Load(escrowed));
			return true;
		}
		int fallback = Array.FindIndex(player.inventory, 0, PotionStorageCarrier.InventorySlots, item => item.IsAir);
		if (fallback >= 0) {
			Ledger.SetCustodySlot(player, fallback, ItemIO.Load(escrowed));
			return true;
		}
		return false;
	}

	internal bool BlocksVanillaInventoryAction() => _inFlight;

	public override bool ShiftClickSlot(Item[] inventory, int context, int slot) =>
		_inFlight || PotionStorageChest.ShiftClick(Player, inventory, context, slot);

	public override void SaveData(TagCompound tag)
	{
		if (_unreadable != null) {
			foreach (var pair in _unreadable) tag[pair.Key] = pair.Value;
			return;
		}
		if (_held is not { } held) return;
		tag["pending"] = held.Transfer.Save();
		tag["nativeBefore"] = held.NativeBefore;
		tag["sidecarBefore"] = held.SidecarBefore;
		tag["state"] = (byte)held.State;
	}

	public override void LoadData(TagCompound tag)
	{
		_held = null;
		_unreadable = null;
		if (tag.Count > 0) {
			try {
				_held = Decode(tag);
			}
			catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException or IOException or System.Collections.Generic.KeyNotFoundException or InvalidOperationException) {
				_unreadable = tag;
				NoitaWorldMod.Instance?.Logger.Warn("PotionStorageRole: quarantined unreadable saved storage custody record.", ex);
			}
		}
		ResetTransientState();
	}

	internal void PrepareAsync(PotionStorageLedger transfer, Action<Receipt> onComplete)
	{
		if (!TryBinding(transfer, out var file, out var binding) || _inFlight || _pendingStart != null || _unreadable != null) {
			onComplete(null);
			return;
		}
		long session = Leaves.Generation;

		if (_held is { } existing) {
			if (!existing.Transfer.Same(transfer)) {
				onComplete(null);
				return;
			}
			_inFlight = true;
			SpellMoveCheckpoint.RunRoleIoLeaf<PrepareCheckResult>(() => {
				try {
					var log = Journal.Read(binding);
					if (log.State != Journal.ReadState.Valid) return new(null, false);
					var actual = ReadPair(file, existing.Transfer.Exchange.Role);
					if (!MatchesHold(actual.Tags, existing) || ActualCarrier(actual.Tags, existing.Transfer) != null)
						return new(null, false);
					var evidence = new PotionStorageLedger.Evidence(existing.NativeBefore, existing.SidecarBefore, actual.Native, actual.Sidecar);
					var rows = existing.Transfer.RoleRecords(Journal.Stage.RoleStoragePrepared, Journal.Stage.RoleStoragePrepared, evidence);
					var receipt = CommitOrProve(binding, log, existing.Transfer.Exchange.Action, rows, actual.Native, actual.Sidecar);
					return new(receipt, receipt != null);
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not verify its native preparation.", error);
					return new(null, false);
				}
			}).ContinueWith(task => Main.QueueMainThreadAction(() => {
				if (!Leaves.IsCurrent(session)) return;
				_inFlight = false;
				var result = task.IsCompletedSuccessfully ? task.Result : default;
				if (result.Ok && ReferenceEquals(_held, existing)) {
					string cur = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(Carrier(Player, existing.Transfer)));
					if (cur == PotionStorageLedger.Digest(existing.Transfer.Exchange.RoleBefore))
						Ledger.SetCustodySlot(Player, existing.Transfer.RoleSlot, new Item());
					else if (cur != null) {
						onComplete(null);
						return;
					}
				}
				onComplete(result.Receipt);
			}), TaskScheduler.Default);
			return;
		}

		string currentDigest = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(Carrier(Player, transfer)));
		string expectedDigest = PotionStorageLedger.Digest(transfer.Exchange.RoleBefore);
		if (currentDigest != expectedDigest) {
			onComplete(null);
			return;
		}

		bool canInitializeRole = transfer.Exchange.Store == null &&
			!Player.GetModPlayer<PotionRoleCustodyLoad>().HasUnprovedData &&
			!Player.GetModPlayer<PotionThrowRoleEscrow>().HasNativeCustody &&
			Player.GetModPlayer<PotionIncomingRole>().Current == null;

		bool warmHashes = SpellMoveCheckpoint.TryGetCachedRoleHashes(file.Path, out string nativeBefore, out string sidecarBefore);
		if (warmHashes && Journal.TryReadCached(binding, out var cachedLog) && cachedLog.State == Journal.ReadState.Valid) {
			if (transfer.Exchange.Store is { } put && !PotionOutboundRole.OwnsEpoch(cachedLog.Snapshot, put.Container, put.Before)) {
				onComplete(null);
				return;
			}
			BeginWarmPrepare(file, binding, transfer, nativeBefore, sidecarBefore, cachedLog, currentDigest, session, onComplete);
			return;
		}

		// Cold-cache W0: warm role hashes and journal off-thread while leaving carrier intact in inventory (vanilla-save safe).
		_pendingStart = transfer;
		_inFlight = true;
		SpellMoveCheckpoint.RunRoleIoLeaf<WarmReadResult>(() => {
			try {
				var log = Journal.Read(binding, bypassCache: true);
				if (log.State == Journal.ReadState.Missing && canInitializeRole)
					log = Journal.Initialize(binding);
				if (log.State != Journal.ReadState.Valid) return new(log, null, null);
				if (transfer.Exchange.Store is { } put && !PotionOutboundRole.OwnsEpoch(log.Snapshot, put.Container, put.Before))
					return new(log, null, null);
				var pair = ReadPair(file, transfer.Exchange.Role);
				return new(log, pair.Native, pair.Sidecar);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not read its baseline snapshot.", error);
				return default;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			_pendingStart = null;
			_inFlight = false;
			if (!task.IsCompletedSuccessfully || task.Result.Native == null || task.Result.Sidecar == null ||
				task.Result.Log is not { State: Journal.ReadState.Valid } warmLog || _held != null ||
				!TryBinding(transfer, out var currentFile, out var currentBinding) || !ReferenceEquals(currentFile, file)) {
				onComplete(null);
				return;
			}
			string recheck = PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(Carrier(Player, transfer)));
			if (recheck != expectedDigest) {
				onComplete(null);
				return;
			}
			BeginWarmPrepare(currentFile, currentBinding, transfer, task.Result.Native, task.Result.Sidecar,
				warmLog, recheck, session, onComplete);
		}), TaskScheduler.Default);
	}

	private void BeginWarmPrepare(PlayerFileData file, Journal.Binding binding, PotionStorageLedger transfer,
		string nativeBefore, string sidecarBefore, Journal.Result log, string currentDigest, long session, Action<Receipt> onComplete)
	{
		var held = new Held(transfer, nativeBefore, sidecarBefore, Phase.Preparing);
		_held = held;
		_escrowedCarrier = transfer.Exchange.RoleBefore;
		_inFlight = true;

		SpellMoveCheckpoint.CapturedRoleSave captured;
		try {
			if (!CaptureProjection(file, transfer, currentDigest, item: null, out captured)) {
				_held = null;
				_escrowedCarrier = null;
				_inFlight = false;
				onComplete(null);
				return;
			}
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not capture its preparation snapshot.", error);
			_held = null;
			_escrowedCarrier = null;
			_inFlight = false;
			onComplete(null);
			return;
		}

		// Clear live carrier immediately so the player cannot drop/drag/duplicate the in-flight item during the background write.
		if (currentDigest != null)
			Ledger.SetCustodySlot(Player, transfer.RoleSlot, new Item());

		SpellMoveCheckpoint.RunRoleIoLeaf<WritePrepareResult>(() => {
			bool diskWritten = false;
			try {
				SpellMoveCheckpoint.WriteCapturedRole(captured);
				diskWritten = true;
				var actual = ReadPair(file, transfer.Exchange.Role);
				if (!MatchesHold(actual.Tags, held) || ActualCarrier(actual.Tags, transfer) != null)
					return new(null, diskWritten);
				var evidence = new PotionStorageLedger.Evidence(held.NativeBefore, held.SidecarBefore, actual.Native, actual.Sidecar);
				var rows = transfer.RoleRecords(Journal.Stage.RoleStoragePrepared, Journal.Stage.RoleStoragePrepared, evidence);
				var receipt = CommitOrProve(binding, log, transfer.Exchange.Action, rows, actual.Native, actual.Sidecar);
				return new(receipt, diskWritten);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not persist its native preparation.", error);
				return new(null, diskWritten);
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			_inFlight = false;
			var result = task.IsCompletedSuccessfully ? task.Result : default;
			if (result.Receipt != null) {
				_escrowedCarrier = null;
				onComplete(result.Receipt);
				return;
			}
			if (!result.DiskWritten && ReferenceEquals(_held, held)) {
				if (TryRestoreEscrowedCarrier(Player, transfer.RoleSlot, _escrowedCarrier)) {
					_held = null;
					_escrowedCarrier = null;
					_pendingLocalRollback = false;
				}
				else {
					_pendingLocalRollback = true;
				}
			}
			onComplete(null);
		}), TaskScheduler.Default);
	}

	internal void StageIncomingAsync(PotionStorageLedger transfer, Action<Receipt> onComplete)
	{
		if (!TryBinding(transfer, out var file, out var binding) || _inFlight ||
			_held is not { } held || !held.Transfer.Same(transfer) ||
			held.State is Phase.Publishing or Phase.Returning || !Carrier(Player, transfer).IsAir) {
			onComplete(null);
			return;
		}
		long session = Leaves.Generation;
		bool changed = held.State != Phase.Staged;
		var previousHeld = held;
		_held = held = held with { State = Phase.Staged };
		_inFlight = true;

		SpellMoveCheckpoint.CapturedRoleSave captured = null;
		if (changed) {
			try {
				if (!CaptureProjection(file, transfer, expected: null, item: null, out captured)) {
					_held = previousHeld;
					_inFlight = false;
					onComplete(null);
					return;
				}
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not capture its staged snapshot.", error);
				_held = previousHeld;
				_inFlight = false;
				onComplete(null);
				return;
			}
		}

		SpellMoveCheckpoint.RunRoleIoLeaf(() => {
			try {
				if (captured != null) SpellMoveCheckpoint.WriteCapturedRole(captured);
				var log = Journal.Read(binding);
				if (log.State != Journal.ReadState.Valid) return null;
				var actual = ReadPair(file, transfer.Exchange.Role);
				if (!MatchesHold(actual.Tags, held) || ActualCarrier(actual.Tags, transfer) != null)
					return null;
				var evidence = new PotionStorageLedger.Evidence(held.NativeBefore, held.SidecarBefore, actual.Native, actual.Sidecar);
				var rows = transfer.RoleRecords(Journal.Stage.RoleStorageStaged, Journal.Stage.RoleStorageStaged, evidence);
				return CommitOrProve(binding, log, transfer.Exchange.Action, rows, actual.Native, actual.Sidecar);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not verify its native staged receipt.", error);
				return null;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			_inFlight = false;
			onComplete(task.IsCompletedSuccessfully ? task.Result : null);
		}), TaskScheduler.Default);
	}

	internal void PublishAsync(PotionStorageLedger transfer, Action<Receipt> onComplete) =>
		CompleteAsync(transfer, canceled: false, onComplete);

	internal void CancelAsync(PotionStorageLedger transfer, Action<Receipt> onComplete) =>
		CompleteAsync(transfer, canceled: true, onComplete);

	private void CompleteAsync(PotionStorageLedger transfer, bool canceled, Action<Receipt> onComplete)
	{
		if (!TryBinding(transfer, out var file, out var binding) || _inFlight ||
			_held is not { } held || !held.Transfer.Same(transfer)) {
			onComplete(null);
			return;
		}
		long session = Leaves.Generation;

		// Pure-Store publish fast path: carrier was already cleared on disk in Prepare; settle directly in .role journal without another Player save.
		if (!canceled && transfer.Exchange.IsPureStore &&
			!(Carrier(Player, transfer)?.ModItem is NoitaThing { IsPotion: true } sameBottle &&
				sameBottle.ContainerIdentity == transfer.Exchange.Store.Container)) {
			_inFlight = true;
			SpellMoveCheckpoint.RunRoleIoLeaf(() => {
				try {
					var log = Journal.Read(binding);
					if (log.State != Journal.ReadState.Valid) return null;
					string native, sidecar;
					if (!SpellMoveCheckpoint.TryGetCachedRoleHashes(file.Path, out native, out sidecar)) {
						var pair = ReadPair(file, transfer.Exchange.Role);
						(native, sidecar) = (pair.Native, pair.Sidecar);
					}
					var evidence = new PotionStorageLedger.Evidence(held.NativeBefore, held.SidecarBefore, native, sidecar);
					var rows = transfer.RoleRecords(Journal.Stage.RoleStorageSettled, Journal.Stage.RoleStoragePublished, evidence);
					return CommitOrProve(binding, log, transfer.Exchange.Action, rows, native, sidecar);
				}
				catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
					NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not settle its pure-store receipt.", error);
					return null;
				}
			}).ContinueWith(task => Main.QueueMainThreadAction(() => {
				if (!Leaves.IsCurrent(session)) return;
				_inFlight = false;
				var receipt = task.IsCompletedSuccessfully ? task.Result : null;
				if (receipt != null && ReferenceEquals(_held, held)) {
					_held = null;
					_escrowedCarrier = null;
				}
				onComplete(receipt);
			}), TaskScheduler.Default);
			return;
		}

		if (!Carrier(Player, transfer).IsAir && !EnsureCarrierFreeForRestore(Player, transfer.RoleSlot)) {
			onComplete(null);
			return;
		}

		Phase terminal = canceled ? Phase.Returning : Phase.Publishing;
		TagCompound delivered = canceled ? transfer.Exchange.ReturnedRoleItem() : transfer.Exchange.RoleAfter;
		string expectedDigest = PotionStorageLedger.Digest(delivered);
		var previousHeld = held;
		_held = held = held with { State = terminal };
		_inFlight = true;

		SpellMoveCheckpoint.CapturedRoleSave captured;
		try {
			if (!CaptureProjection(file, transfer, expected: null, item: delivered, out captured)) {
				_held = previousHeld;
				_inFlight = false;
				onComplete(null);
				return;
			}
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not capture its terminal snapshot.", error);
			_held = previousHeld;
			_inFlight = false;
			onComplete(null);
			return;
		}

		SpellMoveCheckpoint.RunRoleIoLeaf<CompleteRoleResult>(() => {
			try {
				SpellMoveCheckpoint.WriteCapturedRole(captured);
				var actual = ReadPair(file, transfer.Exchange.Role);
				if (!MatchesHold(actual.Tags, held) ||
					PotionStorageLedger.ItemDigest(ActualCarrier(actual.Tags, transfer)) != expectedDigest)
					return default;

				var log = Journal.Read(binding);
				if (log.State != Journal.ReadState.Valid) return default;
				var evidence = new PotionStorageLedger.Evidence(held.NativeBefore, held.SidecarBefore, actual.Native, actual.Sidecar);
				var rows = CompletedRows(held, evidence);

				// Crash Point 1 recovery: .plr persisted Preparing before RoleStoragePrepared reached .role journal.
				if (canceled && rows.All(row => log.Snapshot.Find(row.Action) == null)) {
					if (transfer.Exchange.Store is { } put && !PotionOutboundRole.OwnsEpoch(log.Snapshot, put.Container, put.Before))
						return default;
					var prepRows = transfer.RoleRecords(Journal.Stage.RoleStoragePrepared, Journal.Stage.RoleStoragePrepared, evidence);
					log = Journal.CommitBatch(binding, log, prepRows);
					if (log.State != Journal.ReadState.Valid) return default;
				}

				var receipt = CommitOrProve(binding, log, transfer.Exchange.Action, rows, actual.Native, actual.Sidecar);
				return new(receipt, receipt != null ? ActualCarrier(actual.Tags, transfer) : null);
			}
			catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
				NoitaWorldMod.Instance.Logger.Warn("The shared potion role could not verify the published receipt.", error);
				return default;
			}
		}).ContinueWith(task => Main.QueueMainThreadAction(() => {
			if (!Leaves.IsCurrent(session)) return;
			_inFlight = false;
			var result = task.IsCompletedSuccessfully ? task.Result : default;
			if (result.Receipt == null) {
				onComplete(null);
				return;
			}
			if (!Carrier(Player, transfer).IsAir && !EnsureCarrierFreeForRestore(Player, transfer.RoleSlot)) {
				onComplete(null);
				return;
			}
			if (canceled && transfer.Exchange.Store is { } put)
				Player.GetModPlayer<PotionRoleCustodyLoad>().ClearSharedProjection(put.Container, transfer.Exchange.ReturnEpoch(put));
			if (!canceled && transfer.Exchange.Receive is { } receive)
				Player.GetModPlayer<PotionRoleCustodyLoad>().ClearSharedProjection(receive.Container, receive.After);
			Ledger.SetCustodySlot(Player, transfer.RoleSlot, result.Delivered != null ? ItemIO.Load(result.Delivered) : new Item());
			_held = null;
			_escrowedCarrier = null;
			onComplete(result.Receipt);
		}), TaskScheduler.Default);
	}

	private static bool EnsureCarrierFreeForRestore(Player player, int roleSlot)
	{
		Item current = PotionStorageCarrier.Read(player, roleSlot);
		if (current == null || current.IsAir) return true;
		if (roleSlot < 0 || PotionStorageExchange.IsManaged(current)) return false;
		int free = Array.FindIndex(player.inventory, 0, PotionStorageCarrier.InventorySlots, item => item.IsAir);
		if (free < 0) return false;
		player.inventory[free] = current;
		Ledger.SetCustodySlot(player, roleSlot, new Item());
		return true;
	}

	private static bool CaptureProjection(PlayerFileData file, PotionStorageLedger transfer, string expected, TagCompound item,
		out SpellMoveCheckpoint.CapturedRoleSave captured)
	{
		var previous = _writing;
		try {
			_writing = new(file, transfer, expected, item);
			return SpellMoveCheckpoint.CapturePotionRole(file, out captured);
		}
		finally { _writing = previous; }
	}

	private static Journal.Entry[] CompletedRows(Held held, PotionStorageLedger.Evidence evidence) =>
		held.State == Phase.Returning
			? held.Transfer.RoleRecords(Journal.Stage.RoleStorageReturned, Journal.Stage.RoleStorageAbandoned, evidence)
			: held.Transfer.RoleRecords(Journal.Stage.RoleStorageSettled, Journal.Stage.RoleStoragePublished, evidence);

	private static Receipt CommitOrProve(Journal.Binding binding, Journal.Result log, Guid action, Journal.Entry[] rows, string native, string sidecar)
	{
		if (rows.All(row => log.Snapshot.Find(row.Action) is { } current && current.Stage == row.Stage &&
			Journal.SameTransaction(current, row)))
			return new(action, native, sidecar, log.Sha256);
		var committed = Journal.CommitBatch(binding, log, rows);
		return committed.State == Journal.ReadState.Valid
			? new(action, native, sidecar, committed.Sha256) : null;
	}

	internal static void AfterNativeLoad(PlayerFileData file, byte[] bytes)
	{
		if (Main.dedServ || file is not { IsCloudSave: false, ServerSideCharacter: false, Player: { loadStatus: 0 } player } ||
			!Path.IsPathFullyQualified(file.Path ?? ""))
			return;
		var role = player.GetModPlayer<PotionStorageRole>();
		if (role._held is not { } held) return;
		bool pureStorePreparing = held.State == Phase.Preparing && held.Transfer.Exchange.IsPureStore;
		if (!pureStorePreparing && held.State is not (Phase.Publishing or Phase.Returning))
			return;
		try {
			var owner = held.Transfer.Exchange.Role;
			if (player.GetModPlayer<PerkCharacterIdentity>().Id != owner)
				return;
			using var stream = new MemoryStream(bytes ?? throw new InvalidDataException("The actual role has no native sidecar."));
			var tags = NaturalPotionDiskReader.ReadCompleteSidecar(stream);
			string expected = pureStorePreparing ? null : ExpectedRoleItem(held);
			if (!MatchesHold(tags, held) || PotionStorageLedger.ItemDigest(ActualCarrier(tags, held.Transfer)) != expected)
				return;
			var log = Journal.Read(PotionIncomingRole.RoleBinding(file, owner), bypassCache: true);
			var terminal = pureStorePreparing
				? held.Transfer.RoleRecords(Journal.Stage.RoleStorageSettled, Journal.Stage.RoleStoragePublished,
					new(held.NativeBefore, held.SidecarBefore))
				: CompletedRows(held, new(held.NativeBefore, held.SidecarBefore));
			if (log.State == Journal.ReadState.Valid && terminal.All(row => log.Snapshot.Find(row.Action) is { } actual &&
				actual.Stage == row.Stage && Journal.SameTransaction(actual, row))) {
				role._held = null;
				return;
			}
			if (!pureStorePreparing)
				PotionRoleCustodyLoad.WithholdNativeCarrier(player, held.Transfer.RoleSlot, expected);
		}
		catch (Exception error) when (NaturalPotionRoleCheckpoint.DiskFailure(error)) {
			if (!pureStorePreparing)
				PotionRoleCustodyLoad.WithholdNativeCarrier(player, held.Transfer.RoleSlot, ExpectedRoleItem(held));
			NoitaWorldMod.Instance.Logger.Warn("The shared potion cursor is still waiting for a verified terminal receipt.", error);
		}
	}

	private static string ExpectedRoleItem(Held held) => PotionStorageLedger.Digest(held.State == Phase.Returning
		? held.Transfer.Exchange.ReturnedRoleItem() : held.Transfer.Exchange.RoleAfter);

	internal static void Serialize(PlayerFileData file, Action original)
	{
		if (_writing is not { } projection || !ReferenceEquals(file, projection.File)) {
			original();
			return;
		}
		if (!ReferenceEquals(file.Player, Main.LocalPlayer) ||
			PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(Carrier(file.Player, projection.Transfer))) != projection.Original)
			throw new InvalidDataException("The original cursor changed before the native role write.");
		Item before = Carrier(file.Player, projection.Transfer);
		int slot = projection.Transfer.RoleSlot;
		Ledger.SetCustodySlot(file.Player, slot, projection.Item == null ? new Item() : ItemIO.Load(projection.Item));
		try { original(); }
		finally { Ledger.SetCustodySlot(file.Player, slot, before); }
	}

	internal static void Project(PlayerFileData file, TagCompound tags)
	{
		if (_writing is not { } current || !ReferenceEquals(file, current.File)) return;
		var role = file.Player.GetModPlayer<PotionStorageRole>();
		if (role._held is not { } held || !held.Transfer.Same(current.Transfer) ||
			NaturalPotionRoleCheckpoint.ReadIdentity(tags) != current.Transfer.Exchange.Role ||
			PotionStorageLedger.Digest(PotionStorageExchange.Snapshot(Carrier(file.Player, current.Transfer))) != PotionStorageLedger.Digest(current.Item))
			throw new InvalidDataException("The host save no longer belongs to the selected role or actual cursor object.");
		string area = PotionStorageCarrier.Area(current.Transfer.RoleSlot);
		int index = PotionStorageCarrier.Index(current.Transfer.RoleSlot);
		var rows = tags.GetList<TagCompound>(area).Where(row => row.GetShort("slot") != index).ToList();
		if (current.Item != null) {
			var copy = ItemIO.Save(ItemIO.Load(current.Item));
			copy["slot"] = (short)index;
			rows.Add(copy);
		}
		tags[area] = rows;
	}

	private static Item Carrier(Player player, PotionStorageLedger transfer) =>
		PotionStorageCarrier.Read(player, transfer.RoleSlot);

	private static TagCompound ActualCarrier(TagCompound tags, PotionStorageLedger transfer)
	{
		int index = PotionStorageCarrier.Index(transfer.RoleSlot);
		var rows = tags.GetList<TagCompound>(PotionStorageCarrier.Area(transfer.RoleSlot)).Where(row => row.GetShort("slot") == index).Take(2).ToArray();
		return rows.Length switch {
			0 => null,
			1 => rows[0],
			_ => throw new InvalidDataException("The native role file has more than one row at the verified carrier address."),
		};
	}

	private static Held Decode(TagCompound tag)
	{
		if (!tag.TryGet("pending", out TagCompound pending)) return null;
		string native = tag.GetString("nativeBefore"), sidecar = tag.GetString("sidecarBefore");
		if (!ValidDigest(native) || !ValidDigest(sidecar) || !tag.TryGet("state", out byte stage) ||
			(Phase)stage is not (Phase.Preparing or Phase.Staged or Phase.Publishing or Phase.Returning))
			throw new InvalidDataException("The held shared action has no verified predecessor files or stage.");
		return new(PotionStorageLedger.Read(pending), native, sidecar, (Phase)stage);
	}

	private static bool MatchesHold(TagCompound tags, Held held)
	{
		var saved = NaturalPotionRoleCheckpoint.FindModRecord(tags, nameof(PotionStorageRole), required: true);
		return Decode(saved) is { } native && native.NativeBefore == held.NativeBefore &&
			native.SidecarBefore == held.SidecarBefore && native.State == held.State && native.Transfer.Same(held.Transfer);
	}

	private static bool ValidDigest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

	private static Pair ReadPair(PlayerFileData file, Guid owner)
	{
		string tplrPath = Path.ChangeExtension(file.Path, ".tplr");
		var (nativeBytes, sidecarBytes) = SpellMoveCheckpoint.ReadRoleLocked(() =>
			(File.ReadAllBytes(file.Path), File.ReadAllBytes(tplrPath)));
		using var sidecar = new MemoryStream(sidecarBytes, writable: false);
		var loaded = NaturalPotionDiskReader.ReadCompleteSidecar(sidecar);
		if (nativeBytes.Length == 0 || NaturalPotionRoleCheckpoint.ReadIdentity(loaded) != owner)
			throw new InvalidDataException("The native player files cannot verify this shared action owner.");
		SpellMoveCheckpoint.RememberFileHash(file.Path, nativeBytes);
		SpellMoveCheckpoint.RememberFileHash(tplrPath, sidecarBytes);
		return new(Convert.ToHexString(SHA256.HashData(nativeBytes)), Convert.ToHexString(SHA256.HashData(sidecarBytes)), loaded);
	}

	private bool TryBinding(PotionStorageLedger transfer, out PlayerFileData file, out Journal.Binding binding)
	{
		file = Main.ActivePlayerFileData;
		binding = null;
		if (!Program.IsMainThread || Main.dedServ || Main.gameMenu || !ReferenceEquals(Player, Main.LocalPlayer) || Player.dead ||
			!SpellMoveCheckpoint.Available(Player) || file is not { IsCloudSave: false, ServerSideCharacter: false } ||
			!Path.IsPathFullyQualified(file.Path ?? "") ||
			(Main.netMode == NetmodeID.MultiplayerClient
				? !NetworkSession.Ready || NetworkSession.Identity.Key.MainWorld != transfer.Exchange.World
				: Main.ActiveWorldFileData?.UniqueId != transfer.Exchange.World) ||
			Player.GetModPlayer<PerkCharacterIdentity>().Id != transfer.Exchange.Role)
			return false;
		binding = PotionIncomingRole.RoleBinding(file, transfer.Exchange.Role);
		return true;
	}
}

/// <summary>Briefly blocks conflicting vanilla slot/drop edits during the ~10-15ms async role I/O leaf window.</summary>
public sealed class PotionStorageRoleInputGuard : ModSystem
{
	public override void Load()
	{
		if (Main.dedServ) return;
		On_ItemSlot.LeftClick_ItemArray_int_int += GuardLeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int += GuardRightClick;
		On_Player.DropSelectedItem += GuardDropSelected;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		PotionStorageRole.DrainInFlight();
		On_ItemSlot.LeftClick_ItemArray_int_int -= GuardLeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int -= GuardRightClick;
		On_Player.DropSelectedItem -= GuardDropSelected;
	}

	private static bool Busy() => !Main.gameMenu && Main.LocalPlayer is { active: true } p &&
		p.TryGetModPlayer<PotionStorageRole>(out var role) && role.BlocksVanillaInventoryAction();

	private static void GuardLeftClick(On_ItemSlot.orig_LeftClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (Busy()) return;
		orig(inv, context, slot);
	}

	private static void GuardRightClick(On_ItemSlot.orig_RightClick_ItemArray_int_int orig, Item[] inv, int context, int slot)
	{
		if (Busy()) return;
		orig(inv, context, slot);
	}

	private static void GuardDropSelected(On_Player.orig_DropSelectedItem orig, Player self)
	{
		if (ReferenceEquals(self, Main.LocalPlayer) && Busy()) return;
		orig(self);
	}
}
