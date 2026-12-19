using System;
using System.IO;

namespace NoitaWorld.Core.Data;

/// <summary>
/// Noita's .plz images (spliced pixel scenes): a 24-byte header (version, width, height, bytes per pixel, compressed
/// size, raw size; little-endian int32) and FastLZ-compressed RGBA bytes.
/// </summary>
public static class PlzImage
{
	public static PngImage Decode(byte[] data)
	{
		if (data.Length < 24)
			throw new InvalidDataException("plz: too short");
		// some files store the size negated (same image); tiny ones are stored uncompressed (packed = raw)
		int w = Math.Abs(BitConverter.ToInt32(data, 4)), h = Math.Abs(BitConverter.ToInt32(data, 8)), bpp = BitConverter.ToInt32(data, 12);
		int packed = BitConverter.ToInt32(data, 16), raw = BitConverter.ToInt32(data, 20);
		if (bpp != 4 || w <= 0 || h <= 0 || raw != w * h * 4 || 24 + packed > data.Length)
			throw new InvalidDataException($"plz: unexpected header {w}x{h}x{bpp}, {packed} → {raw}");
		byte[] rgba = packed == raw ? data.AsSpan(24, raw).ToArray() : FastLz.Decompress(data, 24, packed, raw);
		return new PngImage(w, h, rgba);
	}

	/// <summary>A pixel-scene image by path: .png, or .plz (Noita's spliced scenes).</summary>
	public static PngImage Load(NoitaVfs vfs, string path) =>
		path.EndsWith(".plz", StringComparison.OrdinalIgnoreCase) ? Decode(vfs.ReadBytes(path)) : PngImage.Decode(vfs.ReadBytes(path));
}

/// <summary>FastLZ decompression (Ariya Hidayat's format, levels 1 and 2), written from the format description.</summary>
public static class FastLz
{
	public static byte[] Decompress(byte[] src, int offset, int length, int outputSize)
	{
		var op = new byte[outputSize];
		int ip = offset, end = offset + length, o = 0;
		int level = (src[ip] >> 5) + 1;
		int ctrl = src[ip++] & 31;
		while (true) {
			if (ctrl >= 32) {
				int len = (ctrl >> 5) - 1;
				int ofs = (ctrl & 31) << 8;
				int refPos = o - ofs - 1;
				if (len == 6) {
					if (level == 1) {
						len += src[ip++];
					}
					else {
						int code;
						do {
							code = src[ip++];
							len += code;
						} while (code == 255);
					}
				}
				int c = src[ip++];
				refPos -= c;
				len += 3;
				if (level == 2 && c == 255 && ofs == 31 << 8) {
					ofs = src[ip++] << 8;
					ofs += src[ip++];
					refPos = o - ofs - 8191 - 1;
				}
				if (refPos < 0 || o + len > outputSize)
					throw new InvalidDataException("fastlz: bad match");
				for (int i = 0; i < len; i++)
					op[o++] = op[refPos + i];
			}
			else {
				int n = ctrl + 1;
				if (o + n > outputSize || ip + n > end)
					throw new InvalidDataException("fastlz: bad literal run");
				Buffer.BlockCopy(src, ip, op, o, n);
				ip += n;
				o += n;
			}
			if (ip >= end)
				break;
			ctrl = src[ip++];
		}
		if (o != outputSize)
			throw new InvalidDataException($"fastlz: produced {o} of {outputSize} bytes");
		return op;
	}
}
