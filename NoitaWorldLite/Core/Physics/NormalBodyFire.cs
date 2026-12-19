using System;

namespace NoitaWorld.Core.Physics;

/// <summary>Immutable per-source-pixel burning rows: 0 is unlit, other bytes are fire palette row plus one.</summary>
public sealed class NormalBodyFire : IEquatable<NormalBodyFire>
{
	private const int MaxPixels = 1024 * 1024;
	private readonly byte[] _rows;
	private readonly int _hash;
	public int PixelCount => _rows.Length;
	internal ReadOnlySpan<byte> Bytes => _rows;
	public int Row(int pixel) => (uint)pixel < (uint)PixelCount ? _rows[pixel] - 1 : -1;
	public NormalBodyFire(ReadOnlySpan<byte> rows)
	{
		if (rows.Length is < 1 or > MaxPixels) throw new ArgumentException("body fire dimensions");
		_rows = rows.ToArray();
		_hash = HashCode.Combine(rows.Length, NoitaHashing.Fnv1a32(rows));
	}
	public bool Equals(NormalBodyFire other) => ReferenceEquals(this, other) || other != null &&
		_hash == other._hash && Bytes.SequenceEqual(other.Bytes);
	public override bool Equals(object obj) => obj is NormalBodyFire other && Equals(other);
	public override int GetHashCode() => _hash;
}
