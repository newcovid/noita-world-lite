using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The side blocks' homes, planned from Reset's origins before Terraria makes its terrain.</summary>
public sealed class BiomePlan
{
	/// <summary>Tile columns [Low, High).</summary>
	public readonly record struct Range(int Low, int High)
	{
		public int Width => High - Low;
		public int Middle => Low + Width / 2;
		public int Overlap(Range other) => Math.Max(0, Math.Min(High, other.High) - Math.Max(Low, other.Low));
		public Range Expand(int margin) => new(Low - margin, High + margin);
		public Range Inset(int margin) => new(Math.Min(Middle, Low + margin), Math.Max(Middle, High - margin));
		public Range Clamp(Range bounds) => new(Math.Clamp(Low, bounds.Low, bounds.High), Math.Clamp(High, bounds.Low, bounds.High));
		public override string ToString() => $"{Low}..{High}";
	}

	public int SnowSide { get; private init; }
	public Range Centre { get; private init; }
	public int TrunkX { get; private init; }
	public Range West { get; private init; }
	public Range East { get; private init; }
	public Range Band => new(Math.Min(West.Low, East.Low), Math.Max(West.High, East.High));
	public Range EvilAvoidance => Band.Expand(200);
	public Range SnowWanted { get; private init; }
	public Range Snow { get; private init; }
	public Range Beaches { get; private init; }
	public bool BeachFallback { get; private init; }
	public int JungleBefore { get; private init; }
	public int JungleWanted { get; private init; }
	public int Jungle { get; private init; }
	public int JungleHalfWidth { get; private init; }
	public Range JungleRange => new(Jungle - JungleHalfWidth, Jungle + JungleHalfWidth);
	public Range JungleMudCentreBounds { get; private init; }
	public Range JungleBeaches { get; private init; }
	public int? DesertCentre { get; private init; }
	public Range? Desert { get; private init; }
	public Range? DesertUnderground { get; private init; }
	/// <summary>Terraria's planned share of the underground desert: what lies past the east block, away from the trunk.</summary>
	public double? DesertShare => DesertUnderground is { } u && u.Width > 0
		? Math.Max(0, -SnowSide > 0 ? u.High - East.High : East.Low - u.Low) / (double)u.Width : null;
	public int? JungleGap => DesertUnderground is { } d ? Math.Max(JungleRange.Low - d.High, d.Low - JungleRange.High) : null;
	public const int JungleClearance = 100;

	/// <param name="snowCol0">The first of the snow columns (the lake's and the snowy wasteland's); the west block's first by default.</param>
	public static BiomePlan Create(int worldWidth, int snowLeft, int snowRight, int leftBeach, int rightBeach, int jungle,
		int desertCol0, int desertCol1, int desertColumnCount = -1, int snowColumnCount = 27, int featureWidth = 0, int? trunkX = null,
		int snowCol0 = -1, bool nativeOrder = false)
	{
		if (featureWidth <= 0)
			featureWidth = worldWidth;
		int centre = worldWidth / 2;
		var (c0, c1) = FusionLayout.CentreColumns(worldWidth);
		int half = (c1 - c0 + 1) * FusionLayout.CellTiles / 2;
		int side = nativeOrder || ((long)snowLeft + snowRight) / 2 < worldWidth / 2 ? -1 : 1;
		int trunkOffset = (FusionLayout.Columns(worldWidth).col0 - c0) * FusionLayout.CellTiles;
		if (trunkX.HasValue)
			centre = trunkX.Value - trunkOffset + half;
		Range Block(int s, int col0, int col1)
		{
			int near = centre + s * half, far = near + s * (col1 - col0 + 1) * FusionLayout.CellTiles;
			return new Range(Math.Min(near, far), Math.Max(near, far));
		}
		var (_, w0, w1) = FusionLayout.SideBlocks[0];
		var (_, e0, e1) = FusionLayout.SideBlocks[1];
		Range west = Block(side, w0, w1), east = Block(-side, e0, e1);
		bool fallback = leftBeach <= 0 || rightBeach >= worldWidth || rightBeach <= leftBeach;
		Range beaches = fallback ? new Range(Math.Min(250, centre), Math.Max(worldWidth - 250, centre)) : new Range(leftBeach, rightBeach);
		int snowX = west.Low + (Math.Max(w0, snowCol0) - w0) * FusionLayout.CellTiles;
		Range snow = new(snowX, snowX + snowColumnCount * FusionLayout.CellTiles), jungleBounds = beaches.Inset(300);
		int? desertCentre = desertCol0 >= e0 && desertCol1 >= desertCol0 && desertCol1 <= e1
			? east.Low + (desertCol0 + desertCol1 + 1 - 2 * e0) * FusionLayout.CellTiles / 2 : null;
		int desertColumns = desertColumnCount < 0 ? desertCol1 - desertCol0 + 1 : desertColumnCount;
		int vanillaColumns = (int)(80.0 * (featureWidth / 4200.0));
		int desertWidth = DesertBlockColumns(vanillaColumns, desertColumns * FusionLayout.CellTiles) * DesertBlockTiles;
		Range? desert = desertCentre is { } xd ? new Range(xd - desertWidth / 2, xd + desertWidth / 2) : null;
		// JunglePass's main mud runner uses a strength below 600 * worldScale; its radius is half that strength.
		int jungleHalf = TerrariaFeatureSizing.JungleHalfWidth(featureWidth);
		Range noita = new(Math.Min(west.Low, east.Low), Math.Max(west.High, east.High));
		int jungleMargin = (int)(25.0 * (featureWidth / 4200.0 * 1.5));
		int reserve = 2 * (jungleHalf + jungleMargin) + 1;
		Range? underground = null;
		int least = vanillaColumns * DesertBlockTiles / 2;
		if (desert is { } sand) {
			// the hive runs from the surface desert's trunk side across the east block and on away from the trunk to
			// Terraria's share of it; where the jungle (its reserve and clearance) lacks room, the band moves towards the
			// snow, and then the reach shortens
			int near = -side > 0 ? sand.Low : sand.High, far = -side > 0 ? east.High : east.Low;
			int reach = DesertReach(Math.Abs(far - near), least, int.MaxValue);
			underground = -side > 0 ? new Range(near, far + reach) : new Range(far - reach, near);
		}
		int Available() => side < 0 ? beaches.High - Math.Max(noita.High, underground?.High ?? noita.High) - JungleClearance
			: Math.Min(noita.Low, underground?.Low ?? noita.Low) - JungleClearance - beaches.Low;
		int available = Available();
		if (trunkX.HasValue && available < reserve && beaches.Width > noita.Width + 200) {
			int shift = Math.Clamp(side * (reserve - available), beaches.Low + 100 - noita.Low, beaches.High - 100 - noita.High);
			// the trunk stays within the spawn's reach
			shift = side * Math.Min(side * shift, FusionSite.SpawnLimit);
			Range Move(Range r) => new(r.Low + shift, r.High + shift);
			centre += shift;
			west = Move(west);
			east = Move(east);
			snow = Move(snow);
			noita = Move(noita);
			desertCentre += shift;
			desert = desert is { } surface ? Move(surface) : null;
			underground = underground is { } cave ? Move(cave) : null;
			available = Available();
		}
		if (underground is { } u && available < reserve) {
			int reach = -side > 0 ? u.High - east.High : east.Low - u.Low;
			int cut = Math.Min((reserve - available + DesertBlockTiles - 1) / DesertBlockTiles * DesertBlockTiles, Math.Max(0, reach - least));
			underground = -side > 0 ? new Range(u.Low, u.High - cut) : new Range(u.Low + cut, u.High);
		}
		bool move = underground is { } d && jungle + jungleHalf > Math.Min(d.Low, noita.Low) - JungleClearance &&
			jungle - jungleHalf < Math.Max(d.High, noita.High) + JungleClearance;
		int wanted = move ? side < 0 ? Math.Max(underground.Value.High, noita.High) + JungleClearance + jungleHalf
			: Math.Min(underground.Value.Low, noita.Low) - JungleClearance - jungleHalf : jungle;
		Range jungleBeaches = side < 0 ? new(Math.Max(noita.High, underground?.High ?? noita.High) + JungleClearance, beaches.High)
			: new(beaches.Low, Math.Min(noita.Low, underground?.Low ?? noita.Low) - JungleClearance);
		return new BiomePlan {
			SnowSide = side, Centre = new Range(centre - half, centre + half), TrunkX = centre - half + trunkOffset, West = west, East = east,
			Beaches = beaches, BeachFallback = fallback, SnowWanted = snow, Snow = snow.Clamp(beaches.Inset(100)),
			JungleBefore = jungle, JungleWanted = wanted, JungleHalfWidth = jungleHalf,
			JungleBeaches = jungleBeaches,
			JungleMudCentreBounds = beaches.Inset(jungleHalf + jungleMargin),
			Jungle = move ? Math.Clamp(wanted, jungleBounds.Low, jungleBounds.High) : jungle,
			DesertCentre = desertCentre, Desert = desert, DesertUnderground = underground,
		};
	}

	/// <summary>The east block's desert surface, including its landmarks.</summary>
	public static int[] DesertColumns(BiomeTable table)
	{
		var (_, c0, c1) = FusionLayout.SideBlocks[1];
		return SurfaceLayout.DesertColumns(table).Where(c => c >= c0 && c <= c1).ToArray();
	}

	/// <summary>The west block's lake columns in the main world's rows.</summary>
	public static int[] LakeColumns(BiomeTable table)
	{
		var (_, c0, c1) = FusionLayout.SideBlocks[0];
		return Columns(table, c0, c1, 10, 47, n => n.StartsWith("lake", StringComparison.Ordinal));
	}

	private static int[] Columns(BiomeTable table, int c0, int c1, int r0, int r1, Func<string, bool> matches) =>
		Enumerable.Range(c0, c1 - c0 + 1).Where(c => Enumerable.Range(r0, r1 - r0 + 1)
			.Any(r => table.At(c, r) is { } file && matches(Path.GetFileNameWithoutExtension(file)))).ToArray();

	public static IEnumerable<int> DesertOffsets()
	{
		yield return 0;
		for (int d = 32; d <= 512; d += 32) {
			yield return d;
			yield return -d;
		}
	}

	public const int DesertBlockTiles = 4;

	/// <summary>
	/// Terraria's usual snow for a world this size: the vanilla reference's width (Reset's two radii and Generate Ice
	/// Biome's widening down to TerrainPass's upper surface bound, <see cref="BiomeSurface.VanillaReference"/>). A snow
	/// widened for its underground budget stays within it.
	/// </summary>
	public static int UsualSnowWidth(int worldWidth, int worldHeight) =>
		(int)Math.Round(BiomeSurface.VanillaReference(worldWidth, worldHeight)["snow"] * worldWidth);

	/// <summary>
	/// How far a snow whose Terraria snowy surface is <paramref name="width"/> tiles wide may widen: that surface up to
	/// <paramref name="widest"/> tiles, across <paramref name="crossed"/> tiles of Noita's own surface on the way (those
	/// keep theirs and are not snowy), at most <paramref name="space"/>.
	/// </summary>
	public static int SnowRoom(int width, int widest, int space, int crossed = 0) =>
		Math.Max(0, Math.Min(widest - width + Math.Max(0, crossed), space));

	/// <summary>
	/// How far the dungeon reaches from its location, 50 tiles to spare: vanilla's halls wander from it (the world's width
	/// / 60 steps and up to a third more, each a hall 35–80 tiles long that prefers new ground), well over a tenth of the
	/// world's width (a 12968-wide world, seed 31415926: halls over 2265 tiles, 1418 of them past the entrance).
	/// </summary>
	public static int DungeonReach(int worldWidth) => (int)(0.15 * worldWidth) + 50;

	/// <summary>
	/// Where the dungeon's location may lie on <paramref name="side"/> (vanilla's range: its beach to a fifth of the world
	/// in) with its reach off the Noita <paramref name="band"/>; <c>room</c> false, and vanilla's whole range, where the
	/// range has no such place.
	/// </summary>
	public static (int Low, int High, bool Room) DungeonRange(int side, int worldWidth, Range band, int leftBeachEnd, int rightBeachStart)
	{
		int reach = DungeonReach(worldWidth);
		int vanillaLow = side < 0 ? leftBeachEnd + 50 : (int)(worldWidth * 0.8);
		int vanillaHigh = side < 0 ? (int)(worldWidth * 0.2) : rightBeachStart - 50;
		int low = side < 0 ? vanillaLow : Math.Max(vanillaLow, band.High + reach);
		int high = side < 0 ? Math.Min(vanillaHigh, band.Low - reach) : vanillaHigh;
		return low <= high ? (low, high, true) : (vanillaLow, vanillaHigh, false);
	}

	/// <summary>Whole vanilla desert columns at Noita's surface width, with a half-cell transition at either end.</summary>
	public static int DesertBlockColumns(int vanillaColumns, int noitaTileWidth) =>
		noitaTileWidth > 0 ? (int)Math.Ceiling((noitaTileWidth + SurfaceLayout.Transition) / (double)DesertBlockTiles) : vanillaColumns;

	/// <summary>
	/// Terraria's share of the underground desert hive's width, past the east block. The hive is an ellipse, so the part
	/// past the block holds less than this share of its sand; with the rest of the underground desert (the beaches' sand,
	/// the sand round the surface desert) Terraria keeps over the aligned block's quota of the desert's tiles (40%).
	/// </summary>
	public const double DesertWidthShare = 0.25;

	/// <summary>
	/// How far the underground desert reaches past the east block, away from the trunk: Terraria's share of the hive's
	/// width (<see cref="DesertWidthShare"/>) beside the <paramref name="noitaWidth"/> tiles of it under Noita's blocks, in
	/// whole desert blocks, within the <paramref name="room"/>, and at least <paramref name="least"/> (half vanilla's
	/// desert).
	/// </summary>
	public static int DesertReach(int noitaWidth, int least, int room)
	{
		int wanted = (int)Math.Ceiling(noitaWidth * DesertWidthShare / (1 - DesertWidthShare) / DesertBlockTiles) * DesertBlockTiles;
		return Math.Max(least, Math.Min(wanted, room / DesertBlockTiles * DesertBlockTiles));
	}

	/// <summary>Keep the blocks joined, then keep their planned columns, then prefer their native biome.</summary>
	public readonly record struct PlacementScore(int Overlap, int Distance, int Gap)
	{
		public bool BetterThan(PlacementScore other) => Gap < other.Gap || Gap == other.Gap &&
			(Distance < other.Distance || Distance == other.Distance && Overlap > other.Overlap);
	}

	public static PlacementScore Score(FusionLayout.Block block, Range aligned, Range planned, int plannedCol0, int gap, IReadOnlyList<int> columns = null)
	{
		int overlap = columns == null ? aligned.Overlap(new Range(block.TileX0, block.TileX0 + block.Width)) :
			columns.Where(c => c >= block.Col0 && c <= block.Col1).Sum(c => aligned.Overlap(new Range(block.ColX(c), block.ColX(c + 1))));
		int distance = Math.Abs(block.TileX0 - (planned.Low + (block.Col0 - plannedCol0) * FusionLayout.CellTiles));
		return new PlacementScore(overlap, distance, gap);
	}
}
