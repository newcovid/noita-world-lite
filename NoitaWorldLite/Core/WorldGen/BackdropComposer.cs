using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// One biome's background: Noita's tiled image, its four edge strips and the priority that decides whose edge shows
/// where two backgrounds meet (biome XML: background_image, background_edge_left/right/top/bottom,
/// background_edge_priority). A strip is 64 px deep and 640 long, a 512-px side with 64 px of tapered corner at each
/// end; its outer side (the one it is named after) is a jagged rocky outline, its inner side solid.
/// </summary>
public sealed class BackdropStyle
{
	public PngImage Image;
	public PngImage Left, Right, Top, Bottom;
	public int Priority;
	public StaticBackdropMask Mask;
	/// <summary>Breaks priority ties the same way from both sides (the biome file).</summary>
	public string Key = "";

	/// <summary>The strip on the side facing direction <paramref name="dir"/> (0 left, 1 right, 2 up, 3 down).</summary>
	public PngImage Edge(int dir) => dir switch { 0 => Left, 1 => Right, 2 => Top, _ => Bottom };

	private uint[] _pixels;

	/// <summary>The image's pixels, opaque, row by row (made once; any thread).</summary>
	public uint[] Pixels
	{
		get {
			if (_pixels == null && Image is { Width: > 0 } img) {
				var p = new uint[img.Width * img.Height];
				for (int k = 0; k < p.Length; k++)
					p[k] = img.GetPixel(k % img.Width, k / img.Width) | 0xFF000000;
				_pixels = p;
			}
			return _pixels;
		}
	}

	public const string PlainCave = "data/weather_gfx/background_cave_02.png";

	/// <summary>
	/// A biome's style from its XML, images by <paramref name="image"/> (null when missing). A biome without a background
	/// of its own gets Noita's plain cave background; strips the XML doesn't name are looked for by the image's name
	/// (data/weather_gfx/edges/&lt;image&gt;_left.png and so on).
	/// </summary>
	public static BackdropStyle For(BiomeDef def, Func<string, PngImage> image)
	{
		string bg = def?.BackgroundImage ?? "";
		PngImage img = bg.StartsWith("data/", StringComparison.Ordinal) ? image(bg) : null;
		if (img == null)
			img = image(bg = PlainCave);
		var s = new BackdropStyle { Image = img, Key = def?.File ?? "" };
		string Attr(string name) => def != null && def.TopologyAttrs.TryGetValue(name, out string v) && v.StartsWith("data/", StringComparison.Ordinal) ? v : null;
		string stem = "data/weather_gfx/edges/" + System.IO.Path.GetFileNameWithoutExtension(bg);
		PngImage Strip(string side, bool across)
		{
			PngImage p = (Attr("background_edge_" + side) is { } f ? image(f) : null) ?? image($"{stem}_{side}.png");
			int depth = across ? p?.Width ?? 0 : p?.Height ?? 0;
			return depth == BackdropComposer.StripDepth ? p : null;
		}
		s.Left = Strip("left", true);
		s.Right = Strip("right", true);
		s.Top = Strip("top", false);
		s.Bottom = Strip("bottom", false);
		if (def != null && def.TopologyAttrs.TryGetValue("background_edge_priority", out string pr))
			int.TryParse(pr.Trim(), out s.Priority);
		return s;
	}
}

/// <summary>
/// Noita's backgrounds over an area of tiles, meeting the way Noita's do: where two
/// biomes' backgrounds meet, the one with the higher edge priority reaches over the line with its jagged edge strip;
/// where Noita's background meets Terraria's (a tile without it), Noita's ends in its own strip's jagged outline, so
/// Terraria's background shows through a rocky edge, not along tile lines. Pixels are native Noita pixels,
/// RGBA-packed as <see cref="PngImage.GetPixel"/>, 0 for clear. The result depends only on world positions, so areas
/// composed apart (chunks) join without seams.
/// </summary>
public static class BackdropComposer
{
	public const int TilePx = WorldScale.NoitaPixelsPerTile;
	public const int StripDepth = 64, StripLength = 512, StripTaper = 64;

	/// <summary>Where two biomes meet, the winner's strip straddles the line: this deep from its inner side is the line.</summary>
	public const int Overlap = 32;

	/// <summary>Where Noita's background meets Terraria's, the line is this deep in its own strip (the rest lies outside).</summary>
	public const int MaskAt = 48;

	/// <summary>Tiles of the grid needed round the area: the farthest any strip reaches.</summary>
	public const int Margin = (StripDepth + TilePx - 1) / TilePx;

	private static readonly (int dx, int dy)[] Dirs = { (-1, 0), (1, 0), (0, -1), (0, 1) };

	public static bool Wins(BackdropStyle a, BackdropStyle b) =>
		a.Priority != b.Priority ? a.Priority > b.Priority : string.CompareOrdinal(a.Key, b.Key) > 0;

	/// <summary>
	/// Composes <paramref name="w"/>×<paramref name="h"/> tiles at tile (<paramref name="x0"/>, <paramref name="y0"/>)
	/// into <paramref name="dest"/> ((w·8)×(h·8) pixels). <paramref name="grid"/> holds the style of each tile (-1: not
	/// Noita's background) over the area and <see cref="Margin"/> tiles round it, row by row.
	/// </summary>
	public static void Compose(int[] grid, int x0, int y0, int w, int h, IReadOnlyList<BackdropStyle> styles, uint[] dest,
		Func<int, int, (int x, int y)> source = null)
	{
		int gw = w + 2 * Margin, pw = w * TilePx;
		Span<int> k = stackalloc int[4];
		Span<int> other = stackalloc int[4];
		for (int ty = 0; ty < h; ty++)
			for (int tx = 0; tx < w; tx++) {
				int s = grid[(ty + Margin) * gw + tx + Margin];
				if (s < 0 || s >= styles.Count || styles[s] == null) {
					for (int ly = 0; ly < TilePx; ly++)
						Array.Clear(dest, (ty * TilePx + ly) * pw + tx * TilePx, TilePx);
					continue;
				}
				BackdropStyle st = styles[s];
				// in each direction, the first tile with another background (or none) and how far
				bool near = false;
				for (int d = 0; d < 4; d++) {
					k[d] = 0;
					other[d] = s;
					for (int n = 1; n <= Margin; n++) {
						int g = grid[(ty + Margin + Dirs[d].dy * n) * gw + tx + Margin + Dirs[d].dx * n];
						if (g != s) {
							k[d] = n;
							other[d] = g;
							near = true;
							break;
						}
					}
				}
				uint[] img = st.Pixels;
				int iw = st.Image?.Width ?? 1, ih = st.Image?.Height ?? 1;
				int px0 = (x0 + tx) * TilePx, ix0 = Mod(px0, iw);
				for (int ly = 0; ly < TilePx; ly++) {
					int py = (y0 + ty) * TilePx + ly, row = Mod(py, ih) * iw, o = (ty * TilePx + ly) * pw + tx * TilePx;
					for (int lx = 0, ix = ix0; lx < TilePx; lx++, ix = ix + 1 == iw ? 0 : ix + 1) {
						uint col = img != null ? img[row + ix] : 0xFF1C1A1E;
						// away from any edge (most tiles): just the image
						col = near ? Pixel(col, st, styles, k, other, lx, ly, px0 + lx, py) : col;
						if (st.Mask is { } mask) {
							var point = source?.Invoke(px0 + lx, py) ?? (px0 + lx, py);
							uint a = mask.Alpha(point.Item1, point.Item2);
							// Native shader multiplies both colour and alpha; host AlphaBlend expects premultiplied colour.
							uint Channel(int shift) => (((col >> shift) & 255) * a + 127) / 255;
							col = Channel(0) | Channel(8) << 8 | Channel(16) << 16 | Channel(24) << 24;
						}
						dest[o + lx] = col;
					}
				}
			}
	}

	private static uint Pixel(uint col, BackdropStyle st, IReadOnlyList<BackdropStyle> styles, Span<int> k, Span<int> other, int lx, int ly, int px, int py)
	{
		// another biome's background near: the winner's strip straddles the line (sides first, then above and below)
		for (int d = 0; d < 4; d++) {
			if (k[d] == 0 || other[d] < 0 || other[d] >= styles.Count || styles[other[d]] is not { } c)
				continue;
			int dist = Dist(d, k[d], lx, ly);
			if (dist > Overlap)
				continue;
			bool theyWin = Wins(c, st);
			PngImage strip = theyWin ? c.Edge(d ^ 1) : st.Edge(d);
			if (strip == null) {
				theyWin = !theyWin;
				strip = theyWin ? c.Edge(d ^ 1) : st.Edge(d);
			}
			if (strip == null)
				continue;
			// depth into the strip from its inner side: the line is at Overlap
			int q = theyWin ? Overlap + dist - 1 : Overlap - dist;
			uint p = StripPixel(strip, theyWin ? d ^ 1 : d, q, d < 2 ? py : px);
			if (p >> 24 != 0)
				col = p | 0xFF000000;
		}
		// Terraria's background near: ours ends in our strip's outline, the line MaskAt deep in it
		for (int d = 0; d < 4; d++) {
			if (k[d] == 0 || other[d] >= 0)
				continue;
			int q = MaskAt - Dist(d, k[d], lx, ly);
			if (q < 0 || st.Edge(d) is not { } strip)
				continue;
			if (StripPixel(strip, d, q, d < 2 ? py : px) >> 24 == 0)
				return 0;
		}
		return col;
	}

	/// <summary>Pixels from this pixel to the line before the k-th tile in direction d (1 for the pixel next to it).</summary>
	private static int Dist(int d, int k, int lx, int ly) => (k - 1) * TilePx + d switch {
		0 => lx + 1,
		1 => TilePx - lx,
		2 => ly + 1,
		_ => TilePx - ly,
	};

	/// <summary>
	/// A strip facing direction <paramref name="dir"/>, at depth <paramref name="q"/> from its inner side (0..63) and at
	/// world position <paramref name="along"/> along it (the untapered middle repeats every 512 px).
	/// </summary>
	public static uint StripPixel(PngImage strip, int dir, int q, int along)
	{
		if ((uint)q >= StripDepth)
			return 0;
		int a = StripTaper + Mod(along, StripLength);
		int x, y;
		switch (dir) {
			case 0: x = StripDepth - 1 - q; y = a; break; // left: jagged at x 0
			case 1: x = q; y = a; break;                  // right: jagged at x 63
			case 2: x = a; y = StripDepth - 1 - q; break; // top: jagged at y 0
			default: x = a; y = q; break;                 // bottom: jagged at y 63
		}
		if ((uint)x >= strip.Width || (uint)y >= strip.Height)
			return 0;
		return strip.GetPixel(x, y);
	}

	private static int Mod(int a, int n) => (a % n + n) % n;
}
