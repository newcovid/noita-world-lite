using System;

namespace NoitaWorld.Core.Physics;

/// <summary>Immutable final colour destinations per source pixel, independent of physical occupancy and glow.</summary>
public sealed class NormalBodyColorMap : IEquatable<NormalBodyColorMap>
{
	public const byte Current = 1, Left1 = 2, Left2 = 4;
	private const int MaxPixels = 1024 * 1024;
	private readonly byte[] _bits;
	private readonly int _hash;
	public int PixelCount { get; }
	public ReadOnlySpan<byte> Bytes => _bits;

	public NormalBodyColorMap(int pixelCount, ReadOnlySpan<byte> bits)
		: this(pixelCount, CopyBits(pixelCount, bits)) { }

	private static byte[] CopyBits(int pixelCount, ReadOnlySpan<byte> bits)
	{
		if (!ValidBits(pixelCount, bits)) throw new ArgumentException("Invalid body colour map.");
		return bits.ToArray();
	}

	private NormalBodyColorMap(int pixelCount, byte[] bits)
	{
		PixelCount = pixelCount; _bits = bits;
		_hash = HashCode.Combine(pixelCount, NoitaHashing.Fnv1a32(bits));
	}

	public static NormalBodyColorMap FromFlags(ReadOnlySpan<byte> flags)
	{
		if (flags.Length is <= 0 or > MaxPixels) throw new ArgumentException("Invalid body colour map dimensions.");
		var bits = new byte[(flags.Length * 3 + 7) / 8];
		int i = 0, output = 0;
		// Eight three-bit flags fill three bytes without read-modify-write across byte boundaries.
		for (; i + 8 <= flags.Length; i += 8, output += 3) {
			int flag0 = flags[i], flag1 = flags[i + 1], flag2 = flags[i + 2], flag3 = flags[i + 3];
			int flag4 = flags[i + 4], flag5 = flags[i + 5], flag6 = flags[i + 6], flag7 = flags[i + 7];
			if ((flag0 | flag1 | flag2 | flag3 | flag4 | flag5 | flag6 | flag7) > (Current | Left1 | Left2))
				throw new ArgumentException("Invalid body colour destination.");
			int packed = flag0 | flag1 << 3 | flag2 << 6 | flag3 << 9 |
				flag4 << 12 | flag5 << 15 | flag6 << 18 | flag7 << 21;
			bits[output] = (byte)packed;
			bits[output + 1] = (byte)(packed >> 8);
			bits[output + 2] = (byte)(packed >> 16);
		}
		for (; i < flags.Length; i++) {
			byte value = flags[i];
			if (value > (Current | Left1 | Left2)) throw new ArgumentException("Invalid body colour destination.");
			int bit = i * 3, shift = bit & 7, index = bit >> 3;
			bits[index] |= (byte)(value << shift);
			if (shift > 5) bits[index + 1] |= (byte)(value >> (8 - shift));
		}
		return new(flags.Length, bits);
	}

	/// <summary>Bits 1, 2 and 4 select the current, left-one and left-two world cells; other source indices are empty.</summary>
	public byte Flags(int pixel)
	{
		if ((uint)pixel >= (uint)PixelCount) return 0;
		int bit = pixel * 3, shift = bit & 7, index = bit >> 3;
		int value = _bits[index] >> shift;
		if (shift > 5) value |= _bits[index + 1] << (8 - shift);
		return (byte)(value & 7);
	}

	public static bool ValidBits(int count, ReadOnlySpan<byte> bits) => count is > 0 and <= MaxPixels &&
		bits.Length == (count * 3 + 7) / 8 && (count * 3 % 8 == 0 || bits[^1] >> (count * 3 % 8) == 0);
	public bool Equals(NormalBodyColorMap other) => ReferenceEquals(this, other) || other != null &&
		PixelCount == other.PixelCount && _hash == other._hash && Bytes.SequenceEqual(other.Bytes);
	public override bool Equals(object obj) => obj is NormalBodyColorMap other && Equals(other);
	public override int GetHashCode() => _hash;
}
