using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>Reusable visit stamps near a pool search's origin, with exact membership beyond that square.</summary>
internal sealed class PoolSearchVisits
{
	private const int Size = 128;
	private readonly uint[] _marks = new uint[Size * Size];
	private readonly HashSet<(int, int)> _outside = new();
	private uint _stamp;
	private int _x, _y;
	public int Count { get; private set; }
	public void Begin(int x, int y)
	{
		_x = x - Size / 2; _y = y - Size / 2; Count = 0; _outside.Clear();
		if (++_stamp == 0) { Array.Clear(_marks); _stamp = 1; }
	}
	public bool Add((int X, int Y) point)
	{
		int x = point.X - _x, y = point.Y - _y;
		if ((uint)x < Size && (uint)y < Size) {
			int index = y * Size + x;
			if (_marks[index] == _stamp) return false;
			_marks[index] = _stamp;
		}
		else if (!_outside.Add(point)) return false;
		Count++; return true;
	}
}
