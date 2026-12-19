using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// The generation makes a band's Noita world at a time and drops it once placed: hundreds of MB of plain arrays each
/// (the area, its biomes' parts and strips). On a machine with memory to spare the collector lets them pile up for a
/// long while (1.0-R: the sky's 50 row bands took the working set from 6 to 17 GB with 6 GB in use). Between bands the
/// heap is collected once allocations reach at most <see cref="BudgetBytes"/> (a quarter of current headroom under
/// pressure). Constrained runs also compact/decommit at these safe boundaries. When a
/// generation ends the heap is compacted once, large objects too, so the memory it freed goes back to the system (a
/// server kept 7.0 GB after making its world with 4.3 GB in use).
/// </summary>
public static class GenerationHeap
{
	public static long BudgetBytes = 2L << 30;
	private static long _collectedAt;

	/// <summary>Full collections made here since the mod loaded (the generation's memory log).</summary>
	public static int Collections;

	/// <summary>Compute headroom bounded by both the managed-heap limit and total runtime memory load.</summary>
	public static (long Limit, long Available) ComputeMemory(long totalAvailableBytes, long memoryLoadBytes, long managedBytes)
	{
		long limit = totalAvailableBytes > 0 ? totalAvailableBytes : long.MaxValue;
		if (limit == long.MaxValue)
			return (long.MaxValue, long.MaxValue);
		long managed = Math.Max(0, managedBytes);
		long heapHeadroom = Math.Max(0, limit - managed);
		long loadHeadroom = memoryLoadBytes > 0 ? Math.Max(0, limit - memoryLoadBytes) : heapHeadroom;
		return (limit, Math.Clamp(Math.Min(heapHeadroom, loadHeadroom), 0, limit));
	}

	/// <summary>Generation scheduling only: managed-heap limits and total memory load constrain headroom.</summary>
	public static (long Limit, long Available) Memory()
	{
		var gc = GC.GetGCMemoryInfo();
		return ComputeMemory(gc.TotalAvailableMemoryBytes, gc.MemoryLoadBytes, GC.GetTotalMemory(false));
	}

	public static bool Constrained { get { var m = Memory(); return Conserve(m.Limit, m.Available); } }
	public static bool Conserve(long limit, long available) => limit < 12L << 30 || available < 3L << 30;
	public static long AllocationBudget(long available, long maximum) => Math.Min(maximum, Math.Max(16L << 20, available / 4));
	/// <summary>A shared budget for assets that can be decoded again from the same VFS.</summary>
	public static long RebuildableCacheBudget(long limit, long available) => Math.Clamp(Math.Min(limit / 128, available / 8), 16L << 20, 128L << 20);

	public static void BetweenBands()
	{
		if (GC.GetTotalAllocatedBytes() - _collectedAt < AllocationBudget(Memory().Available, BudgetBytes))
			return;
		Collect();
	}

	/// <summary>
	/// A full collection now, whatever was allocated since the last: once the bands are placed, before the regions are
	/// made and before the liquids settle. Those steps ran on top of the last bands' garbage (a large world peaked at
	/// 10.1 GB settling its liquids with 7.3 GB managed, 2.8 GB of it in use).
	/// </summary>
	public static void Collect()
	{
		bool constrained = Constrained;
		GC.Collect(2, constrained ? GCCollectionMode.Aggressive : GCCollectionMode.Forced, blocking: true, compacting: constrained);
		_collectedAt = GC.GetTotalAllocatedBytes();
		Collections++;
	}

	public static void AfterGeneration()
	{
		// aggressive: compacts large objects too and gives the freed memory back at once (a forced compaction left it to
		// the collector's own pace: managed 4.6 -> 2.3 GB, working set 6.80 -> 6.65 GB)
		GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
		_collectedAt = GC.GetTotalAllocatedBytes();
	}
}
