// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>IK limbs animator pass: retain foot targets, choose a leg, then score sampled future stances.</summary>
public static class LimbAnimator
{
	public const int Capacity = 30;
	private const float DefaultLimbLength = 40;
	public readonly record struct Leg(NoitaComponent Joint, bool Attacking = false);
	public sealed class State
	{
		public bool Initialized;
		public Vector2[] Targets { get; } = new Vector2[Capacity];
		public byte[] Save()
		{
			var bytes = new byte[Capacity * 8];
			for (int i = 0; i < Capacity; i++) {
				BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8), Targets[i].X);
				BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4), Targets[i].Y);
			}
			return bytes;
		}
		public void Restore(byte[] bytes, bool initialized, Vector2 offset)
		{
			if (bytes.Length != Capacity * 8) throw new ArgumentException("IK animator target count", nameof(bytes));
			Initialized = initialized;
			for (int i = 0; i < Capacity; i++)
				Targets[i] = new Vector2(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 8)),
					BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * 8 + 4))) + (initialized ? offset : Vector2.Zero);
		}
	}

	private static Vector2 V(NoitaComponent component, string field) { var v = component.V(field); return new(v.X, v.Y); }
	private static void Set(NoitaComponent component, string field, Vector2 v) => component.Set(field, new Vec2(v.X, v.Y));
	private static Vector2 Unit(Vector2 v) { float length = v.Length(); return length > 0 ? v / length : Vector2.Zero; }
	private static Vector2 Direction(float angle) => new((float)Math.Cos(angle), (float)Math.Sin(angle));
	private static float Random(Func<int> next) => next() / NoitaRandom.LcgScale;

	/// <summary>The native pass initializes all thirty slots, including slots without a current child.</summary>
	public static void Initialize(NoitaComponent animator, State state, Vector2 at, Func<int> next)
	{
		Set(animator, "mPrevBodyPosition", at);
		for (int i = 0; i < Capacity; i++) {
			float angle = Random(next) * (2 * MathF.PI), distance = Random(next) * 2;
			state.Targets[i] = at + Direction(angle) * distance;
		}
		state.Initialized = true;
	}

	public static void InitializeJoint(NoitaComponent joint, Vector2 start, Vector2 target)
	{
		Set(joint, "end_position", target); Set(joint, "mEndPrevPos", target);
		Set(joint, "mPart0PrevPos", target); Set(joint, "mPart1PrevPos", target);
		LimbKinematics.Solve(joint, start);
	}

	/// <summary>The native pass chooses overstretched, crowded, too-near or trailing feet, in that order.</summary>
	public static int ChooseLeg(IReadOnlyList<Leg> legs, ReadOnlySpan<Vector2> targets, ReadOnlySpan<bool> attached,
		Vector2 at, Vector2 motion)
	{
		int n = Math.Min(Capacity, legs.Count), balance = 0, chosen = -1;
		Vector2 direction = Unit(motion);
		bool unbalanced = false;
		if (motion.LengthSquared() > 1) {
			for (int i = 0; i < n; i++) balance += Vector2.Dot(Unit(targets[i] - at), direction) > 0 ? 1 : -1;
			unbalanced = Math.Abs(balance) > n * .25f;
		}
		float best = -1_000_000;
		for (int i = 0; i < n; i++) {
			float length = legs[i].Joint.F("length", DefaultLimbLength), stretch = Vector2.Distance(targets[i], at) - length;
			if ((!attached[i] || stretch >= 0) && (!unbalanced || stretch >= 0) && stretch >= length * -.1f && best < stretch) {
				chosen = i; best = stretch;
			}
		}
		if (chosen < 0) {
			for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) {
				if (i == j) continue;
				float distance = Vector2.Distance(targets[i], targets[j]), score = 1 / distance;
				if (distance < legs[i].Joint.F("length", DefaultLimbLength) * .3f && best < score) { chosen = i; best = score; }
			}
		}
		for (int i = 0; i < n; i++) {
			float distance = Vector2.Distance(targets[i], at);
			float score = distance <= legs[i].Joint.F("length", DefaultLimbLength) * .2f ? 1 / distance : -1_000_000;
			if (best < score) { chosen = i; best = score; }
		}
		if (chosen < 0) for (int i = 0; i < n; i++) {
			Vector2 delta = targets[i] - at;
			float length = legs[i].Joint.F("length", DefaultLimbLength) * .8f, score = -Vector2.Dot(Unit(delta), direction);
			if (length * length < delta.LengthSquared() && best < score) { chosen = i; best = score; }
		}
		return chosen;
	}

	/// <summary>The native pass rewards a balanced stance, with forward balance, movement and attachment penalties.</summary>
	public static float Score(IReadOnlyList<Leg> legs, ReadOnlySpan<Vector2> previous, ReadOnlySpan<Vector2> future,
		Vector2 at, Vector2 motion, bool attached, float largeMovementPenalty, float noGroundPenalty)
	{
		Vector2 sum = Vector2.Zero, direction = Unit(motion);
		int n = Math.Min(Capacity, legs.Count), balance = 0;
		float movementPenalty = 1;
		for (int i = 0; i < n; i++) {
			Vector2 delta = future[i] - at;
			sum += delta;
			balance += Vector2.Dot(Unit(delta), direction) > 0 ? 1 : -1;
			if (Vector2.Distance(future[i], previous[i]) > legs[i].Joint.F("length", DefaultLimbLength) * .5f) movementPenalty = largeMovementPenalty;
		}
		float balancePenalty = Math.Abs(balance) > n * .2f ? .1f : 1;
		return movementPenalty * (balancePenalty * (1 / sum.Length())) * (attached ? 1 : noGroundPenalty);
	}

	/// <summary>The native pass uses two of each three entity frames; foot motion follows the preceding target.</summary>
	public static bool Step(NoitaComponent animator, State state, IReadOnlyList<Leg> legs, Vector2 at, int entityId, uint frame,
		Func<int> next, Func<Vector2, Vector2, LimbKinematics.RayHit> trace, float dt = WorldScale.FixedDeltaSeconds)
	{
		Vector2 motion = at - V(animator, "mPrevBodyPosition");
		Set(animator, "mPrevBodyPosition", at);
		int n = Math.Min(Capacity, legs.Count);
		if (animator.B("is_limp")) {
			for (int i = 0; i < n; i++) {
				var joint = legs[i].Joint;
				Vector2 end = V(joint, "end_position"), previous = V(joint, "mEndPrevPos");
				Set(joint, "mEndPrevPos", end);
				end += (end - previous + new Vector2(0, dt * dt * .5f * 600)) * (.9f - i * .02f);
				Vector2 delta = end - at; float length = joint.F("length", DefaultLimbLength);
				if (delta.LengthSquared() > length * length) end = at + Unit(delta) * length;
				Set(joint, "end_position", end); state.Targets[i] = end;
			}
			return false;
		}
		if (unchecked(frame + (uint)entityId) % 3 == 0) return false;
		Span<bool> attached = stackalloc bool[Capacity]; attached.Clear();
		float rayLength = animator.F("ground_attachment_ray_length_coeff", 1.15f);
		for (int i = 0; i < n; i++) {
			Vector2 delta = state.Targets[i] - at; float length = legs[i].Joint.F("length", 40);
			if (delta.LengthSquared() > length * length) delta = Unit(delta) * length;
			var hit = trace(at, at + delta * rayLength);
			if (hit.Hit && Vector2.Distance(at, hit.Point) < length * rayLength) {
				attached[i] = true;
				state.Targets[i] = hit.Point.Y < 0 ? hit.Point + Vector2.UnitY : hit.Point;
			}
		}
		int chosen = ChooseLeg(legs, state.Targets, attached, at, motion);
		bool playedAttach = false;
		if (chosen >= 0) {
			Span<Vector2> future = stackalloc Vector2[Capacity], bestFuture = stackalloc Vector2[Capacity];
			state.Targets.AsSpan().CopyTo(future); bestFuture.Clear();
			int samples = animator.I("future_state_samples", 10);
			float step = 2 * MathF.PI / samples, angle = Random(next) * (2 * MathF.PI), best = 1.17549435e-38f;
			for (int i = 0; i < samples; i++, angle += step) {
				float sampledAngle = Random(next) * (step * .333f * 2) - step * .333f + angle;
				Vector2 direction = Direction(sampledAngle);
				float length = legs[chosen].Joint.F("length", 40);
				var hit = trace(at, at + direction * (length * rayLength));
				float distance = length * (Random(next) * .25f + .75f);
				future[chosen] = hit.Hit ? hit.Point : at + direction * distance;
				float score = Score(legs, state.Targets, future, at, motion, hit.Hit,
					animator.F("large_movement_penalty_coeff", .25f), animator.F("no_ground_attachment_penalty_coeff", .75f));
				if (best < score) { best = score; future.CopyTo(bestFuture); attached[chosen] = hit.Hit; }
			}
			float velocity = animator.F("leg_velocity_coeff", 15);
			for (int i = 0; i < n; i++) {
				if (legs[i].Attacking) continue;
				var joint = legs[i].Joint;
				Vector2 end = V(joint, "end_position"), oldDelta = state.Targets[i] - end;
				state.Targets[i] = bestFuture[i];
				end += oldDelta * dt * velocity; Set(joint, "end_position", end);
				playedAttach |= oldDelta.LengthSquared() > 4 && Vector2.DistanceSquared(state.Targets[i], end) <= 4;
			}
		}
		bool anyGround = false; for (int i = 0; i < n; i++) anyGround |= attached[i];
		animator.Set("mHasGroundAttachmentOnAnyLeg", anyGround);
		return playedAttach;
	}
}
