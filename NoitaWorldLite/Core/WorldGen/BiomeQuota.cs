using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The underground share a block may take, including what earlier blocks booked.</summary>
public static class BiomeQuota
{
	public const double MaxShare = 0.5;
	public const double AlignedMaxShare = 0.6;

	public static bool Over(long total, long used, long added, bool aligned) =>
		total > 2000 && added > 0 && used + added > total * (aligned ? AlignedMaxShare : MaxShare);

	/// <summary>A biome's tiles before and after widening it by <see cref="Columns"/> columns, and Noita's of them.</summary>
	public readonly record struct Widening(int Columns, long Total, long Noita, long TotalBefore, long NoitaBefore, int Room)
	{
		public double Share => Total == 0 ? 0 : Noita / (double)Total;
		public double ShareBefore => TotalBefore == 0 ? 0 : NoitaBefore / (double)TotalBefore;
	}

	/// <summary>
	/// 1.0-D: Terraria's biome widens on its outer side until Noita's take is within <paramref name="share"/> of it; Noita's
	/// columns all stay. <paramref name="kept"/>[d] and <paramref name="taken"/>[d] are the biome's tiles the d-th column
	/// out adds, Terraria's and under Noita's cells. The fewest columns that do, or all of them (the room) when none do.
	/// </summary>
	public static Widening Widen(long total, long noita, IReadOnlyList<long> kept, IReadOnlyList<long> taken, double share = AlignedMaxShare)
	{
		long t = total, n = noita;
		int w = 0;
		while (n > share * t && w < kept.Count) {
			t += kept[w] + taken[w];
			n += taken[w];
			w++;
		}
		return new Widening(w, t, n, total, noita, kept.Count);
	}
}
