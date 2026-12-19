using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Noita's world wang image (world generation): one map per biome region, made from the world seed, laid into one
/// image of (W × 512)/10 × (H × 512)/10 pixels that terrain is sampled from (a pixel per 10 Noita pixels).
/// <list type="bullet">
/// <item>Regions: the biome map row by row; at the first cell of a wang biome not yet taken, the bounding box of its
/// 4-connected cells of that biome; every cell of the biome inside the box takes the box's map.</item>
/// <item>Size: ((x1 + 1) × 512)/10 − (x0 × 512)/10 by the same in y, at most 1024; the map's pixel (lx, ly) is the
/// image's (lx + (x0 × 512)/10, ly + (y0 × 512)/10).</item>
/// <item>Seed: world seed + NEW_GAME_PLUS_COUNT (halved at 2³¹ − 1 or more) starts a Park–Miller state, stepped once
/// and then (width mod 11) + (seed mod 12) times; each of up to 100 tries steps it once and seeds stb's generator
/// with the state × 2147483645 / (2³¹ − 1).</item>
/// <item>A try: the herringbone map (<see cref="WangTemplate.Generate"/>); coalmine's and excavationsite's pixel-scene
/// markers clear white rectangles; maps up to 205 pixels high must have a path from the top row to the bottom (see
/// <see cref="FindPath"/>), else the next try. After the tries the rectangles are black, then RandomColor recolours
/// each 4-connected patch of an input colour from the same state.</item>
/// </list>
/// </summary>
public sealed class WangWorld
{
	private const double Unit = 4.656612875e-10;
	private const int Cell = BiomeTable.CellSize, MaxSide = 1024, PathHeightLimit = 205;
	private const int PathMinX = 159, PathMaxX = 223; // BIOME_PATH_FIND_WORLD_POS_MIN_X / _MAX_X
	private const float RandomBlockChance = 0.5f;     // BIOME_RANDOM_BLOCK_CHANCE
	private const int Tries = 100;
	public const string Coalmine = "data/wang_tiles/coalmine.png", Excavationsite = "data/wang_tiles/excavationsite.png";
	public const string CoalmineExtra = "data/wang_tiles/extra_layers/coalmine.png";

	/// <summary>Noita's packed pixel for a colour written 0xRRGGBB.</summary>
	private static uint Px(uint rgb) => 0xFF000000 | (rgb >> 16 & 0xFF) | (rgb & 0xFF00) | (rgb & 0xFF) << 16;

	private static readonly uint Black = Px(0), White = Px(0xFFFFFF), Coffee = Px(0xC0FFEE);
	private static readonly uint[] SceneMarkers = {
		Px(0xFF00FF), Px(0xFF0080), Px(0xFF0AFF), Px(0xC35700), Px(0x00AC64), Px(0x00AC6E), Px(0x7868FF),
		Px(0x70D79E), Px(0x70D79F), Px(0x70D7A0), Px(0x70D7A1),
	};

	private static readonly ConcurrentDictionary<string, bool> Noted = new();

	/// <summary>Records a step taken where Noita's own is not known (world generation), once.</summary>
	public static void Note(string what) => Noted.TryAdd(what, false);

	/// <summary>The notes not handed out yet, for the host to log once each.</summary>
	public static List<string> TakeNotes()
	{
		var list = new List<string>();
		foreach (string k in Noted.Keys)
			if (Noted.TryUpdate(k, true, false))
				list.Add(k);
		return list;
	}

	/// <summary>One biome region: its box on the biome map (cells, inclusive) and its map.</summary>
	public sealed class Region
	{
		public string Biome;
		public int X0, Y0, X1, Y1, W, H;
		public uint[] Map;
		/// <summary>The path a try found from the top row to the bottom (map pixels), or null.</summary>
		public HashSet<int> Path;
		/// <summary>
		/// After the try that found the path: the passable pixels flooded again from its top run (map pixels, non-zero
		/// where reached), the open path a spawn pixel next to them is on; null for maps without a path check.
		/// </summary>
		public byte[] Reached;
		public int TriesUsed;
		public bool Found;
		/// <summary>The image pixel of the map's corner: ((x0 × 512)/10, (y0 × 512)/10).</summary>
		public int ImageX => X0 * Cell / 10;
		public int ImageY => Y0 * Cell / 10;
	}

	public readonly int MapWidth, MapHeight, Width, Height;
	public readonly double OffX, OffY;
	public readonly List<Region> Regions = new();
	/// <summary>The image, Noita's packed pixels, row by row; black where no wang biome lies.</summary>
	public readonly uint[] Image;
	private readonly Region[] _byCell;

	/// <param name="biomeAt">The biome file of a biome-map cell (column, row), or null.</param>
	/// <param name="isWang">Whether a biome is made from a wang map (a template or a static tile).</param>
	/// <param name="make">Makes a region's map (<see cref="Make"/>, from the generator's data).</param>
	public WangWorld(int mapWidth, int mapHeight, int offsetY, Func<int, int, string> biomeAt, Func<string, bool> isWang, Action<Region> make)
	{
		MapWidth = mapWidth;
		MapHeight = mapHeight;
		Width = mapWidth * Cell / 10;
		Height = mapHeight * Cell / 10;
		OffX = mapWidth * 0.5 * Cell;
		OffY = offsetY * (double)Cell;
		_byCell = new Region[mapWidth * mapHeight];
		var visited = new bool[mapWidth * mapHeight];
		for (int y = 0; y < mapHeight; y++)
			for (int x = 0; x < mapWidth; x++) {
				string b = biomeAt(x, y);
				if (visited[y * mapWidth + x] || b == null || !isWang(b))
					continue;
				var (x0, y0, x1, y1) = Component(x, y, b, biomeAt);
				var r = new Region { Biome = b, X0 = x0, Y0 = y0, X1 = x1, Y1 = y1 };
				r.W = Math.Clamp((x1 + 1) * Cell / 10 - x0 * Cell / 10, 1, MaxSide);
				r.H = Math.Clamp((y1 + 1) * Cell / 10 - y0 * Cell / 10, 1, MaxSide);
				for (int cy = y0; cy <= y1; cy++)
					for (int cx = x0; cx <= x1; cx++)
						if (biomeAt(cx, cy) == b) {
							visited[cy * mapWidth + cx] = true;
							_byCell[cy * mapWidth + cx] = r;
						}
				Regions.Add(r);
			}
		Parallel.ForEach(Regions, make);
		Image = new uint[Width * Height];
		Array.Fill(Image, Black);
		for (int cy = 0; cy < mapHeight; cy++)
			for (int cx = 0; cx < mapWidth; cx++) {
				if (_byCell[cy * mapWidth + cx] is not { Map: { } map } r)
					continue;
				// a box taller or wider than the map's 1024 pixels reads it again from its start (as one run of pixels)
				for (int iy = cy * Cell / 10; iy < (cy + 1) * Cell / 10 && iy < Height; iy++)
					for (int ix = cx * Cell / 10; ix < (cx + 1) * Cell / 10 && ix < Width; ix++)
						Image[iy * Width + ix] = map[((iy - r.ImageY) * r.W + ix - r.ImageX) % map.Length];
			}
	}

	/// <summary>The region whose map covers a biome-map cell, or null.</summary>
	public Region At(int cx, int cy) => (uint)cx < (uint)MapWidth && (uint)cy < (uint)MapHeight ? _byCell[cy * MapWidth + cx] : null;

	/// <summary>The image's pixel at (x, y), wrapping both ways as Noita reads it.</summary>
	public uint Pixel(int x, int y) => Image[Mod(y, Height) * Width + Mod(x, Width)];

	private static int Mod(int a, int n) => (a % n + n) % n;

	/// <summary>The biome-map cell an image pixel was blitted from: the cell whose [(c × 512)/10, ((c + 1) × 512)/10) holds it.</summary>
	private static int CellOf(int p)
	{
		int c = p * 10 / Cell;
		while ((c + 1) * Cell / 10 <= p)
			c++;
		while (c > 0 && c * Cell / 10 > p)
			c--;
		return c;
	}

	/// <summary>The bounding box of the 4-connected cells of a biome from (x, y) (flood order left, up, right, down).</summary>
	private (int, int, int, int) Component(int x, int y, string b, Func<int, int, string> biomeAt)
	{
		int x0 = x, y0 = y, x1 = x, y1 = y;
		var seen = new HashSet<int> { y * MapWidth + x };
		var stack = new Stack<(int, int)>();
		stack.Push((x, y));
		while (stack.Count > 0) {
			var (cx, cy) = stack.Pop();
			x0 = Math.Min(x0, cx);
			y0 = Math.Min(y0, cy);
			x1 = Math.Max(x1, cx);
			y1 = Math.Max(y1, cy);
			foreach (var (nx, ny) in new[] { (cx - 1, cy), (cx, cy - 1), (cx + 1, cy), (cx, cy + 1) })
				if ((uint)nx < (uint)MapWidth && (uint)ny < (uint)MapHeight && biomeAt(nx, ny) == b && seen.Add(ny * MapWidth + nx))
					stack.Push((nx, ny));
		}
		return (x0, y0, x1, y1);
	}

	// ---- one region ---------------------------------------------------------------------------------------------

	/// <summary>A Park–Miller state seeded from a 32-bit seed as Noita does (halved at 2³¹ − 1 or more, stepped once).</summary>
	private static double Seeded(uint seed)
	{
		double d = seed;
		if (d >= 2147483647.0)
			d *= 0.5;
		double state = (int)d;
		NoitaRandom.Step(ref state);
		return state;
	}

	/// <summary>
	/// Makes a region's map. <paramref name="template"/>: the biome's template, or null for a static tile, whose image
	/// <paramref name="staticImage"/> is the map from its corner; <paramref name="templateFile"/> names it (coalmine's and
	/// excavationsite's have their own steps); <paramref name="extraLayer"/>: coalmine's extra layer;
	/// <paramref name="randomColors"/>: the biome's RandomColor inputs and outputs (packed pixels); <paramref name="limits"/>:
	/// wang_scripts.csv's spawn colours (packed pixels) with in-path or outside-path limits (<see cref="SpawnLimits"/>).
	/// </summary>
	public static void Make(Region r, uint worldSeed, int newGamePlus, double offX, WangTemplate template, string templateFile, PngImage staticImage,
		PngImage extraLayer, IReadOnlyDictionary<uint, uint[]> randomColors, IReadOnlyDictionary<uint, SpawnLimit> limits = null)
	{
		uint seed = unchecked(worldSeed + (uint)newGamePlus);
		double state = Seeded(seed);
		for (int k = (int)((uint)r.W % 11 + seed % 12); k > 0; k--)
			NoitaRandom.Step(ref state);
		int w = r.W, h = r.H;
		uint[] map = null;
		var rects = new List<(int x, int y, int w, int h)>();
		if (template == null) {
			map = new uint[w * h];
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
					map[y * w + x] = staticImage != null && x < staticImage.Width && y < staticImage.Height ? staticImage.GetPixel(x, y) | 0xFF000000 : Black;
		}
		else {
			bool scenes = templateFile == Coalmine || templateFile == Excavationsite;
			for (int t = 0; t < Tries; t++) {
				NoitaRandom.Step(ref state);
				var rng = new WangTemplate.Rand(state * Unit * 2147483645.0);
				map = template.Generate(w, h, rng, out bool complete) ?? Filled(w, h, Black);
				if (!complete)
					Note($"the wang map of {r.Biome} stopped where no tile matched; the rest is black (Noita leaves its buffer as it was)");
				r.TriesUsed = t + 1;
				rects.Clear();
				if (scenes)
					SceneRects(map, w, h, rects);
				if (h > PathHeightLimit) {
					r.Found = true;
					break;
				}
				if (FindPath(r, map, w, h, worldSeed, offX, templateFile, extraLayer, limits)) {
					r.Found = true;
					break;
				}
			}
			foreach (var (x, y, rw, rh) in rects)
				Fill(map, w, x, y, rw, rh, Black);
		}
		RandomColor(map, w, h, ref state, randomColors);
		r.Map = map;
	}

	private static uint[] Filled(int w, int h, uint c)
	{
		var a = new uint[w * h];
		Array.Fill(a, c);
		return a;
	}

	private static void Fill(uint[] map, int w, int x0, int y0, int rw, int rh, uint c)
	{
		for (int y = y0; y < y0 + rh; y++)
			for (int x = x0; x < x0 + rw; x++)
				map[y * w + x] = c;
	}

	private static bool IsBlack(uint p) => (p & 0xFFFFFF) == 0;

	/// <summary>
	/// Coalmine's and excavationsite's pixel-scene markers: each marks the black rectangle down and right of it, as long
	/// as the black runs right and down from the pixel diagonally below it; filled white during the tries.
	/// </summary>
	private static void SceneRects(uint[] map, int w, int h, List<(int, int, int, int)> rects)
	{
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				if (Array.IndexOf(SceneMarkers, map[y * w + x] | 0xFF000000) < 0)
					continue;
				int rx = 0, ry = 0;
				while (x + 1 + rx < w && y + 1 < h && IsBlack(map[(y + 1) * w + x + 1 + rx]) && rx < 10000)
					rx++;
				while (y + 1 + ry < h && x + 1 < w && IsBlack(map[(y + 1 + ry) * w + x + 1]) && ry < 10000)
					ry++;
				Fill(map, w, x + 1, y + 1, rx, ry, White);
				rects.Add((x + 1, y + 1, rx, ry));
			}
	}

	private static bool Passable(uint p) => IsBlack(p) || (p | 0xFF000000) == Coffee;

	/// <summary>The maximal passable runs of a row, left to right, sorted as Noita sorts them (short runs last).</summary>
	private static List<(int x, int y, int len)> Runs(uint[] map, int w, int y)
	{
		var runs = new List<(int x, int y, int len)>();
		for (int x = 0; x < w;) {
			if (!Passable(map[y * w + x])) {
				x++;
				continue;
			}
			int len = 0;
			while (x + len < w && Passable(map[y * w + x + len]))
				len++;
			runs.Add((x, y, len));
			x += len + 1;
		}
		runs.Sort((a, b) => Key(a).CompareTo(Key(b)));
		return runs;
	}

	private static float Key((int x, int y, int len) r) => r.x + r.len / 2 + (r.len < 7 ? 2048 : 0);

	/// <summary>
	/// The path check of a try: passable pixels are black and C0FFEE. From each run of the top row in turn (coalmine:
	/// from x 142, after its extra layer; other maps under the mountain: from the column at world x 159–223, opened
	/// 7 rows deep), a breadth-first search (down, left, right, up) until a run of the bottom row is reached at its
	/// middle. Then C0FFEE patches the path crosses are black; every other C0FFEE patch is white or black at random from
	/// the world seed (<see cref="RandomBlocks"/>), on a failed try too.
	/// </summary>
	private static bool FindPath(Region r, uint[] map, int w, int h, uint worldSeed, double offX, string templateFile, PngImage extra,
		IReadOnlyDictionary<uint, SpawnLimit> limits)
	{
		List<(int x, int y, int len)> top = Runs(map, w, 0), bottom = Runs(map, w, h - 1);
		bool coalmine = templateFile == Coalmine;
		if (coalmine) {
			top = new List<(int, int, int)> { (142, 0, 12) };
			if (extra != null)
				for (int y = 0; y < Math.Min(h, extra.Height); y++)
					for (int x = 0; x < Math.Min(w, extra.Width); x++) {
						uint e = extra.GetPixel(x, y);
						if ((e & 0xFFFFFF) == (Px(0x000042) & 0xFFFFFF))
							map[y * w + x] = Black;
						else if (e >> 24 != 0 && (e & 0xFFFFFF) != 0)
							map[y * w + x] = e | 0xFF000000;
					}
		}
		else {
			double regionX = r.X0 * (double)Cell - offX;
			int a = (int)((PathMinX - regionX) / 10), span = (PathMaxX - PathMinX) / 10;
			if (a >= 0 && a < w && a + span >= 0 && a + span < w && h >= 7) {
				top = new List<(int, int, int)> { (a, 0, span / 10) };
				for (int y = 0; y <= 6; y++)
					for (int x = a; x <= a + span; x++)
						map[y * w + x] = Black;
			}
		}
		var field = new byte[w * h];
		int found = -1, start = -1;
		foreach (var (sx0, sy, len) in top) {
			Array.Clear(field);
			int sx = sx0 + len / 2;
			if ((uint)sx >= (uint)w || !Passable(map[sy * w + sx]))
				continue;
			int maxY = Bfs(map, w, h, sx, sy, field);
			if (maxY < h - 1)
				continue;
			foreach (var (bx, by, blen) in bottom)
				if (field[by * w + bx + blen / 2] != 0) {
					found = by * w + bx + blen / 2;
					break;
				}
			if (found >= 0) {
				start = sy * w + sx;
				r.Path = Trace(field, w, found, start);
				break;
			}
		}
		var visited = new bool[w * h];
		if (found < 0) {
			RandomBlocks(map, w, h, worldSeed, visited);
			return false;
		}
		if (coalmine) {
			for (int y = 0; y < Math.Min(15, h); y++)
				for (int x = 140; x < Math.Min(158, w); x++)
					if ((map[y * w + x] & 0xFFFFFF) == 0xFEFEFE)
						map[y * w + x] = Black;
			if (extra != null)
				for (int y = 0; y < Math.Min(h, extra.Height); y++)
					for (int x = 0; x < Math.Min(w, extra.Width); x++)
						if ((extra.GetPixel(x, y) & 0xFFFFFF) == (Px(0x004200) & 0xFFFFFF))
							map[y * w + x] = Black;
		}
		foreach (int p in r.Path)
			if ((map[p] | 0xFF000000) == Coffee)
				Flood(map, w, h, p % w, p / w, Coffee, Black, visited);
		RandomBlocks(map, w, h, worldSeed, visited);
		var reached = new byte[w * h];
		Bfs(map, w, h, start % w, start / w, reached);
		r.Reached = reached;
		if (limits is { Count: > 0 })
			SpawnLimits(map, w, h, reached, worldSeed, limits);
		return true;
	}

	/// <summary>
	/// A spawn call's is_open_path for the spawn pixel at image (x, y): the pixel or one of its side neighbours was
	/// reached by the flood from the path's top run (<see cref="Region.Reached"/>); false where the map had no path check.
	/// </summary>
	public bool OpenPath(int x, int y)
	{
		x = Mod(x, Width);
		y = Mod(y, Height);
		int cx = x * 10 / Cell, cy = y * 10 / Cell;
		while (cx > 0 && x < cx * Cell / 10) cx--;
		while (x >= (cx + 1) * Cell / 10) cx++;
		while (cy > 0 && y < cy * Cell / 10) cy--;
		while (y >= (cy + 1) * Cell / 10) cy++;
		if (At(cx, cy) is not { Reached: { } reached } r)
			return false;
		int lx = x - r.ImageX, ly = y - r.ImageY;
		bool Hit(int px, int py) => (uint)px < (uint)r.W && (uint)py < (uint)r.H && reached[py * r.W + px] != 0;
		return Hit(lx, ly) || Hit(lx - 1, ly) || Hit(lx + 1, ly) || Hit(lx, ly - 1) || Hit(lx, ly + 1);
	}

	/// <summary>A spawn colour's limits in and outside the path (wang_scripts.csv; −1: none).</summary>
	public readonly record struct SpawnLimit(uint Argb, int InMin, int InMax, int OutMin, int OutMax);

	/// <summary>
	/// After a path is found: the passable pixels reached from the winning top run, flooded again; a pixel of a limited
	/// spawn colour is in the path when it or a side neighbour was reached. Its pixels in a shuffle from the world seed,
	/// each colour (in ascending order) draws a cap in and a cap outside the path from the seed's stream, and the pixels
	/// past a cap become black (air).
	/// </summary>
	private static void SpawnLimits(uint[] map, int w, int h, byte[] field, uint worldSeed, IReadOnlyDictionary<uint, SpawnLimit> limits)
	{
		bool Reached(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && field[y * w + x] != 0;
		var records = new List<(int i, uint colour, bool inPath)>();
		for (int i = 0; i < map.Length; i++)
			if (limits.ContainsKey(map[i] | 0xFF000000)) {
				int x = i % w, y = i / w;
				records.Add((i, map[i] | 0xFF000000, Reached(x, y) || Reached(x - 1, y) || Reached(x + 1, y) || Reached(x, y - 1) || Reached(x, y + 1)));
			}
		double state = Seeded(worldSeed);
		for (int i = records.Count - 1; i >= 0; i--) {
			NoitaRandom.Step(ref state);
			int j = (int)(state * Unit * (i + 1));
			(records[i], records[j]) = (records[j], records[i]);
		}
		double caps = Seeded(worldSeed);
		int Cap(int min, int max)
		{
			if (min == -1 || max == -1)
				return -1;
			NoitaRandom.Step(ref caps);
			return min + (int)((max - min + 1) * caps * Unit);
		}
		foreach (var (colour, l) in limits.OrderBy(p => p.Value.Argb)) {
			int capIn = Cap(l.InMin, l.InMax), capOut = Cap(l.OutMin, l.OutMax), inCount = 0, outCount = 0;
			for (int k = 0; k < records.Count;) {
				var (i, c, inPath) = records[k];
				if (c != colour) {
					k++;
					continue;
				}
				int n = inPath ? ++inCount : ++outCount, cap = inPath ? capIn : capOut;
				if (cap == -1 || n <= cap) {
					k++;
					continue;
				}
				map[i] = Black;
				records[k] = records[^1];
				records.RemoveAt(records.Count - 1);
			}
		}
	}

	/// <summary>Breadth-first over passable pixels, each marked with the step that reached it; the deepest row reached.</summary>
	private static int Bfs(uint[] map, int w, int h, int sx, int sy, byte[] field)
	{
		var queue = new Queue<int>();
		queue.Enqueue(sy * w + sx);
		int maxY = sy;
		while (queue.Count > 0) {
			int p = queue.Dequeue(), x = p % w, y = p / w;
			maxY = Math.Max(maxY, y);
			// down (entered from above), left (from the right), right (from the left), up (from below)
			Visit(x, y + 1, 2);
			Visit(x - 1, y, 5);
			Visit(x + 1, y, 4);
			Visit(x, y - 1, 3);
		}
		return maxY;

		void Visit(int x, int y, byte from)
		{
			if ((uint)x >= (uint)w || (uint)y >= (uint)h)
				return;
			int i = y * w + x;
			if (field[i] != 0 || !Passable(map[i]))
				return;
			field[i] = from;
			queue.Enqueue(i);
		}
	}

	private static HashSet<int> Trace(byte[] field, int w, int end, int start)
	{
		var path = new HashSet<int>();
		for (int p = end, guard = field.Length; p != start && guard > 0; guard--) {
			path.Add(p);
			int x = p % w, y = p / w;
			switch (field[p]) {
				case 2: y--; break;
				case 3: y++; break;
				case 4: x--; break;
				case 5: x++; break;
				default: return path;
			}
			p = y * w + x;
		}
		return path;
	}

	/// <summary>Fills the 4-connected patch of colour <paramref name="from"/> at (x, y) with <paramref name="to"/>.</summary>
	private static void Flood(uint[] map, int w, int h, int x, int y, uint from, uint to, bool[] visited)
	{
		var stack = new Stack<int>();
		stack.Push(y * w + x);
		while (stack.Count > 0) {
			int p = stack.Pop();
			if (visited[p] || (map[p] | 0xFF000000) != (from | 0xFF000000))
				continue;
			visited[p] = true;
			map[p] = to;
			int px = p % w, py = p / w;
			if (px > 0) stack.Push(p - 1);
			if (py > 0) stack.Push(p - w);
			if (px < w - 1) stack.Push(p + 1);
			if (py < h - 1) stack.Push(p + w);
		}
	}

	/// <summary>
	/// C0FFEE patches not on the path, row by row: each white when the next number of a state seeded from the world
	/// seed (anew each time) is below BIOME_RANDOM_BLOCK_CHANCE, else black.
	/// </summary>
	private static void RandomBlocks(uint[] map, int w, int h, uint worldSeed, bool[] visited)
	{
		double state = Seeded(worldSeed);
		for (int i = 0; i < map.Length; i++) {
			if (visited[i] || (map[i] | 0xFF000000) != Coffee)
				continue;
			NoitaRandom.Step(ref state);
			Flood(map, w, h, i % w, i / w, Coffee, (float)(state * Unit) < RandomBlockChance ? White : Black, visited);
		}
	}

	/// <summary>RandomColor: row by row, each pixel of an input colour draws an output for its 4-connected patch.</summary>
	private static void RandomColor(uint[] map, int w, int h, ref double state, IReadOnlyDictionary<uint, uint[]> colors)
	{
		if (colors == null || colors.Count == 0)
			return;
		var visited = new bool[w * h];
		for (int i = 0; i < map.Length; i++) {
			uint p = map[i] | 0xFF000000;
			if (IsBlack(p) || !colors.TryGetValue(p, out uint[] outs) || outs.Length == 0)
				continue;
			NoitaRandom.Step(ref state);
			int k = (int)(state * Unit * outs.Length);
			Flood(map, w, h, i % w, i / w, p, outs[Math.Min(k, outs.Length - 1)], visited);
		}
	}
}
