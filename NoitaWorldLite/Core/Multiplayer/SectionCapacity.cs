using System;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Grows a peer's section flags without changing the coordinates already received.</summary>
public static class SectionCapacity
{
	public static bool[,] Ensure(bool[,] sections, int width, int height)
	{
		if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
		if (sections != null && sections.GetLength(0) >= width && sections.GetLength(1) >= height) return sections;
		var grown = new bool[Math.Max(sections?.GetLength(0) ?? 0, width), Math.Max(sections?.GetLength(1) ?? 0, height)];
		if (sections != null)
			for (int x = 0; x < sections.GetLength(0); x++)
				for (int y = 0; y < sections.GetLength(1); y++) grown[x, y] = sections[x, y];
		return grown;
	}
}
