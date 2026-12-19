using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Append/update-only tile masks in insertion order. Entry storage grows in small blocks;
/// only the int lookup table is rebuilt, rather than copying a large dictionary entry array and buckets together.</summary>
internal sealed class OrderedCellMasks
{
	private const int Bits = 10, Size = 1 << Bits, Mask = Size - 1;
	private readonly List<int[]> _keys = new();
	private readonly List<ulong[]> _values = new();
	private int[] _lookup = new int[128]; // insertion index + 1, zero means empty
	public int Count { get; private set; }
	internal long AllocatedPayloadBytes => _lookup.LongLength * 4 + (long)_keys.Count * Size * 12;
	private int Key(int index) => _keys[index >> Bits][index & Mask];
	private ulong Value(int index) => _values[index >> Bits][index & Mask];
	private static int Hash(int key)
	{
		uint h = unchecked((uint)key);
		h ^= h >> 16; h *= 0x7feb352du; h ^= h >> 15; h *= 0x846ca68bu; h ^= h >> 16;
		return (int)h;
	}
	private int Find(int key, out int slot)
	{
		int mask = _lookup.Length - 1; slot = Hash(key) & mask;
		while (_lookup[slot] != 0) {
			int index = _lookup[slot] - 1;
			if (Key(index) == key) return index;
			slot = (slot + 1) & mask;
		}
		return -1;
	}
	public ulong GetValueOrDefault(int key)
	{
		int index = Find(key, out _);
		return index >= 0 ? Value(index) : 0;
	}
	public ulong this[int key] {
		get {
			int index = Find(key, out _);
			return index >= 0 ? Value(index) : throw new KeyNotFoundException();
		}
		set {
			int index = Find(key, out int slot);
			if (index >= 0) { _values[index >> Bits][index & Mask] = value; return; }
			if ((long)(Count + 1) * 4 > (long)_lookup.Length * 3) {
				GrowLookup(); Find(key, out slot);
			}
			if ((Count & Mask) == 0) { _keys.Add(new int[Size]); _values.Add(new ulong[Size]); }
			_keys[Count >> Bits][Count & Mask] = key;
			_values[Count >> Bits][Count & Mask] = value;
			_lookup[slot] = ++Count;
		}
	}
	private void GrowLookup()
	{
		var next = new int[checked(_lookup.Length * 2)]; int mask = next.Length - 1;
		for (int i = 0; i < Count; i++) {
			int slot = Hash(Key(i)) & mask;
			while (next[slot] != 0) slot = (slot + 1) & mask;
			next[slot] = i + 1;
		}
		_lookup = next;
	}
	public IEnumerator<(int Position, ulong Mask)> GetEnumerator()
	{
		for (int i = 0; i < Count; i++) yield return (Key(i), Value(i));
	}
}
