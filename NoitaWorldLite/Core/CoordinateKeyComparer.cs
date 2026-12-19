using System;
using System.Collections.Generic;

namespace NoitaWorld.Core;

/// <summary>Keys packed as two signed 32-bit coordinates. Int64's default hash XORs the coordinates, putting
/// whole diagonals of a rectangular world in the same bucket. Mix both coordinates without changing the key.</summary>
public sealed class CoordinateKeyComparer : IEqualityComparer<long>
{
	public static readonly CoordinateKeyComparer Instance = new();
	private CoordinateKeyComparer() { }
	public bool Equals(long x, long y) => x == y;
	public int GetHashCode(long key) => HashCode.Combine((int)key, (int)(key >> 32));
}

/// <summary>Value-type 2D signed coordinate key with inline mixed hash so generic collections devirtualize comparisons.</summary>
public readonly record struct CoordKey(int X, int Y)
{
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public static CoordKey FromPackedXHigh(long packed) => new((int)(packed >> 32), (int)packed);

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public static CoordKey FromPackedYHigh(long packed) => new((int)packed, (int)(packed >> 32));

	public long PackedXHigh => (long)X << 32 | (uint)Y;
	public long PackedYHigh => (long)Y << 32 | (uint)X;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public override int GetHashCode()
	{
		uint h = (uint)X * 0x9E3779B1u ^ (uint)Y * 0x85EBCA77u;
		return (int)(h ^ (h >> 16));
	}
}
