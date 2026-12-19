using System;

namespace NoitaWorld.Core.Data;

/// <summary>Noita post_final.frag fog taps evaluated on their shared quarter-cell lattice.</summary>
internal sealed class PostFxFogFilter
{
	internal const int SubdivisionBits = 2, Subdivision = 1 << SubdivisionBits;
	private float[] _upsampled = [];
	private float[] _filtered = [];

	/// <summary>Coordinates are quarter cells relative to the center of the first source texel.</summary>
	internal ReadOnlySpan<float> Apply(ReadOnlySpan<float> source, int sourceWidth, int firstX, int firstY,
		int width, int height, bool reduced)
	{
		int padding = reduced ? 2 : 3;
		int stride = width + 2 * padding;
		int rows = height + 2 * padding;
		int needed = stride * rows;
		if (_upsampled.Length < needed)
			_upsampled = new float[needed];
		if (_filtered.Length < width * height)
			_filtered = new float[width * height];

		int lastX = sourceWidth - 1, lastY = source.Length / sourceWidth - 1;
		for (int y = 0; y < rows; y++) {
			int sy = Math.Clamp(firstY + y - padding, 0, lastY * Subdivision);
			int iy = sy / Subdivision;
			float dy = (sy % Subdivision) / (float)Subdivision;
			int a = iy * sourceWidth, b = Math.Min(iy + 1, lastY) * sourceWidth;
			for (int x = 0; x < stride; x++) {
				int sx = Math.Clamp(firstX + x - padding, 0, lastX * Subdivision);
				int ix = sx / Subdivision, jx = Math.Min(ix + 1, lastX);
				float dx = (sx % Subdivision) / (float)Subdivision;
				float top = Lerp(source[a + ix], source[a + jx], dx);
				float bottom = Lerp(source[b + ix], source[b + jx], dx);
				_upsampled[y * stride + x] = Lerp(top, bottom, dy);
			}
		}

		int diagonal = reduced ? 2 : 1;
		int rowStep = diagonal * stride;
		for (int y = 0; y < height; y++) {
			int start = (y + padding) * stride + padding;
			for (int x = 0; x < width; x++) {
				int i = start + x;
				float sum = _upsampled[i] + _upsampled[i - rowStep - diagonal] + _upsampled[i - rowStep + diagonal]
					+ _upsampled[i + rowStep - diagonal] + _upsampled[i + rowStep + diagonal];
				if (!reduced)
					sum += _upsampled[i - 3] + _upsampled[i + 3] + _upsampled[i - 3 * stride] + _upsampled[i + 3 * stride];
				_filtered[y * width + x] = sum / (reduced ? 5f : 9f);
			}
		}
		return _filtered.AsSpan(0, width * height);
	}

	private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
