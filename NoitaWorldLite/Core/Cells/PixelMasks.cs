using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// A tile's native pixels as a row-major mask (`WorldScale.TileArea` bits), and Terraria's tile shapes as masks. Pixel-exact ground
/// Keeps which pixels of a tile are left after explosions, eaters and acid, and gives the tile the Terraria
/// shape nearest to them for collision (Terraria collides by tile: full, half, or one of four slopes).
/// </summary>
public static class PixelMasks
{
	public const ulong Full = WorldScale.FullTileMask;

	/// <summary>Shapes in Terraria's SlopeType order (solid, down-left, down-right, up-left, up-right), then a half block; None: no tile.</summary>
	public const int Solid = 0, DownLeft = 1, DownRight = 2, UpLeft = 3, UpRight = 4, Half = 5, None = -1;

	/// <summary>Fewer pixels than this left: nothing to stand on, the tile goes (its pixels go to the matter layer).</summary>
	public const int MinPixels = WorldScale.TileArea / 8;

	private static readonly ulong[] Shapes = BuildShapes();

	private static ulong[] BuildShapes()
	{
		var s = new ulong[6];
		for (int shape = 0; shape < 6; shape++)
			for (int ly = 0; ly < WorldScale.NoitaPixelsPerTile; ly++)
				for (int lx = 0; lx < WorldScale.NoitaPixelsPerTile; lx++)
					if (Covers(shape, lx, ly))
						s[shape] |= 1UL << (ly * WorldScale.NoitaPixelsPerTile + lx);
		return s;
	}

	/// <summary>Which of a tile's pixels a shape covers (the same triangles Terraria draws and collides with).</summary>
	public static bool Covers(int shape, int lx, int ly) => shape switch {
		Half => ly >= WorldScale.NoitaPixelsPerTile / 2,
		DownLeft => ly >= lx,
		DownRight => ly >= WorldScale.TileMask - lx,
		UpLeft => ly <= WorldScale.TileMask - lx,
		UpRight => ly <= lx,
		_ => true,
	};

	public static ulong Shape(int shape) => shape is >= 0 and < 6 ? Shapes[shape] : 0;

	/// <summary>A bitten falling block immediately hands its remainder to loose matter.</summary>
	public static int AfterBite(ulong remaining, bool falling) => falling ? None : Fit(remaining);

	/// <summary>Whether a bitten-tile mask is a valid non-empty partial subset that fits a host collision shape.</summary>
	public static bool IsValidPartialMask(ulong mask) => mask != 0 && mask != Full && Fit(mask) != None;

	public static int Count(ulong mask) => BitOperations.PopCount(mask);

	public static bool Has(ulong mask, int lx, int ly) => (mask >> (ly * WorldScale.NoitaPixelsPerTile + lx) & 1) != 0;

	/// <summary>
	/// The shape whose collision best matches the pixels left: fewest pixels that differ, where a shape claiming empty
	/// pixels counts double (bumping into air you can see is worse than passing through a sliver of rock). None when
	/// too little is left, or when no shape beats having no tile at all.
	/// </summary>
	public static int Fit(ulong mask)
	{
		if (mask == Full)
			return Solid;
		int count = Count(mask);
		if (count < MinPixels)
			return None;
		int best = None, bestCost = count;
		for (int shape = 0; shape < 6; shape++) {
			ulong s = Shapes[shape];
			int cost = Count(mask & ~s) + 2 * Count(s & ~mask);
			if (cost < bestCost) {
				best = shape;
				bestCost = cost;
			}
		}
		return best;
	}

	/// <summary>
	/// The shape nearest the pixels by the same cost, never no tile: generated ground keeps the tile that holds its pixels
	/// (the underside of a ceiling, the side of a thin wall: Terraria has no shape for them, the nearest claims least air).
	/// </summary>
	public static int Nearest(ulong mask)
	{
		if (mask == Full)
			return Solid;
		int best = Solid, bestCost = int.MaxValue;
		for (int shape = 0; shape < 6; shape++) {
			ulong s = Shapes[shape];
			int cost = Count(mask & ~s) + 2 * Count(s & ~mask);
			if (cost < bestCost) {
				best = shape;
				bestCost = cost;
			}
		}
		return best;
	}

	/// <summary>Pixels of tile (tx, ty) whose centres lie within <paramref name="r"/> of (cx, cy), all in Noita pixels.</summary>
	public static ulong Disc(int tx, int ty, float cx, float cy, float r)
	{
		float r2 = r * r, x0 = tx * WorldScale.NoitaPixelsPerTile + 0.5f - cx, y0 = ty * WorldScale.NoitaPixelsPerTile + 0.5f - cy;
		// the whole tile inside, or none of it near
		float nx = x0 < 0 ? (x0 + WorldScale.TileMask > 0 ? 0 : x0 + WorldScale.TileMask) : x0, ny = y0 < 0 ? (y0 + WorldScale.TileMask > 0 ? 0 : y0 + WorldScale.TileMask) : y0;
		if (nx * nx + ny * ny > r2)
			return 0;
		float fx = System.Math.Max(System.Math.Abs(x0), System.Math.Abs(x0 + WorldScale.TileMask)), fy = System.Math.Max(System.Math.Abs(y0), System.Math.Abs(y0 + WorldScale.TileMask));
		if (fx * fx + fy * fy <= r2)
			return Full;
		ulong m = 0;
		for (int ly = 0; ly < WorldScale.NoitaPixelsPerTile; ly++) {
			float dy = y0 + ly, dy2 = dy * dy;
			if (dy2 > r2)
				continue;
			for (int lx = 0; lx < WorldScale.NoitaPixelsPerTile; lx++) {
				float dx = x0 + lx;
				if (dx * dx + dy2 <= r2)
					m |= 1UL << (ly * WorldScale.NoitaPixelsPerTile + lx);
			}
		}
		return m;
	}

	/// <summary>Each pixel of <paramref name="mask"/> kept with a probability (eaters' eat_probability), from a seed.</summary>
	public static ulong Thin(ulong mask, float probability, ref uint seed)
	{
		if (probability >= 1)
			return mask;
		uint threshold = (uint)(System.Math.Clamp(probability, 0, 1) * uint.MaxValue);
		ulong m = mask;
		while (m != 0) {
			int b = BitOperations.TrailingZeroCount(m);
			m &= m - 1;
			seed = seed * 1664525 + 1013904223;
			if (seed > threshold)
				mask &= ~(1UL << b);
		}
		return mask;
	}
}
