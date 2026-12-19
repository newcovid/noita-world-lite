using System;

namespace NoitaWorld.Core.Physics;

/// <summary>Immutable source-pixel ownership for a partially occluded grid body. Null means an unoccluded image.</summary>
public sealed class NormalBodyVisibility : IEquatable<NormalBodyVisibility>
{
	private const int MaxPixels = 1024 * 1024;
	private readonly byte[] _bits;
	private readonly int _hash;
	public int PixelCount { get; }
	internal ReadOnlySpan<byte> Bytes => _bits;

	public NormalBodyVisibility(int pixelCount, ReadOnlySpan<byte> bits)
	{
		if (!ValidBits(pixelCount, bits)) throw new ArgumentException("Invalid body visibility.");
		PixelCount = pixelCount; _bits = bits.ToArray();
		_hash = HashCode.Combine(pixelCount, NoitaHashing.Fnv1a32(bits));
	}

	public bool Contains(int pixel) => (uint)pixel < (uint)PixelCount && (_bits[pixel >> 3] & (1 << (pixel & 7))) != 0;
	public static bool ValidBits(int count, ReadOnlySpan<byte> bits) => count is > 0 and <= MaxPixels &&
		bits.Length == (count + 7) / 8 && (count % 8 == 0 || bits[^1] >> (count % 8) == 0);
	public bool Equals(NormalBodyVisibility other) => ReferenceEquals(this, other) || other != null &&
		PixelCount == other.PixelCount && _hash == other._hash && Bytes.SequenceEqual(other.Bytes);
	public override bool Equals(object obj) => obj is NormalBodyVisibility other && Equals(other);
	public override int GetHashCode() => _hash;
}
