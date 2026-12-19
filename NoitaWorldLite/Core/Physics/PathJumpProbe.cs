using System;
using System.Numerics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>sample a ballistic jump and accept its first supported descending node.</summary>
public static class PathJumpProbe
{
	public readonly record struct Result(Point Landing, Vector2 Velocity, int Samples);
	public static Result? Trace(Point from, Vector2 delta, float speed, float lob, float gravity, byte danger,
		Func<Point, byte> flags, Func<Point, bool> available = null)
	{
		Vector2 velocity = AnimalJumpVelocity.Solve(Vector2.Zero, delta, speed, lob, gravity);
		float time = velocity.X == 0 ? 0 : delta.X / velocity.X;
		int count = (int)((MathF.Abs(delta.X) + MathF.Abs(velocity.Y * time) + MathF.Abs(gravity * .5f * time * time)) * .25f);
		if (count < 1 || count > 511) return null;
		float stepX = delta.X / count, stepTime = velocity.X == 0 ? 0 : stepX / velocity.X;
		float x = 0, y = 0, elapsed = 0;
		Point previous = from;
		int samples = 0;
		for (int i = 0; i < count; i++) {
			x += stepX; y += velocity.Y * stepTime; elapsed += stepTime;
			Point point = Point.FromPixel((int)(from.X + x), (int)(from.Y + y + gravity * .5f * elapsed * elapsed));
			if (available != null && !available(point)) continue;
			samples++;
			byte mask = flags(point);
			if ((mask & PathGridMask.AnySolid) != 0 || (mask & danger & 15) != 0) return null;
			if (PathGroundRules.CanStand(point, p => (flags(p) & PathGridMask.AnySolid) != 0) && point.Y > previous.Y)
				return new(point, velocity, samples);
			previous = point;
		}
		return null;
	}
}
