using System;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>PreparingJump's exit writes Controls.mJumpVelocity with this ballistic rule.</summary>
public static class AnimalJumpVelocity
{
	private const float MinDistance = 1.1920928955078125e-7f;
	private const float GravityScale = .00027777781360782683f;

	public static Vector2 Solve(Vector2 from, Vector2 target, float speed, float lob, float gravity, bool hasVelocity = false)
	{
		if (hasVelocity) return target;
		Vector2 delta = target - from;
		float distance = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
		if (speed == 0 || distance < MinDistance) return Vector2.Zero;
		float time = lob * WorldScale.TicksPerSecond * (distance / speed);
		return new(delta.X / time / WorldScale.FixedDeltaSeconds,
			(delta.Y - gravity * GravityScale * time * time * .5f) / time / WorldScale.FixedDeltaSeconds);
	}
}
