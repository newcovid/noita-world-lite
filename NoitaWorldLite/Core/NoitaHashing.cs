using System;

namespace NoitaWorld.Core;

/// <summary>Shared deterministic FNV-1a hashing primitives for headless Core and runtime modules.</summary>
public static class NoitaHashing
{
	public const uint Fnv32OffsetBasis = 2166136261u;
	public const uint Fnv32Prime = 16777619u;
	public const ulong Fnv64OffsetBasis = 14695981039346656037UL;
	public const ulong Fnv64Prime = 1099511628211UL;

	public static uint Fnv1a32(ReadOnlySpan<byte> data) => Fnv1a32Step(Fnv32OffsetBasis, data);

	public static uint Fnv1a32(ReadOnlySpan<char> text) => Fnv1a32Step(Fnv32OffsetBasis, text);

	public static int Fnv1a32Int(ReadOnlySpan<char> text) => unchecked((int)Fnv1a32(text));

	public static uint Fnv1a32Step(uint hash, byte value) => unchecked((hash ^ value) * Fnv32Prime);

	public static uint Fnv1a32Step(uint hash, ReadOnlySpan<byte> data)
	{
		foreach (byte value in data)
			hash = unchecked((hash ^ value) * Fnv32Prime);
		return hash;
	}

	public static uint Fnv1a32Step(uint hash, ReadOnlySpan<char> text)
	{
		foreach (char c in text)
			hash = unchecked((hash ^ c) * Fnv32Prime);
		return hash;
	}

	public static ulong Fnv1a64(ReadOnlySpan<byte> data) => Fnv1a64Step(Fnv64OffsetBasis, data);

	public static ulong Fnv1a64(ReadOnlySpan<char> text) => Fnv1a64Step(Fnv64OffsetBasis, text);

	public static ulong Fnv1a64Step(ulong hash, byte value) => unchecked((hash ^ value) * Fnv64Prime);

	public static ulong Fnv1a64Step(ulong hash, uint value) => unchecked((hash ^ value) * Fnv64Prime);

	public static ulong Fnv1a64Step(ulong hash, ulong value) => unchecked((hash ^ value) * Fnv64Prime);

	public static ulong Fnv1a64Step(ulong hash, ReadOnlySpan<byte> data)
	{
		foreach (byte value in data)
			hash = unchecked((hash ^ value) * Fnv64Prime);
		return hash;
	}

	public static ulong Fnv1a64Step(ulong hash, ReadOnlySpan<char> text)
	{
		foreach (char c in text)
			hash = unchecked((hash ^ c) * Fnv64Prime);
		return hash;
	}
}
