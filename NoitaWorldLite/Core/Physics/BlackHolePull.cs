using System;
using System.Numerics;

namespace NoitaWorld.Core.Physics;

/// <summary>The native black-hole entity velocity branch, in Noita pixels/second per tick.</summary>
public static class BlackHolePull
{
	/// <summary>one random damage impulse shared by the entire mortal query.</summary>
	public static Vector2 DamageImpulse(float angleRoll, float lengthRoll)
	{
		float angle = angleRoll * 2 * MathF.PI, length = 30 + lengthRoll * 90;
		float c = MathF.Cos(angle), s = MathF.Sin(angle);
		return new(length * 0.5f * c - length * s, length * 0.5f * s + length * c);
	}

	public static Vector2 VelocityDelta(Vector2 fromCenter, float radius, float force)
	{
		// The native entity query is an AABB, including its corners; the fixture force branch uses a circle.
		if (MathF.Abs(fromCenter.X) > radius || MathF.Abs(fromCenter.Y) > radius)
			return Vector2.Zero;
		// The native pass branches on the computed length before dividing, including squared-length underflow.
		float length = MathF.Sqrt(fromCenter.X * fromCenter.X + fromCenter.Y * fromCenter.Y);
		if (!(length > 0)) return Vector2.Zero;
		Vector2 toward = new(-fromCenter.X / length, -fromCenter.Y / length);
		return force * (1.5f * toward + new Vector2(-toward.Y, toward.X));
	}

	/// <summary>Project an ordinary host item's centre and velocity onto the native VelocityComponent branch.</summary>
	public static Vector2 WorldVelocityDelta(Vector2 fromCenterWorld, float radius, float force, float stepSeconds)
		=> VelocityDelta(fromCenterWorld / WorldScale.WorldPixelsPerNoitaPixel, radius, force)
			* (WorldScale.WorldPixelsPerNoitaPixel * stepSeconds);

	/// <summary>Grid-to-Box2D conversion origin measured in the supported native reference build.</summary>
	public static readonly Vector2 ReferencePhysicsOrigin = new(215.5f, 121f);

	/// <summary>Native fixture force, in Box2D units, applied at the black hole's centre.</summary>
	public static Vector2 FixtureForce(Vector2 fromCenterPixels, float radius, float force, float mass, Vector2 physicsOrigin)
	{
		float reach = radius * 1.5f;
		float distance = fromCenterPixels.Length();
		if (reach < 0 || distance > reach) return Vector2.Zero;
		Vector2 outward = distance > 0.0000011920929f ? fromCenterPixels / distance : Vector2.Zero;
		Vector2 tangent = new(-outward.Y, outward.X);
		float falloff = reach != 0 ? 1 - distance / reach : 1;
		// The original passes a direction through its position converter: retain the origin subtraction.
		// Removing it gives a different force; independent native hooks verified all four axes and a corner.
		return -Math.Min(mass, 1) * force * falloff / BodyCellRule.PxPerUnit
			* (outward + (force * tangent - physicsOrigin) / BodyCellRule.PxPerUnit);
	}
}
