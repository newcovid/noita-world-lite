using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Physics;

/// <summary>A body image's pixels: packed one bit a pixel, row by row, for saves and stashes of rigid bodies, and several images made one.</summary>
public static class BodyPixels
{
	/// <summary>A native crack moves every packed colour channel, including alpha, 60 percent toward white.</summary>
	public static uint CrackColour(uint colour)
	{
		uint pale = 0;
		for (int shift = 0; shift < 32; shift += 8)
			pale |= (uint)((int)(0.4f * (colour >> shift & 255)) + 153) << shift;
		return pale;
	}

	public static byte[] Pack(bool[,] mask)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var bits = new byte[(w * h + 7) / 8];
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (mask[x, y]) {
					int i = y * w + x;
					bits[i >> 3] |= (byte)(1 << (i & 7));
				}
		return bits;
	}

	/// <summary>The mask back from its bits; bits missing at the end are empty pixels.</summary>
	public static bool[,] Unpack(byte[] bits, int w, int h)
	{
		var mask = new bool[Math.Max(0, w), Math.Max(0, h)];
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				int i = y * w + x;
				mask[x, y] = (i >> 3) < bits.Length && (bits[i >> 3] & 1 << (i & 7)) != 0;
			}
		return mask;
	}

	/// <summary>
	/// One picture for several images of a body, each placed by the image pixel at the body origin: where each image's
	/// top-left goes in it (whole pixels, rounded against the first image), its size and its pixel at the body origin.
	/// </summary>
	public static (int w, int h, float pivotX, float pivotY, (int x, int y)[] at) Compose(IReadOnlyList<(int w, int h, float pivotX, float pivotY)> images)
	{
		if (images.Count == 0)
			return (0, 0, 0, 0, Array.Empty<(int, int)>());
		var at = new (int x, int y)[images.Count];
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
		for (int k = 0; k < images.Count; k++) {
			var (w, h, px, py) = images[k];
			at[k] = ((int)MathF.Round(images[0].pivotX - px), (int)MathF.Round(images[0].pivotY - py));
			x0 = Math.Min(x0, at[k].x);
			y0 = Math.Min(y0, at[k].y);
			x1 = Math.Max(x1, at[k].x + w);
			y1 = Math.Max(y1, at[k].y + h);
		}
		for (int k = 0; k < at.Length; k++)
			at[k] = (at[k].x - x0, at[k].y - y0);
		return (x1 - x0, y1 - y0, images[0].pivotX - x0, images[0].pivotY - y0, at);
	}
}
