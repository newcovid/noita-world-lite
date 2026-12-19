using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Where hardmode's hallow and evil stripes run in a fusion world: one on each side of the Noita band, in
/// Terraria's own terrain. Vanilla starts them 30–40% of the world's width in from its edges (20–30% on the
/// dungeon's side) and walks them down the whole depth, 3 tiles sideways every 5 rows, towards the middle. Here
/// each slants towards the band and reaches its edge at the world's bottom; it leans over the world's depth as
/// vanilla's over the budget's vanilla world (<see cref="TerrariaFeatureSizing.DepthScale"/>), and starts as much
/// further out as vanilla's start lies outside the 40% line.
/// </summary>
public static class HardmodeStripes
{
	/// <summary>Vanilla's stripe: rows walked down per step and its sideways speed.</summary>
	public const double StepRows = 5, VanillaSpeed = 3;

	/// <summary>Vanilla's nearest start to the middle, as a share of the width in from the edge.</summary>
	public const double Nearest = 0.4;

	/// <summary>
	/// Half the widest stripe: 250 tiles of a 4200-wide world, scaled to the budget, its diamond's edge up to 15% out
	/// (GERunner's 1 + Next(-10, 11) × 0.015).
	/// </summary>
	public static double HalfWidth(int budget) => 250 * 0.5 * 1.15 * budget / 4200.0;

	/// <summary>The Noita band's columns: the centre block, the side blocks and the Laboratory (its east edge one past the last).</summary>
	public static (int Low, int High) Band(FusionLayout layout)
	{
		int low = layout.WideX0, high = layout.WideX1;
		foreach (FusionLayout.Block b in layout.Blocks)
			(low, high) = (Math.Min(low, b.TileX0), Math.Max(high, b.TileX0 + b.Width));
		if (layout.HasLab) {
			int x = layout.LabTile.x;
			(low, high) = (Math.Min(low, x), Math.Max(high, x + FusionLayout.LabCols * FusionLayout.CellTiles));
		}
		return (low, high);
	}

	/// <summary>The stripe's start column and sideways speed for vanilla's (<paramref name="vanillaStart"/>).</summary>
	/// <param name="bandLow">The band's west edge (tile column).</param>
	/// <param name="bandHigh">The band's east edge (one past its last column).</param>
	/// <param name="beach">The margin vanilla keeps from the world's edges (WorldGen.beachDistance).</param>
	public static (int Start, double Speed) Place(int worldWidth, int worldHeight, int bandLow, int bandHigh, int beach, int vanillaStart)
	{
		int budget = TerrariaFeatureSizing.Width(worldWidth);
		double depth = TerrariaFeatureSizing.DepthScale(worldWidth, worldHeight);
		bool west = vanillaStart < worldWidth / 2;
		double share = west ? vanillaStart / (double)worldWidth : 1 - vanillaStart / (double)worldWidth;
		double half = HalfWidth(budget);
		int side = west ? -1 : 1;
		double end = west ? bandLow - half : bandHigh + half;
		double drift = VanillaSpeed / depth * worldHeight / StepRows;
		double start = end + side * (drift + Math.Clamp(Nearest - share, 0, 0.2) * budget);
		start = Math.Clamp(start, beach + half, Math.Max(beach + half, worldWidth - beach - half));
		double speed = (end - start) * StepRows / worldHeight;
		// a start held back by the beach slants less; a side too narrow for the stripe runs it straight down
		if (Math.Sign(speed) == side)
			speed = 0;
		speed = Math.Clamp(speed, -VanillaSpeed / depth, VanillaSpeed / depth);
		return ((int)Math.Round(start), speed);
	}
}
