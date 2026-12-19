namespace NoitaWorld.Core.Cells;

/// <summary>Color-only expansion of straight RGBA matter texels before narrow-edge filtering.</summary>
internal static class MatterPixelColors
{
	internal static uint ExpandTransparent(uint left, uint right, uint above, uint below)
	{
		if ((left | right | above | below) >> 24 == 0)
			return 0;
		uint l = left >> 24, r = right >> 24, a = above >> 24, b = below >> 24;
		uint total = l + r + a + b;
		uint Channel(int shift) => (((left >> shift & 255) * l + (right >> shift & 255) * r
			+ (above >> shift & 255) * a + (below >> shift & 255) * b + total / 2) / total) << shift;
		return Channel(0) | Channel(8) | Channel(16);
	}

	internal static uint Premultiply(uint color)
	{
		uint alpha = color >> 24;
		if (alpha is 0 or 255)
			return alpha == 0 ? 0 : color;
		return color & 0xff000000 | (color & 255) * alpha / 255
			| (((color >> 8 & 255) * alpha / 255) << 8) | (((color >> 16 & 255) * alpha / 255) << 16);
	}
}
