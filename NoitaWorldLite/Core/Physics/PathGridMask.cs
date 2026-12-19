using System;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>The native pass aggregates sixteen pixel masks into one four-pixel path node.</summary>
public static class PathGridMask
{
	public const byte FullSolid = 0x10, Liquid = 0x20, AnySolid = 0x40;
	/// <summary>Loose matter in one host tile; an empty chunk needs no simulation arrays.</summary>
	public static bool TileHasMatter(CellChunk chunk, int lx, int ly)
	{
		if (chunk.Population == 0) return false;
		ushort[] materials = chunk.Mat;
		for (int y = 0; y < WorldScale.NoitaPixelsPerTile; y++) {
			int row = (ly + y) * CellChunk.Size + lx;
			for (int x = 0; x < WorldScale.NoitaPixelsPerTile; x++)
				if (materials[row + x] != 0) return true;
		}
		return false;
	}

	/// <summary>Presence-only query for a matter-empty host tile. Read wall bits before material arrays; open tiles
	/// need none of the compressed simulation state. The material codes are the host bridge's solid/resting-sand kinds.</summary>
	public static bool EmptyTileSolid(CellChunk chunk, int lx, int ly, ReadOnlySpan<byte> kinds, ulong ignored = 0)
	{
		ulong walls = 0;
		for (int y = 0; y < WorldScale.NoitaPixelsPerTile; y++) {
			ulong row = chunk.Solid[ly + y] >> lx & WorldScale.TileRowMask;
			walls |= row << (y * WorldScale.NoitaPixelsPerTile);
			row &= ~(ignored >> (y * WorldScale.NoitaPixelsPerTile));
			while (row != 0) {
				int x = System.Numerics.BitOperations.TrailingZeroCount(row), i = (ly + y) * CellChunk.Size + lx + x;
				row &= row - 1;
				ushort m = chunk.SolidMatAt(i);
				if (m == 0 || kinds[m] == 1 || kinds[m] == 2 && ((chunk.Flags[i] & CellChunk.Stuck) != 0 || chunk.Fall[i] == 0)) return true;
			}
		}
		int block = CellChunk.BlockOf(lx, ly);
		ushort liquid = chunk.HostMat[block];
		ulong occupied = chunk.HostCells[block] & ~(walls | ignored) & WorldScale.FullTileMask;
		if (occupied == 0 || liquid == 0 || kinds[liquid] == 0) return false;
		if (kinds[liquid] == 1) return true;
		while (occupied != 0) {
			int bit = System.Numerics.BitOperations.TrailingZeroCount(occupied);
			occupied &= occupied - 1;
			int i = (ly + bit / WorldScale.NoitaPixelsPerTile) * CellChunk.Size + lx + bit % WorldScale.NoitaPixelsPerTile;
			if ((chunk.Flags[i] & CellChunk.Stuck) != 0 || chunk.Fall[i] == 0) return true;
		}
		return false;
	}
	public static byte Aggregate(ReadOnlySpan<byte> pixels)
	{
		if (pixels.Length != 16) throw new ArgumentException("A path node contains sixteen pixels.", nameof(pixels));
		Span<int> counts = stackalloc int[6];
		counts.Clear();
		foreach (byte pixel in pixels)
			for (int bit = 0; bit < 6; bit++) if ((pixel & (1 << bit)) != 0) counts[bit]++;
		int flags = counts[4] > 0 ? AnySolid : counts[5] > 10 ? Liquid : 0;
		if (counts[4] > 14) flags |= FullSolid;
		for (int bit = 0; bit < 4; bit++) if (counts[bit] > 2) flags |= 1 << bit;
		return (byte)flags;
	}
	/// <summary>surface swimming takes precedence over diving and has its own edge surcharge.</summary>
	public static float LiquidSurcharge(byte flags, byte above, bool dive, bool surface)
	{
		if ((flags & Liquid) == 0) return 0;
		if (surface && (above & (AnySolid | Liquid)) == 0) return 10000;
		return dive ? 13000 : float.PositiveInfinity;
	}
}
