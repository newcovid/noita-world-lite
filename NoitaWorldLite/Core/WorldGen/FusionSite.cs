using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Full-height sites within the mandatory terrain budget, near the spawn when one fits there.</summary>
public static class FusionSite
{
	public const int SpawnLimit = 4000 / WorldScale.NoitaPixelsPerTile, SpawnClearance = 150, SearchOffset = 256 / WorldScale.NoitaPixelsPerTile;
	public const int CompactSearchOffset = SearchOffset + 2 * FusionLayout.CellTiles;
	public static int PlannedX(int worldWidth, int spawn) => spawn -
		(FusionLayout.Columns(worldWidth).col1 - FusionLayout.Columns(worldWidth).col0 + 1) * FusionLayout.CellTiles - SpawnClearance - 16;

	public readonly record struct Candidate(int X, int Ground, int Overrun, int Distance, int SpawnDistance, bool WithinQuota)
	{
		public long Cost => (long)Ground + Distance * 3L + Math.Max(0, SpawnDistance - SpawnLimit) * 60L;
	}

	public static Candidate? Choose(IReadOnlyList<Candidate> sites, int nearSpawn, int? plannedX = null, bool relocateSpawn = false,
		int searchOffset = SearchOffset)
	{
		IEnumerable<Candidate> eligible = sites;
		if (sites.Any(s => s.Overrun <= 0))
			eligible = eligible.Where(s => s.Overrun <= 0);
		if (eligible.Any(s => s.WithinQuota))
			eligible = eligible.Where(s => s.WithinQuota);
		if (plannedX is { } x && eligible.Any(s => s.X == x && (relocateSpawn || s.SpawnDistance <= SpawnLimit)))
			return eligible.First(s => s.X == x);
		if (plannedX is { } near && eligible.Any(s => Math.Abs(s.X - near) <= searchOffset && (relocateSpawn || s.SpawnDistance <= SpawnLimit))) {
			eligible = eligible.Where(s => Math.Abs(s.X - near) <= searchOffset && (relocateSpawn || s.SpawnDistance <= SpawnLimit));
			if (relocateSpawn)
				return eligible.OrderBy(s => Math.Abs(s.X - near)).ThenBy(s => s.Cost).First();
		}
		if (eligible.Any(s => s.SpawnDistance <= SpawnLimit))
			eligible = eligible.Where(s => s.SpawnDistance <= SpawnLimit);
		if (eligible.Any(s => s.SpawnDistance <= nearSpawn))
			eligible = eligible.Where(s => s.SpawnDistance <= nearSpawn);
		return eligible.OrderBy(s => s.Cost).Select(s => (Candidate?)s).FirstOrDefault();
	}
}
