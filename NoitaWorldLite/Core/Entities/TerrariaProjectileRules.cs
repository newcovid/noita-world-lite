using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Pure host-projectile interoperability rules: reflection cooldowns, finite clamped velocities,
/// hostile/friendly deflection polarity, single-touch-per-frame gating, and melee thorns bounds.
/// </summary>
public static class TerrariaProjectileRules
{
	public const int ReflectedCooldownTicks = 15;
	public const int TeamNone = 0;
	public const int TeamPlayer = 1;
	public const int TeamEnemy = 2;

	/// <summary>Maximum host projectile speed in world pixels per tick (80 px/tick = 1200 Noita px/s).</summary>
	public const float MaxWorldSpeed = 80f;

	/// <summary>Minimum squared host speed (world px/tick)^2 required to deflect or eat a projectile.</summary>
	public const float MinDeflectWorldSpeedSq = 0.01f;

	public const float DefaultReflectedDamageScale = 1.0f;
	public const int MaxReflectedDamage = 300;
	public const float MaxThornsFactor = 5.0f;
	public const int MaxThornsDamage = 500;

	public static (float Vx, float Vy) ClampVelocity(float vx, float vy, float maxMagnitude = MaxWorldSpeed)
	{
		if (!float.IsFinite(vx) || !float.IsFinite(vy) || !float.IsFinite(maxMagnitude) || maxMagnitude <= 0f)
			return (0f, 0f);
		double speedSq = (double)vx * vx + (double)vy * vy;
		double maxSq = (double)maxMagnitude * maxMagnitude;
		if (speedSq > maxSq) {
			double scale = maxMagnitude / Math.Sqrt(speedSq);
			return ((float)(vx * scale), (float)(vy * scale));
		}
		return (vx, vy);
	}

	public static (float Vx, float Vy) ReflectVelocity(float vx, float vy, float nx, float ny, float maxMagnitude = MaxWorldSpeed)
	{
		(float cvx, float cvy) = ClampVelocity(vx, vy, maxMagnitude);
		if (cvx == 0f && cvy == 0f)
			return (0f, 0f);

		if (float.IsFinite(nx) && float.IsFinite(ny)) {
			double normSq = (double)nx * nx + (double)ny * ny;
			if (normSq > 1e-12) {
				double invNorm = 1.0 / Math.Sqrt(normSq);
				double ux = nx * invNorm;
				double uy = ny * invNorm;
				double dot = cvx * ux + cvy * uy;
				if (dot < 0.0) {
					float rx = (float)(cvx - 2.0 * dot * ux);
					float ry = (float)(cvy - 2.0 * dot * uy);
					return ClampVelocity(rx, ry, maxMagnitude);
				}
				return (cvx, cvy);
			}
		}

		return ClampVelocity(-cvx, -cvy, maxMagnitude);
	}

	public static int ScaleReflectedDamage(int damage, float scale = DefaultReflectedDamageScale, int maxDamage = MaxReflectedDamage)
	{
		if (damage <= 0 || !float.IsFinite(scale) || scale <= 0f || maxDamage <= 0)
			return 0;
		double scaled = Math.Round((double)damage * scale);
		if (!double.IsFinite(scaled))
			return maxDamage;
		return (int)Math.Clamp(scaled, 1.0, maxDamage);
	}

	public static bool ShouldDeflect(bool isFriendly, bool isHostile, bool guardsEnemy) =>
		guardsEnemy ? (isFriendly && !isHostile) : (isHostile && !isFriendly);

	/// <summary>
	/// Whether a falling-block projectile (Terraria <c>aiStyle == ProjAIStyleID.FallingTile</c> or
	/// <c>ProjectileID.Sets.FallingBlockTileItem</c>) represents a world-gravity terrain block or Dirt Rod block
	/// rather than a combat projectile (Antlion sand spit, Snow Balla snowballs, or player Sandgun shots).
	/// World falling blocks must never be proxied, repelled, orbited, slowed, or eaten by Noita perks or shields.
	/// </summary>
	public static bool IsWorldFallingBlock(bool isFallingBlockProjectile, bool isDirtBall, bool isAntlionSandSpit,
		bool isFriendly, bool isHostile)
	{
		if (!isFallingBlockProjectile)
			return false;
		if (isAntlionSandSpit)
			return false;
		if (isDirtBall)
			return true;
		return isFriendly == isHostile;
	}

	public static bool IsMeleeStrike(bool isWhip, bool countsAsSummonMeleeSpeed, bool countsAsMelee,
		bool isOwnerHeldProj, bool usesOwnerMeleeHitCd, bool ownerHitCheck, bool tileCollide, int aiStyle)
	{
		if (isWhip || countsAsSummonMeleeSpeed)
			return true;
		if (!countsAsMelee)
			return false;
		if (isOwnerHeldProj || usesOwnerMeleeHitCd || (ownerHitCheck && !tileCollide))
			return true;
		return aiStyle is 13 or 15 or 19 or 20 or 69 or 75 or 99 or 117 or 140 or 141 or 142 or 161 or 168 or 182 or 188 or 189 or 190;
	}

	public static string ClassifyDamageChannel(bool isWhip, bool countsAsSummonMeleeSpeed, bool countsAsMelee,
		bool isOwnerHeldProj, bool usesOwnerMeleeHitCd, bool ownerHitCheck, bool tileCollide, int aiStyle) =>
		IsMeleeStrike(isWhip, countsAsSummonMeleeSpeed, countsAsMelee, isOwnerHeldProj, usesOwnerMeleeHitCd, ownerHitCheck, tileCollide, aiStyle)
			? "melee"
			: "projectile";

	public static bool CanReflect(int currentCooldownTicks, int currentTeam, int shieldTeam) =>
		shieldTeam != TeamNone && currentCooldownTicks <= 0 && currentTeam != shieldTeam;

	public static bool CanTouchField(long currentFrame, long lastFieldFrame) =>
		currentFrame != lastFieldFrame;

	public static bool CanApplyThorns(bool isAuthorityWrite, bool isNoitaBlow, bool isMeleeSource, int hurtDamage, bool inThornsRetaliation) =>
		isAuthorityWrite && isNoitaBlow && isMeleeSource && hurtDamage > 0 && !inThornsRetaliation;

	public static int ComputeThornsDamage(int hurtDamage, float thornsFactor, bool turtleThorns, bool cactusThorns, bool expertMode, bool masterMode)
	{
		if (hurtDamage <= 0)
			return 0;
		double total = 0.0;
		if (thornsFactor > 0f && float.IsFinite(thornsFactor))
			total += hurtDamage * Math.Min((double)thornsFactor, MaxThornsFactor);
		if (turtleThorns)
			total += hurtDamage * 2.0;
		if (cactusThorns)
			total += masterMode ? 45.0 : expertMode ? 30.0 : 15.0;
		if (total <= 0.0 || !double.IsFinite(total))
			return 0;
		return (int)Math.Clamp(Math.Round(total), 1.0, MaxThornsDamage);
	}
}
