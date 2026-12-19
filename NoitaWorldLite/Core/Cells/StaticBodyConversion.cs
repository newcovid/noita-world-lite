using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>The source-material flood used by the native queued conversion.</summary>
public static class StaticBodyConversion
{
	public const int Side = 384, Half = Side / 2;
	public readonly record struct Cell(ushort Material, uint Colour);
	public readonly record struct Pixel(int X, int Y, uint Colour);
	public sealed record Region(int X, int Y, int Width, int Height, int OriginX, int OriginY, Pixel[] Pixels);

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;
	private static readonly (int X, int Y)[] Seeds = [(0, 1), (-1, 0), (1, 0), (0, -1)];
	private static readonly (int X, int Y)[] Neighbours = [(-1, 0), (0, -1), (1, 0), (0, 1)];

	/// <summary>
	/// Snapshot all regions next to the removed trigger cell. Each seed has its own 384-square window; selected cells
	/// are logically removed before the next seed. Colours are copied before the host commits any ownership change.
	/// </summary>
	public static List<Region> Collect(int triggerX, int triggerY, ushort source, Func<int, int, Cell> read)
	{
		var result = new List<Region>();
		var taken = new HashSet<long> { Key(triggerX, triggerY) };
		foreach (var (dx, dy) in Seeds)
			if (CollectRegion(triggerX + dx, triggerY + dy, source, read, taken) is { } region)
				result.Add(region);
		return result;
	}

	/// <summary>The native pass starts at the still present ignition seed. The gathered pixels become one body.</summary>
	public static Region CollectConnected(int x, int y, ushort source, Func<int, int, Cell> read) =>
		CollectRegion(x, y, source, read, new HashSet<long>());

	private static Region CollectRegion(int sx, int sy, ushort source, Func<int, int, Cell> read, HashSet<long> taken)
	{
		if (taken.Contains(Key(sx, sy)) || read(sx, sy).Material != source) return null;
		int left = sx - Half, top = sy - Half;
		var visited = new bool[Side * Side];
		var queue = new Queue<(int X, int Y)>();
		var pixels = new List<Pixel>();
		int minX = sx, maxX = sx, minY = sy, maxY = sy;
		void Enqueue(int x, int y)
		{
			int lx = x - left, ly = y - top;
			if ((uint)lx >= Side || (uint)ly >= Side) return;
			int index = ly * Side + lx;
			if (visited[index]) return;
			visited[index] = true;
			queue.Enqueue((x, y));
		}
		Enqueue(sx, sy);
		while (queue.TryDequeue(out var at)) {
			if (taken.Contains(Key(at.X, at.Y))) continue;
			Cell cell = read(at.X, at.Y);
			if (cell.Material != source) continue;
			taken.Add(Key(at.X, at.Y));
			pixels.Add(new(at.X, at.Y, cell.Colour));
			minX = Math.Min(minX, at.X); maxX = Math.Max(maxX, at.X);
			minY = Math.Min(minY, at.Y); maxY = Math.Max(maxY, at.Y);
			foreach (var step in Neighbours) Enqueue(at.X + step.X, at.Y + step.Y);
		}
		return pixels.Count == 0 ? null : new(minX, minY, maxX - minX + 1, maxY - minY + 1, left, top, pixels.ToArray());
	}
}
