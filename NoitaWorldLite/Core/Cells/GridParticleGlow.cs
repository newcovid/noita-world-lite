using System;

namespace NoitaWorld.Core.Cells;

/// <summary>The scene pass of an ordinary cosmetic grid particle, in the high two raster bits.</summary>
public enum GridParticleAppearance : byte
{
	Front = 0,
	Rear = 0x40,
	Glow = 0x80,
	Ultrabright = 0xc0,
}

/// <summary>The two opacity paths for a glowing ordinary Noita grid particle.</summary>
internal static class GridParticleGlow
{
	internal const int HaloSize = 24;
	internal const int LongHaloHeight = 16;
	internal const byte AppearanceMask = 0xc0;
	private const float HaloAlpha = 0.03f;
	private const float LongHaloAlpha = 0.20f;

	internal static GridParticleAppearance Classify(bool authoredGlow, bool renderBack, bool ultrabright) =>
		authoredGlow ? (ultrabright ? GridParticleAppearance.Ultrabright : GridParticleAppearance.Glow) :
		renderBack ? GridParticleAppearance.Rear : GridParticleAppearance.Front;

	internal static bool HasHalo(GridParticleAppearance appearance) =>
		appearance is GridParticleAppearance.Glow or GridParticleAppearance.Ultrabright;

	// The two ordinary vectors and the common luminous vector.
	internal static int PoolIndex(GridParticleAppearance appearance) =>
		HasHalo(appearance) ? 2 : appearance == GridParticleAppearance.Rear ? 1 : 0;

	internal static GridParticleAppearance AppearanceOf(byte raster) => (GridParticleAppearance)(raster & AppearanceMask);

	// Current alpha is particle state; a contact-shortened lifetime does not change it.
	internal static byte SharpOpacity(float opacity) => Pack(opacity);

	// The native pass fades the halo over its final second. The native passes pack the square and long quads separately.
	internal static byte HaloOpacity(float opacity, float lifeTicks, bool ultrabright = false, bool drawLong = false, float glowWeight = 1f)
	{
		opacity *= Math.Clamp(lifeTicks / WorldScale.TicksPerSecondF, 0f, 1f);
		float coefficient = drawLong ? LongHaloAlpha : HaloAlpha;
		float boost = ultrabright ? (drawLong ? 3f : 50f) : 1f;
		return (byte)((int)(opacity * coefficient * boost * glowWeight * 255f) & byte.MaxValue);
	}

	internal static (float Width, float BeforeAnchor, float Angle) LongHalo(float dx, float dy)
	{
		var (length, angle) = ParticleRaster.Long(dx, dy);
		return (LongHaloHeight + 1.5f * length, (LongHaloHeight + length) / 2f, angle);
	}

	private static byte Pack(float opacity) => (byte)(Math.Min(1f, opacity) * 255f);
}
