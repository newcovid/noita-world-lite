using System;

namespace NoitaWorld.Core.Cells;

/// <summary>The native converter's integer circle ring, including repeated visits and the adjacent row.</summary>
public static class ConverterCircle
{
	internal interface IPointVisitor
	{
		void Visit(int x, int y);
	}

	private readonly struct DelegateVisitor(Action<int, int> point) : IPointVisitor
	{
		public void Visit(int x, int y) => point(x, y);
	}

	public static void Visit(int cx, int cy, int radius, Action<int, int> point)
	{
		var visitor = new DelegateVisitor(point);
		Visit(cx, cy, radius, ref visitor);
	}

	internal static void Visit<TVisitor>(int cx, int cy, int radius, ref TVisitor point) where TVisitor : struct, IPointVisitor
	{
		int x = 0, y = radius - 1, error = 1 - 2 * radius, dx = 1, dy = 1;
		while (y >= x) {
			point.Visit(cx + y, cy + x); point.Visit(cx + x, cy + y);
			point.Visit(cx - x, cy + y); point.Visit(cx - y, cy + x);
			point.Visit(cx - y, cy - x); point.Visit(cx - x, cy - y);
			point.Visit(cx + x, cy - y); point.Visit(cx + y, cy - x);
			point.Visit(cx + y, cy + x + 1); point.Visit(cx + x, cy + y + 1);
			point.Visit(cx - x, cy + y + 1); point.Visit(cx - y, cy + x + 1);
			point.Visit(cx - y, cy - x + 1); point.Visit(cx - x, cy - y + 1);
			point.Visit(cx + x, cy - y + 1); point.Visit(cx + y, cy - x + 1);
			if (error <= 0) {
				error += dx; x++; dx += 2;
				if (error <= 0) continue;
			}
			y--; dy += 2; error += dy - 2 * radius;
		}
	}
}
