using System;
using System.Numerics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's four-pixel sight ray: biased grid coordinates, half-step DDA and excluded end node.</summary>
public static class PathGridRay
{
	public readonly record struct Result(bool Clear, Point? Hit);
	public static Result Trace(Vector2 from, Vector2 to, Func<Point, bool> blocked, Func<Point, bool> available = null,
		Action<Point> clearNode = null)
	{
		Point start = Point.FromPixel((int)from.X, (int)from.Y), end = Point.FromPixel((int)to.X, (int)to.Y);
		if (available != null && (!available(start) || !available(end))) return new(false, null);
		int x = start.X / 4, ex = end.X / 4, y = start.Y / 4 - 1, ey = end.Y / 4 - 1;
		if (start.X < 0) { x--; ex--; }
		int dx = ex - x, dy = ey - y;
		bool horizontal = Math.Abs(dy) <= Math.Abs(dx);
		if (!horizontal) { (x,y) = (y,x); (ex,ey) = (ey,ex); (dx,dy) = (dy,dx); }
		float error = 0, secondary = y, slope = dx == 0 ? 1 : MathF.Abs((float)dy / dx);
		int step = Math.Sign(dx), side = dy >= 0 ? 1 : -1;
		for (; x != ex; x += step) {
			Point point = horizontal ? new(x * 4, (int)(secondary * 4)) : new((int)(secondary * 4), x * 4);
			if (available != null && !available(point)) return new(false, null);
			if (blocked(point)) return new(false, point);
			clearNode?.Invoke(point);
			error += slope;
			if (error >= .5f) { error -= 1; secondary += side; }
		}
		return new(true, null);
	}
}
