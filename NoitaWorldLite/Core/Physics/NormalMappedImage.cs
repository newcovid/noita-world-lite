using System;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>The native solid-cell normal-map colour and its quarter-strength glow buffer value.</summary>
public readonly record struct NormalImagePixel(uint Color, uint Glow);

/// <summary>
/// Physics-image normals. Image R/G encode a normalized planar normal; material colour supplies the albedo. Both
/// outputs are quantized before the scene composition.
/// </summary>
public static class NormalMappedImage
{
	public static Vector2 Normal(uint encoded)
	{
		float x = (encoded & 255) / 255f * 2f - 1f;
		float y = (encoded >> 8 & 255) / 255f * 2f - 1f;
		float length = MathF.Sqrt(x * x + y * y);
		return length > 0f ? new(x / length, y / length) : Vector2.Zero;
	}

	/// <summary>The two renderer columns selected by the native four-second specular sweep.</summary>
	public static bool Swept(int column, int phaseColumn) => column == phaseColumn || column == phaseColumn - 1;

	public static int SweepColumn(float seconds, int rendererWidth)
	{
		float cycle = seconds * 0.25f;
		return (int)((cycle - (int)cycle) * rendererWidth);
	}

	/// <summary>
	/// Shades one occupied image cell. The caller supplies the body's effective material colour, including any body
	/// override, and its actual angle and spin. Specular and forced-white flags belong to the native body bridge;
	/// the sweep is evaluated in renderer coordinates. Transparent pixels do not create solid cells.
	/// </summary>
	public static NormalImagePixel Shade(uint encoded, uint materialColor, float angle, float angularVelocity = 0f,
		bool specular = false, bool forceWhite = false, bool swept = false)
	{
		if (encoded >> 24 == 0) return default;
		// Native code narrows the body's angle to float, calls double sin/cos, then narrows their results.
		float sin = (float)Math.Sin(angle), cos = (float)Math.Cos(angle);
		return ShadeNormal(encoded, Normal(encoded), materialColor, sin, cos, angularVelocity, specular, forceWhite, swept);
	}

	public static NormalImagePixel ShadeNormal(uint encoded, Vector2 normal, uint materialColor, float sin, float cos,
		float angularVelocity = 0f, bool specular = false, bool forceWhite = false, bool swept = false)
	{
		if (encoded >> 24 == 0) return default;
		float light = Math.Clamp(-(normal.X * sin + normal.Y * cos), 0f, 1f);
		if (forceWhite || specular && (swept || MathF.Abs(angularVelocity) > 0.1f && light >= 0.995f))
			return new(encoded | 0x00FFFFFF, 0x003F3F3F);
		float amount = light * 0.7f + 0.3f;
		float r = (materialColor & 255) / 255f * amount;
		float g = (materialColor >> 8 & 255) / 255f * amount;
		float b = (materialColor >> 16 & 255) / 255f * amount;
		float a = (materialColor >> 24) / 255f;
		uint color = Byte(r) | Byte(g) << 8 | Byte(b) << 16 | Byte(a) << 24;
		uint glow = Byte(r * 0.25f) | Byte(g * 0.25f) << 8 | Byte(b * 0.25f) << 16;
		return new(color, glow);
	}

	private static uint Byte(float value) => (uint)(int)(value * 255f) & 255;
}
