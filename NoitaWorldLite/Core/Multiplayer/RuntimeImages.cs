using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Lossless immutable runtime pictures. Large payloads are prepared separately before an entity names them.</summary>
public static class RuntimeImages
{
	public const string Prefix = "rt:";
	public const int MaxSide = 1024, MaxPixels = 512 * 512;
	public const int HeaderBytes = 9, InlineBytes = 16 * 1024, MaxEncoded = MaxPixels * 9 + 65536;
	public static string Path(int id) => Prefix + id;
	public static bool Is(string path)
	{
		if (path == null || !path.StartsWith(Prefix, StringComparison.Ordinal) || path.Length == Prefix.Length || path.Length > Prefix.Length + 9)
			return false;
		for (int i = Prefix.Length; i < path.Length; i++)
			if (path[i] is < '0' or > '9') return false;
		return true;
	}

	public static byte[] Encode(int width, int height, ReadOnlySpan<uint> rgba, NormalImageSurface surface = null)
	{
		if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || width * height > MaxPixels || rgba.Length != width * height ||
			surface != null && !surface.Valid(rgba.Length)) return null;
		using var packed = new MemoryStream();
		using (var zip = new DeflateStream(packed, CompressionLevel.Fastest, true)) {
			WriteColors(zip, rgba);
			if (surface != null) { WriteColors(zip, surface.Colors); zip.Write(surface.Normals); }
		}
		if (packed.Length + HeaderBytes > MaxEncoded) return null;
		using var result = new MemoryStream((int)packed.Length + HeaderBytes);
		using (var writer = new BinaryWriter(result, System.Text.Encoding.UTF8, true)) {
			writer.Write((ushort)width); writer.Write((ushort)height); writer.Write((byte)(surface == null ? 0 : 1));
			writer.Write((int)packed.Length);
		}
		packed.WriteTo(result);
		return result.ToArray();
	}

	public static RuntimePixels Decode(byte[] bytes)
	{
		if (bytes == null || bytes.Length is < HeaderBytes or > MaxEncoded) throw new InvalidDataException("runtime image size");
		using var input = new MemoryStream(bytes, false);
		using var reader = new BinaryReader(input);
		int width = reader.ReadUInt16(), height = reader.ReadUInt16(), mode = reader.ReadByte(), length = reader.ReadInt32();
		if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || width * height > MaxPixels || mode > 1 ||
			length <= 0 || length != input.Length - input.Position) throw new InvalidDataException("runtime image header");
		int count = width * height;
		var rgba = new uint[count];
		uint[] colors = mode == 1 ? new uint[count] : null;
		byte[] normals = mode == 1 ? new byte[(count + 7) / 8] : null;
		try {
			using var zip = new DeflateStream(input, CompressionMode.Decompress, true);
			ReadColors(zip, rgba);
			if (mode == 1) { ReadColors(zip, colors); zip.ReadExactly(normals); }
			if (zip.ReadByte() != -1) throw new InvalidDataException("runtime image trailing pixels");
		}
		catch (Exception error) when (error is not InvalidDataException) { throw new InvalidDataException("runtime image pixels", error); }
		var surface = mode == 1 ? new NormalImageSurface(colors, normals) : null;
		if (surface != null && !surface.Valid(count)) throw new InvalidDataException("runtime image mask");
		return new(width, height, rgba, surface);
	}

	public static int DecodedBytes(ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length is < HeaderBytes or > MaxEncoded) throw new InvalidDataException("runtime image size");
		int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes), height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]);
		int mode = bytes[4], length = BinaryPrimitives.ReadInt32LittleEndian(bytes[5..]);
		if (width is < 1 or > MaxSide || height is < 1 or > MaxSide || width * height > MaxPixels || mode > 1 ||
			length <= 0 || length != bytes.Length - HeaderBytes) throw new InvalidDataException("runtime image header");
		int count = width * height;
		return mode == 0 ? count * sizeof(uint) : count * 2 * sizeof(uint) + (count + 7) / 8;
	}

	private static void WriteColors(Stream target, ReadOnlySpan<uint> colors)
	{
		if (BitConverter.IsLittleEndian) { target.Write(MemoryMarshal.AsBytes(colors)); return; }
		Span<byte> pixel = stackalloc byte[4];
		foreach (uint color in colors) { BinaryPrimitives.WriteUInt32LittleEndian(pixel, color); target.Write(pixel); }
	}
	private static void ReadColors(Stream source, Span<uint> colors)
	{
		source.ReadExactly(MemoryMarshal.AsBytes(colors));
		if (!BitConverter.IsLittleEndian)
			for (int i = 0; i < colors.Length; i++) colors[i] = BinaryPrimitives.ReverseEndianness(colors[i]);
	}
}
