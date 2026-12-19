using System;
using System.Buffers.Binary;
using System.IO;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>The native pass loads colors_lava.bmp; the native pass selects a column of Graphics.fire_colors_index while burning.</summary>
public sealed class CellFirePalette
{
	public const string Path = "data/materials_gfx/colors_lava.bmp";
	public int Width { get; }
	public int Height { get; }
	private readonly uint[] _pixels;
	private CellFirePalette(int width, int height, uint[] pixels) => (Width, Height, _pixels) = (width, height, pixels);

	/// <summary>The installed palette is an uncompressed 24-bit BMP. Accept 32-bit RGB too, ignoring its unused alpha.</summary>
	public static CellFirePalette Decode(ReadOnlySpan<byte> bmp)
	{
		if (bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M') throw new InvalidDataException("fire palette BMP");
		static int I(ReadOnlySpan<byte> source, int at) => BinaryPrimitives.ReadInt32LittleEndian(source.Slice(at, 4));
		int offset = I(bmp, 10), header = I(bmp, 14), width = I(bmp, 18), height = I(bmp, 22);
		int bits = BinaryPrimitives.ReadUInt16LittleEndian(bmp.Slice(28, 2));
		if (header < 40 || header > bmp.Length - 14 || width is < 1 or > 4096 || height == 0 || height is < -255 or > 255 ||
			BinaryPrimitives.ReadUInt16LittleEndian(bmp.Slice(26, 2)) != 1 || bits is not (24 or 32) || I(bmp, 30) != 0)
			throw new InvalidDataException("fire palette format");
		int rows = Math.Abs(height), stride = (width * (bits / 8) + 3) & ~3;
		if (offset < 14 + header || offset > bmp.Length || (long)stride * rows > bmp.Length - offset)
			throw new InvalidDataException("fire palette length");
		var pixels = new uint[width * rows];
		for (int y = 0; y < rows; y++) for (int x = 0; x < width; x++) {
			int at = offset + (height > 0 ? rows - 1 - y : y) * stride + x * (bits / 8);
			pixels[y * width + x] = 0xff000000 | (uint)bmp[at + 2] | (uint)bmp[at + 1] << 8 | (uint)bmp[at] << 16;
		}
		return new(width, rows, pixels);
	}

	public uint Sample(int row, uint random)
	{
		if ((uint)row >= (uint)Height) throw new InvalidDataException("material fire_colors_index");
		return _pixels[row * Width + (int)((random >> 16 & NoitaRandom.LcgMask) % (uint)Width)];
	}

	/// <summary>(palette, black, 64) computes each packed channel times 64, shifted right eight.</summary>
	public static uint Glow(uint colour) => (colour >> 2) & 0x3f3f3f3f;
}
