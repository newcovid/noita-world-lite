using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// A Noita wang tile template (data/wang_tiles/*.png): Sean Barrett's stb_herringbone_wang_tile image format, the corner
/// variant Noita uses. The header is the last 9 bytes of the first row, read backwards, each XOR (i × 55); tiles sit in
/// the enumeration order of stb's template, so a tile's place gives its corner colours. Horizontal tiles are 2s × s,
/// vertical ones s × 2s, each in a cell with a 1-pixel frame (s = short side). Corners: a b c over d e f (horizontal),
/// a b c down the left side and d e f down the right (vertical); corner (i, j) of the output grid has colour class
/// (i - j + 1) mod 4.
/// </summary>
public sealed class WangTemplate
{
	public sealed class WangTile
	{
		public int A, B, C, D, E, F;
		public uint[] Pixels; // RGBA, row-major, Width × Height
		public int Width, Height;
	}

	public readonly int[] NumColor = new int[4];
	public int VaryX, VaryY, ShortSide;
	public bool IsCorner;
	public readonly List<WangTile> HTiles = new(), VTiles = new();
	private readonly Dictionary<long, List<WangTile>> _hByCorners = new(), _vByCorners = new();

	public static WangTemplate Parse(PngImage img)
	{
		var t = new WangTemplate();
		var header = new byte[9];
		int rowBytes = img.Width * 3;
		for (int i = 0; i < 9; i++) {
			int b = rowBytes - 1 - i; // byte index in an RGB row
			uint px = img.GetPixel(b / 3, 0);
			int channel = b % 3; // 0 R, 1 G, 2 B
			byte v = channel switch { 0 => (byte)(px & 0xFF), 1 => (byte)(px >> 8 & 0xFF), _ => (byte)(px >> 16 & 0xFF) };
			header[i] = (byte)(v ^ (i * 55));
		}
		if (header[7] != 0xC0)
			throw new NotSupportedException("only corner-type wang templates are supported (header[7] = " + header[7] + ")");
		t.IsCorner = true;
		for (int i = 0; i < 4; i++)
			t.NumColor[i] = Math.Max(1, (int)header[i]);
		t.VaryX = Math.Max(1, (int)header[4]);
		t.VaryY = Math.Max(1, (int)header[5]);
		t.ShortSide = header[6];
		int s = t.ShortSide;
		int[] nc = t.NumColor;
		int ypos = 2;
		for (int k = 0; k < nc[2]; k++)
			for (int j = 0; j < nc[1]; j++)
				for (int i = 0; i < nc[0]; i++)
					for (int q = 0; q < t.VaryY; q++) {
						int xpos = 0;
						for (int v = 0; v < t.VaryX; v++)
							for (int c = 0; c < nc[3]; c++)
								for (int b = 0; b < nc[2]; b++)
									for (int a = 0; a < nc[1]; a++) {
										t.Add(t.HTiles, t._hByCorners, img, xpos, ypos, 2 * s, s, a, b, c, i, j, k);
										xpos += 2 * s + 3;
									}
						ypos += s + 3;
					}
		ypos += 2;
		for (int k = 0; k < nc[3]; k++)
			for (int j = 0; j < nc[0]; j++)
				for (int i = 0; i < nc[1]; i++)
					for (int q = 0; q < t.VaryX; q++) {
						int xpos = 0;
						for (int v = 0; v < t.VaryY; v++)
							for (int c = 0; c < nc[2]; c++)
								for (int b = 0; b < nc[3]; b++)
									for (int a = 0; a < nc[0]; a++) {
										t.Add(t.VTiles, t._vByCorners, img, xpos, ypos, s, 2 * s, a, b, c, i, j, k);
										xpos += s + 3;
									}
						ypos += 2 * s + 3;
					}
		return t;
	}

	private static long Key(int a, int b, int c, int d, int e, int f) => ((((((long)a * 64 + b) * 64 + c) * 64 + d) * 64 + e) * 64) + f;

	private void Add(List<WangTile> list, Dictionary<long, List<WangTile>> byCorners, PngImage img, int x0, int y0, int w, int h,
		int a, int b, int c, int d, int e, int f)
	{
		var tile = new WangTile { A = a, B = b, C = c, D = d, E = e, F = f, Width = w, Height = h, Pixels = new uint[w * h] };
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				int px = x0 + 1 + x, py = y0 + 1 + y;
				tile.Pixels[y * w + x] = px < img.Width && py < img.Height ? img.GetPixel(px, py) : 0xFF000000;
			}
		list.Add(tile);
		long key = Key(a, b, c, d, e, f);
		if (!byCorners.TryGetValue(key, out var l))
			byCorners[key] = l = new List<WangTile>();
		l.Add(tile);
	}

	/// <summary>
	/// stb's STB_HBWANG_RAND as Noita builds it (world generation): a Park–Miller state seeded with a try's seed, each
	/// number the next state × 2147483645 / (2³¹ − 1), truncated.
	/// </summary>
	public sealed class Rand
	{
		private const double Unit = 4.656612875e-10;
		private double _state;

		public Rand(double seed)
		{
			_state = (int)seed;
			Entities.NoitaRandom.Step(ref _state);
		}

		public uint Next()
		{
			Entities.NoitaRandom.Step(ref _state);
			return unchecked((uint)(long)Math.Truncate(_state * Unit * 2147483645.0));
		}
	}

	/// <summary>stb's maximum map size in short sides (STB_HBWANG_MAX_X and _Y).</summary>
	public const int MaxSides = 100;

	/// <summary>
	/// A herringbone map of w × h template pixels (RGBA, row-major) as Noita makes it (stb_herringbone_wang_tile's corner
	/// path): h + 4 rows are generated and the top 4 dropped. Corner colours row by row over w/s + 6 by (h + 4)/s + 6
	/// corners, colour class (i − j + 1) mod 4, then stb's pass that breaks up repeated corners; horizontal
	/// tiles at i ≡ j (mod 4) from row −1 (those wholly left of or above the map left out), vertical ones three units on;
	/// each tile one of those whose six corners match, at random in the template's order. When no tile matches, the map
	/// stops there and the rest stays black (<paramref name="complete"/> false); null when the map is larger than stb's
	/// limit.
	/// </summary>
	public uint[] Generate(int w, int h, Rand rng, out bool complete)
	{
		complete = false;
		int s = ShortSide, H = h + 4;
		int xmax = w / s + 6, ymax = H / s + 6;
		if (xmax > MaxSides + 6 || ymax > MaxSides + 6)
			return null;
		var output = new uint[w * H];
		var c = new int[ymax, xmax];
		int[] nc = NumColor;
		for (int j = 0; j < ymax; j++)
			for (int i = 0; i < xmax; i++)
				c[j, i] = (int)(rng.Next() % (uint)nc[(i - j + 1) & 3]);
		// stb's repetition reduction: a 2×3 or 3×2 block of corners equal along the diagonal changes one colour
		bool M(int x, int y) => c[y, x] == c[y + 1, x + 1];
		for (int j = 0; j < ymax - 3; j++)
			for (int i = 0; i < xmax - 3; i++) {
				int n1 = nc[(i - j + 1) & 3], n2 = nc[(i - j + 2) & 3];
				if (M(i, j) && M(i, j + 1) && M(i, j + 2) && M(i + 1, j) && M(i + 1, j + 1) && M(i + 1, j + 2) && n1 > 1)
					c[j + 1, i + 1] = (int)((c[j + 1, i + 1] + 1 + rng.Next() % (uint)(n1 - 1)) % (uint)n1);
				if (M(i, j) && M(i + 1, j) && M(i + 2, j) && M(i, j + 1) && M(i + 1, j + 1) && M(i + 2, j + 1) && n2 > 1)
					c[j + 1, i + 2] = (int)((c[j + 1, i + 2] + 1 + rng.Next() % (uint)(n2 - 1)) % (uint)n2);
			}
		int ypos = -s;
		for (int j = -1; ypos < H; j++, ypos += s) {
			int phase = j & 3;
			for (int i = phase == 0 ? 0 : phase - 4; ; i += 4) {
				int xpos = i * s;
				if (xpos >= w)
					break;
				if (xpos + 2 * s >= 0 && ypos >= 0) {
					if (Pick(_hByCorners, rng, c[j + 2, i + 2], c[j + 2, i + 3], c[j + 2, i + 4], c[j + 3, i + 2], c[j + 3, i + 3], c[j + 3, i + 4]) is not { } ht)
						return Drop(output, w, h);
					Blit(output, w, H, ht, xpos, ypos);
				}
				if (xpos + 3 * s < w) {
					if (Pick(_vByCorners, rng, c[j + 2, i + 5], c[j + 3, i + 5], c[j + 4, i + 5], c[j + 2, i + 6], c[j + 3, i + 6], c[j + 4, i + 6]) is not { } vt)
						return Drop(output, w, h);
					Blit(output, w, H, vt, xpos + 3 * s, ypos);
				}
			}
		}
		complete = true;
		return Drop(output, w, h);
	}

	/// <summary>The map without the 4 rows generated over it.</summary>
	private static uint[] Drop(uint[] output, int w, int h)
	{
		var map = new uint[w * h];
		Array.Copy(output, 4 * w, map, 0, w * h);
		for (int i = 0; i < map.Length; i++)
			if (map[i] == 0)
				map[i] = 0xFF000000;
		return map;
	}

	private static WangTile Pick(Dictionary<long, List<WangTile>> byCorners, Rand rng, int a, int b, int c, int d, int e, int f)
	{
		if (!byCorners.TryGetValue(Key(a, b, c, d, e, f), out var l) || l.Count == 0)
			return null;
		return l[(int)(rng.Next() % (uint)l.Count)];
	}

	private static void Blit(uint[] output, int w, int h, WangTile t, int x0, int y0)
	{
		for (int y = 0; y < t.Height; y++) {
			int oy = y0 + y;
			if (oy < 0 || oy >= h)
				continue;
			for (int x = 0; x < t.Width; x++) {
				int ox = x0 + x;
				if (ox < 0 || ox >= w)
					continue;
				output[oy * w + ox] = t.Pixels[y * t.Width + x];
			}
		}
	}
}
