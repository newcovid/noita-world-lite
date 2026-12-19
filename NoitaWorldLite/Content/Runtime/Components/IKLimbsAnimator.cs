// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

internal static class LimbAnimationRandom
{
	private sealed class Stream
	{
		private uint _seed = 1;
		public int Next() => NoitaRandom.EngineRoll15(ref _seed);
	}
	private static readonly ConditionalWeakTable<EntityWorld, Stream> Streams = new();
	internal static Func<int> For(EntityWorld world) => Streams.GetValue(world, _ => new()).Next;
}

/// <summary>Authority-owned animated IK targets. Existing IK limbs solve and draw the resulting segments.</summary>
public sealed class IKLimbsAnimatorBehaviour() : NoitaComponent("IKLimbsAnimatorComponent"), IOrdered, IEntityTransferState
{
	public int Order => 58;
	protected override bool InitializeWhileDisabled => true;
	private readonly LimbAnimator.State _state = new();
	private readonly List<LimbAnimator.Leg> _legs = new();
	private Func<int> _random;
	private Func<NVector, NVector, LimbKinematics.RayHit> _trace;
	private static bool _scopeNoted;
	internal bool Initialized => _state.Initialized;
	private void Collect()
	{
		_legs.Clear();
		foreach (var child in Entity.Children) {
			if (!child.Alive) continue;
			var joint = child.Components.FirstOrDefault(c => c.TypeName == "IKLimbComponent");
			if (joint == null) continue;
			_legs.Add(new(joint, (child.First("IKLimbAttackerComponent")?.I("mState") ?? 0) != 0));
			if (_legs.Count == LimbAnimator.Capacity) break;
		}
	}
	public override void OnAdded()
	{
		_random = LimbAnimationRandom.For(World);
		LimbAnimator.Initialize(this, _state, new(Entity.X, Entity.Y), _random);
		Collect();
		for (int i = 0; i < _legs.Count; i++) {
			var joint = _legs[i].Joint;
			LimbAnimator.InitializeJoint(joint, new(joint.Entity.X, joint.Entity.Y), _state.Targets[i]);
		}
		if (_scopeNoted) return;
		_scopeNoted = true;
		NoitaWorldLite.NoitaWorldMod.Instance?.Logger.Warn("IK animator [ik_animator_scope]: native target selection, stance scoring and limp motion use the host surface ray and an independent engine random stream; shared engine random consumption, attachment sound and generic affect_flying remain host-adapted.");
	}
	private LimbKinematics.RayHit Trace(NVector start, NVector end)
	{
		ushort skip = (ushort)I("ray_skip_material");
		if (skip == 0 && Cells.MatterSystem.World is { } cells) { skip = cells.M.Id("aluminium"); Set("ray_skip_material", (int)skip); }
		var hit = AnimalSurfaceRay.Trace(start, end, skip, PhysicsAIBehaviour.AttackRayCell);
		return new(hit.Hit, hit.Point);
	}
	public override void Update()
	{
		Collect();
		_random ??= LimbAnimationRandom.For(World); _trace ??= Trace;
		LimbAnimator.Step(this, _state, _legs, new(Entity.X, Entity.Y), Entity.Id, unchecked((uint)World.Frame), _random, _trace);
	}
	public Dictionary<string, object> CaptureTransferState() => new() {
		["initialized"] = _state.Initialized, ["targets"] = _state.Save(), ["previous"] = V("mPrevBodyPosition"),
	};
	public void RestoreTransferState(Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context)
	{
		var offset = new NVector(context.OffsetX, context.OffsetY);
		_state.Restore((byte[])state["targets"], (bool)state["initialized"], offset);
		var previous = (Vec2)state["previous"];
		Set("mPrevBodyPosition", new Vec2(previous.X + offset.X, previous.Y + offset.Y));
	}
}
