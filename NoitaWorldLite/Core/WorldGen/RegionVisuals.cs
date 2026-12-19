using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Exact uint scene colours. Most generated pixels have no visual override: a missing 4096-pixel
/// page is all zero, and writing zero there allocates nothing.</summary>
public sealed class RegionVisuals : IReadOnlyList<uint>
{
	private const int Bits = 12, Size = 1 << Bits, Mask = Size - 1;
	private readonly uint[][] _pages;
	public int Length { get; }
	public int Count => Length;
	public long AllocatedBytes {
		get { long bytes = _pages.LongLength * IntPtr.Size; foreach (var page in _pages) bytes += (page?.LongLength ?? 0) * 4; return bytes; }
	}
	public RegionVisuals(int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);
		Length = length; _pages = new uint[(int)(((long)length + Mask) >> Bits)][];
	}
	public RegionVisuals(uint[] values) : this(values.Length) => Write(0, values);
	public uint this[int index] {
		get { Check(index); return Volatile.Read(ref _pages[index >> Bits])?[index & Mask] ?? 0; }
		set {
			Check(index); int block = index >> Bits;
			if (_pages[block] == null) {
				if (value == 0) return;
				Ensure(block);
			}
			_pages[block][index & Mask] = value;
		}
	}
	private uint[] Ensure(int block)
	{
		if (Volatile.Read(ref _pages[block]) is { } page) return page;
		var created = new uint[Math.Min(Size, Length - (block << Bits))];
		return Interlocked.CompareExchange(ref _pages[block], created, null) ?? created;
	}
	private void Check(int index) { if ((uint)index >= (uint)Length) throw new ArgumentOutOfRangeException(nameof(index)); }
	private void Range(int start, int count)
	{
		if (start < 0 || count < 0 || start > Length - count) throw new ArgumentOutOfRangeException(nameof(start));
	}
	private void Write(int at, ReadOnlySpan<uint> source)
	{
		while (!source.IsEmpty) {
			int block = at >> Bits, offset = at & Mask, n = Math.Min(Size - offset, source.Length);
			var part = source[..n]; var page = _pages[block];
			if (page == null) {
				bool nonzero = false;
				foreach (uint value in part) if (value != 0) { nonzero = true; break; }
				if (nonzero) page = Ensure(block);
			}
			if (page != null) part.CopyTo(page.AsSpan(offset, n));
			at += n; source = source[n..];
		}
	}
	private void Clear(int at, int count)
	{
		while (count > 0) {
			int offset = at & Mask, n = Math.Min(Size - offset, count);
			if (_pages[at >> Bits] is { } page) Array.Clear(page, offset, n);
			at += n; count -= n;
		}
	}
	public void CopyTo(RegionVisuals target, int source, int destination, int count)
	{
		Range(source, count); target.Range(destination, count);
		if (ReferenceEquals(this, target)) {
			if (destination > source) for (int i = count - 1; i >= 0; i--) target[destination + i] = this[source + i];
			else for (int i = 0; i < count; i++) target[destination + i] = this[source + i];
			return;
		}
		while (count > 0) {
			int offset = source & Mask, n = Math.Min(Size - offset, count);
			if (_pages[source >> Bits] is { } page) target.Write(destination, page.AsSpan(offset, n));
			else target.Clear(destination, n);
			source += n; destination += n; count -= n;
		}
	}
	public RegionVisuals Crop(int start, int length)
	{
		var output = new RegionVisuals(length); CopyTo(output, start, 0, length); return output;
	}
	public void Fill(uint value)
	{
		if (value == 0) { Array.Clear(_pages); return; }
		for (int block = 0; block < _pages.Length; block++) {
			_pages[block] ??= new uint[Math.Min(Size, Length - (block << Bits))];
			Array.Fill(_pages[block], value);
		}
	}
	public uint[] ToArray()
	{
		var output = new uint[Length];
		for (int block = 0; block < _pages.Length; block++)
			if (_pages[block] is { } page) page.CopyTo(output, block << Bits);
		return output;
	}
	// Materialization is for diagnostics/comparison only. Generation and placement use the sparse indexer/copies.
	public ReadOnlySpan<uint> AsSpan() => ToArray();
	public ReadOnlySpan<uint> AsSpan(int start, int length) { Range(start, length); return Crop(start, length).ToArray(); }
	public IEnumerator<uint> GetEnumerator() { for (int i = 0; i < Length; i++) yield return this[i]; }
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
