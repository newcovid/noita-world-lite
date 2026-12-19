using System;
using System.IO;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Cells;

/// <summary>The fire-cell branch: age palettes, distinct from a burning body's random lava colours.</summary>
public sealed class CellFireColors
{
	public const string ColorPath = "data/materials_gfx/colors_fire.png", GlowPath = "data/materials_gfx/colors_fire_glow.png";
	/// <summary>Both age palette coordinates have reached their final column by this age.</summary>
	public const int LastAge = 40;
	private readonly PngImage _color, _glow;
	public CellFireColors(PngImage color, PngImage glow)
	{
		if (color == null || glow == null || color.Width < 1 || glow.Width < 1 || color.Height != glow.Height || color.Height < 1)
			throw new InvalidDataException("fire age palettes");
		_color = color; _glow = glow;
	}

	/// <summary>Unsigned subtraction retains the creation jitter when the world's frame is still close to zero.</summary>
	public static int Age(uint frame, uint born) => (int)Math.Min((uint)LastAge, unchecked(frame - born));

	/// <summary>The projection's zero means no fire; 1..41 carry ages 0..40. Older fire has the same appearance.</summary>
	public static byte Phase(uint frame, uint born) => (byte)(Age(frame, born) + 1);

	public (uint Color, uint Glow) At(int row, int age)
	{
		if ((uint)row >= (uint)_color.Height || age < 0) throw new ArgumentOutOfRangeException();
		float t = Math.Min(age, LastAge) / 40f;
		uint color = Sample(_color, row, t * t, false);
		return (color, age < 15 ? Sample(_glow, row, t, true) : CellFirePalette.Glow(color));
	}

	// quarter the glow table at load, preserve direct-column alpha, force interpolated alpha to 255.
	private static uint Sample(PngImage image, int row, float t, bool quarter)
	{
		uint Pixel(int x) => quarter ? CellFirePalette.Glow(image.GetPixel(x, row)) : image.GetPixel(x, row);
		float x = image.Width * t;
		if (x >= image.Width) return Pixel(image.Width - 1);
		if (x <= 0) return Pixel(0);
		int column = (int)x;
		uint a = Pixel(column);
		if (x == column || column + 1 == image.Width) return a;
		uint b = Pixel(column + 1), result = 0xff000000;
		float amount = x - column;
		for (int shift = 0; shift < 24; shift += 8) {
			float first = (a >> shift & 255) / 255f, second = (b >> shift & 255) / 255f;
			result |= (uint)((first + (second - first) * amount) * 255f) << shift;
		}
		return result;
	}
}
