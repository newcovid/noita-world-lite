using System;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>IK limb attacker pass: prepare for one second, then extend for roughly one third of a second.</summary>
public static class EnemyLimbAttackRules
{
	/// <summary>The installed LimbBoss query stores a candidate throughout enumeration and tests attack reach once.</summary>
	internal static NoitaEntity BossCandidate(IEnumerable<NoitaEntity> candidates, Vector2 origin, float search, float strike,
		Predicate<NoitaEntity> eligible, Predicate<NoitaEntity> obstructed)
	{
		NoitaEntity result = null;
		float distance = 0;
		foreach (var candidate in candidates) {
			float d = Vector2.DistanceSquared(origin, new(candidate.X, candidate.Y));
			if (!(d < search * search) || !eligible(candidate)) continue;
			result = obstructed?.Invoke(candidate) == true ? null : candidate;
			distance = d;
		}
		return result != null && MathF.Sqrt(distance) <= strike ? result : null;
	}

	public static void Reset(NoitaComponent attacker)
	{
		attacker.Set("mState", 0); attacker.Set("mStateTimer", 0f); attacker.Set("mTargetEntity", 0);
	}

	public static void Acquire(NoitaComponent attacker, NoitaEntity target)
	{
		attacker.Set("mTargetEntity", target.Id); attacker.Set("mState", 1); attacker.Set("mStateTimer", 0f);
	}

	/// <summary>Returns the attack phase; runtime contact queries operate at the actual eased limb endpoint.</summary>
	public static bool Step(NoitaComponent attacker, NoitaComponent limb, Vector2 origin, Vector2? target, Func<float> random01, float dt = WorldScale.FixedDeltaSeconds)
	{
		int state = attacker.I("mState");
		Vec2 currentTarget = attacker.V("mTarget");
		Vector2 desired = new(currentTarget.X, currentTarget.Y);
		float timer = attacker.F("mStateTimer"), length = Math.Max(0, limb.F("length", 60));
		bool striking = false;
		if (state is 1 or 2) {
			if (target == null || Vector2.Distance(origin, target.Value) > 1.2f * length) {
				Reset(attacker); state = 0;
			}
			else {
				Vector2 delta = target.Value - origin;
				if (delta.LengthSquared() > length * length && delta != Vector2.Zero) delta = Vector2.Normalize(delta) * length;
				if (state == 1) {
					timer += dt;
					desired = origin + delta * .75f + new Vector2(random01() * 10 - 5, random01() * 10 - 5);
					if (timer > 1) { state = 2; timer = 0; }
				}
				else {
					timer += dt * 3.0030029f;
					desired = origin + delta * (MathF.Sin(timer * 15) * .25f + .85f);
					striking = true;
					if (timer > 1) { Reset(attacker); state = 0; timer = 0; }
				}
			}
		}
		attacker.Set("mState", state); attacker.Set("mStateTimer", timer);
		attacker.Set("mTarget", new Vec2(desired.X, desired.Y));
		FollowTarget(attacker, limb, dt);
		return striking;
	}

	public static void FollowTarget(NoitaComponent attacker, NoitaComponent limb, float dt = 1f / 60)
	{
		Vec2 target = attacker.V("mTarget");
		Vec2 currentEnd = limb.V("end_position");
		float amount = dt * attacker.F("leg_velocity_coeff", 15);
		limb.Set("end_position", new Vec2(currentEnd.X + (target.X - currentEnd.X) * amount,
			currentEnd.Y + (target.Y - currentEnd.Y) * amount));
	}
}
