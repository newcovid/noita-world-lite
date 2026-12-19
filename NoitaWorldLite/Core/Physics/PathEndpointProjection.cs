using System;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>The native pass endpoint adjustment using the axial subset of the native grid ray.</summary>
public static class PathEndpointProjection
{
	public static Point Goal(Point goal, Func<Point, bool> solid)
	{
		bool inside = solid(goal);
		Point? hit = Ray(goal, 0, inside ? -32 : 32, inside, solid);
		return hit is { } at ? new(goal.X, at.Y + (inside ? 0 : -4)) : goal;
	}

	public static Point Start(Point start, bool canFly, Func<Point, bool> solid)
	{
		if (solid(start))
			return Ray(start, -12, 0, true, solid) ?? Ray(start, 12, 0, true, solid) ??
				Ray(start, 0, -12, true, solid) ?? start;
		if (canFly) return start;
		return Ray(start, 0, 12, false, solid) is { } at ? new(at.X, at.Y - 4) : start;
	}

	private static Point? Ray(Point start, int dx, int dy, bool findAir, Func<Point, bool> solid)
	{
		// Native ray offsets the sampled grid row by one, and negative X by one column.
		Point at = new(start.X - (start.X < 0 ? 4 : 0), start.Y - 4);
		int count = (Math.Abs(dx) + Math.Abs(dy)) / 4;
		for (int i = 0; i < count; i++, at = new(at.X + Math.Sign(dx) * 4, at.Y + Math.Sign(dy) * 4))
			if (solid(at) != findAir) return at;
		return null;
	}
}
