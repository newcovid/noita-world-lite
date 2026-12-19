#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NoitaWorld.Core.Lite;

/// <summary>Classifies a shared-storage exchange for fast journal-authoritative custody vs ordinary-companion checkpoints.</summary>
public static class PotionStorageClassification
{
	/// <summary>True only when depositing a managed flask into an empty storage target with no item returning to the role.</summary>
	public static bool IsPureStore(bool hasStore, bool hasReceive, bool hasChestBefore) =>
		hasStore && !hasReceive && !hasChestBefore;

	/// <summary>True when either side of a chest swap involves a non-managed ordinary Terraria item.</summary>
	public static bool HasOrdinaryCompanion(bool hasStore, bool hasReceive, bool hasChestBefore, bool hasRoleBefore) =>
		(!hasStore && hasRoleBefore) || (!hasReceive && hasChestBefore);
}

/// <summary>Safe compaction predicates for custody journals (preserving cross-owner recovery and cancellation records).</summary>
public static class PotionJournalCompaction
{
	public readonly record struct EntryMeta(Guid Action, Guid Owner, Guid Container, Guid BeforeEpoch, Guid AfterEpoch,
		bool IsWorldCommitted, bool IsWorldCanceled, bool IsRoleTerminalStorage);

	/// <summary>
	/// Returns world entry actions whose Active payload can safely be stripped.
	/// A committed world storage record is compacted ONLY when a later committed world storage record for the same
	/// container consumes its AfterEpoch under the SAME owner (proving that owner already cleared its single pending hold).
	/// WorldStorageCanceled records are never compacted or evicted.
	/// </summary>
	public static HashSet<Guid> ComputeCompactedWorldActions(IReadOnlyList<EntryMeta> entries)
	{
		var consumedBySameOwner = new HashSet<(Guid Container, Guid Epoch, Guid Owner)>();
		for (int i = 0; i < entries.Count; i++) {
			var e = entries[i];
			if (e.IsWorldCommitted)
				consumedBySameOwner.Add((e.Container, e.BeforeEpoch, e.Owner));
		}

		var compactable = new HashSet<Guid>();
		for (int i = 0; i < entries.Count; i++) {
			var e = entries[i];
			if (e.IsWorldCommitted && !e.IsWorldCanceled &&
				consumedBySameOwner.Contains((e.Container, e.AfterEpoch, e.Owner)))
				compactable.Add(e.Action);
		}
		return compactable;
	}

	public static bool CanStripRoleActive(EntryMeta entry) => entry.IsRoleTerminalStorage;
}

/// <summary>
/// Pure two-pass causal world storage reconciliation planner across vanilla chests and Magic Storage units.
/// Immune to random-GUID ordering of journal entries by resolving the linear epoch chain per ContainerIdentity.
/// </summary>
public static class PotionStorageReconciler
{
	public enum ContainerKind : byte { NativeChest = 1, MagicStorage = 2 }

	public readonly record struct JournalRecord(
		Guid Action,
		Guid Owner,
		Guid Container,
		Guid BeforeEpoch,
		Guid AfterEpoch,
		bool IsCommitted,
		bool IsPrepared,
		bool IsStore,
		bool IsReceive,
		ContainerKind Kind,
		int X,
		int Y,
		int Slot,
		Guid Endpoint,
		bool HasPayload);

	public readonly record struct LiveItem(
		int Token,
		Guid Container,
		Guid Epoch,
		ContainerKind Kind,
		int X,
		int Y,
		int Slot,
		bool FreesCapacity = true);

	public readonly record struct ContainerState(
		ContainerKind Kind,
		int X,
		int Y,
		bool Exists,
		Guid SavedEndpoint,
		int ChestSlotCount,
		bool[]? ChestSlotOccupied,
		int MagicFreeSlots);

	public readonly record struct PurgeAction(LiveItem Item, bool DuplicateExact);

	public readonly record struct MaterializeAction(
		JournalRecord Record,
		int TargetSlot,
		bool AdoptEndpointGeneration);

	public readonly record struct AdoptGenerationAction(ContainerKind Kind, int X, int Y, Guid Endpoint);

	public sealed record PlanResult(
		IReadOnlyList<PurgeAction> Purges,
		IReadOnlyList<MaterializeAction> Materializations,
		IReadOnlyList<JournalRecord> PendingRecoveries,
		IReadOnlyList<AdoptGenerationAction> AdoptedGenerations,
		IReadOnlySet<Guid> PausedContainers);

	public static PlanResult Plan(
		IReadOnlyList<JournalRecord> records,
		IReadOnlyList<LiveItem> liveItems,
		IReadOnlyList<ContainerState> containers)
	{
		var committedConsumed = new HashSet<(Guid Container, Guid Epoch)>();
		var preparedEpochs = new HashSet<(Guid Container, Guid Epoch)>();
		var activeStoresByContainer = new Dictionary<Guid, List<JournalRecord>>();

		for (int i = 0; i < records.Count; i++) {
			var r = records[i];
			if (r.IsCommitted) {
				committedConsumed.Add((r.Container, r.BeforeEpoch));
			}
			else if (r.IsPrepared) {
				preparedEpochs.Add((r.Container, r.BeforeEpoch));
				preparedEpochs.Add((r.Container, r.AfterEpoch));
			}
		}

		for (int i = 0; i < records.Count; i++) {
			var r = records[i];
			if (!r.IsCommitted || !r.IsStore) continue;
			var key = (r.Container, r.AfterEpoch);
			if (committedConsumed.Contains(key) || preparedEpochs.Contains(key)) continue;
			if (!activeStoresByContainer.TryGetValue(r.Container, out var list))
				activeStoresByContainer[r.Container] = list = [];
			list.Add(r);
		}

		var paused = new HashSet<Guid>();
		var activeStored = new Dictionary<Guid, JournalRecord>();
		foreach (var (container, list) in activeStoresByContainer) {
			if (list.Count == 1) activeStored[container] = list[0];
			else paused.Add(container);
		}

		// Mutable slot occupancy map cloned from snapshots so Pass 1 purges immediately free slots for Pass 2 swaps.
		var containerMap = new Dictionary<(ContainerKind Kind, int X, int Y), ContainerMutable>();
		for (int i = 0; i < containers.Count; i++) {
			var c = containers[i];
			bool[]? occupied = c.ChestSlotOccupied != null ? (bool[])c.ChestSlotOccupied.Clone() : null;
			containerMap[(c.Kind, c.X, c.Y)] = new ContainerMutable(c, occupied);
		}

		// PASS 1: Purge every live managed item whose epoch was consumed by a committed transaction
		// (unless protected by an active WorldStoragePrepared), and deduplicate exact copies.
		var purges = new List<PurgeAction>();
		var survivingByContainer = new Dictionary<Guid, List<LiveItem>>();
		var seenExact = new HashSet<(Guid Container, Guid Epoch)>();

		for (int i = 0; i < liveItems.Count; i++) {
			var live = liveItems[i];
			var key = (live.Container, live.Epoch);
			bool inPrepared = preparedEpochs.Contains(key);
			if (!inPrepared && committedConsumed.Contains(key)) {
				purges.Add(new(live, DuplicateExact: false));
				FreeSlotIfContainer(containerMap, live);
				continue;
			}
			if (!inPrepared && !seenExact.Add(key)) {
				purges.Add(new(live, DuplicateExact: true));
				FreeSlotIfContainer(containerMap, live);
				continue;
			}
			if (!survivingByContainer.TryGetValue(live.Container, out var list))
				survivingByContainer[live.Container] = list = [];
			list.Add(live);
		}

		// PASS 2: Materialize missing active stored potions in deterministic Container GUID order.
		var materializations = new List<MaterializeAction>();
		var pendingRecoveries = new List<JournalRecord>();
		var adoptedGenerations = new List<AdoptGenerationAction>();
		var adoptedKeys = new HashSet<(ContainerKind Kind, int X, int Y)>();

		foreach (var container in activeStored.Keys.OrderBy(id => id)) {
			var rec = activeStored[container];
			if (paused.Contains(container)) continue;

			if (survivingByContainer.TryGetValue(container, out var present) && present.Count > 0) {
				LiveItem? exact = null;
				bool conflictingEpoch = false;
				for (int i = 0; i < present.Count; i++) {
					if (present[i].Epoch == rec.AfterEpoch) exact = present[i];
					else if (!preparedEpochs.Contains((container, present[i].Epoch))) conflictingEpoch = true;
				}
				if (exact is { } matched && !conflictingEpoch) {
					// Already materialized in the world (possibly moved by SortChest or Magic Storage compaction).
					if (containerMap.TryGetValue((rec.Kind, rec.X, rec.Y), out var existing) && existing.State.Exists &&
						existing.AdoptedEndpoint == Guid.Empty && rec.Endpoint != Guid.Empty &&
						matched.Kind == rec.Kind && matched.X == rec.X && matched.Y == rec.Y &&
						adoptedKeys.Add((rec.Kind, rec.X, rec.Y))) {
						existing.AdoptedEndpoint = rec.Endpoint;
						adoptedGenerations.Add(new(rec.Kind, rec.X, rec.Y, rec.Endpoint));
					}
					continue;
				}
				// Conflicting epoch exists in the world — pause container instead of creating a duplicate.
				paused.Add(container);
				continue;
			}

			if (!rec.HasPayload) {
				paused.Add(container);
				continue;
			}

			if (!containerMap.TryGetValue((rec.Kind, rec.X, rec.Y), out var target) || !target.State.Exists) {
				pendingRecoveries.Add(rec);
				continue;
			}

			bool generationMatches = target.AdoptedEndpoint == rec.Endpoint;
			bool canAdopt = target.AdoptedEndpoint == Guid.Empty && rec.Endpoint != Guid.Empty;
			if (!generationMatches && !canAdopt) {
				pendingRecoveries.Add(rec);
				continue;
			}

			if (rec.Kind == ContainerKind.MagicStorage) {
				if (target.MagicFreeSlots <= 0) {
					pendingRecoveries.Add(rec);
					continue;
				}
				target.MagicFreeSlots--;
				bool adopt = canAdopt && adoptedKeys.Add((rec.Kind, rec.X, rec.Y));
				if (canAdopt) target.AdoptedEndpoint = rec.Endpoint;
				if (adopt) adoptedGenerations.Add(new(rec.Kind, rec.X, rec.Y, rec.Endpoint));
				materializations.Add(new(rec, TargetSlot: -1, AdoptEndpointGeneration: canAdopt));
			}
			else {
				int chosen = PickChestSlot(target, rec.Slot);
				if (chosen < 0) {
					pendingRecoveries.Add(rec);
					continue;
				}
				target.Occupied![chosen] = true;
				bool adopt = canAdopt && adoptedKeys.Add((rec.Kind, rec.X, rec.Y));
				if (canAdopt) target.AdoptedEndpoint = rec.Endpoint;
				if (adopt) adoptedGenerations.Add(new(rec.Kind, rec.X, rec.Y, rec.Endpoint));
				materializations.Add(new(rec, TargetSlot: chosen, AdoptEndpointGeneration: canAdopt));
			}
		}

		return new(purges, materializations, pendingRecoveries, adoptedGenerations, paused);
	}

	private sealed class ContainerMutable(ContainerState state, bool[]? occupied)
	{
		internal readonly ContainerState State = state;
		internal readonly bool[]? Occupied = occupied;
		internal Guid AdoptedEndpoint = state.SavedEndpoint;
		internal int MagicFreeSlots = Math.Max(0, state.MagicFreeSlots);
	}

	private static void FreeSlotIfContainer(Dictionary<(ContainerKind Kind, int X, int Y), ContainerMutable> map, LiveItem item)
	{
		if (!item.FreesCapacity || !map.TryGetValue((item.Kind, item.X, item.Y), out var c)) return;
		if (item.Kind == ContainerKind.NativeChest) {
			if (c.Occupied != null && (uint)item.Slot < (uint)c.Occupied.Length)
				c.Occupied[item.Slot] = false;
		}
		else {
			c.MagicFreeSlots++;
		}
	}

	private static int PickChestSlot(ContainerMutable target, int preferred)
	{
		if (target.Occupied == null) return -1;
		if ((uint)preferred < (uint)target.Occupied.Length && !target.Occupied[preferred])
			return preferred;
		for (int i = 0; i < target.Occupied.Length; i++)
			if (!target.Occupied[i]) return i;
		return -1;
	}
}

/// <summary>Sequential async batch queue for singleplayer Deposit All / Quick Stack managed flasks.</summary>
public sealed class SequentialBatchQueue<T>
{
	private readonly Queue<T> _pending = new();
	private bool _active;

	public int Count => _pending.Count;
	public bool Active => _active;

	public void Enqueue(T item) => _pending.Enqueue(item);

	public bool TryBeginNext(out T next)
	{
		if (_active || !_pending.TryDequeue(out next!)) {
			next = default!;
			return false;
		}
		_active = true;
		return true;
	}

	public void CompleteCurrent() => _active = false;

	public void Clear()
	{
		_pending.Clear();
		_active = false;
	}
}

/// <summary>
/// Tracks pure-I/O leaf background tasks with a monotonic session generation for deadlock-free OnWorldUnload draining.
/// Tracked tasks must perform pure I/O and never synchronously wait on the main thread.
/// </summary>
public sealed class LeafTaskTracker
{
	private readonly object _gate = new();
	private readonly HashSet<Task> _active = [];
	private long _generation = 1;

	public long Generation => Volatile.Read(ref _generation);

	public bool IsCurrent(long generation) => Volatile.Read(ref _generation) == generation;

	public int ActiveCount
	{
		get { lock (_gate) return _active.Count; }
	}

	public long AdvanceSession() => Interlocked.Increment(ref _generation);

	public Task RunLeaf(Action work)
	{
		Task task = Task.Run(work);
		Track(task);
		return task;
	}

	public Task<T> RunLeaf<T>(Func<T> work)
	{
		Task<T> task = Task.Run(work);
		Track(task);
		return task;
	}

	public void Track(Task task)
	{
		if (task.IsCompleted) return;
		lock (_gate) _active.Add(task);
		_ = task.ContinueWith(static (completed, state) => {
			var self = (LeafTaskTracker)state!;
			lock (self._gate) self._active.Remove(completed);
		}, this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
	}

	public bool Drain(TimeSpan timeout)
	{
		long deadline = Environment.TickCount64 + (long)Math.Max(1, timeout.TotalMilliseconds);
		while (true) {
			Task[] snapshot;
			lock (_gate) {
				if (_active.Count == 0) return true;
				snapshot = _active.ToArray();
			}
			long remaining = deadline - Environment.TickCount64;
			if (remaining <= 0) return false;
			try {
				if (!Task.WaitAll(snapshot, (int)Math.Min(remaining, int.MaxValue)))
					return false;
			}
			catch (AggregateException) {
				// Faulted leaf tasks are removed by their continuation; loop rechecks remaining tasks.
			}
		}
	}
}
