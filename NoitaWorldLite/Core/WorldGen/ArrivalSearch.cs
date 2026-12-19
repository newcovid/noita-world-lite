using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Finds a valid body centre without editing the destination. The predicate checks the whole body and travel boundaries.</summary>
public static class ArrivalSearch
{
	public const int Margin = 42, Nearby = 40;

	public static (int x, int y)? Find(int width, int height, int x, int y, int spawnX, int spawnY, Func<int, int, bool> free, bool preferRow = false)
	{
		int right = width - Margin - 1, bottom = height - Margin - 1;
		if (right < Margin || bottom < Margin) return null;
		x = Math.Clamp(x, Margin, right);
		y = Math.Clamp(y, Margin, bottom);
		bool At(int px, int py) => px >= Margin && px <= right && py >= Margin && py <= bottom && free(px, py);
		(int x, int y)? Near(int cx, int cy)
		{
			if (At(cx, cy)) return (cx, cy);
			for (int r = 1; r <= Nearby; r++) {
				for (int dx = -r; dx <= r; dx++) {
					if (At(cx + dx, cy - r)) return (cx + dx, cy - r);
					if (At(cx + dx, cy + r)) return (cx + dx, cy + r);
				}
				for (int dy = -r + 1; dy < r; dy++) {
					if (At(cx - r, cy + dy)) return (cx - r, cy + dy);
					if (At(cx + r, cy + dy)) return (cx + r, cy + dy);
				}
			}
			return null;
		}
		(int x, int y)? OnRow(int start)
		{
			for (int d = start; d <= Math.Max(x - Margin, right - x); d++) {
				if (At(x - d, y)) return (x - d, y);
				if (At(x + d, y)) return (x + d, y);
			}
			return null;
		}
		if (preferRow && OnRow(0) is { } sameHeight) return sameHeight;
		if (Near(x, y) is { } nearby) return nearby;
		// Dense buildings can fill the nearby square. Keep the column first, then try the row and world spawn.
		for (int d = Nearby + 1; d <= Math.Max(y - Margin, bottom - y); d++) {
			if (At(x, y - d)) return (x, y - d);
			if (At(x, y + d)) return (x, y + d);
		}
		if (!preferRow && OnRow(Nearby + 1) is { } sameRow) return sameRow;
		if (Near(Math.Clamp(spawnX, Margin, right), Math.Clamp(spawnY, Margin, bottom)) is { } spawn) return spawn;
		// The margins of generated vertical worlds are usually found immediately. This also covers an isolated cavity.
		for (int py = Margin; py <= bottom; py++)
			for (int px = Margin; px <= right; px++)
				if (At(px, py)) return (px, py);
		return null;
	}
}
