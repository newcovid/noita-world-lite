using System;

namespace NoitaWorld.Core.Data;

/// <summary>Builds the original post-composition noise texture as unpremultiplied RGBA bytes.</summary>
public static class SceneDither
{
	public const int Size = 1024;

	/// <summary>Packs R into the low byte so little-endian uploads preserve the original channel order.</summary>
	public static uint[] CreatePixels()
	{
		var pixels = new uint[Size * Size];
		long state = 16807; // The native pass advances the fixed seed 1 once before the fill.
		for (int i = 0; i < pixels.Length; i++) {
			uint red = NextChannel(ref state);
			uint green = NextChannel(ref state);
			uint blue = NextChannel(ref state);
			uint alpha = NextChannel(ref state);
			pixels[i] = red | green << 8 | blue << 16 | alpha << 24;
		}
		return pixels;
	}

	private static uint NextChannel(ref long state)
	{
		state = state * 16807 % 2147483647;
		// The native pass converts to single before the triangular transform and truncates after scaling.
		float unit = (float)(state * 4.656612875e-10);
		float centered = unit * 2f - 1f;
		if (centered == 0f)
			return 127;
		float root = (float)Math.Sqrt(Math.Abs(centered));
		float shifted = centered / root - (centered < 0f ? -1f : 1f);
		float shaped = ((shifted + 0.5f) + 0.5f) * 0.5f;
		return (uint)(shaped * 255f);
	}
}
