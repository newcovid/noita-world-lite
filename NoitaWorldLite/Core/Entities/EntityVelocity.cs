using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Noita's velocity pass for an entity without a physics body: VelocityComponent's speed is held to 61440 px/s
/// (limit_to_max_velocity); on a frame the entity's whole-pixel position changed it counts the liquid cells that
/// aren't a sand among the 3×3 round it (mLatestLiquidHitCount), and with displace_liquid each of them is thrown
/// out of the grid with chance 75 / 101 as a cell particle flying back at a tenth of the entity's velocity turned
/// by U(−0.3, 0.3) rad. With updates_velocity: gravity only when the cell under it (x, y + 1) is air, a liquid that
/// isn't a sand or a gas (not on ground, sand, fire or a body's cell), the biome's multiplier on the vertical part;
/// then air_friction, liquid_drag × the count, death when the count is over a set liquid_death_threshold, and the
/// terminal-velocity clamp. Velocities in px/s.
/// </summary>
public static class EntityVelocity
{
	public const float MaxSpeed = 61440f;
	/// <summary>The chance out of 101 that a counted liquid cell is thrown (rand % 101 &lt; 75).</summary>
	public const int DisplacePercent = 75;

	/// <summary>What a cell is to the system: air, a liquid that isn't a sand (static liquids too), a gas, or anything else.</summary>
	public enum Cell : byte { Air, Liquid, Gas, Other }

	public struct Params
	{
		public float GravityX, GravityY, AirFriction, TerminalVelocity, LiquidDrag;
		public bool ApplyTerminalVelocity, UpdatesVelocity, LimitToMaxVelocity;
		public int LiquidDeathThreshold;
	}

	/// <summary>
	/// One frame of the velocity. <paramref name="below"/> is the cell under the entity, <paramref name="liquidHits"/> the
	/// count this frame (0 when it stayed in its pixel). Whether the liquid drowns it (liquid_death_threshold).
	/// </summary>
	public static bool Integrate(ref float vx, ref float vy, in Params p, Cell below, int liquidHits, float gravityMultiplier, float dt)
	{
		if (p.LimitToMaxVelocity && vx * vx + vy * vy > MaxSpeed * MaxSpeed) {
			float s = MaxSpeed / MathF.Sqrt(vx * vx + vy * vy);
			vx *= s;
			vy *= s;
		}
		if (!p.UpdatesVelocity)
			return false;
		if (below != Cell.Other) {
			vx += p.GravityX * dt;
			vy += p.GravityY * dt * gravityMultiplier;
		}
		vx -= dt * vx * p.AirFriction;
		vy -= dt * vy * p.AirFriction;
		bool drowned = false;
		if (liquidHits > 0) {
			float drag = p.LiquidDrag * dt * liquidHits;
			vx -= vx * drag;
			vy -= vy * drag;
			drowned = p.LiquidDeathThreshold > 0 && p.LiquidDeathThreshold < liquidHits;
		}
		if (p.ApplyTerminalVelocity && vx * vx + vy * vy > p.TerminalVelocity * p.TerminalVelocity) {
			float len = MathF.Sqrt(vx * vx + vy * vy), s = len > 0 ? p.TerminalVelocity / len : 0;
			vx *= s;
			vy *= s;
		}
		return drowned;
	}

	/// <summary>A thrown liquid cell's velocity: −0.1 × the entity's, turned by <paramref name="u"/> ∈ [0, 1] × 0.6 − 0.3 rad.</summary>
	public static (float vx, float vy) Splash(float vx, float vy, float u)
	{
		float a = u * 0.6f - 0.3f, c = MathF.Cos(a), s = MathF.Sin(a), x = vx * 0.1f, y = vy * 0.1f;
		return (-(x * c - y * s), -(y * c + x * s));
	}
}
