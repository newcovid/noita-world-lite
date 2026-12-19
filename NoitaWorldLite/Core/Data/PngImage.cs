using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace NoitaWorld.Core.Data;

/// <summary>
/// Minimal PNG codec for Noita's assets: decodes non-interlaced 8-bit grayscale/RGB/palette/gray-alpha/RGBA images
/// (including tRNS colour-key transparency) to straight-alpha RGBA, and encodes RGBA images.
/// </summary>
public sealed class PngImage
{
	public int Width { get; }
	public int Height { get; }
	/// <summary>RGBA bytes, row-major, straight (non-premultiplied) alpha.</summary>
	public byte[] Rgba { get; }

	public PngImage(int width, int height, byte[] rgba = null)
	{
		Width = width;
		Height = height;
		Rgba = rgba ?? new byte[width * height * 4];
	}

	public uint GetPixel(int x, int y)
	{
		int i = (y * Width + x) * 4;
		return (uint)(Rgba[i] | Rgba[i + 1] << 8 | Rgba[i + 2] << 16 | Rgba[i + 3] << 24);
	}

	public byte Alpha(int x, int y) => Rgba[(y * Width + x) * 4 + 3];

	public static PngImage Decode(byte[] data) => Decode(data, int.MaxValue);

	internal static PngImage Decode(byte[] data, int maxDimension)
	{
		var (width, height, pixels) = DecodePixels(data, maxDimension, int.MaxValue, grayscale: false);
		return new PngImage(width, height, pixels);
	}

	internal static (int Width, int Height, byte[] Coverage) DecodeGrayscale(byte[] data, int maxDimension, int maxPixels) =>
		DecodePixels(data, maxDimension, maxPixels, grayscale: true);

	private static (int Width, int Height, byte[] Pixels) DecodePixels(byte[] data, int maxDimension, int maxPixels, bool grayscale)
	{
		if (data.Length < 8 || data[0] != 0x89 || data[1] != 'P' || data[2] != 'N' || data[3] != 'G')
			throw new InvalidDataException("not a PNG");
		int pos = 8, width = 0, height = 0, bitDepth = 0, colorType = 0, interlace = 0;
		byte[] palette = null, trns = null;
		using var idat = new MemoryStream();
		while (pos + 8 <= data.Length) {
			int len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
			string type = System.Text.Encoding.ASCII.GetString(data, pos + 4, 4);
			var chunk = data.AsSpan(pos + 8, len);
			switch (type) {
				case "IHDR":
					if (pos != 8 || len != 13)
						throw new InvalidDataException("invalid PNG header");
					width = BinaryPrimitives.ReadInt32BigEndian(chunk);
					height = BinaryPrimitives.ReadInt32BigEndian(chunk[4..]);
					bitDepth = chunk[8];
					colorType = chunk[9];
					interlace = chunk[12];
					break;
				case "PLTE":
					palette = chunk.ToArray();
					break;
				case "tRNS":
					trns = chunk.ToArray();
					break;
				case "IDAT":
					idat.Write(chunk);
					break;
			}
			pos += 12 + len;
			if (type == "IEND")
				break;
		}
		if (width < 1 || height < 1 || width > maxDimension || height > maxDimension || (long)width * height > maxPixels)
			throw new InvalidDataException("invalid PNG dimensions");
		if (grayscale && colorType != 0)
			throw new InvalidDataException("font atlas must be grayscale");
		if (colorType == 3 && (palette == null || palette.Length % 3 != 0))
			throw new InvalidDataException("invalid PNG palette");
		if (interlace != 0)
			throw new NotSupportedException("interlaced PNG");
		if (bitDepth != 8)
			throw new NotSupportedException($"PNG bit depth {bitDepth}");
		int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new NotSupportedException($"PNG colour type {colorType}") };

		idat.Position = 2; // skip zlib header
		using var inflate = new DeflateStream(idat, CompressionMode.Decompress);

		int stride = checked(width * channels);
		var cur = new byte[stride];
		var prev = new byte[stride];
		var pixels = new byte[checked(width * height * (grayscale ? 1 : 4))];
		for (int y = 0; y < height; y++) {
			int filter = inflate.ReadByte();
			if (filter < 0)
				throw new EndOfStreamException("truncated PNG pixels");
			inflate.ReadExactly(cur);
			Unfilter((byte)filter, cur, prev, channels);
			if (grayscale) cur.CopyTo(pixels, y * width);
			else if (colorType == 6) cur.CopyTo(pixels, y * stride);
			else for (int x = 0; x < width; x++) {
				int o = (y * width + x) * 4;
				byte r, g, b, a = 255;
				switch (colorType) {
					case 0:
						r = g = b = cur[x];
						if (trns is { Length: >= 2 } && cur[x] == trns[1])
							a = 0;
						break;
					case 2:
						r = cur[x * 3];
						g = cur[x * 3 + 1];
						b = cur[x * 3 + 2];
						if (trns is { Length: >= 6 } && r == trns[1] && g == trns[3] && b == trns[5])
							a = 0;
						break;
					case 3:
						int idx = cur[x];
						r = palette[idx * 3];
						g = palette[idx * 3 + 1];
						b = palette[idx * 3 + 2];
						if (trns != null && idx < trns.Length)
							a = trns[idx];
						break;
					default: // Grayscale with alpha (type 4).
						r = g = b = cur[x * 2];
						a = cur[x * 2 + 1];
						break;
				}
				pixels[o] = r;
				pixels[o + 1] = g;
				pixels[o + 2] = b;
				pixels[o + 3] = a;
			}
			(prev, cur) = (cur, prev);
		}
		if (inflate.ReadByte() >= 0)
			throw new InvalidDataException("excess PNG pixel data");
		return (width, height, pixels);
	}

	private static void Unfilter(byte filter, byte[] cur, byte[] prev, int bpp)
	{
		switch (filter) {
			case 0:
				return;
			case 1:
				for (int i = bpp; i < cur.Length; i++)
					cur[i] += cur[i - bpp];
				return;
			case 2:
				for (int i = 0; i < cur.Length; i++)
					cur[i] += prev[i];
				return;
			case 3:
				for (int i = 0; i < cur.Length; i++)
					cur[i] += (byte)(((i >= bpp ? cur[i - bpp] : 0) + prev[i]) / 2);
				return;
			case 4:
				for (int i = 0; i < cur.Length; i++) {
					int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
					int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
					cur[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
				}
				return;
			default:
				throw new InvalidDataException("bad PNG filter " + filter);
		}
	}

	/// <summary>Nearest-neighbour upscale by an integer factor (pixel-art friendly).</summary>
	public PngImage Upscale(int factor)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(factor, 1);
		var o = new PngImage(Width * factor, Height * factor);
		if (factor == 1) {
			Rgba.CopyTo(o.Rgba.AsSpan());
			return o;
		}
		ReadOnlySpan<uint> src = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(Rgba);
		Span<uint> dst = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(o.Rgba);
		int outWidth = o.Width;
		for (int sy = 0; sy < Height; sy++) {
			ReadOnlySpan<uint> srcRow = src.Slice(sy * Width, Width);
			int firstRow = sy * factor * outWidth;
			Span<uint> dstRow = dst.Slice(firstRow, outWidth);
			for (int sx = 0; sx < Width; sx++)
				dstRow.Slice(sx * factor, factor).Fill(srcRow[sx]);
			for (int r = 1; r < factor; r++)
				dstRow.CopyTo(dst.Slice(firstRow + r * outWidth, outWidth));
		}
		return o;
	}

	/// <summary>
	/// Encodes a tModLoader RawImg v1 payload (version=1, width, height, premultiplied RGBA8) with integer
	/// <c>(c * a) / 255</c> premultiplication identical to <c>ReLogic.Content.Readers.PngReader.PreMultiplyAlpha</c>.
	/// </summary>
	public byte[] EncodeRawImgPremultiplied()
	{
		int pixelBytes = Rgba.Length;
		var raw = new byte[12 + pixelBytes];
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(0, 4), 1);
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4, 4), Width);
		BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(8, 4), Height);
		ReadOnlySpan<byte> src = Rgba;
		Span<byte> dst = raw.AsSpan(12, pixelBytes);
		for (int i = 0; i < pixelBytes; i += 4) {
			byte a = src[i + 3];
			if (a == 255) {
				dst[i] = src[i];
				dst[i + 1] = src[i + 1];
				dst[i + 2] = src[i + 2];
				dst[i + 3] = 255;
			}
			else if (a != 0) {
				dst[i] = (byte)((src[i] * a) / 255);
				dst[i + 1] = (byte)((src[i + 1] * a) / 255);
				dst[i + 2] = (byte)((src[i + 2] * a) / 255);
				dst[i + 3] = a;
			}
		}
		return raw;
	}

	/// <summary>Copies a sub-rectangle.</summary>
	public PngImage Crop(int x0, int y0, int w, int h)
	{
		var o = new PngImage(w, h);
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				int sx = x0 + x, sy = y0 + y;
				if (sx >= 0 && sy >= 0 && sx < Width && sy < Height)
					Buffer.BlockCopy(Rgba, (sy * Width + sx) * 4, o.Rgba, (y * w + x) * 4, 4);
			}
		return o;
	}

	/// <summary>Alpha-composites <paramref name="top"/> over this image at (dx, dy).</summary>
	public void DrawOver(PngImage top, int dx, int dy)
	{
		for (int y = 0; y < top.Height; y++)
			for (int x = 0; x < top.Width; x++) {
				int tx = dx + x, ty = dy + y;
				if (tx < 0 || ty < 0 || tx >= Width || ty >= Height)
					continue;
				int s = (y * top.Width + x) * 4, d = (ty * Width + tx) * 4;
				int sa = top.Rgba[s + 3];
				if (sa == 0)
					continue;
				int da = Rgba[d + 3];
				int oa = sa + da * (255 - sa) / 255;
				for (int c = 0; c < 3; c++)
					Rgba[d + c] = (byte)((top.Rgba[s + c] * sa + Rgba[d + c] * da * (255 - sa) / 255) / Math.Max(1, oa));
				Rgba[d + 3] = (byte)oa;
			}
	}

	public byte[] Encode()
	{
		using var ms = new MemoryStream();
		ms.Write(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A });
		var ihdr = new byte[13];
		BinaryPrimitives.WriteInt32BigEndian(ihdr, Width);
		BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), Height);
		ihdr[8] = 8;
		ihdr[9] = 6;
		WriteChunk(ms, "IHDR", ihdr);
		using (var zs = new MemoryStream()) {
			using (var z = new ZLibStream(zs, CompressionLevel.Fastest, leaveOpen: true)) {
				for (int y = 0; y < Height; y++) {
					z.WriteByte(0);
					z.Write(Rgba, y * Width * 4, Width * 4);
				}
			}
			WriteChunk(ms, "IDAT", zs.ToArray());
		}
		WriteChunk(ms, "IEND", Array.Empty<byte>());
		return ms.ToArray();
	}

	private static void WriteChunk(Stream s, string type, byte[] data)
	{
		Span<byte> len = stackalloc byte[4];
		BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
		s.Write(len);
		byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
		s.Write(typeBytes);
		s.Write(data);
		uint crc = Crc32(typeBytes, 0xFFFFFFFF);
		crc = Crc32(data, crc) ^ 0xFFFFFFFF;
		BinaryPrimitives.WriteUInt32BigEndian(len, crc);
		s.Write(len);
	}

	private static uint[] _crcTable;

	private static uint Crc32(byte[] data, uint crc)
	{
		if (_crcTable == null) {
			var t = new uint[256];
			for (uint n = 0; n < 256; n++) {
				uint c = n;
				for (int k = 0; k < 8; k++)
					c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
				t[n] = c;
			}
			_crcTable = t;
		}
		foreach (byte b in data)
			crc = _crcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
		return crc;
	}
}
