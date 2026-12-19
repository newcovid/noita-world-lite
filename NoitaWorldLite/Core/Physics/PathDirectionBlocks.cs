using System.Collections.Generic;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>remember failed entry directions at the destination node.</summary>
public sealed class PathDirectionBlocks
{
	private readonly Dictionary<Point, byte> _blocks = new();
	public int Count => _blocks.Count;
	public void Clear() => _blocks.Clear();
	public bool ClearOnFailedSearch(int timesStuck, long frame, long deadline)
	{
		if (timesStuck <= 5 && frame < deadline) return false;
		Clear(); return true;
	}
	public void Block(Point from, Point to)
	{
		byte direction = from.X < to.X ? (byte)1 : from.X > to.X ? (byte)2 :
			from.Y < to.Y ? (byte)4 : from.Y > to.Y ? (byte)8 : (byte)0;
		if (direction != 0) _blocks[to] = (byte)(_blocks.GetValueOrDefault(to) | direction);
	}
	public bool Allows(Point from, Point to)
	{
		byte blocked = _blocks.GetValueOrDefault(to);
		return !((blocked & 1) != 0 && from.X < to.X || (blocked & 2) != 0 && from.X > to.X ||
			(blocked & 4) != 0 && from.Y < to.Y || (blocked & 8) != 0 && from.Y > to.Y);
	}
}
