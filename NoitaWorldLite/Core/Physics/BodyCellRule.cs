using System;

namespace NoitaWorld.Core.Physics;

/// <summary>What a rigid body's pixel finds in the cell it goes to, as Noita's placement of a body cell tells them apart.</summary>
public enum BodyCellOccupant : byte
{
	Empty,
	/// <summary>Static or stuck ground (a host tile here), or a resting sand that isn't plain long-resting sand.</summary>
	Ground,
	/// <summary>A plain (not sticky) sand that has rested more than 19 updates.</summary>
	LongRestingSand,
	/// <summary>A liquid or a moving powder.</summary>
	Soft,
	Gas,
	Fire,
	/// <summary>Another body's pixel.</summary>
	Body,
}

/// <summary>What happens at the cell.</summary>
public enum BodyCellAction : byte
{
	/// <summary>The body's pixel goes into the cell.</summary>
	Write,
	/// <summary>The cell keeps what it has; the body's pixel is not in the grid this frame.</summary>
	Keep,
	/// <summary>
	/// The cell keeps what it has and throws a new grid particle of its material; the body's pixel is not in the grid
	/// this frame.
	/// </summary>
	Copy,
	/// <summary>What the cell had goes (<see cref="BodyCellRule.Pushed"/>) and the body's pixel goes in.</summary>
	Replace,
}

/// <summary>
/// Noita's placement of a moving rigid body's cells into the grid (cell grid): velocities in Box2D units a second
/// (one unit is <see cref="PxPerUnit"/> Noita px), particle velocities in px/s. Pure: the rolls come from the
/// caller.
/// </summary>
public static class BodyCellRule
{
	public const float PxPerUnit = 10f;

	/// <summary>
	/// Noita's fixture constructor scales densities strictly greater than one by this factor.
	/// </summary>
	public const float DensityScale = 0.1f;

	/// <summary>density <= 1 is retained; density > 1 is multiplied by 0.1.</summary>
	public static float FixtureDensity(float density) => density > 1 ? density * DensityScale : density;

	/// <summary>Bridge is last held by telekinesis, initially INT_MIN, not its creation frame.</summary>
	public static bool EnvironmentForcesAllowed(long frame, long lastHeldFrame = int.MinValue) => lastHeldFrame < frame - 1;

	/// <summary>Body1 / Body2: force at the centre when the entity's y+8 sample is a non-sand liquid.</summary>
	public static (float x, float y) BuoyancyForce(float coefficient, float mass, float vx, float vy, float gx, float gy, float gravityScale)
	{
		float k = -coefficient * mass;
		return ((vx + gx * gravityScale) * k, (vy + gy * gravityScale) * k);
	}

	/// <summary>within a selected cleanup pass: tiny bridges always qualify; other bridges require auto_clean and no
	/// pixel successfully placed in the grid. The candidate roll is consumed before checking placement, but only for a
	/// tiny bridge or one with auto_clean enabled.</summary>
	public static bool Clean(int pixelCount, bool autoClean, bool inGrid, Func<int> roll101) =>
		(pixelCount < 2 || autoClean) && roll101() > 19 && (pixelCount < 2 || !inGrid);

	/// <summary>
	/// The force a projectile stopped by a body's cell puts on the body for one step (Noita's world collision, → Box2D
	/// ApplyForce): the distance it went this frame (px) × physics_impulse_coeff × its VelocityComponent mass / <see
	/// cref="PxPerUnit"/>, along its way. <paramref name="vx"/>, <paramref name="vy"/> in px/s, 60 frames a second.
	/// Vanilla 2026-10-28: an arrow (500, 0.35) at 1000 px/s gives a falling 121-pixel crate 6.6 units/s across (6.7
	/// by this).
	/// </summary>
	public static (float x, float y) ShotForce(float vx, float vy, float coeff, float mass)
	{
		float k = coeff * mass / (WorldScale.TicksPerSecondF * PxPerUnit);
		return (vx * k, vy * k);
	}

	/// <summary>Noita's mass of <paramref name="pixels"/> pixels of a material of this density.</summary>
	public static float Mass(float pixels, float density) => pixels / (PxPerUnit * PxPerUnit) * FixtureDensity(density);

	/// <summary>
	/// The force to give one of our bodies (density 1, <paramref name="pxPerMeter"/> px a metre) so it speeds up as a Noita
	/// body of the same pixels in a material of <paramref name="density"/> does under a force of 1 in Noita's units
	/// (Lua's PhysicsApplyForce takes these: vanilla 2026-10-28, twice brimstone's weight lifts it at the fall's rate).
	/// </summary>
	public static float ForceScale(float density, float pxPerMeter)
	{
		float perMeter = PxPerUnit / pxPerMeter;
		return perMeter * perMeter * perMeter / FixtureDensity(density);
	}

	/// <summary>
	/// What the body's pixel does to <paramref name="occupant"/>: <paramref name="speed2"/> is the squared speed of the
	/// body at the cell, <paramref name="minSide"/> the body image's smaller side, <paramref name="roll101"/> a roll in
	/// 0..100. Soft cells (liquids, moving powders, gas, fire) are replaced at any speed; a body whose material has
	/// solid_go_through_sand (<paramref name="goesThrough"/>) replaces ground and resting sand too. Plain sand resting
	/// longer than 19 updates gives way to a body at least 8 pixels across by the speed: kept under s2 = 5, replaced over
	/// 20, between with chance (5·s2 − 25)·8 / 101. Other ground is kept.
	/// </summary>
	public static BodyCellAction Decide(BodyCellOccupant occupant, float speed2, int minSide, Func<int> roll101, bool goesThrough = false)
	{
		switch (occupant) {
			case BodyCellOccupant.Empty:
				return BodyCellAction.Write;
			case BodyCellOccupant.Body:
				return BodyCellAction.Keep;
			case BodyCellOccupant.Soft or BodyCellOccupant.Gas or BodyCellOccupant.Fire:
				return BodyCellAction.Replace;
		}
		if (goesThrough)
			return BodyCellAction.Replace;
		if (occupant == BodyCellOccupant.LongRestingSand && minSide >= 8) {
			int s = (int)speed2;
			if (s >= 5) {
				int p = (s * 5 - 25) * 8;
				if (s > 20 || p > 100 || roll101() < p)
					return BodyCellAction.Replace;
			}
		}
		return speed2 <= 9 ? BodyCellAction.Keep : BodyCellAction.Copy;
	}

	/// <summary>The copy's velocity (px/s) and how far above the cell it starts, from the body's velocity at the cell.</summary>
	public static (float vx, float vy, float lift) CopyVelocity(float vx, float vy, Func<float> u)
	{
		float s2 = vx * vx + vy * vy;
		float f = s2 > 49 ? 2f : s2 > 25 ? 1f : 0.1f;
		float y = Between(-0.3f * vy, -1.1f * vy, u()), x = Between(0.8f * vx, -1.2f * vx, u());
		return (x * f * 5, y * f * 5, f);
	}

	/// <summary>
	/// A replaced liquid-class cell throws a thrown particle of its material when the body moves faster than 2 units/s at
	/// the cell: its velocity (px/s) and how far above the cell it starts; null when slower.
	/// </summary>
	public static (float vx, float vy, float lift)? ReplaceCopyVelocity(float vx, float vy, int minSide, Func<float> u)
	{
		if (vx * vx + vy * vy <= 4)
			return null;
		float a = (u() * 3 - 1.5f + vx) * 2.2f;
		float b = u() * 3 - 1.5f + vy;
		float scale = minSide / 20f * 5;
		float y = Between(-0.3f * b, -1.1f * b, u()), x = Between(a, -a, u());
		return (x * scale, y * scale, minSide / 20f);
	}

	/// <summary>
	/// Where a replaced liquid-class cell goes (cell grid): a grid particle when the body falls faster than 25 px/s,
	/// with the body's velocity turned back and slowed (px/s); otherwise (null) it goes back into the grid above where
	/// it was with this frame's lifted cells. Body velocity in px/s.
	/// </summary>
	public static (float vx, float vy)? Pushed(float bodyVx, float bodyVy, Func<float> u)
	{
		if (bodyVy <= 25)
			return null;
		float k = u() * 0.25f + 0.5f, angle = u() - 0.5f;
		return Turn(-bodyVx * k, -bodyVy * k, angle);
	}

	/// <summary>Gravity (px/s²) and friction (a second) of the grid particle a replaced gas cell becomes.</summary>
	public const float PushedGasGravity = -100f, PushedGasFriction = 0.2f;

	/// <summary>
	/// A replaced gas cell becomes a grid particle going with the body: its velocity × U(0.75, 1.25) turned by
	/// U(−0.25, 0.25) rad (px/s), rising at <see cref="PushedGasGravity"/>. A replaced fire cell is gone.
	/// </summary>
	public static (float vx, float vy) PushedGas(float bodyVx, float bodyVy, Func<float> u)
	{
		float k = u() * 0.5f + 0.75f, angle = u() * 0.5f - 0.25f;
		return Turn(bodyVx * k, bodyVy * k, angle);
	}

	/// <summary>The force (Box2D units) a replaced liquid-class cell puts on the body: −0.05 × mass × |linear velocity| × point velocity.</summary>
	public static (float x, float y) Drag(float mass, float linearSpeed, float vx, float vy) =>
		(-0.05f * mass * linearSpeed * vx, -0.05f * mass * linearSpeed * vy);

	/// <summary>
	/// How far a cell a solid_go_through_sand body goes through is darkened before it goes: its colour × (1 − t), t from a
	/// roll <paramref name="u"/> ∈ [0, 1] as 0.3 + 0.45·u.
	/// </summary>
	public static float GoThroughDarkening(float u) => u * 0.45f + 0.3f;

	/// <summary>The body's linear acceleration (units/s²) from what pushes it through sand, held to 5000.</summary>
	public static (float x, float y) ClampAcceleration(float ax, float ay)
	{
		float a2 = ax * ax + ay * ay;
		if (a2 <= 2.5e7f)
			return (ax, ay);
		float k = 5000f / MathF.Sqrt(a2);
		return (ax * k, ay * k);
	}

	/// <summary>The body's angular acceleration (rad/s²) from what pushes it through sand, held to ±2000.</summary>
	public static float ClampAngular(float alpha) => MathF.Abs(alpha) > 2000f ? MathF.CopySign(2000f, alpha) : alpha;

	/// <summary>
	/// Whether a solid_on_collision_explode body at ground or resting sand is fast and heavy enough to go off:
	/// |v × 0.995| over 5 units/s and its momentum |v × 0.995 × mass| over 200 (linear velocity, Box2D mass).
	/// </summary>
	public static bool Armed(float vx, float vy, float mass)
	{
		float speed = MathF.Sqrt(vx * vx + vy * vy) * 0.995f;
		return speed > 5f && speed * mass > 200f;
	}

	/// <summary>
	/// The radius of an armed body's explosion at the cell, from the material's ExplosionConfig: none unless the speed
	/// (units/s) is over cell_explosion_velocity_min; √(speed × 0.5 × mass × cell_explosion_power), at most
	/// cell_explosion_radius_max, and none unless over cell_explosion_radius_min.
	/// </summary>
	public static float? CollisionExplosionRadius(float speed, float mass, float power, float radiusMin, float radiusMax, float velocityMin)
	{
		if (speed <= velocityMin)
			return null;
		float r = MathF.Min(MathF.Sqrt(speed * 0.5f * mass * power), radiusMax);
		return r > radiusMin ? r : null;
	}

	/// <summary>
	/// The radius of the explosion a solid_on_collision_explode body sets off where it touches something (Noita's
	/// collision handler): √(speed × 0.5 × mass × cell_explosion_power), at most cell_explosion_radius_max; under
	/// cell_explosion_radius_min it is raised to that when the roll <paramref name="u"/> ∈ [0, 1] is under
	/// cell_explosion_probability. None under radius_min, or when the speed (units/s) is under
	/// cell_explosion_velocity_min read as px/s.
	/// </summary>
	public static float? ContactExplosionRadius(float speed, float mass, float power, float radiusMin, float radiusMax, float velocityMin,
		float probability, Func<float> u)
	{
		float r = MathF.Min(MathF.Sqrt(speed * 0.5f * mass * power), radiusMax);
		if (r < radiusMin && u() < probability)
			r = radiusMin;
		return r >= radiusMin && velocityMin / PxPerUnit <= speed ? r : null;
	}

	/// <summary>
	/// Selects the active collision-exploding material for a rigid body image: when per-pixel materials exist,
	/// only live mask pixels are inspected so stale scalar primary materials never trigger false blasts after
	/// in-place material conversion; otherwise falls back to the scalar primary/fallback material.
	/// </summary>
	public static ushort ContactExplosionMaterial(bool[,] mask, ushort[] pixelMaterials, ushort primaryMaterial,
		Func<ushort, bool> explodes, ushort fallbackMaterial = 0)
	{
		if (pixelMaterials != null) {
			if (mask == null || pixelMaterials.Length != mask.Length)
				return 0;
			int width = mask.GetLength(0), height = mask.GetLength(1);
			for (int y = 0; y < height; y++)
				for (int x = 0; x < width; x++)
					if (mask[x, y] && pixelMaterials[y * width + x] is var pm && explodes(pm))
						return pm;
			return 0;
		}
		if (explodes(primaryMaterial)) return primaryMaterial;
		return fallbackMaterial != 0 && explodes(fallbackMaterial) ? fallbackMaterial : (ushort)0;
	}

	private static float Between(float a, float b, float t) => MathF.Min(a, b) + t * MathF.Abs(a - b);

	private static (float x, float y) Turn(float x, float y, float angle)
	{
		float c = MathF.Cos(angle), s = MathF.Sin(angle);
		return (c * x - s * y, s * x + c * y);
	}
}
