using System;

namespace NoitaWorld.Core.Data;

internal readonly record struct FungalBannerFrame(float Open, byte Alpha);

/// <summary>Stock three-piece reality mutation message, timed from the accepted shift.</summary>
internal static class FungalBannerLayout
{
	internal const int Cap = 48, Height = 48;
	internal const uint ImportantDuration = 240;

	internal static byte LogAlpha(long age) => age is >= 1 and <= 300 ? (byte)Math.Min(127, (301 - age) * 255 / 120) : (byte)0;

	internal static bool TryFrame(long age, out FungalBannerFrame frame)
	{
		if (age is < 12 or > 240) {
			frame = default;
			return false;
		}
		frame = new(Opening(age - 11), (byte)Math.Min(255, (241 - age) * 255 / 60));
		return true;
	}

	internal static bool TryQueuedFrame(int remaining, int presentations, out FungalBannerFrame frame)
	{
		if (remaining <= 0 || presentations <= 11) {
			frame = default;
			return false;
		}
		frame = new(Opening(presentations - 11), (byte)(Math.Min(60, remaining) * 255 / 60));
		return true;
	}

	private static float Opening(long visibleFrames) => visibleFrames < 22 ? 1f - MathF.Pow(0.8f, visibleFrames) : 1f;
}
