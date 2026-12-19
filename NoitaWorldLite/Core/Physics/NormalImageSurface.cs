using System;

namespace NoitaWorld.Core.Physics;

/// <summary>Material albedo and an explicit normal-encoded bit per source pixel. Zero albedo can remain transparent.</summary>
public sealed record NormalImageSurface(uint[] Colors, byte[] Normals)
{
	public bool Encoded(int pixel) => (Normals[pixel >> 3] & (1 << (pixel & 7))) != 0;

	public bool Valid(int pixels) => Colors != null && Colors.Length == pixels && Normals != null &&
		Normals.Length == (pixels + 7) / 8 && (pixels % 8 == 0 || (Normals[^1] >> (pixels % 8)) == 0);

	/// <summary>Ordinary source RGBA uses the same world-cell projection without decoding normals or adding their glow.</summary>
	public static NormalImageSurface Plain(int pixels) => new(new uint[pixels], new byte[(pixels + 7) / 8]);

	public static NormalImageSurface Uniform(ReadOnlySpan<uint> pixels, uint color)
	{
		var colors = new uint[pixels.Length];
		var normals = new byte[(pixels.Length + 7) / 8];
		for (int i = 0; i < pixels.Length; i++)
			if (pixels[i] >> 24 != 0) {
				colors[i] = color;
				normals[i >> 3] |= (byte)(1 << (i & 7));
			}
		return new(colors, normals);
	}

	public NormalImageSurface Keep(bool[,] mask)
	{
		int width = mask.GetLength(0), count = width * mask.GetLength(1);
		if (!Valid(count)) throw new ArgumentException("Normal surface dimensions differ from its body mask.");
		var colors = new uint[count];
		var normals = new byte[(count + 7) / 8];
		for (int y = 0; y < mask.GetLength(1); y++)
			for (int x = 0; x < width; x++) {
				int i = y * width + x;
				if (mask[x, y] && Encoded(i)) {
					colors[i] = Colors[i];
					normals[i >> 3] |= (byte)(1 << (i & 7));
				}
			}
		return new(colors, normals);
	}
}

/// <summary>Per-body display state; source normals and material colors remain independent of the current pose.</summary>
public readonly record struct NormalBodyStyle(float Spin = 0, byte Flags = 0, uint Color = 0, NormalBodyPose? Pose = null,
	NormalBodyVisibility Visibility = null, NormalBodyColorMap ColorMap = null, NormalBodyVisibility Characters = null, NormalBodyFire Fire = null)
{
	public const byte Specular = 1, White = 2;
	public bool Valid => float.IsFinite(Spin) && MathF.Abs(Spin) <= 1e6f && (Flags & ~(Specular | White)) == 0 &&
		(Pose == null || Pose.Value.Valid);
}

/// <summary>
/// Last grid-placement anchor relative to the ordinary float display position (Noita pixels), and its precise angle.
/// Shading retains the current draw angle. The relative anchor follows client interpolation and prediction offsets.
/// </summary>
public readonly record struct NormalBodyPose(double OffsetX, double OffsetY, double Angle)
{
	public bool Valid => new ImageGridPose(OffsetX, OffsetY, Angle).Valid;
	public static NormalBodyPose Lerp(NormalBodyPose a, NormalBodyPose b, float amount) => new(
		a.OffsetX + (b.OffsetX - a.OffsetX) * amount, a.OffsetY + (b.OffsetY - a.OffsetY) * amount,
		a.Angle + Math.IEEERemainder(b.Angle - a.Angle, Math.PI * 2) * amount);
}
