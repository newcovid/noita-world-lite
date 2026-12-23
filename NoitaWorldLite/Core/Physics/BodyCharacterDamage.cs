using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>DamageModel's rigid pixel scan and physics-hit delivery.</summary>
public static class BodyCharacterDamage
{
	public const int BossInvincibilityFrames = 75;
	public const double BossSoftThresholdRatio = 0.015;
	public const double BossHardCapRatio = 0.03;
	public const double BossConsecutiveDecay = 0.65;
	public const double BossConsecutiveFloor = 0.18;
	public const int BossDecayResetFrames = 480;

	public readonly record struct Body(bool Static, bool Awake, float Mass, int Width, int Height,
		bool DamagesPlayer = false, int Source = 0, int ExcludedEntity = 0, int ExcludeUntil = 0,
		int LastTelekinesisFrame = int.MinValue, int TelekinesisCaster = 0, bool DirectThrow = false,
		int SpellCaster = 0);
	public readonly record struct Hit(float Damage, Vector2 Velocity, int Source, int TelekinesisCaster, bool DirectThrow = false, int SpellCaster = 0);
	public readonly record struct BossPhysicsState(bool HasHit, int LastHitFrame, int ConsecutiveHits);

	/// <summary>Tracks shared invincibility frames and adaptive dynamic damage reduction per logical Boss group.</summary>
	public sealed class BossTracker
	{
		private readonly Dictionary<int, BossPhysicsState> _groups = new();

		public bool IsInvincible(int groupKey, int frame) =>
			_groups.TryGetValue(groupKey, out var state) && state.HasHit &&
			unchecked(frame - state.LastHitFrame) is >= 0 and < BossInvincibilityFrames;

		public int ConsecutiveHitsOf(int groupKey, int frame) =>
			_groups.TryGetValue(groupKey, out var state) && state.HasHit &&
			unchecked(frame - state.LastHitFrame) is >= 0 and < BossDecayResetFrames
				? state.ConsecutiveHits
				: 0;

		public double? TryMitigate(int groupKey, double rawDamage, double bossMaxHp, int frame)
		{
			if (!(rawDamage > 0) || !double.IsFinite(rawDamage)) return null;
			bool hasState = _groups.TryGetValue(groupKey, out var state) && state.HasHit;
			int elapsed = hasState ? unchecked(frame - state.LastHitFrame) : int.MaxValue;
			if (hasState && elapsed is >= 0 and < BossInvincibilityFrames)
				return null;
			int stacks = hasState && elapsed is >= 0 and < BossDecayResetFrames ? state.ConsecutiveHits : 0;
			double mitigated = SoftCapBossDamage(rawDamage, bossMaxHp) * AdaptiveBossMultiplier(stacks);
			_groups[groupKey] = new BossPhysicsState(true, frame, Math.Min(stacks + 1, 16));
			if (_groups.Count > 64) Prune(frame);
			return mitigated;
		}

		public void Forget(int groupKey) => _groups.Remove(groupKey);
		public void Clear() => _groups.Clear();

		private void Prune(int frame)
		{
			var stale = new List<int>();
			foreach (var (key, state) in _groups) {
				int elapsed = unchecked(frame - state.LastHitFrame);
				if (!state.HasHit || elapsed < 0 || elapsed >= BossDecayResetFrames)
					stale.Add(key);
			}
			foreach (int key in stale) _groups.Remove(key);
		}
	}

	/// <summary>Compresses single-hit damage above 1.5% Boss MaxHP asymptotically toward a 3.0% Boss MaxHP hard ceiling.</summary>
	public static double SoftCapBossDamage(double rawDamage, double bossMaxHp)
	{
		if (!(rawDamage > 0) || !double.IsFinite(rawDamage)) return 0;
		if (!(bossMaxHp > 0) || !double.IsFinite(bossMaxHp)) return rawDamage;
		double soft = bossMaxHp * BossSoftThresholdRatio;
		if (rawDamage <= soft) return rawDamage;
		double span = bossMaxHp * (BossHardCapRatio - BossSoftThresholdRatio);
		double excess = rawDamage - soft;
		return soft + span * (excess / (excess + span));
	}

	/// <summary>Consecutive-hit adaptive damage multiplier: 100% -> 65% -> 42.25% -> 27.46% -> 18% floor.</summary>
	public static double AdaptiveBossMultiplier(int consecutiveHits) =>
		consecutiveHits <= 0 ? 1.0 : Math.Max(BossConsecutiveFloor, Math.Pow(BossConsecutiveDecay, consecutiveHits));

	public static bool Eligible(Body body, int frame, int target, bool physicsObjectsDamage) =>
		!body.Static && body.Awake && (physicsObjectsDamage || body.DamagesPlayer) &&
		!(frame < body.ExcludeUntil && target == body.ExcludedEntity) && unchecked(frame - 1) > body.LastTelekinesisFrame;

	public static float PlayerCap(int width, int height)
	{
		int max = Math.Max(width, height);
		return max <= 5 ? 2 : max <= 10 ? 4 : max <= 15 ? 8 : Math.Min(width, height) <= 19 ? 16 :
			max <= 29 ? 20 : max <= 39 ? 32 : max <= 49 ? 48 : max <= 59 ? 64 : float.PositiveInfinity;
	}
	public static float Score(Vector2 centre, Vector2 pixel, Vector2 velocity, float mass, float cap = float.PositiveInfinity)
	{
		float speed = velocity.Length();
		if (!(speed > 5)) return 0;
		Vector2 direction = centre - pixel;
		float length = direction.Length();
		if (!(length > 0)) return 0;
		float projection = Vector2.Dot(velocity / speed, direction / length);
		float excess = speed - 5;
		return MathF.Min(projection * (excess * excess) * mass, cap);
	}
	public static void Accumulate(NoitaComponent damage, Body body, Vector2 centre, Vector2 pixel, Vector2 velocity, bool player)
	{
		int frame = unchecked((int)damage.World.Frame);
		if (!Eligible(body, frame, damage.Entity.Id, damage.B("physics_objects_damage"))) return;
		float score = Score(centre, pixel, velocity, body.Mass, player ? PlayerCap(body.Width, body.Height) : float.PositiveInfinity);
		if (!(score > damage.F("mPhysicsDamageThisFrame"))) return;
		damage.Set("mPhysicsDamageThisFrame", score); damage.Set("mPhysicsDamageVecThisFrame", new Vec2(velocity.X, velocity.Y));
		// Native only overwrites attribution when this bridge supplies it; an uncredited secondary prop preserves an earlier
		// kick/throw attribution, while an independently player-cast physics spell clears stale telekinesis flags.
		if (body.Source != 0) damage.Set("mPhysicsDamageEntity", body.Source);
		if (body.TelekinesisCaster != 0 && unchecked(frame - 180) < body.LastTelekinesisFrame) {
			damage.Set("mPhysicsDamageTelekinesisCasterEntity", body.TelekinesisCaster);
			damage.Set("litePhysicsDamageDirectThrow", body.DirectThrow);
			damage.Set("mPhysicsDamageSpellCasterEntity", 0);
		}
		else if (body.SpellCaster != 0) {
			damage.Set("mPhysicsDamageTelekinesisCasterEntity", 0);
			damage.Set("litePhysicsDamageDirectThrow", false);
			damage.Set("mPhysicsDamageSpellCasterEntity", body.SpellCaster);
		}
	}
	public static void ClearPending(NoitaComponent damage)
	{
		damage.Set("mPhysicsDamageThisFrame", 0);
		damage.Set("mPhysicsDamageEntity", 0);
		damage.Set("mPhysicsDamageTelekinesisCasterEntity", 0);
		damage.Set("litePhysicsDamageDirectThrow", false);
		damage.Set("mPhysicsDamageSpellCasterEntity", 0);
	}
	public static Hit? Take(NoitaComponent damage, double hp)
	{
		int frame = unchecked((int)damage.World.Frame);
		float amount = damage.F("mPhysicsDamageThisFrame") * .1f;
		if (!(amount > 0) || unchecked(frame - damage.I("mPhysicsDamageLastFrame")) <= 20 && hp > amount) return null;
		Vec2 velocity = damage.V("mPhysicsDamageVecThisFrame");
		var hit = new Hit(amount, new(velocity.X, velocity.Y), damage.I("mPhysicsDamageEntity"), damage.I("mPhysicsDamageTelekinesisCasterEntity"),
			damage.B("litePhysicsDamageDirectThrow"), damage.I("mPhysicsDamageSpellCasterEntity"));
		damage.Set("mPhysicsDamageLastFrame", frame);
		ClearPending(damage);
		return hit;
	}
}
