using System;
using System.Collections.Generic;
using System.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>PhysicsAI force and facing control over a Box2D body. Distances and velocities are Noita pixels.</summary>
public static class CreatureSteering
{
	public static void Apply(Body body, NoitaComponent ai, Vector2 target, float gravity = PhysicsWorld.Gravity,
		bool grounded = false, bool swimming = false, float? totalMass = null, Func<int, int, bool> available = null,
		bool holdPosition = false)
	{
		if (body.Type() != BodyType.Dynamic) return;
		// The native pass uses the centre of mass and native Box2D velocity. The target vector is normalised, independent
		// of distance; gravity compensation and velocity damping precede the force limit.
		float px = PhysicsWorld.PxPerMeter;
		Vector2 centre = PhysicsWorld.NativeFloatPosition(body.GetWorldCenterPrecise());
		Vector2 centrePx = PhysicsWorld.PixelsFromNativeFloat(centre);
		Vector2 targetNat = PhysicsWorld.NativeFloatPosition(target);
		Vector2 targetPx = PhysicsWorld.PixelsFromNativeFloat(targetNat);
		Vector2 linearVel = body.GetLinearVelocity();
		bool boundary = ai.B("keep_inside_world", true) && available != null &&
			NeedsBoundaryBrake(centrePx, linearVel, available) &&
			!CanRecoverTowardAvailableTarget(centrePx, targetPx, linearVel, available);
		Vector2 delta = boundary || holdPosition ? Vector2.Zero : targetNat - centre;
		Vector2 direction = delta.LengthSquared() > 0 ? Vector2.Normalize(delta) : Vector2.Zero;
		// The native pass adds the swimming compensation separately, outside the thrust limit. The native pass is -1:
		// cancel velocity plus gravity, scaled by the combined body mass.
		if (swimming)
			body.ApplyForceToCenter(-(body.GetLinearVelocity() + new Vector2(0, gravity / px * body.GetGravityScale()))
				* (totalMass ?? body.GetMass()), true);
		if (ai.B("levitate", true) || grounded || swimming || boundary) {
			float damping = holdPosition ? MathF.Max(ai.F("force_balancing_coeff", 1.5f), 4f) : ai.F("force_balancing_coeff", 1.5f);
			Vector2 acceleration = direction * ai.F("force_coeff", 30)
				- new Vector2(0, gravity / px * body.GetGravityScale())
				- body.GetLinearVelocity() * damping;
			float limit = Math.Max(0, ai.F("force_max", 100));
			if (acceleration.LengthSquared() > limit * limit) acceleration = Vector2.Normalize(acceleration) * limit;
			if (!ai.B("v0_jump_logic", true) && !swimming && !boundary) acceleration.Y = 0;
			body.ApplyForceToCenter(acceleration * (totalMass ?? body.GetMass()), true);
		}
		float angle = body.GetAngle() % MathF.Tau;
		if (angle > MathF.PI) angle -= MathF.Tau;
		if (angle < -MathF.PI) angle += MathF.Tau;
		float rotationTarget = ai.F("mRotationTarget") + ai.F("rotation_speed") / 60 * (body.GetLinearVelocity().X < 0 ? -1 : 1);
		if (rotationTarget > MathF.Tau) rotationTarget = 0;
		ai.Set("mRotationTarget", rotationTarget);
		float torque = (rotationTarget - angle) * ai.F("torque_coeff", 50)
			- body.GetAngularVelocity() * ai.F("torque_balancing_coeff", 0.2f);
		float torqueMax = Math.Max(0, ai.F("torque_max", 50));
		// This is raw torque, not angular acceleration. Fixed-rotation bodies retain zero angular response.
		body.ApplyTorque(Math.Clamp(torque, -torqueMax, torqueMax), true);
	}

	public static bool NeedsBoundaryBrake(Vector2 centre, Vector2 velocity, Func<int, int, bool> available)
	{
		// The native pass checks five Noita pixels ahead, with float-to-int truncation.
		Vector2 ahead = centre + (velocity.LengthSquared() > 0 ? Vector2.Normalize(velocity) * 5 : Vector2.Zero);
		return !available((int)ahead.X, (int)ahead.Y);
	}

	/// <summary>
	/// In a finite host world, once a body has crossed outside <paramref name="available"/> (or is skimming the border) while
	/// its <paramref name="target"/> lies inside <paramref name="available"/>, suppressing thrust would lock it outside forever.
	/// Allow inward thrust whenever already out-of-bounds or steering opposite an outward velocity.
	/// </summary>
	public static bool CanRecoverTowardAvailableTarget(Vector2 centre, Vector2 target, Vector2 velocity, Func<int, int, bool> available)
	{
		if (available == null || !available((int)target.X, (int)target.Y))
			return false;
		if (!available((int)centre.X, (int)centre.Y))
			return true;
		Vector2 inward = target - centre;
		return inward.LengthSquared() > 0f && Vector2.Dot(inward, velocity) < 0f;
	}

	/// <summary>The native LimbBoss state numbers; move targets and phase timing are written by its Lua script.</summary>
	public static Vector2 LimbTarget(NoitaComponent limb, Vector2 at, Vector2 nest, Vector2 player) => limb.I("state") switch {
		0 => nest,
		1 or 5 => player,
		2 => at + (at - player),
		4 => new Vector2(limb.F("mMoveToPositionX"), limb.F("mMoveToPositionY")),
		_ => at,
	};

}

/// <summary>Bounded flying A* with body clearance. Native asynchronous jobs and node state are not represented here.</summary>
public static class CreaturePath
{
	public static Vector2 Next(Vector2 start, Vector2 goal, float radius, Func<Vector2, Vector2, bool> clear, int budget = 512)
	{
		bool Pass(Vector2 a, Vector2 b) => clear(a, b) && clear(a + new Vector2(radius, 0), b + new Vector2(radius, 0)) &&
			clear(a - new Vector2(radius, 0), b - new Vector2(radius, 0)) && clear(a + new Vector2(0, radius), b + new Vector2(0, radius)) &&
			clear(a - new Vector2(0, radius), b - new Vector2(0, radius));
		if (Pass(start, goal)) return goal;
		float step = Math.Max(16, radius * 2 + 4);
		var queue = new PriorityQueue<(int x, int y), float>();
		var costs = new Dictionary<(int, int), float> { [(0, 0)] = 0 };
		var parents = new Dictionary<(int, int), (int, int)>();
		queue.Enqueue((0, 0), 0);
		(int x, int y) best = (0, 0);
		float nearest = Vector2.DistanceSquared(start, goal);
		while (budget-- > 0 && queue.TryDequeue(out var node, out _)) {
			Vector2 at = start + new Vector2(node.x, node.y) * step;
			float dist = Vector2.DistanceSquared(at, goal);
			if (dist < nearest) { nearest = dist; best = node; }
			if (node != (0, 0) && Pass(at, goal)) { best = node; break; }
			for (int y = -1; y <= 1; y++) for (int x = -1; x <= 1; x++) {
				if (x == 0 && y == 0) continue;
				var next = (node.x + x, node.y + y);
				Vector2 pos = start + new Vector2(next.Item1, next.Item2) * step;
				float cost = costs[node] + (x == 0 || y == 0 ? step : step * 1.414214f);
				if (costs.TryGetValue(next, out float old) && old <= cost || !Pass(at, pos)) continue;
				costs[next] = cost; parents[next] = node;
				queue.Enqueue(next, cost + Vector2.Distance(pos, goal));
			}
		}
		while (parents.TryGetValue(best, out var prev) && prev != (0, 0)) best = prev;
		return best == (0, 0) ? start : start + new Vector2(best.x, best.y) * step;
	}
}
