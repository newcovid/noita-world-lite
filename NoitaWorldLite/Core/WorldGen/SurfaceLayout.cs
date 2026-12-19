using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Noita's surface cells on the placed blocks' grids, including the centre's winter and hills.</summary>
public sealed class SurfaceLayout
{
	public const int Row = 13, Transition = FusionLayout.CellTiles;
	public BiomePlan.Range[] Snow { get; }
	public BiomePlan.Range[] SnowTransitions { get; }
	public BiomePlan.Range[] Winter { get; }
	public BiomePlan.Range[] Lake { get; }
	public BiomePlan.Range[] Desert { get; }
	public BiomePlan.Range[] Forest { get; }
	public BiomePlan.Range[] Band { get; }

	public SurfaceLayout(FusionLayout layout, BiomeTable table)
	{
		Band = Merge(layout.Blocks.Select(b => new BiomePlan.Range(b.TileX0, b.TileX0 + b.Width))
			.Append(new BiomePlan.Range(layout.WideX0, layout.WideX1)));
		Winter = Ranges(layout, WinterColumns(table));
		Lake = Ranges(layout, LakeColumns(table));
		Snow = Merge(Winter.Concat(Lake));
		SnowTransitions = Snow.Select(r => r.Expand(Transition / Math.Max(1, Snow.Length))).ToArray();
		Desert = Ranges(layout, DesertColumns(table));
		Forest = Ranges(layout, Columns(table, n => n.StartsWith("hills", StringComparison.Ordinal) ||
			n.StartsWith("mountain", StringComparison.Ordinal) && n != "mountain_lake"));
	}

	public static int[] WinterColumns(BiomeTable table) => Columns(table, n => n is "winter" or "bridge");
	public static int[] LakeColumns(BiomeTable table) => Columns(table, n => n == "lake");
	public static int[] DesertColumns(BiomeTable table) => Columns(table, n => n == "desert" ||
		n.StartsWith("pyramid", StringComparison.Ordinal) || n is "scale" or "biome_watchtower");
	private static int[] Columns(BiomeTable table, Func<string, bool> matches) => Enumerable.Range(0, table.Map.Width)
		.Where(c => table.At(c, Row) is { } f && matches(Path.GetFileNameWithoutExtension(f))).ToArray();

	public static int? ColumnX(FusionLayout layout, int col)
	{
		foreach (FusionLayout.Block block in layout.Blocks)
			if (col >= block.Col0 && col <= block.Col1)
				return block.ColX(col);
		return col >= layout.Wide0 && col <= layout.Wide1 ? layout.ColX(col) : null;
	}

	public static BiomePlan.Range[] Ranges(FusionLayout layout, IEnumerable<int> columns) => Merge(columns
		.Select(c => ColumnX(layout, c)).Where(x => x.HasValue)
		.Select(x => new BiomePlan.Range(x.Value, x.Value + FusionLayout.CellTiles)));

	public static BiomePlan.Range[] Merge(IEnumerable<BiomePlan.Range> ranges)
	{
		var result = new List<BiomePlan.Range>();
		foreach (BiomePlan.Range r in ranges.Where(r => r.Width > 0).OrderBy(r => r.Low)) {
			if (result.Count > 0 && result[^1].High >= r.Low)
				result[^1] = new(result[^1].Low, Math.Max(result[^1].High, r.High));
			else
				result.Add(r);
		}
		return result.ToArray();
	}

	/// <summary>The parts of <paramref name="ranges"/> outside <paramref name="minus"/>.</summary>
	public static BiomePlan.Range[] Except(BiomePlan.Range[] ranges, BiomePlan.Range[] minus)
	{
		var result = new List<BiomePlan.Range>();
		foreach (BiomePlan.Range r in ranges) {
			int low = r.Low;
			foreach (BiomePlan.Range m in minus.Where(m => m.High > r.Low && m.Low < r.High).OrderBy(m => m.Low)) {
				if (m.Low > low)
					result.Add(new(low, m.Low));
				low = Math.Max(low, m.High);
			}
			if (low < r.High)
				result.Add(new(low, r.High));
		}
		return result.ToArray();
	}

	public static bool Contains(BiomePlan.Range[] ranges, int x)
	{
		foreach (BiomePlan.Range r in ranges)
			if (x >= r.Low && x < r.High)
				return true;
		return false;
	}

	/// <summary>Vanilla's row contour, translated and scaled to each placed part of the snowy surface.</summary>
	public static BiomePlan.Range SnowRow(BiomePlan.Range row, BiomePlan.Range origin, BiomePlan.Range target, int totalWidth)
	{
		double scale = target.Width / (double)Math.Max(1, totalWidth);
		return new(target.Low + (int)Math.Round((row.Low - origin.Low) * scale),
			target.High + (int)Math.Round((row.High - origin.High) * scale));
	}

	/// <summary>
	/// The side Terraria's snow widens to: away from the trunk (<paramref name="trunkMid"/>), the side its part farthest
	/// from the trunk lies on, -1 west, 1 east; 0 without snow. A west block west of the trunk has its lake at the band's
	/// west end; one east of the trunk (a mirrored world) has its lake by the centre block and its hills between the lake
	/// and the band's east end (<see cref="Crossed"/>), and the base map's centre winter is across the trunk.
	/// </summary>
	public static int SnowOuterSide(BiomePlan.Range[] snow, int trunkMid)
	{
		if (snow.Length == 0)
			return 0;
		int west = trunkMid - snow[0].Middle, east = snow[^1].Middle - trunkMid;
		return west >= east ? -1 : 1;
	}

	/// <summary>
	/// Terraria's snowy surface: <paramref name="top"/> (the snowy columns, widened) but for Noita's own surfaces in it,
	/// the hills it crosses and the lake.
	/// </summary>
	public BiomePlan.Range[] TerrariaSnowy(BiomePlan.Range[] top) => Except(Except(top, Forest), Lake);

	/// <summary>
	/// The width of Noita's own surface (<paramref name="forest"/>: the hills) between the snow's outer edge and the end of
	/// Noita's band on <paramref name="side"/>: a widening there crosses it, the hills keeping their surface, before it
	/// reaches Terraria's ground past the band. 0 where the snow reaches the band's end (or but for an edge wall of solid
	/// rock, Terraria's ground).
	/// </summary>
	public static int Crossed(BiomePlan.Range[] snow, BiomePlan.Range[] band, BiomePlan.Range[] forest, int side)
	{
		if (side == 0 || snow.Length == 0 || band.Length == 0)
			return 0;
		BiomePlan.Range beyond = side < 0 ? new(band[0].Low, snow[0].Low) : new(snow[^1].High, band[^1].High);
		return beyond.Width <= 0 ? 0 : forest.Sum(f => f.Overlap(beyond));
	}

	/// <summary>
	/// Where a widened strip's column <paramref name="x"/> takes its ragged bottom from: reflected back and forth over the
	/// part it widens ([<paramref name="low"/>, <paramref name="high"/>) before widening), outward on <paramref name="side"/>:
	/// the snow's own bottom beside the strip, mirrored.
	/// </summary>
	public static int Reflect(int x, int low, int high, int side)
	{
		int width = Math.Max(1, high - low);
		int d = side < 0 ? low - 1 - x : x - high;
		if (d < 0)
			return x;
		int p = d % (2 * width), r = p < width ? p : 2 * width - 1 - p;
		return side < 0 ? low + r : high - 1 - r;
	}

	/// <summary>The snow's outermost part on <paramref name="side"/> made <paramref name="tiles"/> wider outward.</summary>
	public static BiomePlan.Range[] Widen(BiomePlan.Range[] ranges, int side, int tiles)
	{
		if (tiles <= 0 || side == 0 || ranges.Length == 0)
			return ranges;
		var widened = (BiomePlan.Range[])ranges.Clone();
		if (side < 0)
			widened[0] = new(widened[0].Low - tiles, widened[0].High);
		else
			widened[^1] = new(widened[^1].Low, widened[^1].High + tiles);
		return widened;
	}

	/// <summary>
	/// A block's surface-window cells (the lake's, the snowy wasteland's: each goes in whole at its own columns) as tile
	/// rectangles, column <paramref name="col0"/> at tile x <paramref name="tileX0"/>: a native cell's height per row from
	/// the surface row (14) at <paramref name="surfaceY"/>.
	/// </summary>
	public static IEnumerable<(int x, int y, int w, int h)> WindowRects(IEnumerable<(int col, int row)> windowCells, int col0, int col1,
		int tileX0, int surfaceY) => windowCells.Where(c => c.col >= col0 && c.col <= col1).OrderBy(c => c.col).ThenBy(c => c.row)
		.Select(c => (tileX0 + (c.col - col0) * FusionLayout.CellTiles, surfaceY + (c.row - 14) * FusionLayout.CellTiles,
			FusionLayout.CellTiles, FusionLayout.CellTiles));

	public static int SnowSourceX(int x, BiomePlan.Range origin, BiomePlan.Range target) =>
		origin.Low + (int)Math.Floor((x - target.Low) * origin.Width / (double)Math.Max(1, target.Width));

	/// <summary>
	/// The surface lake and its statue row, up to the first deep-lake row and down to <paramref name="lastRow"/> at most
	/// (the lowest row the lake's own ground surface reaches, <see cref="WorldGenerator.SurfaceLastRow"/>).
	/// </summary>
	public static int LakeRows(BiomeTable table, int col0, int cols, int lastRow = int.MaxValue)
	{
		int end = Row + 1;
		while (end < table.Map.Height && end <= lastRow && Enumerable.Range(col0, cols).Any(c =>
			table.At(c, end) is { } f && Path.GetFileNameWithoutExtension(f) is "lake" or "lake_statue"))
			end++;
		return end - Row;
	}

	/// <param name="lastRow">The last row of a window over (first column, columns); none by default.</param>
	public static IEnumerable<(int Col0, int Cols, int Rows)> LakeWindows(BiomeTable table, FusionLayout layout = null, Func<int, int, int> lastRow = null) =>
		Merge(LakeColumns(table).Where(c => layout == null || ColumnX(layout, c).HasValue).Select(c => new BiomePlan.Range(c, c + 1)))
			.Select(r => (r.Low, r.Width, LakeRows(table, r.Low, r.Width, lastRow?.Invoke(r.Low, r.Width) ?? int.MaxValue)));
}
