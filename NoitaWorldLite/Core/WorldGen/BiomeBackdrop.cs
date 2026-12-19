using System;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Noita's biome background visibility in native world pixels, independently of the host's surface height.</summary>
public sealed class BiomeBackdrop
{
	public readonly bool HasImage, Limited;
	public readonly float Height;
	public readonly StaticBackdropMask Mask;

	public BiomeBackdrop(BiomeDef def, PngImage mask = null, int originX = 0, int originY = 0)
	{
		HasImage = def.BackgroundImage.StartsWith("data/", StringComparison.Ordinal);
		Limited = def.LimitBackgroundImage;
		Height = def.BackgroundImageHeight;
		if (def.StaticBackgroundMask.Length > 0 && mask != null)
			Mask = new StaticBackdropMask(mask, originX, originY, def.StaticBackgroundThreshold);
	}

	/// <summary>Whether any native pixel in a host tile has a biome background. Scene images are a separate layer.</summary>
	public bool CoversTile(int x, int y)
	{
		const int P = WorldScale.NoitaPixelsPerTile;
		if (!HasImage || Limited && y + P - 0.5f < Height)
			return false;
		if (Mask == null)
			return true;
		for (int py = 0; py < P; py++)
			for (int px = 0; px < P; px++)
				if ((!Limited || y + py + 0.5f >= Height) && Mask.Alpha(x + px, y + py) > 0)
					return true;
		return false;
	}
}

/// <summary>
/// static_tile_bg_mask: ten native world pixels per mask texel, anchored at the biome component's first map cell.
/// The native sprite_static_tile_bg.frag reads red with bilinear filtering and a threshold (default 0.5), shifts UV
/// by 0.007 and uses its pixel-art filter plus eight N-rooks samples., backgrounds.
/// </summary>
public sealed class StaticBackdropMask
{
	public readonly int X, Y, Width, Height;
	private readonly PngImage _image;
	private readonly float _threshold;
	private readonly Lazy<byte[]> _alpha;
	private static readonly (int x, int y)[] Samples = { (-4, -4), (-3, 1), (-2, 4), (-1, -2), (1, 2), (2, -3), (3, 3), (4, -1) };

	public StaticBackdropMask(PngImage image, int x, int y, float threshold)
	{
		_image = image;
		(X, Y, Width, Height) = (x, y, image.Width * 10, image.Height * 10);
		_threshold = threshold;
		_alpha = new Lazy<byte[]>(Raster);
	}

	public byte Alpha(int x, int y)
	{
		x -= X;
		y -= Y;
		return (uint)x < Width && (uint)y < Height ? _alpha.Value[y * Width + x] : _threshold <= 0 ? (byte)255 : (byte)0;
	}

	private byte[] Raster()
	{
		var alpha = new byte[Width * Height];
		for (int y = 0; y < Height; y++)
			for (int x = 0; x < Width; x++) {
				int count = 0;
				foreach (var (sx, sy) in Samples) {
					float u = (x + 0.5f) / Width + 0.007f + sx / (512f * _image.Width);
					float v = (y + 0.5f) / Height + 0.007f + sy / (512f * _image.Height);
					if (Red(Filter(u, Width) * _image.Width - 0.5f, Filter(v, Height) * _image.Height - 0.5f) >= _threshold)
						count++;
				}
				alpha[y * Width + x] = (byte)((count * 255 + 4) / 8);
			}
		return alpha;
	}

	private static float Filter(float uv, int size)
	{
		float p = uv * size, whole = MathF.Floor(p), f = p - whole;
		return (whole + Math.Clamp(6.25f * f, 0, 0.5f) + Math.Clamp(6.25f * (f - 1) + 0.5f, 0, 0.5f)) / size;
	}

	private float Red(float x, float y)
	{
		int ix = (int)MathF.Floor(x), iy = (int)MathF.Floor(y);
		float fx = x - ix, fy = y - iy;
		// Native binding sets GL_CLAMP_TO_BORDER, with the zero border colour.
		float R(int px, int py) => (uint)px < _image.Width && (uint)py < _image.Height ? (_image.GetPixel(px, py) & 255) / 255f : 0;
		return (R(ix, iy) * (1 - fx) + R(ix + 1, iy) * fx) * (1 - fy) +
			(R(ix, iy + 1) * (1 - fx) + R(ix + 1, iy + 1) * fx) * fy;
	}
}
