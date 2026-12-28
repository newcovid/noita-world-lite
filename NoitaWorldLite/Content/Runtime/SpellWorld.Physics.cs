using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	internal readonly Dictionary<int, CameraBodies.LoadTransform> BodyLoadTransforms = new();
	internal override bool HasDirectTransformOverride => BodyLoadTransforms.Count != 0;
	internal override (float X, float Y, float Rotation, float ScaleX, float ScaleY) ReadLuaTransform(NoitaEntity entity)
		=> CameraBodies.LuaTransform(entity) ?? base.ReadLuaTransform(entity);

	internal Vector2? PreLuaEmissionOrigin(NoitaEntity entity) =>
		entity.PreLuaOriginFrame == _preLuaOriginEpoch ? new Vector2(entity.PreLuaOriginX, entity.PreLuaOriginY) : null;

	internal override void SetLuaTransform(NoitaEntity entity, float x, float? y, float? rotation, float? scaleX, float? scaleY, bool apply)
	{
		if (!apply) {
			float prevX = entity.X, prevY = entity.Y;
			if (!CameraBodies.SetLuaTransform(entity, x, y, rotation, scaleX, scaleY))
				base.SetLuaTransform(entity, x, y, rotation, scaleX, scaleY, apply: false);
			// Native cosmetic emitters sample the carrier before a Lua script relocates it on the same tick.
			if ((entity.X != prevX || entity.Y != prevY) && UpdatedComponent is LuaScriptComponent &&
				entity.PreLuaOriginFrame != _preLuaOriginEpoch) {
				entity.PreLuaOriginX = prevX;
				entity.PreLuaOriginY = prevY;
				entity.PreLuaOriginFrame = _preLuaOriginEpoch;
			}
			return;
		}

		var current = ReadLuaTransform(entity);
		float appliedY = y ?? current.Y;
		if (this is not OwnerSpellWorld owner || !owner.Bodies.ApplyMirrorPosition(entity, x, appliedY)) {
			for (int i = 0; i < entity.Components.Count && entity.Alive; i++)
				if (entity.Components[i] is PhysicsBodyBehaviour body) body.ApplyLuaPosition(x, appliedY);
		}
		CameraBodies.PublishedPosition(entity);
		base.SetLuaTransform(entity, x, appliedY, current.Rotation, current.ScaleX, current.ScaleY, apply: true);
	}

	internal override void EntityLoadedByLua(NoitaEntity source, string file, NoitaEntity child)
	{
		// Native EntityLoad initializes an enabled Body1 before returning its handle to Lua.
		if (child?.First("PhysicsBodyComponent") is PhysicsBodyBehaviour body)
			SafeCall(body, body, static b => b.EnsureBody1Built(fromLuaLoad: true));
	}

	public override int PhysicsAddBodyImage(NoitaEntity e, string image, string material, float ox, float oy, bool centered,
		bool isCircle = false, string materialImage = "", bool useImageColours = true)
	{
		EnsureBody(e);
		BodyRig rig = BodyRig.For(e);
		if (!rig.Built)
			e.First<PhysicsBodyBehaviour>()?.BecomeRig();
		if (this is TWorld && BodyKeep.BindRestoredLuaImage(e, image, material, ox, oy, centered, isCircle, materialImage, useImageColours, out int restored)) return restored;
		return rig.AddBody(this, e, image, material, ox, oy, centered, isCircle, materialImage, useImageColours);
	}

	public override int PhysicsAddBodyBox(NoitaEntity e, string material, float ox, float oy, float w, float h, bool centered)
	{
		EnsureBody(e);
		return BodyRig.For(e).AddBody(this, e, BodyRig.BoxSpec(material, w, h), material, ox, oy, centered);
	}

	public override void PhysicsInitFromComponents(NoitaEntity e)
	{
		foreach (PhysicsBodyBehaviour b in e.Components.OfType<PhysicsBodyBehaviour>())
			b.ManualReady = true;
	}

	/// <summary>Bodies made in Lua on an entity without a body component (a bridge spawner): it gets one to build them.</summary>
	private void EnsureBody(NoitaEntity e)
	{
		if (e.Components.OfType<PhysicsBodyBehaviour>().Any())
			return;
		var body = new PhysicsBodyBehaviour("PhysicsBody2Component");
		AddComponent(e, body);
		OnComponentAddedLive(body);
	}

	public override void PhysicsAddJoint(NoitaEntity e, int body0, int body1, float ox, float oy, bool hasAt, string type, bool breakable = true) =>
		BodyRig.For(e).AddJoint(body0, body1, ox, oy, hasAt, type.StartsWith("WELD", StringComparison.Ordinal), breakable);

	public override void ApplyForce(NoitaEntity entity, float fx, float fy)
	{
		if (!float.IsFinite(fx) || !float.IsFinite(fy)) return;
		if (entity?.First<PhysicsBodyBehaviour>() is { Driven: true } body && body.ApplyForce(fx, fy)) return;
		if (this is OwnerSpellWorld owner && owner.Bodies.Target(entity) is { } target) { owner.Bodies.PushTarget(target, fx, fy); return; }
		switch (entity) {
			case NpcProxy np when this is TWorld && np.Npc.knockBackResist > 0:
				NoitaImpulsePlayer.AddNpcImpulse(np.Npc, NoitaScale.VelToWorld(new Vector2(fx, fy)) * (0.05f * np.Npc.knockBackResist));
				break;
			case PlayerProxy pp when this is TWorld:
				NoitaImpulsePlayer.ApplyImpulse(pp.Player, NoitaScale.VelToWorld(new Vector2(fx, fy)) * 0.05f);
				break;
			default:
				// a rigid body (a prop, a mushroom's cap) takes it in Box2D; anything else as a push on its velocity
				if (entity != null && entity.TryGetFastVelocity(out float vx, out float vy))
					entity.TrySetFastVelocity(vx + fx * 0.05f, vy + fy * 0.05f);
				break;
		}
	}

	public override void ApplyTorque(NoitaEntity entity, float torque)
	{
		if (this is OwnerSpellWorld owner && owner.Bodies.Target(entity) is { } target) owner.Bodies.Physics.ApplyTorque(target.Body, torque);
		else entity?.First<PhysicsBodyBehaviour>()?.ApplyTorque(torque);
	}

	/// <summary>
	/// As Noita's PhysicsApplyForceOnAreaUsingLua (its query callback): the box's fixtures' bodies that are not
	/// static, each once, at most 4096, those of <paramref name="ignore"/> left out; each is asked with its Noita
	/// mass, its body origin (its image's top-left pixel) and velocity, and 0 for the entity (constant in Noita); then
	/// a dynamic one takes the force at the point it names (woken; the turn about its centre of mass follows) and the
	/// angular impulse over its inertia. Noita's units become ours by the body's own mass ratio, so it speeds up as
	/// Noita's body would (the same box gains 5 units/s a second under 5 × its mass).
	/// </summary>
	public override void ApplyForceOnArea(NoitaEntity ignore, float minX, float minY, float maxX, float maxY, AreaForce force)
	{
		if (Cells.PhysicsSystem.World is not { } pw)
			return;
		if (this is OwnerSpellWorld owner)
			owner.Bodies.Require(new Vector2(minX, minY) * NoitaScale.Px, new Vector2(maxX, maxY) * NoitaScale.Px);
		var bodies = new List<Box2D.NetStandard.Dynamics.Bodies.Body>();
		var seen = new HashSet<Box2D.NetStandard.Dynamics.Bodies.Body>();
		pw.B2.QueryAABB(f => {
			var b = f.Body;
			if (b.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static || !seen.Add(b))
				return true;
			if (ignore != null && b.UserData == ignore)
				return true;
			if (bodies.Count >= 4096)
				return false;
			bodies.Add(b);
			return true;
		}, new Box2D.NetStandard.Collision.AABB(Core.Physics.PhysicsWorld.ToMeters(minX, minY), Core.Physics.PhysicsWorld.ToMeters(maxX, maxY)));
		const float PerUnit = Core.Physics.PhysicsWorld.PxPerMeter / Core.Physics.BodyCellRule.PxPerUnit;
		foreach (var b in bodies) {
			var e = b.UserData as NoitaEntity;
			float ours = b.GetMass();
			float mass = Cells.BodyCells.NoitaMass(e, b);
			Vector2 pivot = this is OwnerSpellWorld privateWorld && privateWorld.Bodies.TryBody(b, out var mirror) ? mirror.Images.FirstOrDefault()?.Pivot ?? Vector2.Zero : e != null ? BodyDamage.Shapes(e, b).Select(s => s.pivot).FirstOrDefault() : Vector2.Zero;
			var p = b.GetWorldPoint(Core.Physics.PhysicsWorld.ToMeters(-pivot.X, -pivot.Y)) * Core.Physics.PhysicsWorld.PxPerMeter;
			var v = b.GetLinearVelocity() * PerUnit;
			var (x, y, fx, fy, angular) = force(0, mass, p.X, p.Y, v.X, v.Y, b.GetAngularVelocity());
			if (b.Type() != Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic || ours <= 0)
				continue;
			if (fx != 0 || fy != 0) {
				float k = ours / mass / PerUnit;
				pw.ApplyForce(b, new System.Numerics.Vector2(fx * k, fy * k), Core.Physics.PhysicsWorld.ToMeters(x, y));
			}
			// Noita adds it to the angular velocity over the inverse inertia about the centre of mass, in its units (inertia:
			// mass by length squared)
			if (angular != 0 && b.GetInertia() - ours * b.GetLocalCenter().LengthSquared() is var inertia and > 0)
				pw.AddAngularVelocity(b, angular / (inertia * mass / ours * PerUnit * PerUnit));
		}
	}
}
