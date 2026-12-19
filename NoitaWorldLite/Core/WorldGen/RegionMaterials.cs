using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Exact ushort materials. A 4096-pixel page is uniform, palette-indexed or a dense array;
/// empty rectangles allocate only page descriptors. Compact only after the page's writers have finished.</summary>
public sealed class RegionMaterials : IReadOnlyList<ushort>
{
	private const int Bits = 12, Size = 1 << Bits, Mask = Size - 1;
	private readonly Page[] _pages;
	private readonly ushort[] _uniform;
	public int Length { get; }
	public int Count => Length;
	public long AllocatedBytes {
		get { long bytes = _pages.LongLength * IntPtr.Size + _uniform.LongLength * 2; foreach (var page in _pages) bytes += page?.StoredBytes ?? 0; return bytes; }
	}
	public RegionMaterials(int length)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(length);
		Length = length; int pages = (int)(((long)length + Mask) >> Bits);
		_pages = new Page[pages]; _uniform = new ushort[pages];
	}
	public RegionMaterials(ushort[] values) : this(values.Length) => Write(0, values);
	public ushort this[int index] {
		get { Check(index); int block = index >> Bits; return Volatile.Read(ref _pages[block])?.Get(index & Mask) ?? _uniform[block]; }
		set {
			Check(index); int block = index >> Bits;
			if (_pages[block] == null && value == _uniform[block]) return;
			Ensure(block).Set(index & Mask,value);
		}
	}
	private Page Ensure(int block)
	{
		if (Volatile.Read(ref _pages[block]) is { } page) return page;
		var created = new Page(Math.Min(Size, Length - (block << Bits)),_uniform[block]);
		return Interlocked.CompareExchange(ref _pages[block], created, null) ?? created;
	}
	private sealed class Page
	{
		private readonly int _length;
		private readonly object _gate = new();
		private readonly ushort[] _palette = new ushort[16];
		private readonly int[] _indices;
		private int _count = 1;
		private volatile ushort[] _dense;
		// Keep the original index/palette payload after promotion for readers already in Get.
		public int StoredBytes => _indices.Length * 4 + 32 + (_dense?.Length ?? 0) * 2;
		public Page(int length, ushort uniform)
		{
			_length=length; _palette[0]=uniform; _indices=new int[(length+7)/8];
		}
		public ushort Get(int index) => _dense is { } dense ? dense[index]
			: _palette[(int)((uint)Volatile.Read(ref _indices[index>>3]) >> ((index&7)*4) & 15)];
		public void Set(int index, ushort value) { lock (_gate) SetCore(index,value); }
		private void SetCore(int index, ushort value)
		{
			if (_dense is { } dense) { dense[index]=value; return; }
			int slot=0;
			while (slot<_count && _palette[slot]!=value) slot++;
			if (slot==_count) {
				if (_count==16) {
					var expanded=new ushort[_length];
					for (int i=0;i<_length;i++) expanded[i]=Get(i);
					expanded[index]=value; _dense=expanded; return;
				}
				_palette[_count++]=value;
			}
			int word=index>>3, shift=(index&7)*4;
			Volatile.Write(ref _indices[word],(_indices[word] & ~(15<<shift)) | slot<<shift);
		}
		public void Write(int offset, ReadOnlySpan<ushort> source)
		{
			lock (_gate) for (int i=0;i<source.Length;i++) SetCore(offset+i,source[i]);
		}
		public void Fill(int offset, int count, ushort value)
		{
			lock (_gate) for (int i=0;i<count;i++) SetCore(offset+i,value);
		}
		public void CopyTo(Span<ushort> target, int offset=0)
		{
			lock (_gate) for (int i=0;i<target.Length;i++) target[i]=Get(offset+i);
		}
		public bool Uniform(out ushort value)
		{
			lock (_gate) {
				value=Get(0);
				for (int i=1;i<_length;i++) if (Get(i)!=value) return false;
				return true;
			}
		}
	}
	private void Check(int index) { if ((uint)index >= (uint)Length) throw new ArgumentOutOfRangeException(nameof(index)); }
	private void Range(int start, int count)
	{
		if (start < 0 || count < 0 || start > Length - count) throw new ArgumentOutOfRangeException(nameof(start));
	}
	private void Write(int at, ReadOnlySpan<ushort> source)
	{
		while (!source.IsEmpty) {
			int block = at >> Bits, offset = at & Mask, n = Math.Min(Size - offset, source.Length);
			var part = source[..n]; bool same = true; ushort value = part[0];
			foreach (ushort item in part) if (item != value) { same = false; break; }
			if (same) Fill(at,n,value);
			else Ensure(block).Write(offset,part);
			at += n; source = source[n..];
		}
	}
	private void Fill(int at, int count, ushort value)
	{
		while (count > 0) {
			int block = at >> Bits, offset = at & Mask, n = Math.Min(Size - offset, count);
			if (offset == 0 && n == Math.Min(Size,Length - at)) { _uniform[block] = value; _pages[block] = null; }
			else if (_pages[block] != null || _uniform[block] != value) Ensure(block).Fill(offset,n,value);
			at += n; count -= n;
		}
	}
	public void Compact()
	{
		for (int block = 0; block < _pages.Length; block++)
			if (_pages[block] is { } page) {
				if (page.Uniform(out ushort value)) { _uniform[block] = value; _pages[block] = null; }
			}
	}
	public void CopyTo(RegionMaterials target, int source, int destination, int count)
	{
		Range(source,count); target.Range(destination,count);
		if (ReferenceEquals(this,target)) {
			if (destination > source) for (int i = count-1; i >= 0; i--) target[destination+i] = this[source+i];
			else for (int i = 0; i < count; i++) target[destination+i] = this[source+i];
			return;
		}
		Span<ushort> buffer=stackalloc ushort[Size];
		while (count > 0) {
			int block = source >> Bits, offset = source & Mask, n = Math.Min(Size-offset,count);
			if (_pages[block] is { } page) { page.CopyTo(buffer[..n],offset); target.Write(destination,buffer[..n]); }
			else target.Fill(destination,n,_uniform[block]);
			source += n; destination += n; count -= n;
		}
	}
	public RegionMaterials Crop(int start, int length)
	{
		var output = new RegionMaterials(length); CopyTo(output,start,0,length); return output;
	}
	public void Fill(ushort value) { Array.Clear(_pages); Array.Fill(_uniform,value); }
	public ushort[] ToArray()
	{
		var output = new ushort[Length];
		for (int block = 0; block < _pages.Length; block++) {
			int at = block << Bits;
			if (_pages[block] is { } page) page.CopyTo(output.AsSpan(at,Math.Min(Size,Length-at)));
			else if (_uniform[block] != 0) Array.Fill(output,_uniform[block],at,Math.Min(Size,Length-at));
		}
		return output;
	}
	public ReadOnlySpan<ushort> AsSpan() => ToArray();
	public ReadOnlySpan<ushort> AsSpan(int start, int length) { Range(start,length); return Crop(start,length).ToArray(); }
	public IEnumerator<ushort> GetEnumerator() { for (int i=0;i<Length;i++) yield return this[i]; }
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
