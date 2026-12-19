using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Unit conversion between Noita and Terraria. Noita entities live in Noita pixels (positions) and Noita pixels per
/// second (velocities); the world scale defines their relation to Terraria tiles. Frames are 1:1.
/// </summary>
public static class NoitaScale
{
	public const int TicksPerSecond = WorldScale.TicksPerSecond;
	public const float TicksPerSecondF = WorldScale.TicksPerSecondF;
	public const float TicksPerSecondSquaredF = WorldScale.TicksPerSecondSquaredF;

	public const float Px = WorldScale.WorldPixelsPerNoitaPixel;
	public const float Dt = WorldScale.FixedDeltaSeconds;
	// Default entity-system clock. Fixed 1/60 constants in individual native operations use Dt.
	public const float EntityDelta = WorldScale.NoitaEntityDelta;

	public static Vector2 ToWorld(float x, float y) => new(x * Px, y * Px);
	public static Vector2 ToWorld(NoitaEntity e) => new(e.X * Px, e.Y * Px);
	public static Vector2 ToWorld(Vec2 v) => new(v.X * Px, v.Y * Px);
	public static Vector2 FromWorld(Vector2 w) => w / Px;

	/// <summary>Noita px/s → Terraria px/tick.</summary>
	public static Vector2 VelToWorld(Vector2 noitaPerSecond) => noitaPerSecond * Px * Dt;

	/// <summary>Noita px/s² → Terraria px/tick².</summary>
	public static float GravityToTick(float noitaPerSecondSquared) => noitaPerSecondSquared * Px / TicksPerSecondSquaredF;

	/// <summary>Noita px/s² → Noita px/tick².</summary>
	public static float NoitaGravityToTick(float noitaPerSecondSquared) => noitaPerSecondSquared / TicksPerSecondSquaredF;

	/// <summary>Seconds → host ticks at 60 Hz.</summary>
	public static float SecondsToTicks(float seconds) => seconds * TicksPerSecondF;
}
