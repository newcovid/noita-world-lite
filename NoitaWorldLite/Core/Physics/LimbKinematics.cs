// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Native IK walking targets and the two-circle sprite bend, in Noita world pixels.</summary>
public static class LimbKinematics
{
	public readonly record struct RayHit(bool Hit, Vector2 Point);
	public readonly record struct Pose(Vector2 Knee, Vector2 End, float ThighExtra);
	private const float DefaultLimbLength = 40;

	// IK limb walker and limb initialization.
	public static void InitializeWalker(NoitaComponent walker, Vector2 at)
	{
		var position = new Vec2(at.X, at.Y);
		walker.Set("mTarget", position);
		walker.Set("mPrevTarget", position);
		walker.Set("mPrevCenterPosition", position);
	}

	private static Vector2 V(NoitaComponent component, string name)
	{
		Vec2 value = component.V(name);
		return new(value.X, value.Y);
	}

	private static Vector2 Unit(Vector2 vector)
	{
		float length = MathF.Sqrt(vector.X * vector.X + vector.Y * vector.Y);
		return length > 0 ? vector / length : Vector2.Zero;
	}

	private static Vector2 Rotate(Vector2 direction, float angle)
	{
		float cosine = (float)Math.Cos(angle), sine = (float)Math.Sin(angle);
		return new(direction.X * cosine - direction.Y * sine, direction.Y * cosine + direction.X * sine);
	}

	/// <summary>search around movement, retain attachments and relax the endpoint towards its target.</summary>
	public static void Walk(NoitaComponent walker, NoitaComponent limb, Vector2 at,
		Func<int> random15, Func<Vector2, Vector2, RayHit> trace, float dt = WorldScale.FixedDeltaSeconds)
	{
		Vector2 motion = at - V(walker, "mPrevCenterPosition"), direction = Unit(motion);
		float speed = MathF.Sqrt(motion.X * motion.X + motion.Y * motion.Y);
		float length = limb.F("length", DefaultLimbLength), angleLimit = walker.F("ground_attachment_max_angle", .8f);
		bool attached = walker.I("mState") == 1, found;
		Vector2 target = V(walker, "mTarget"), hitPoint = Vector2.Zero;
		if (attached) {
			Vector2 delta = target - at;
			if (delta.LengthSquared() > length * length) delta = Unit(delta) * length;
			RayHit ray = trace(at, at + delta * walker.F("ground_attachment_ray_length_coeff", 1.15f));
			hitPoint = ray.Point;
			target = hitPoint;
			found = ray.Hit && Vector2.Distance(at, hitPoint) < length * walker.F("ground_attachment_ray_length_coeff", 1.15f);
		}
		else {
			int tries = walker.I("ground_attachment_max_tries", 10);
			float spread = random15() / NoitaRandom.LcgScale * .2f;
			float step = (angleLimit - spread) / tries;
			found = false;
			for (int attempt = 0; attempt < tries; attempt++) {
				float angle = random15() / NoitaRandom.LcgScale * (spread - -spread) + -spread;
				Vector2 end = at + Rotate(direction, angle) * length;
				spread += step;
				RayHit ray = trace(at, end);
				hitPoint = ray.Point;
				found = ray.Hit;
				if (found && attempt < tries - 1 && walker.Entity?.Parent is { } parent)
					foreach (NoitaEntity child in parent.Children) {
						if (child.First("IKLimbWalkerComponent") is { } other &&
							Vector2.Distance(V(other, "mTarget"), hitPoint) < walker.F("ground_attachment_min_spread", 16)) {
							found = false;
							break;
						}
					}
				if (found) break;
			}
		}
		if (found) {
			if (!attached) walker.Set("mPrevTarget", new Vec2(target.X, target.Y));
			target = hitPoint;
			walker.Set("mState", 1);
		}
		else {
			walker.Set("mState", 0);
			// rand() is consumed even when the body has not moved; Lua's RNG is a separate stream.
			if (random15() % 11 == 0 && speed > .01f) {
				float angle = random15() / NoitaRandom.LcgScale * (angleLimit - -angleLimit) + -angleLimit;
				target = at + Rotate(direction, angle) * length;
			}
		}
		Vector2 endPosition = V(limb, "end_position");
		float coefficient = walker.F("leg_velocity_coeff", 15);
		endPosition.X += (target.X - endPosition.X) * dt * coefficient;
		endPosition.Y += (target.Y - endPosition.Y) * dt * coefficient;
		limb.Set("end_position", new Vec2(endPosition.X, endPosition.Y));
		walker.Set("mTarget", new Vec2(target.X, target.Y));
		walker.Set("mPrevCenterPosition", new Vec2(at.X, at.Y));
	}

	/// <summary>quarter-length circles, a smoothed bend side, and an overlapping thigh.</summary>
	public static Pose Solve(NoitaComponent limb, Vector2 start, float dt = WorldScale.FixedDeltaSeconds)
	{
		Vector2 end = V(limb, "end_position"), midpoint = (start + end) * .5f;
		Vector2 first = (midpoint + start) * .5f, second = (midpoint + end) * .5f;
		float radius = limb.F("length", DefaultLimbLength) * .5f * .5f;
		Vector2 delta = second - first;
		float distance = MathF.Sqrt(delta.X * delta.X + delta.Y * delta.Y);
		int count = distance == 0 || distance > radius + radius ? 0 : distance == radius + radius ? 1 : 2;
		Vector2 knee = midpoint;
		float side = limb.F("mJointSideInterpolation");
		float desired = count > 1 && end.X < start.X ? 1 : 0;
		side = (desired - side) * dt * 10 + side;
		limb.Set("mJointSideInterpolation", side);
		if (count > 0) {
			double along = (double)distance * distance / (distance * 2.0);
			double height = Math.Sqrt((double)(radius * radius) - along * along);
			double x = first.X + delta.X * along / distance, y = first.Y + delta.Y * along / distance;
			Vector2 a = new((float)(x + delta.Y * height / distance), (float)(y - delta.X * height / distance));
			Vector2 b = new((float)(x - delta.Y * height / distance), (float)(y + delta.X * height / distance));
			knee = count > 1 ? (b - a) * side + a : a;
		}
		float extra = limb.F("thigh_extra_lenght", 2);
		float angle = MathF.Atan2(delta.Y, delta.X);
		Vector2 joint = knee + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * extra;
		limb.Set("mJointWorldPos", new Vec2(joint.X, joint.Y));
		return new(knee, end, extra);
	}
}
