namespace NoitaWorld.Core.Cells;

/// <summary>The native passes gas writes before the world's alpha-blended graphics pass.</summary>
internal static class GasPixelColors
{
	/// <summary>The native pass changes the blend factor during the last hundred moves, retaining the original source RGBA.</summary>
	internal static uint Alpha(uint colour, ushort remaining) =>
		(colour >> 24) * (uint)System.Math.Min(100, (int)remaining) / 100;

	/// <summary>an expired finite gas returns drawing kind 4, skipped before either write.</summary>
	internal static bool CanDraw(ushort remaining, bool finite) => !finite || remaining > 0;

	/// <summary>Low RGBA, then the independent blend factor and a presence bit; a live zero-factor write still exists.</summary>
	internal static ulong Source(uint colour, ushort remaining, bool finite)
	{
		if (!CanDraw(remaining, finite)) return 0;
		uint alpha = finite ? Alpha(colour, remaining) : colour >> 24;
		return 1UL << 40 | (ulong)alpha << 32 | colour;
	}
	internal static uint Over(ulong source, uint destination) => source == 0 ? destination : Over((uint)source, destination, (uint)(source >> 32) & 255);

	// Each native gas sample covers its own cell and the cell immediately to its left.
	internal static ulong FromEast(ulong row, ulong nextChunkFirst) =>
		row >> 1 | (nextChunkFirst == 0 ? 0UL : 1UL << CellChunk.Mask);

	// An 8-bit scene-mask channel stores presence and a percent that reproduces the independent factor.
	// Source alpha remains in its own RGBA texture, including live alpha-zero sources.
	internal static byte FadeCode(ulong source)
	{
		if (source == 0) return 0;
		uint alpha = (uint)(source >> 24) & 255, factor = (uint)(source >> 32) & 255;
		uint percent = alpha == 0 ? 100 : System.Math.Max(1U, (factor * 100 + alpha - 1) / alpha);
		return (byte)(1 + percent);
	}

	internal static uint Over(uint source, uint destination, uint alpha)
	{
		const uint lanes = 0x00ff00ff;
		uint inverse = 255 - alpha;
		uint rb = (source & lanes) * alpha + (destination & lanes) * inverse;
		uint ga = (source >> 8 & lanes) * alpha + (destination >> 8 & lanes) * inverse;
		return (rb >> 8 & lanes) | (ga & ~lanes);
	}
}
