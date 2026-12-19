using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>One registry's issued cast handles. A retired number stays reserved because Lua can retain it.
/// Dense pages cost one bit per number. Sparse pages grow only with actual registrations.</summary>
internal sealed class CastHandleHistory
{
	internal const int First = 1 << 29;
	internal const int Count = 1 << 29;
	private sealed class Page
	{
		private ushort[] _small = new ushort[4];
		private int _used;
		private ulong[] _bits;
		internal bool Contains(int bit) => _bits != null ? (_bits[bit >> 6] & 1UL << (bit & 63)) != 0
			: Array.IndexOf(_small,(ushort)bit,0,_used)>=0;
		internal bool Claim(int bit)
		{
			if (Contains(bit)) return false;
			if (_bits == null && _used < 64) {
				if (_small.Length == _used) Array.Resize(ref _small,_used*2);
				_small[_used++] = (ushort)bit;
			}
			else {
				if (_bits == null) {
					_bits=new ulong[64];
					foreach (int old in _small) _bits[old >> 6] |= 1UL << (old & 63);
					_small=null;
				}
				_bits[bit >> 6] |= 1UL << (bit & 63);
			}
			return true;
		}
	}
	private readonly Dictionary<int,Page> _pages = new();
	internal static int Candidate(CastEventKey key) => First + (int)(key.RandomSeed(0x524547u) & (Count-1));
	internal bool Contains(int id) => id>=First && id<First+Count && _pages.TryGetValue(id>>12,out var page) && page.Contains(id&4095);
	internal bool Claim(int id)
	{
		if (id < First || id >= First + Count) return false;
		if (!_pages.TryGetValue(id>>12,out var page)) _pages.Add(id>>12,page=new());
		return page.Claim(id&4095);
	}
}
