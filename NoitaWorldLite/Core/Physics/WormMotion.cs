using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>worm pass head step, in native pixels per update.</summary>
internal readonly record struct WormMotion(Vec2 Direction, float Vertical, float Speed)
{
	internal WormMotion Advance(Vec2 at, Vec2 goal, float targetSpeed, float turn, float acceleration,
		float gravity, float groundDeceleration, bool inGround, out Vec2 proposed)
	{
		const float dt = WorldScale.NoitaEntityDelta;
		Vec2 desired = Unit(goal.X - at.X, goal.Y - at.Y);
		float steering = inGround ? .5f : .25f;
		var direction = new Vec2(Direction.X + (desired.X - Direction.X) * steering * turn,
			Direction.Y + (desired.Y - Direction.Y) * steering * turn);
		float vertical = inGround ? Vertical - Vertical * dt * groundDeceleration : Vertical + gravity * dt;
		float speed = Speed + (targetSpeed - Speed) * acceleration * dt;
		proposed = new(at.X + direction.X * speed, at.Y + (direction.Y * speed + vertical));
		return new(direction, vertical, speed);
	}

	internal WormMotion Reject() => new(Direction, 0, 0);

	internal static Vec2 Follow(Vec2 previous, Vec2 ahead, float distance, float gravity, bool inGround, out float rotation)
	{
		float y = inGround ? previous.Y : previous.Y + gravity * WorldScale.NoitaEntityDelta;
		Vec2 direction = Unit(ahead.X - previous.X, ahead.Y - y);
		float dx = direction.X * distance, dy = direction.Y * distance;
		rotation = Facing(dx, dy);
		return new(ahead.X - dx, ahead.Y - dy);
	}

	internal static float Facing(float dx, float dy)
	{
		Vec2 direction = Unit(dx, dy);
		return (float)Math.Atan2(direction.Y, direction.X);
	}

	private static Vec2 Unit(float x, float y)
	{
		float length = MathF.Sqrt(x * x + y * y);
		return length > 0 ? new(x / length, y / length) : default;
	}
}
