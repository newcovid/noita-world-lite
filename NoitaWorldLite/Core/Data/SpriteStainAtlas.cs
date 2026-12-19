using System;
using System.Numerics;

namespace NoitaWorld.Core.Data;

/// <summary>The stock stain atlas' upload and linear sampler for one logical slot.</summary>
internal static class SpriteStainAtlas
{
	private const int Extent = 1024, SlotSide = 64, SlotsAcross = Extent / SlotSide;

	internal static bool Fits(int width, int height) => width is > 0 and <= SlotSide && height is > 0 and <= SlotSide;

	internal static uint Pack(float r, float g, float b, float a) =>
		Quantize(r) | Quantize(g) << 8 | Quantize(b) << 16 | Quantize(a) << 24;

	private static uint Quantize(float value) => (uint)Math.Clamp((int)(value * 255f), 0, 255);
	private static float Channel(uint value, int shift) => (byte)(value >> shift) / 255f;

	internal static uint Stage(uint current, uint left)
	{
		// The original sums raw straight RGBA and weights the sum by the left texel's alpha.
		float divisor = 1f + Channel(left, 24);
		return Pack((Channel(current, 0) + Channel(left, 0)) / divisor,
			(Channel(current, 8) + Channel(left, 8)) / divisor,
			(Channel(current, 16) + Channel(left, 16)) / divisor,
			(Channel(current, 24) + Channel(left, 24)) / divisor);
	}

	internal static Vector4 Sample(ReadOnlySpan<uint> staged, int width, int height, int slot, byte u, byte v)
	{
		int slotX = slot % SlotsAcross * SlotSide, slotY = slot / SlotsAcross * SlotSide;
		float x = slotX + u / 255f * width - 0.5f, y = slotY + v / 255f * height - 0.5f;
		int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
		float tx = x - x0, ty = y - y0;
		Vector4 top = Vector4.Lerp(Tap(staged, width, height, slotX, slotY, x0, y0),
			Tap(staged, width, height, slotX, slotY, x0 + 1, y0), tx);
		Vector4 bottom = Vector4.Lerp(Tap(staged, width, height, slotX, slotY, x0, y0 + 1),
			Tap(staged, width, height, slotX, slotY, x0 + 1, y0 + 1), tx);
		return Vector4.Lerp(top, bottom, ty);
	}

	internal static Vector4 Project(uint source, Vector4 stain, byte v, bool fade, bool invisible)
	{
		if (fade || invisible)
			stain *= Math.Min(v / 255f + 0.35f, 1f);
		Vector3 color = new(Channel(source, 0), Channel(source, 8), Channel(source, 16));
		Vector3 rgb = Vector3.Lerp(color, new(stain.X, stain.Y, stain.Z), Math.Min(stain.W * 1.5f, 1f));
		float coverage = Math.Min(Channel(source, 24) * (invisible ? 0.125f + stain.W : 1f), 1f);
		return new(rgb * coverage, coverage);
	}

	private static Vector4 Tap(ReadOnlySpan<uint> staged, int width, int height, int slotX, int slotY, int x, int y)
	{
		x = Math.Clamp(x, 0, Extent - 1);
		y = Math.Clamp(y, 0, Extent - 1);
		int lx = x - slotX, ly = y - slotY;
		// Adjacent logical slots never share backing pixels. Untouched atlas texels use the stock initial RG ramp.
		uint rgba = (uint)lx < width && (uint)ly < height ? staged[ly * width + lx]
			: (uint)(x * 255 / Extent | (y * 255 / Extent) << 8 | 63 << 24);
		return new(Channel(rgba, 0), Channel(rgba, 8), Channel(rgba, 16), Channel(rgba, 24));
	}
}
