using System;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>The AI projectile launcher's lob/prediction branch; time is in native frames.</summary>
public static class AnimalProjectileVelocity
{
	private const float MinDistance = 1.1920928955078125e-7f;
	private const float GravityScale = .00027777781360782683f;

	public static Vector2 Solve(Vector2 delta, float speed, float lob, Vector2 gravity, Vector2? predictedVelocity = null, float spread = 0)
	{
		float distance = delta.Length();
		Vector2 velocity = Vector2.Zero;
		if (speed != 0 && distance >= MinDistance) {
			float time = distance / speed;
			if (predictedVelocity is { } moving) { delta += moving * time * WorldScale.TicksPerSecond; time = delta.Length() / speed; }
			time *= lob * WorldScale.TicksPerSecond;
			velocity = new((delta.X - gravity.X * GravityScale * time * time * .5f) / time / WorldScale.FixedDeltaSeconds,
				(delta.Y - gravity.Y * GravityScale * time * time * .5f) / time / WorldScale.FixedDeltaSeconds);
		}
		float c = MathF.Cos(spread), s = MathF.Sin(spread);
		return new(velocity.X * c - velocity.Y * s, velocity.Y * c + velocity.X * s);
	}
}
