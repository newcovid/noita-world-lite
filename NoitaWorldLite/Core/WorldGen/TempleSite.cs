using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// The lihzahrd temple's site in a fusion world. Vanilla's Jungle Temple step tries spots between the rock layer and 500
/// tiles above the world's bottom, in a share of the world's width on the side away from the dungeon (0.15–0.40 of it,
/// widened to 0.10–0.40 and 0.05–0.40 after two million misses each), until one is jungle grass, and builds the temple's
/// rooms from there (WorldGen.makeTemple). In a vanilla world that share is where Reset put the jungle (its origin at
/// 0.15–0.30). The fusion plan moves the jungle past the Noita band and the desert (<see cref="BiomePlan"/>), on plain
/// seeds to the world's edge, where the share reaches only the jungle's inner edge: the spot was jungle grass on that
/// edge and the rooms went on into the stone (a small world, seed 12345: the share's 1297.. against a jungle at
/// 452..1327). Here the spot is jungle grass in the jungle's own columns, as far from their edges at every depth the
/// rooms reach as the rooms reach, so the temple lies in the jungle.
/// </summary>
public static class TempleSite
{
	/// <summary>
	/// What a column holds over a band of rows: <see cref="Jungle"/> where its mud and jungle grass are at least its other
	/// ground, <see cref="Other"/> where other ground is more, <see cref="Open"/> without ground (a cave), <see cref="Blocked"/>
	/// where it holds something the temple must not cover (the shimmer, the dungeon), <see cref="Neutral"/> for what neither
	/// is jungle nor ends it (the temple itself, once it stands).
	/// </summary>
	public enum Ground : byte { Open, Jungle, Other, Blocked, Neutral }

	/// <summary>The rows of a band of the jungle's survey.</summary>
	public const int BandRows = 16;

	/// <summary>The columns of other ground in a row that end the jungle; a patch of stone narrower stays inside it.</summary>
	public const int Gap = 24;

	/// <summary>
	/// The jungle's columns in one band, <paramref name="columns"/>[i] being column <paramref name="x0"/> + i: runs of
	/// jungle columns, through caves and stone patches narrower than <paramref name="gap"/>, from their first jungle column
	/// to past their last; of these the one overlapping <paramref name="near"/> most (the wider on a tie). Null where none does.
	/// </summary>
	public static BiomePlan.Range? Span(IReadOnlyList<Ground> columns, int x0, BiomePlan.Range near, int gap = Gap)
	{
		BiomePlan.Range? best = null;
		int bestOverlap = 0, start = -1, last = -1, other = 0;
		void Close()
		{
			if (start < 0)
				return;
			var run = new BiomePlan.Range(x0 + start, x0 + last + 1);
			int overlap = run.Overlap(near);
			if (overlap > bestOverlap || overlap == bestOverlap && overlap > 0 && run.Width > best.Value.Width)
				(best, bestOverlap) = (run, overlap);
			start = -1;
		}
		for (int i = 0; i < columns.Count; i++) {
			switch (columns[i]) {
				case Ground.Jungle:
					if (start < 0)
						start = i;
					last = i;
					other = 0;
					break;
				case Ground.Other:
					if (start >= 0 && ++other >= gap)
						Close();
					break;
				case Ground.Blocked:
					Close();
					break;
			}
		}
		Close();
		return best;
	}

	/// <summary>How far a temple's rooms reach from the spot it is built from: sideways, up and down.</summary>
	public readonly record struct Rooms(int Left, int Right, int Up, int Down)
	{
		public int Reach => Math.Max(Left, Right);
	}

	/// <summary>
	/// One temple's rooms as WorldGen.makeTemple lays them out from its spot: 10–16 rooms per 4200 tiles of Terraria's
	/// width, 25–50 tiles wide and 20–35 high (the last one 88–102 by 60–66), each beside the one before, in rows that go
	/// back and forth, each a room longer than the one above it (the first of one or two), none overlapping. The bricks
	/// fill the rooms and the hull between them, so the rooms' bounds are the temple's.
	/// </summary>
	public static Rooms Layout(int featureWidth, Random random)
	{
		double scale = featureWidth / 4200.0;
		int count = random.Next((int)(scale * 10), (int)(scale * 16));
		int dir = random.Next(2) == 0 ? -1 : 1;
		int x = 0, y = 0, rowLength = random.Next(1, 3), inRow = 0;
		int left = 0, right = 0, up = 0, down = 0;
		var placed = new List<(int L, int T, int R, int B)>(count);
		for (int i = 0; i < count; i++) {
			inRow++;
			int nextDir = dir, cx, cy, overlap = -10;
			(int L, int T, int R, int B) room;
			while (true) {
				cx = x;
				cy = y;
				int w = random.Next(25, 50), h = Math.Min(random.Next(20, 35), w);
				if (i == count - 1) {
					w = random.Next(55, 65);
					h = Math.Min(random.Next(45, 50), w);
					w = (int)(w * 1.6);
					h = (int)(h * 1.35);
					cy += random.Next(5, 10);
				}
				if (inRow > rowLength) {
					cy += random.Next(h + 1, h + 3) + overlap;
					cx += random.Next(-5, 6);
					nextDir = -dir;
				}
				else {
					cx += (random.Next(w + 1, w + 3) + overlap) * nextDir;
					cy += random.Next(-5, 6);
				}
				room = (cx - w / 2, cy - h / 2, cx - w / 2 + w, cy - h / 2 + h);
				bool hits = false;
				foreach (var p in placed) {
					hits |= room.L < p.R && p.L < room.R && room.T < p.B && p.T < room.B;
					if (random.Next(100) == 0)
						overlap++;
				}
				if (!hits)
					break;
			}
			if (inRow > rowLength) {
				rowLength++;
				inRow = 1;
			}
			placed.Add(room);
			(dir, x, y) = (nextDir, cx, cy);
			(left, right, up, down) = (Math.Max(left, -room.L), Math.Max(right, room.R), Math.Max(up, -room.T), Math.Max(down, room.B));
		}
		return new Rooms(left, right, up, down);
	}

	private static readonly Dictionary<int, Rooms> Extents = new();

	/// <summary>
	/// How far a temple's rooms reach for Terraria's width <paramref name="featureWidth"/>: sideways and down, 99 temples in
	/// 100 within it; up, all of them (2000 layouts of <see cref="Layout"/>, the same every time).
	/// </summary>
	public static Rooms Extent(int featureWidth)
	{
		lock (Extents) {
			if (Extents.TryGetValue(featureWidth, out Rooms known))
				return known;
			var random = new Random(featureWidth);
			Rooms[] all = Enumerable.Range(0, 2000).Select(_ => Layout(featureWidth, random)).ToArray();
			int Quantile(Func<Rooms, int> of) => all.Select(of).OrderBy(v => v).ElementAt((int)(0.99 * (all.Length - 1)));
			int reach = Quantile(r => r.Reach);
			return Extents[featureWidth] = new Rooms(reach, reach, all.Max(r => r.Up), Quantile(r => r.Down));
		}
	}

	/// <summary>
	/// Where in row <paramref name="y"/> the spot may be for <paramref name="rooms"/> to stay inside the jungle: the columns
	/// <see cref="Rooms.Reach"/> inside the jungle's span (<paramref name="spans"/>, one per band from row
	/// <paramref name="top"/>) in every band from <see cref="Rooms.Up"/> above the row to <see cref="Rooms.Down"/> below.
	/// Null where a band has no span or they leave no room.
	/// </summary>
	public static BiomePlan.Range? SpotColumns(IReadOnlyList<BiomePlan.Range?> spans, int top, int y, Rooms rooms)
	{
		int b0 = (y - rooms.Up - top) / BandRows, b1 = (y + rooms.Down - top) / BandRows;
		if (y - rooms.Up < top || b1 >= spans.Count)
			return null;
		int low = int.MinValue, high = int.MaxValue;
		for (int b = b0; b <= b1; b++) {
			if (spans[b] is not { } span)
				return null;
			low = Math.Max(low, span.Low + rooms.Reach);
			high = Math.Min(high, span.High - rooms.Reach);
		}
		return low < high ? new BiomePlan.Range(low, high) : null;
	}

	/// <summary>The rooms scaled by <paramref name="share"/>: the margin kept as the search relaxes it.</summary>
	public static Rooms Scaled(Rooms rooms, double share) => new((int)(rooms.Left * share), (int)(rooms.Right * share),
		(int)(rooms.Up * share), (int)(rooms.Down * share));

	/// <summary>
	/// The share of the vanilla step's width range for the temple's spot: 0.1 to 0.1 + <paramref name="spread"/> (0.25, then
	/// 0.30 and 0.35) of the world's width from its middle, on the side away from the dungeon (<paramref name="dungeonSide"/>).
	/// </summary>
	public static BiomePlan.Range VanillaColumns(int worldWidth, int dungeonSide, double spread)
	{
		int a = (int)((0.1 * -dungeonSide + 0.5) * worldWidth), b = (int)(((0.1 + spread) * -dungeonSide + 0.5) * worldWidth);
		return new BiomePlan.Range(Math.Min(a, b), Math.Max(a, b));
	}
}
