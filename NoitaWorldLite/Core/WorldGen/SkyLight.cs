using System;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Noita's sky light (sky light): a coarse map of 64 px blocks, each worth the non-empty cells in it (<see
/// cref="BlockValue"/>); the light comes down every column of blocks from the top of the world at full and each
/// block takes its value's share (<see cref="Propagate"/>); the texture keeps a block's light or the mean of the
/// two blocks on each side, whichever is more (<see cref="Smooth"/>), and the shader takes the block with the four
/// beside it and squares it (<see cref="Ambient"/>). Noita lights the world's layer (cells, sprites, scene
/// background images) by at least that; the sky behind is never lit.
/// </summary>
public static class SkyLight
{
	/// <summary>A block of the coarse map, in Noita px.</summary>
	public const int Block = 64;

	/// <summary>The light a block takes per unit of its value: a full block, 255, takes 0.3686.</summary>
	public static readonly float PerValue = BitConverter.Int32BitsToSingle(0x3abd70a4);

	/// <summary>A block's value from its non-empty cells (of 64 × 64): a sixteenth of them less one, from 0 to 255.</summary>
	public static byte BlockValue(int filled) => (byte)Math.Clamp(filled / 16 - 1, 0, 255);

	/// <summary>
	/// The light of each block (<paramref name="cols"/> × <paramref name="rows"/>, row-major, top row first): from
	/// <paramref name="top"/> (the light coming into the first row, per column; full when null) down, each block takes
	/// its value × <see cref="PerValue"/>, never below 0; a block that <paramref name="inject"/>s is full again.
	/// </summary>
	public static float[] Propagate(byte[] values, int cols, int rows, float[] top = null, Func<int, int, bool> inject = null)
	{
		var light = new float[cols * rows];
		for (int x = 0; x < cols; x++) {
			float l = top?[x] ?? 1f;
			for (int y = 0; y < rows; y++) {
				int i = y * cols + x;
				l = inject?.Invoke(x, y) == true ? 1f : Math.Max(0f, l - values[i] * PerValue);
				light[i] = l;
			}
		}
		return light;
	}

	/// <summary>
	/// The skylight texture: each block's light, or the mean of the two blocks on each side when that is more. Past the
	/// grid's sides the side block's light is taken (make the grid two blocks wider than what is read on each side).
	/// </summary>
	public static float[] Smooth(float[] light, int cols, int rows)
	{
		var tex = new float[light.Length];
		float At(int x, int y) => light[y * cols + Math.Clamp(x, 0, cols - 1)];
		for (int y = 0; y < rows; y++)
			for (int x = 0; x < cols; x++)
				tex[y * cols + x] = Math.Max(At(x, y), 0.25f * (At(x - 2, y) + At(x - 1, y) + At(x + 1, y) + At(x + 2, y)));
		return tex;
	}

	/// <summary>The texture at (<paramref name="u"/>, <paramref name="v"/>) in blocks (a block's middle at its index + 0.5), filtered between the four nearest (past the edge, the edge block).</summary>
	public static float Sample(float[] tex, int cols, int rows, float u, float v)
	{
		float fx = u - 0.5f, fy = v - 0.5f;
		int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
		float tx = fx - x0, ty = fy - y0;
		float At(int px, int py) => tex[Math.Clamp(py, 0, rows - 1) * cols + Math.Clamp(px, 0, cols - 1)];
		return (At(x0, y0) * (1 - tx) + At(x0 + 1, y0) * tx) * (1 - ty) + (At(x0, y0 + 1) * (1 - tx) + At(x0 + 1, y0 + 1) * tx) * ty;
	}

	/// <summary>The shader's sky ambient at (<paramref name="u"/>, <paramref name="v"/>) in blocks: half the texture there and half the mean of it a block to each side, above and below, squared.</summary>
	public static float Ambient(float[] tex, int cols, int rows, float u, float v)
	{
		float s = 0.5f * (Sample(tex, cols, rows, u, v) + 0.25f * (Sample(tex, cols, rows, u - 1, v) + Sample(tex, cols, rows, u + 1, v) +
			Sample(tex, cols, rows, u, v - 1) + Sample(tex, cols, rows, u, v + 1)));
		return s * s;
	}
}
