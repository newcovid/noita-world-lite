using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The four exact generation states, two bits per pixel. Atomic word updates keep disjoint
/// pixels safe even when parallel biome writers meet inside the same sixteen-pixel word.</summary>
public sealed class RegionKinds : IReadOnlyList<GenCell>
{
	private readonly int[] _words;
	public int Length { get; }
	public int Count => Length;
	public long StoredBytes => _words.LongLength * sizeof(int);
	public RegionKinds(int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);
		Length = length; _words = new int[(int)(((long)length + 15) / 16)];
	}
	public RegionKinds(GenCell[] values) : this(values.Length)
	{
		for (int i = 0; i < values.Length; i++) this[i] = values[i];
	}
	public GenCell this[int index] {
		get { Check(index); return (GenCell)((uint)Volatile.Read(ref _words[index >> 4]) >> ((index & 15) * 2) & 3); }
		set {
			Check(index); Validate(value);
			int shift = (index & 15) * 2, mask = 3 << shift, bits = (int)value << shift;
			ref int word = ref _words[index >> 4];
			int old = Volatile.Read(ref word), next;
			do {
				next = (old & ~mask) | bits;
				if (next == old) return;
				int observed = Interlocked.CompareExchange(ref word, next, old);
				if (observed == old) return;
				old = observed;
			} while (true);
		}
	}
	private void Check(int index) { if ((uint)index >= (uint)Length) throw new ArgumentOutOfRangeException(nameof(index)); }
	private static void Validate(GenCell value) { if ((uint)value > 3) throw new ArgumentOutOfRangeException(nameof(value)); }
	private void Range(int start, int length)
	{
		if (start < 0 || length < 0 || start > Length - length) throw new ArgumentOutOfRangeException(nameof(start));
	}
	/// <summary>Whole-buffer fill is used only before writers start.</summary>
	public void Fill(GenCell value)
	{
		Validate(value); Array.Fill(_words, unchecked((int)((uint)value * 0x55555555u)));
	}
	public void Fill(GenCell value, int start, int length)
	{
		Range(start, length); Validate(value);
		for (int i = 0; i < length; i++) this[start + i] = value;
	}
	public bool Contains(GenCell value)
	{
		Validate(value);
		for (int i = 0; i < Length; i++) if (this[i] == value) return true;
		return false;
	}
	public void CopyTo(RegionKinds target, int source, int destination, int length)
	{
		Range(source, length); target.Range(destination, length);
		if (ReferenceEquals(this, target) && destination > source)
			for (int i = length - 1; i >= 0; i--) target[destination + i] = this[source + i];
		else
			for (int i = 0; i < length; i++) target[destination + i] = this[source + i];
	}
	public RegionKinds Crop(int start, int length)
	{
		var output = new RegionKinds(length); CopyTo(output, start, 0, length); return output;
	}
	public GenCell[] ToArray()
	{
		var output = new GenCell[Length]; for (int i = 0; i < Length; i++) output[i] = this[i]; return output;
	}
	// Materialization is for diagnostics only; generation uses packed reads and copies.
	public ReadOnlySpan<GenCell> AsSpan() => ToArray();
	public ReadOnlySpan<GenCell> AsSpan(int start, int length) => Crop(start, length).ToArray();
	public IEnumerator<GenCell> GetEnumerator() { for (int i = 0; i < Length; i++) yield return this[i]; }
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
