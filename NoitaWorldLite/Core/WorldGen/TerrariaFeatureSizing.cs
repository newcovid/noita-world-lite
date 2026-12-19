using System;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Vanilla generation's budget beside the reserved Noita surface cells: its width, and the depth of the vanilla
/// world that width makes (vanilla's worlds are 7 wide to 2 deep). A fusion world is deeper than that (Noita's map
/// below the surface), so what vanilla spreads over its depth by the width alone comes that many times over, and
/// what it makes a fixed depth below the surface goes that many times deeper.
/// </summary>
public static class TerrariaFeatureSizing
{
	public static int ReservedWidth(int worldWidth)
	{
		var (first, last) = FusionLayout.CentreColumns(worldWidth);
		return (last - first + 1 + FusionLayout.SideBlocks.Sum(b => b.col1 - b.col0 + 1)) * FusionLayout.CellTiles;
	}

	public static int Width(int worldWidth) => Math.Max(1, FusionDimensions.BudgetWorldWidth(worldWidth) - ReservedWidth(worldWidth));
	public static int SkyLakes(int width) => 1 + (width > 6000 ? 1 : 0) + (width > 8000 ? 1 : 0);
	public static int EvilRegions(int width) => (int)Math.Ceiling(width * 0.00045);
	public static int JungleHalfWidth(int width) => (int)Math.Ceiling(300.0 * (width / 4200.0 * 1.5));

	/// <summary>The depth of the vanilla world as wide as the budget (4200 × 1200, 6400 × 1800, 8400 × 2400 keep 7 : 2).</summary>
	public static double ReferenceHeight(int worldWidth) => Width(worldWidth) * 2.0 / 7.0;

	/// <summary>How many times deeper the world is than its budget's vanilla world (at least 1).</summary>
	public static double DepthScale(int worldWidth, int worldHeight) => Math.Max(1, worldHeight / ReferenceHeight(worldWidth));

	/// <summary>
	/// Vanilla passes whose count comes from the world's width as a WorldGenRange (Granite's caves) though they spread
	/// over the whole depth below the surface: the count scales by <see cref="DepthScale"/> too.
	/// </summary>
	public static readonly string[] DepthRangePasses = { "Granite" };

	/// <summary>
	/// The rows vanilla's Shimmer pass picks its lake's depth from: its band ((surface + rock) / 2 + 50 down to
	/// ((height − 250) × 2 + rock) / 3, at most height − 460) worked out for the budget's vanilla world (each line over
	/// <paramref name="depthScale"/>), kept at the same depth below this world's surface. Vanilla's retries draw from
	/// (surface + rock) / 2 + 20 of this world down to the bottom, so the bottom stays at least 50 below that.
	/// </summary>
	public static (int Top, int Bottom) ShimmerBand(double surface, double rock, int height, double depthScale)
	{
		double s = surface / depthScale, r = rock / depthScale, h = height / depthScale;
		int top = (int)(s + r) / 2 + 50;
		int bottom = Math.Min((int)((h - 250) * 2 + r) / 3, (int)h - 460);
		if (bottom <= top)
			bottom = top + 50;
		int t = (int)(surface + top - s), b = (int)(surface + bottom - s);
		return (t, Math.Max(b, (int)(surface + rock) / 2 + 70));
	}
}
