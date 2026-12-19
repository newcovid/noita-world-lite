using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>A fixed write mask: native scene terrain may return around the world's retained buildings.</summary>
public static class SceneRestoration
{
	public readonly record struct Cell(bool ForeignTile, bool ForeignWall, bool Decorated);

	/// <summary>The final generated terrain, after fusion paths and liquid settling, packed for world storage.</summary>
	public static byte[] Capture(int width, int height, Func<int, int, bool> ground)
	{
		var bits = new byte[(width * height + 7) / 8];
		for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) {
			int i = y * width + x;
			if (ground(x, y)) bits[i >> 3] |= (byte)(1 << (i & 7));
		}
		return bits;
	}

	public static bool HadGround(byte[] terrain, int index) => (terrain[index >> 3] & (1 << (index & 7))) != 0;

	/// <summary>Scene pixels can cross biome boundaries; placement needs at least half of a tile covered.</summary>
	public static bool CoversTile(NoitaRegion region, int x, int y)
	{
		int covered = 0;
		for (int bit = 0; bit < WorldScale.TileArea; bit++)
			if (region.KindAt(x + (bit & WorldScale.TileMask), y + (bit >> WorldScale.TileBits)) != GenCell.None && ++covered >= WorldScale.TileArea / 2) return true;
		return false;
	}

	public static bool[] Mask(int width, int height, Func<int, int, Cell> read)
	{
		var mask = new bool[width * height];
		for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) {
			Cell c = read(x, y);
			bool keep = c.ForeignWall || c.Decorated;
			// Keep the footing and side/ceiling attachments of objects, including falling Terraria blocks.
			for (int dy = -1; dy <= 1 && !keep; dy++) for (int dx = -1; dx <= 1 && !keep; dx++)
				keep = read(x + dx, y + dy).ForeignTile;
			mask[y * width + x] = !keep;
		}
		return mask;
	}
}
