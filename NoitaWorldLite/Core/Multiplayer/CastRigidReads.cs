using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Physical pixels a predicted cut vacated. A later query through empty space must depend on the cut,
/// even after Box2D removes its fixture. Buckets have the same dimensions as the native cell workers.</summary>
internal sealed class CastRigidReads
{
	private readonly Dictionary<(int X, int Y), List<(int X, int Y, CastEventKey Key)>> _chunks = new();
	internal bool Any => _chunks.Count != 0;
	internal void Clear() => _chunks.Clear();
	internal void Add(int x, int y, CastEventKey key)
	{
		var bucket = (x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (!_chunks.TryGetValue(bucket, out var pixels)) _chunks.Add(bucket, pixels = new());
		pixels.Add((x, y, key));
	}
	internal void Gather(float x0, float y0, float x1, float y1, ISet<CastEventKey> result, bool line)
	{
		if (!Any) return;
		int loX = (int)MathF.Floor(Math.Min(x0,x1)), loY = (int)MathF.Floor(Math.Min(y0,y1));
		int hiX = (int)MathF.Floor(Math.Max(x0,x1)), hiY = (int)MathF.Floor(Math.Max(y0,y1));
		for (int cy = loY >> CellChunk.Bits; cy <= hiY >> CellChunk.Bits; cy++)
			for (int cx = loX >> CellChunk.Bits; cx <= hiX >> CellChunk.Bits; cx++) {
				if (!_chunks.TryGetValue((cx, cy), out var pixels)) continue;
				foreach (var cell in pixels) {
					if (cell.X < loX || cell.X > hiX || cell.Y < loY || cell.Y > hiY) continue;
					if (line && !Crosses(x0, y0, x1-x0, y1-y0, cell.X, cell.Y)) continue;
					result.Add(cell.Key);
				}
			}
	}
	private static bool Crosses(double x, double y, double dx, double dy, int i, int j)
	{
		double enter=0, leave=1;
		return Span(x, dx, i, ref enter, ref leave) && Span(y, dy, j, ref enter, ref leave);
	}
	private static bool Span(double value, double step, int cell, ref double enter, ref double leave)
	{
		if (step == 0) return value >= cell && value <= cell + 1;
		double a = (cell - value) / step, b = (cell + 1 - value) / step;
		enter = Math.Max(enter, Math.Min(a, b)); leave = Math.Min(leave, Math.Max(a, b));
		return enter <= leave;
	}
}
