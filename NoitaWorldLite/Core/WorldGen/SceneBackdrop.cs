using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// A pixel scene's background image placed in a world (LoadPixelScene's background, LoadBackgroundSprite): Noita draws
/// it behind the cells, over the sky and the biome's background. The mountain's scenes bring the inside of the mountain
/// this way (hall_background.png behind the hall, left_entrance_background.png behind the way in, right_background.png
/// behind the east side); where none lies, the open air above the ground shows the sky.
/// </summary>
/// <param name="X">The image's left edge, in Noita px of the world it is placed in (tile × <see cref="WorldScale.NoitaPixelsPerTile"/>).</param>
/// <param name="ClipX0">The tiles it may show on, [ClipX0, ClipX1) × [ClipY0, ClipY1): the part of the world its region was placed on.</param>
public readonly record struct SceneBackdrop(string File, int X, int Y, int ClipX0, int ClipY0, int ClipX1, int ClipY1)
{
	/// <summary>In a backdrop grid (<see cref="BackdropComposer.Compose"/>): a tile with a scene's image alone, no biome background (out in the open).</summary>
	public const int SceneOnly = -2;

	public bool Clips(int tx, int ty) => tx >= ClipX0 && tx < ClipX1 && ty >= ClipY0 && ty < ClipY1;

	/// <summary>
	/// Per tile of a region (<see cref="NoitaRegion.Width"/> / <see cref="WorldScale.NoitaPixelsPerTile"/> a row): how
	/// many of the tile's pixels (of <see cref="WorldScale.TileArea"/>) the region's scene backgrounds cover.
	/// </summary>
	public static byte[] Coverage(NoitaRegion r, Func<string, PngImage> image)
	{
		const int P = WorldScale.NoitaPixelsPerTile;
		int tw = r.Width / P, th = r.Height / P;
		var covered = new byte[tw * th];
		if (r.Backgrounds.Count == 0)
			return covered;
		var px = new bool[r.Width * r.Height];
		foreach (PlacedImage bg in r.Backgrounds) {
			if (image(bg.File) is not { } img)
				continue;
			int x0 = Math.Max(0, bg.X - r.X0), y0 = Math.Max(0, bg.Y - r.Y0);
			int x1 = Math.Min(r.Width, bg.X - r.X0 + img.Width), y1 = Math.Min(r.Height, bg.Y - r.Y0 + img.Height);
			for (int y = y0; y < y1; y++)
				for (int x = x0; x < x1; x++)
					if (img.Alpha(x + r.X0 - bg.X, y + r.Y0 - bg.Y) != 0)
						px[y * r.Width + x] = true;
		}
		for (int ty = 0; ty < th; ty++)
			for (int tx = 0; tx < tw; tx++) {
				int n = 0;
				for (int b = 0; b < WorldScale.TileArea; b++)
					if (px[(ty * P + (b >> WorldScale.TileBits)) * r.Width + tx * P + (b & WorldScale.TileMask)])
						n++;
				covered[ty * tw + tx] = (byte)n;
			}
		return covered;
	}

	/// <summary>
	/// Draws scene backgrounds over a composed area (<see cref="BackdropComposer.Compose"/>: <paramref name="w"/>×<paramref name="h"/>
	/// tiles at tile (<paramref name="x0"/>, <paramref name="y0"/>)), on the tiles that have Noita's background
	/// (<paramref name="grid"/> ≥ 0: over the biome's background, as Noita draws them) or are <see cref="SceneOnly"/>
	/// (the image alone, over the sky: out in the open Noita lights it by the sky and draws it in its own colours), inside
	/// each one's clip.
	/// </summary>
	public static void Overlay(int[] grid, int x0, int y0, int w, int h, IReadOnlyList<(SceneBackdrop at, PngImage image)> scenes, uint[] dest)
	{
		if (scenes == null || scenes.Count == 0)
			return;
		const int P = WorldScale.NoitaPixelsPerTile, m = BackdropComposer.Margin;
		int gw = w + 2 * m, pw = w * P;
		foreach (var (at, img) in scenes) {
			if (img == null)
				continue;
			int tx0 = Math.Max(Math.Max(0, at.ClipX0 - x0), FloorDiv(at.X, P) - x0), ty0 = Math.Max(Math.Max(0, at.ClipY0 - y0), FloorDiv(at.Y, P) - y0);
			int tx1 = Math.Min(Math.Min(w, at.ClipX1 - x0), FloorDiv(at.X + img.Width - 1, P) + 1 - x0);
			int ty1 = Math.Min(Math.Min(h, at.ClipY1 - y0), FloorDiv(at.Y + img.Height - 1, P) + 1 - y0);
			for (int ty = ty0; ty < ty1; ty++)
				for (int tx = tx0; tx < tx1; tx++) {
					int g = grid[(ty + m) * gw + tx + m];
					if (g < 0 && g != SceneOnly)
						continue;
					for (int ly = 0; ly < P; ly++) {
						int iy = (y0 + ty) * P + ly - at.Y;
						if ((uint)iy >= (uint)img.Height)
							continue;
						for (int lx = 0; lx < P; lx++) {
							int ix = (x0 + tx) * P + lx - at.X;
							if ((uint)ix >= (uint)img.Width)
								continue;
							uint p = img.GetPixel(ix, iy);
							uint a = p >> 24;
							if (a == 0)
								continue;
							int o = (ty * P + ly) * pw + tx * P + lx;
							dest[o] = a == 255 || dest[o] >> 24 == 0 ? p | 0xFF000000 : Blend(dest[o], p, a);
						}
					}
				}
		}
	}

	private static uint Blend(uint under, uint over, uint a)
	{
		uint Ch(int shift) => (((over >> shift) & 0xFF) * a + ((under >> shift) & 0xFF) * (255 - a)) / 255;
		return Ch(0) | Ch(8) << 8 | Ch(16) << 16 | 0xFF000000;
	}

	private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
}
