using System;
using System.Threading.Tasks;

namespace NoitaWorld.Core;

/// <summary>Shared worker-count policy for client particle presentation and dedicated-server pure compute batches.</summary>
public static class ParallelismPolicy
{
	internal static int? MaxDegreeOverrideForTests { get; set; }

	public static int ResolveMaxDegree(bool isDedServ) =>
		ResolveMaxDegree(isDedServ, Environment.ProcessorCount, MaxDegreeOverrideForTests);

	internal static int ResolveMaxDegree(bool isDedServ, int processorCount, int? overrideForTests = null)
	{
		int cores = Math.Max(1, processorCount);
		if (overrideForTests is int v)
			return Math.Clamp(v, 1, cores);
		if (cores <= 1)
			return 1;
		return isDedServ
			? Math.Clamp(cores - 2, 2, 6)
			: Math.Clamp(cores / 2, 2, 4);
	}

	public static ParallelOptions ForClient() => new() { MaxDegreeOfParallelism = ResolveMaxDegree(isDedServ: false) };

	public static ParallelOptions ForServer(bool isDedServ) => new() { MaxDegreeOfParallelism = ResolveMaxDegree(isDedServ) };
}
