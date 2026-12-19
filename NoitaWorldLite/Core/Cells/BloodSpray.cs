using System;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's blood on a hit (damage model pass's damage): an entity that is not frozen, hit for damage above 0 by a
/// blow whose blood_count_multiplier is above 0, throws (int)((U(DAMAGE_BLOOD_AMOUNT_MIN, MAX) × blood_multiplier +
/// 0.5) × blood_count_multiplier) real grid particles of its blood material from the hit point; the blow's scaled
/// impulse is turned cumulatively by U(−0.6, 0.6) rad for each particle, then multiplied by 20 × U(0.5, 1.25) px/s.
/// A projectile's impulse is its velocity × ragdoll_force_multiplier and its scale √(0.005 /
/// ragdoll_force_multiplier); a message without them (Lua's EntityInflictDamage) has scale 1.
/// </summary>
public static class BloodSpray
{
	/// <summary>magic_numbers.xml's DAMAGE_BLOOD_AMOUNT_MIN / MAX.</summary>
	public const int AmountMin = 20, AmountMax = 40;
	/// <summary>ProjectileComponent's default ragdoll_force_multiplier.</summary>
	public const float DefaultRagdollForce = 0.025f;

	public static int Count(float bloodMultiplier, float countMultiplier, Func<float> u01, int amountMin = AmountMin, int amountMax = AmountMax) =>
		(int)(((u01() * (amountMax - amountMin) + amountMin) * bloodMultiplier + 0.5f) * countMultiplier);

	/// <summary>The damage message's impulse scale for a projectile with this ragdoll_force_multiplier.</summary>
	public static float ImpulseScale(float ragdollForce) => ragdollForce != 0 ? MathF.Sqrt(0.005f / ragdollForce) : 1f;

	/// <summary>
	/// One particle's velocity (px/s) and its offset from the hit point (px), in Noita's order of draws: speed, angle,
	/// then the y and x offsets (U(−1.5, 1.5) each). Start the burst with the message's impulse times its scale. Each
	/// particle retains its rotated impulse for the next particle; the speed multiplier does not accumulate.
	/// </summary>
	public static (float vx, float vy, float dx, float dy) Particle(ref float impulseX, ref float impulseY, Func<float> u01)
	{
		float speed = u01() * 0.75f + 0.5f;
		float angle = u01() * 1.2f - 0.6f;
		float x = impulseX, y = impulseY;
		float c = MathF.Cos(angle), s = MathF.Sin(angle);
		impulseX = x * c - y * s;
		impulseY = y * c + x * s;
		float dy = u01() * 3 - 1.5f, dx = u01() * 3 - 1.5f;
		return (impulseX * 20 * speed, impulseY * 20 * speed, dx, dy);
	}
}
