using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Cells;

/// <summary>How an edge decal is placed (materials.xml EdgeGraphics type).</summary>
public enum EdgeStyle : byte { ColorEdgePixels, Everywhere, CardinalDirections, NormalBased }

/// <summary>One image of an edge decal: the angles it is used for, as a stripe or whole, flipped at random or not.</summary>
public sealed record EdgeImage(string File, float MinAngle, float MaxAngle, bool HorizontalStripe, bool VerticalStripe, bool RandomRotation);

/// <summary>One &lt;EdgeGraphics&gt; of a material (materials.xml Graphics/Edge).</summary>
public sealed record EdgeGraphic(EdgeStyle Style, float Percent, bool SameMaterial, bool SameType, bool Overwrite, uint Color, EdgeImage[] Images)
{
	/// <summary>
	/// A material's edge decals from its &lt;Graphics&gt;, with Noita's defaults for what an entry leaves out (type
	/// COLOR_EDGE_PIXELS, percent 1, require_same_material 1, require_same_material_type 0, overwrite 0, color ff123123).
	/// Colours as RGBA (red in the low byte).
	/// </summary>
	public static EdgeGraphic[] Parse(XElement graphics)
	{
		XElement edge = graphics?.Element("Edge");
		if (edge == null)
			return null;
		var list = new List<EdgeGraphic>();
		foreach (XElement e in edge.Elements("EdgeGraphics")) {
			var images = new List<EdgeImage>();
			foreach (XElement i in e.Element("Images")?.Elements("Image") ?? Array.Empty<XElement>())
				if (i.Attribute("filename")?.Value is { Length: > 0 } file)
					images.Add(new EdgeImage(file, F(i, "min_angle", 0), F(i, "max_angle", 360), B(i, "do_only_horizontal_stripe", false),
						B(i, "do_only_vertical_stripe", false), B(i, "allow_random_rotation", false)));
			EdgeStyle style = e.Attribute("type")?.Value switch {
				"EVERYWHERE" => EdgeStyle.Everywhere,
				"CARDINAL_DIRECTIONS" => EdgeStyle.CardinalDirections,
				"NORMAL_BASED" => EdgeStyle.NormalBased,
				_ => EdgeStyle.ColorEdgePixels,
			};
			uint color = MaterialsXml.ArgbHexToRgba(e.Attribute("color")?.Value ?? "ff123123");
			list.Add(new EdgeGraphic(style, F(e, "percent", 1), B(e, "require_same_material", true), B(e, "require_same_material_type", false),
				B(e, "overwrite", false), color, images.ToArray()));
		}
		return list.Count == 0 ? null : list.ToArray();
	}

	private static float F(XElement e, string name, float fallback) =>
		float.TryParse(e.Attribute(name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;

	private static bool B(XElement e, string name, bool fallback) => e.Attribute(name)?.Value is { } v ? v is "1" or "true" : fallback;
}

/// <summary>What <see cref="EdgeDecals.Paint"/> needs to know about materials and places.</summary>
public interface IEdgeRules
{
	/// <summary>The material's edge decals, or null.</summary>
	EdgeGraphic[] Graphics(ushort material);

	/// <summary>Noita's "same type" class: cell type, sand or not, static or not (all static ground is one).</summary>
	int TypeOf(ushort material);

	/// <summary>A decal image, or null when it can't be read.</summary>
	PngImage Image(EdgeImage image);

	/// <summary>Decals may be painted at this pixel (its biome doesn't skip edge textures).</summary>
	bool Allowed(int x, int y);

	/// <summary>The world position Noita gives this pixel when it samples an image by position (a stripe's column or row).</summary>
	(int x, int y) TexturePoint(int x, int y) => (x, y);
}

/// <summary>
/// Noita's edge decals on static ground, painted once from the ground as it was made (terrain edges): a pixel of a
/// material with EdgeGraphics, with at least 2 of its 8 neighbours empty or another material, takes each of its
/// material's entries in turn, with probability percent. For all but NORMAL_BASED, 2 or 3 of its 4 side neighbours
/// must be "same" (the same material when require_same_material, else the same material or type when
/// require_same_material_type). COLOR_EDGE_PIXELS blends the entry's colour over the pixel; EVERYWHERE draws a
/// random image centred on it; CARDINAL_DIRECTIONS and NORMAL_BASED draw the first image (from a random one on)
/// whose angle range holds the direction into the ground (from the full side of its 3×3 block; from 16 rays of 5
/// pixels), y down, 90° a floor. Stripe images draw one column (row) of the image, the one at the pixel's x (y)
/// modulo its width (height). Image pixels are alpha-blended over pixels of the same material only, each pixel once
/// unless the entry overwrites.
/// </summary>
public static class EdgeDecals
{
	/// <summary>Farthest a decal reaches from the pixel it is drawn at (half the largest image, 32 pixels, and a step).</summary>
	public const int Reach = 17;

	/// <summary>How far round its pixel a decal looks at the ground (the NORMAL_BASED rays).</summary>
	public const int Look = 5;

	/// <summary>The margin the ground must be known in round the painted window.</summary>
	public const int Margin = Reach + Look + 1;

	/// <summary>
	/// Paints the decals that reach window [wx, wx + ww) × [wy, wy + wh) into <paramref name="colour"/> (RGBA, the window
	/// row by row). <paramref name="made"/>: the ground as it was made, material per pixel (0 none) over the window and
	/// <see cref="Margin"/> round it, row by row; <paramref name="now"/>: the ground now, over the window (decals land only
	/// on pixels still there). Deterministic per world pixel and <paramref name="seed"/>, so neighbouring windows agree.
	/// </summary>
	public static void Paint(IEdgeRules rules, int wx, int wy, int ww, int wh, ushort[] made, ushort[] now, uint[] colour, uint seed)
	{
		int gw = ww + 2 * Margin, gh = wh + 2 * Margin, gx = wx - Margin, gy = wy - Margin;
		var painted = new bool[ww * wh];
		ushort Made(int x, int y)
		{
			int lx = x - gx, ly = y - gy;
			return (uint)lx < (uint)gw && (uint)ly < (uint)gh ? made[ly * gw + lx] : (ushort)0;
		}
		ushort lastMaterial = 0;
		EdgeGraphic[] lastEntries = null;
		// anchors in world row order: a pixel two decals reach takes them in the same order whichever window paints it
		for (int y = wy - Reach; y < wy + wh + Reach; y++)
			for (int x = wx - Reach, i = (y - gy) * gw + (x - gx); x < wx + ww + Reach; x++, i++) {
				ushort m = made[i];
				if (m == 0)
					continue;
				if (m != lastMaterial) {
					lastMaterial = m;
					lastEntries = rules.Graphics(m);
				}
				if (lastEntries is not { } entries)
					continue;
				// at least 2 of its 8 neighbours empty or another material
				int same = (made[i - gw - 1] == m ? 1 : 0) + (made[i - gw] == m ? 1 : 0) + (made[i - gw + 1] == m ? 1 : 0) + (made[i - 1] == m ? 1 : 0) +
					(made[i + 1] == m ? 1 : 0) + (made[i + gw - 1] == m ? 1 : 0) + (made[i + gw] == m ? 1 : 0) + (made[i + gw + 1] == m ? 1 : 0);
				if (same > 6 || !rules.Allowed(x, y))
					continue;
				uint rng = Hash((uint)x, (uint)y, seed);
				int type = rules.TypeOf(m);
				Func<int, int, bool> sameA = (px, py) => Made(px, py) == m;
				Func<int, int, bool> sameB = (px, py) => Made(px, py) is var n && n != 0 && (n == m || rules.TypeOf(n) == type);
				for (int k = 0; k < entries.Length; k++) {
					EdgeGraphic e = entries[k];
					if (Next(ref rng) > e.Percent)
						continue;
					// the side test: the same material, else the same type; neither asked, none
					Func<int, int, bool> mask = e.SameMaterial ? sameA : e.SameType ? sameB : null;
					if (e.Style != EdgeStyle.NormalBased && mask != null) {
						int sides = (mask(x - 1, y) ? 1 : 0) + (mask(x + 1, y) ? 1 : 0) + (mask(x, y - 1) ? 1 : 0) + (mask(x, y + 1) ? 1 : 0);
						if (sides is not (2 or 3))
							continue;
					}
					switch (e.Style) {
						case EdgeStyle.ColorEdgePixels:
							Blend(x, y, e.Color, m, e.Overwrite);
							break;
						case EdgeStyle.Everywhere:
							if (e.Images.Length > 0)
								Draw(e.Images[(int)(NextInt(ref rng) % (uint)e.Images.Length)], x, y, 0, m, e.Overwrite, ref rng);
							break;
						default:
							// the cardinal block: the same material, else the same type; the rays: the same type when asked, else material
							float? angle = e.Style == EdgeStyle.CardinalDirections ? CardinalOf(e.SameMaterial ? sameA : sameB, x, y)
								: Normal(x, y, e.SameType ? sameB : sameA);
							if (angle is not { } a || e.Images.Length == 0)
								break;
							int start = (int)(NextInt(ref rng) % (uint)e.Images.Length);
							for (int j = 0; j < e.Images.Length; j++) {
								EdgeImage img = e.Images[(start + j) % e.Images.Length];
								if (img.MinAngle <= a && a < img.MaxAngle) {
									Draw(img, x, y, a, m, e.Overwrite, ref rng);
									break;
								}
							}
							break;
					}
				}
			}

		// the 3×3 block's full side: the ground is that way (top-left set: left column, else top row; then bottom row, right column)
		static float? CardinalOf(Func<int, int, bool> s, int x, int y)
		{
			int count = 0;
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
					if (s(x + dx, y + dy))
						count++;
			if (count >= 8)
				return null;
			if (s(x - 1, y - 1)) {
				if (s(x - 1, y) && s(x - 1, y + 1))
					return 180;
				if (s(x, y - 1) && s(x + 1, y - 1))
					return 270;
			}
			if (s(x - 1, y + 1) && s(x, y + 1) && s(x + 1, y + 1))
				return 90;
			if (s(x + 1, y - 1) && s(x + 1, y) && s(x + 1, y + 1))
				return 0;
			return 0;
		}

		// away from the rays that leave the ground within 5 pixels
		float? Normal(int x, int y, Func<int, int, bool> s)
		{
			double sx = 0, sy = 0;
			bool any = false;
			for (int r = 0; r < 16; r++) {
				double t = r * Math.PI / 8, cx = Math.Cos(t), cy = Math.Sin(t);
				for (int step = 1; step <= Look; step++)
					if (!s(x + (int)Math.Round(cx * step), y + (int)Math.Round(cy * step))) {
						sx += cx;
						sy += cy;
						any = true;
						break;
					}
			}
			if (!any)
				return null;
			if (Math.Abs(sx) < 1e-9 && Math.Abs(sy) < 1e-9)
				return 0;
			double deg = Math.Atan2(-sy, -sx) * 180 / Math.PI;
			return (float)(deg < 0 ? deg + 360 : deg);
		}

		void Draw(EdgeImage img, int x, int y, float angle, ushort m, bool overwrite, ref uint rng)
		{
			if (rules.Image(img) is not { Width: > 0 } pic)
				return;
			int w = pic.Width, h = pic.Height;
			if (img.HorizontalStripe || img.VerticalStripe) {
				if (angle >= 135 && angle < 225)
					x++;
				else if (angle >= 225 && angle < 315)
					y++;
			}
			if (img.HorizontalStripe) {
				int col = Mod(rules.TexturePoint(x, y).x, w);
				for (int r = 0; r < h; r++)
					Put(pic.GetPixel(col, r), x, y - h / 2 + r, m, overwrite);
				return;
			}
			if (img.VerticalStripe) {
				int row = Mod(rules.TexturePoint(x, y).y, h);
				for (int c = 0; c < w; c++)
					Put(pic.GetPixel(c, row), x - w / 2 + c, y, m, overwrite);
				return;
			}
			bool flipX = false, flipY = false, transpose = false;
			if (img.RandomRotation) {
				flipX = (NextInt(ref rng) & 1) != 0;
				flipY = (NextInt(ref rng) & 1) != 0;
				transpose = (NextInt(ref rng) & 1) != 0;
			}
			int dw = transpose ? h : w, dh = transpose ? w : h, ox = x - dw / 2, oy = y - dh / 2;
			for (int py = 0; py < dh; py++)
				for (int px = 0; px < dw; px++) {
					int sx = transpose ? py : px, sy = transpose ? px : py;
					if (flipX) sx = w - 1 - sx;
					if (flipY) sy = h - 1 - sy;
					Put(pic.GetPixel(sx, sy), ox + px, oy + py, m, overwrite);
				}
		}

		void Put(uint pixel, int x, int y, ushort m, bool overwrite)
		{
			if (pixel != 0)
				Blend(x, y, pixel, m, overwrite);
		}

		void Blend(int x, int y, uint over, ushort m, bool overwrite)
		{
			int lx = x - wx, ly = y - wy;
			if ((uint)lx >= (uint)ww || (uint)ly >= (uint)wh)
				return;
			int i = ly * ww + lx;
			if (now[i] != m || !overwrite && painted[i])
				return;
			uint a = over >> 24, under = colour[i];
			uint r = ((over & 0xFF) * a + (under & 0xFF) * (255 - a) + 127) / 255;
			uint g = ((over >> 8 & 0xFF) * a + (under >> 8 & 0xFF) * (255 - a) + 127) / 255;
			uint b = ((over >> 16 & 0xFF) * a + (under >> 16 & 0xFF) * (255 - a) + 127) / 255;
			uint ua = under >> 24, na = Math.Min(255, a + ua - a * ua / 255);
			colour[i] = r | g << 8 | b << 16 | na << 24;
			painted[i] = true;
		}
	}

	private static int Mod(int a, int n) => (a % n + n) % n;

	/// <summary>A pixel's own random stream, from its world position.</summary>
	private static uint Hash(uint x, uint y, uint seed)
	{
		uint h = x * 0x8DA6B343u ^ y * 0xD8163841u ^ seed * 0xCB1AB31Fu;
		h ^= h >> 15;
		h *= 0x2C1B3C6Du;
		h ^= h >> 12;
		h *= 0x297A2D39u;
		return h ^ h >> 15;
	}

	private static uint NextInt(ref uint s)
	{
		s = s * 1664525u + 1013904223u;
		uint h = s ^ s >> 16;
		h *= 0x7FEB352Du;
		return h ^ h >> 15;
	}

	/// <summary>Uniform in [0, 1].</summary>
	private static float Next(ref uint s) => (NextInt(ref s) >> 8) / (float)((1 << 24) - 1);
}
