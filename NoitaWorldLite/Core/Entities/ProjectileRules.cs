using System;
using System.Numerics;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// projectile pass's registration lifetime, trigger dispatch and countdown gates, unit-step wall contact, bounce
/// step, and non-bouncing terrain stop facing.
/// </summary>
public static class ProjectileRules
{
	public static int RegisterLifetime(NoitaComponent component, ref uint engineRandom,
		Func<uint, int, int, uint> overrideState = null)
	{
		int lifetime = component.I("lifetime", -1);
		int spread = component.I("lifetime_randomness");
		if (spread > 0) {
			uint before = engineRandom;
			int offset = NoitaRandom.EngineRange(ref engineRandom, -spread, spread);
			if (overrideState != null) {
				uint input = overrideState(before, -spread, spread);
				if (input != before) offset = NoitaRandom.EngineRange(ref input, -spread, spread);
			}
			lifetime += offset;
		}
		if (component.Tags.Contains("tablet")) lifetime = -1;
		component.Set("lifetime", lifetime);
		component.Set("mStartingLifetime", lifetime);
		return lifetime;
	}

	public static void ApplyGunLifetimeAdd(NoitaComponent component, int lifetimeAdd)
	{
		if (lifetimeAdd != 0 && component.I("lifetime", -1) is >= 0 and var lifetime)
			component.Set("lifetime", lifetime + lifetimeAdd);
	}

	public static void ExtendTriggerAncestors(NoitaComponent childProjectile, NoitaEntity parentProjectile)
	{
		if (parentProjectile == null || !childProjectile.B("attach_to_parent_trigger")) return;
		if (childProjectile.Entity != null && childProjectile.Entity.Parent != parentProjectile)
			parentProjectile.AddChild(childProjectile.Entity);
		int duration = childProjectile.I("lifetime", -1);
		if (duration < 0) return;
		for (var ancestor = parentProjectile; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor.First("ProjectileComponent", includeDisabled: true) is { } carrier)
				carrier.Set("lifetime", carrier.I("lifetime", -1) + duration);
	}

	public static bool ShouldFireTimer(TriggerKind trigger, bool triggered, int age, int triggerDelayFrames) =>
		trigger == TriggerKind.Timer && !triggered && age >= Math.Max(1, triggerDelayFrames);

	public static bool ReleasesPayloadOnEntityHit(TriggerKind trigger, bool triggered, bool hasPayload) =>
		!triggered && hasPayload && trigger is TriggerKind.HitWorld or TriggerKind.Timer;

	public static bool StepLifetime(NoitaComponent component, ref int life)
	{
		bool expiring = life != -1 && --life <= 0;
		if (!expiring) component.Set("lifetime", life);
		return expiring;
	}

	public static bool WalkWallRay<TState>(float x0, float y0, float x1, float y1, TState state,
		Func<TState, int, int, bool, bool> isOpen, out Vector2 open, out Vector2 normal, out int blockedX, out int blockedY)
	{
		if (!CellRay.Walk(x0, y0, x1, y1, state, isOpen, out float hx, out float hy, out blockedX, out blockedY)) {
			open = new(x1, y1);
			normal = Vector2.Zero;
			return false;
		}
		float dx = x1 - x0, dy = y1 - y0;
		open = new(hx, hy);
		normal = Math.Abs(dx) > Math.Abs(dy) ? new(-Math.Sign(dx), 0) : new(0, -Math.Sign(dy));
		return true;
	}

	public static bool EvaluateBounce(Vector2 incoming, Vector2 reflected, bool gridHit, bool surfaceFound,
		int bouncesLeft, bool bounceAtAnyAngle, bool bounceAlways, out bool reflectedBounce)
	{
		reflectedBounce = (!gridHit || surfaceFound) &&
			(Vector2.Dot(reflected, incoming) > .75f || bounceAtAnyAngle);
		return bouncesLeft > 0 && (reflectedBounce || bounceAlways);
	}

	public static (Vector2 Outgoing, Vector2 NextPosition) BounceStep(Vector2 hit, Vector2 incoming, Vector2 reflected,
		bool reflectedBounce, float bounceEnergy, float dt, Func<float> rollEngineUnit)
	{
		Vector2 outgoing = reflected * bounceEnergy;
		if (!reflectedBounce) {
			// The native pass reverses both components and perturbs the angle by ±0.1 radians.
			float angle = .2f * rollEngineUnit() - .1f;
			float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
			Vector2 reversed = incoming * -bounceEnergy;
			outgoing = new(reversed.X * cos - reversed.Y * sin, reversed.X * sin + reversed.Y * cos);
		}
		return (outgoing, hit + outgoing * dt);
	}

	public static float StoppedRotation(bool velocitySetsRotation, float currentRotation, Vector2 direction,
		Func<float> rollEngineUnit)
	{
		if (!velocitySetsRotation) return currentRotation;
		float heading = direction == Vector2.Zero ? 0f : MathF.Atan2(direction.Y, direction.X);
		return heading + (.2f * rollEngineUnit() - .1f);
	}
}
