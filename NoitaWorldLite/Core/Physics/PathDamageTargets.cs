using System;
using System.Numerics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>Burning and EscapingPrey have no coordinate goal.</summary>
public static class PathDamageTargets
{
	public static bool InHome(Point point, Vector2 home, float radius) => radius <= 0 ||
		Vector2.DistanceSquared(new(point.X, point.Y), home) <= radius * radius;

	public static bool Escaping(Point point, int herd, Vector2 threat, float radius, Vector2 home, float homeRadius) =>
		InHome(point, home, homeRadius) && radius * radius <= Vector2.DistanceSquared(new(point.X, point.Y), threat) && herd < 0;

	public static bool Burning(Point point, byte avoid, Vector2 home, float homeRadius,
		Func<Point, byte> flags, Func<Point, byte> liquidPixels)
	{
		if (!InHome(point, home, homeRadius) || !FullSafeLiquid(point)) return false;
		var above = new Point(point.X, point.Y - 4);
		return FullSafeLiquid(above) && FullSafeLiquid(new(above.X - 4, above.Y)) && FullSafeLiquid(new(above.X + 4, above.Y));

		bool FullSafeLiquid(Point p) => (flags(p) & PathGridMask.Liquid) != 0 && (flags(p) & avoid & 15) == 0 && liquidPixels(p) == 16;
	}
}
