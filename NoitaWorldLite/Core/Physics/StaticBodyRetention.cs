using System.Collections.Generic;

namespace NoitaWorld.Core.Physics;

/// <summary>The surviving piece of native static ice, after largest-first partitioning.</summary>
public static class StaticBodyRetention
{
	/// <summary>Type 5 retains the uppermost piece, preserving the first on a tie; the selected entry swaps with entry zero.</summary>
	public static void RetainTop(List<(bool[,] mask, int count)> pieces)
	{
		// The native pass sends single cells to a separate output before the native pass selects a static piece.
		pieces.RemoveAll(piece => piece.count < 2);
		if (pieces.Count < 2) return;
		int chosen = 0, best = int.MaxValue;
		for (int i = 0; i < pieces.Count; i++) {
			bool[,] mask = pieces[i].mask;
			int top = int.MaxValue;
			for (int y = 0; y < mask.GetLength(1) && top == int.MaxValue; y++)
				for (int x = 0; x < mask.GetLength(0); x++)
					if (mask[x, y]) { top = y; break; }
			if (top < best) { best = top; chosen = i; }
		}
		if (chosen != 0)
			(pieces[0], pieces[chosen]) = (pieces[chosen], pieces[0]);
	}
}
