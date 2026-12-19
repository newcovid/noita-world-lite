using System;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Visible terrain and a bounded, directional lookahead that always retains the rear of the view.</summary>
public static class TerrainView
{
	public static ChunkRect Region(int x, int y, int viewWidth, int viewHeight, float vx, float vy,
		int width, int height, bool prefetch, bool minimum = false, int scanWidth = 0, int scanHeight = 0)
	{
		// Terraria clamps its camera at world edges, so the player can be off-centre there.
		int halfWidth = Math.Min((viewWidth + 31) / 32, (width - 1) / 2);
		int halfHeight = Math.Min((viewHeight + 31) / 32, (height - 1) / 2);
		x = Math.Clamp(x, halfWidth, width - 1 - halfWidth);
		y = Math.Clamp(y, halfHeight, height - 1 - halfHeight);
		int rx = Math.Clamp((viewWidth + 31) / 32 + 8, 40, 136);
		int ry = Math.Clamp((viewHeight + 31) / 32 + 8, 32, 80);
		int dx = 0, dy = 0;
		if (prefetch) {
			rx += minimum ? 16 : 32;
			ry += minimum ? 8 : 16;
			if (!minimum) {
				// Keep Terraria's nearby-tile scan supplied even on a narrow viewport.
				rx = Math.Max(rx, Math.Min(128, scanWidth / 2 + 8));
				ry = Math.Max(ry, Math.Min(88, scanHeight / 2 + 8));
			}
			dx = (int)Math.Clamp(vx * 60 / 16, -64, 64);
			dy = (int)Math.Clamp(vy * 60 / 16, -32, 32);
		}
		return new((ushort)(Math.Clamp(x - rx + Math.Min(0, dx), 0, width - 1) / CellChunk.TilesPerSide),
			(ushort)(Math.Clamp(y - ry + Math.Min(0, dy), 0, height - 1) / CellChunk.TilesPerSide),
			(ushort)(Math.Clamp(x + rx + Math.Max(0, dx), 0, width - 1) / CellChunk.TilesPerSide),
			(ushort)(Math.Clamp(y + ry + Math.Max(0, dy), 0, height - 1) / CellChunk.TilesPerSide));
	}
}
