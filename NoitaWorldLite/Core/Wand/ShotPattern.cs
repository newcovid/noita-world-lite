using System;

namespace NoitaWorld.Core.Wand;

/// <summary>Open fans include both edges; a full circle has one distinct direction per projectile.</summary>
public static class ShotPattern
{
	/// <summary>Native launch combines the authored and wand widths, then samples from minus half to plus half.</summary>
	public static float SpreadHalfAngle(float wandDegrees, float authoredRadians) =>
		Math.Clamp(wandDegrees * (MathF.PI / 180f) + authoredRadians, 0f, MathF.Tau) * .5f;

	public static float Degrees(float halfAngle, int index, int count)
	{
		if (count <= 1 || halfAngle == 0) return 0;
		// Native gun comparison uses 179 degrees, so nearly closed fans also omit the repeated edge.
		int intervals = halfAngle >= 179 ? count : count - 1;
		return -halfAngle + 2 * halfAngle * index / intervals;
	}

	public static float StepRadians(float halfAngle, int count) =>
		count > 1 ? 2 * (halfAngle * (MathF.PI / 180f)) / (halfAngle >= 179 ? count : count - 1) : 0;
}
