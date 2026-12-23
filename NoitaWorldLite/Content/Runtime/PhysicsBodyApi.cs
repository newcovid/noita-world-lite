using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Joints;
using Box2D.NetStandard.Numerics;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

internal static class PhysicsBodyApi
{
	internal const int FirstPrivate = 1 << 30;
	internal const uint TransformOperation = 9;
	internal readonly record struct Root(int Component, int Rank, bool Handle, bool Applies, Vector2 OriginPivot);
	internal sealed record Edit(double X, double Y, float? Angle, float? Vx, float? Vy, float? Angular);

	internal static Body RootBody(NoitaEntity entity, PhysicsBodyBehaviour component) =>
		component.TypeName == "PhysicsBody2Component" ? BodyRig.Of(entity)?.Root ?? component.OwnedBody : component.OwnedBody;

	internal static IEnumerable<Body> Roots(NoitaEntity entity, int componentId, List<PhysicsBodyBehaviour> pending = null)
	{
		if (entity == null || !entity.Alive) yield break;
		var components = entity.Components.OfType<PhysicsBodyBehaviour>().Where(c => componentId == 0 || c.Id == componentId)
			.OrderBy(c => c.TypeName == "PhysicsBody2Component" ? 1 : 0).ToArray();
		if (components.Length == 0) yield break;
		foreach (var component in components) if (component.Enabled) component.EnsureAdded();
		PhysicsBodyBehaviour.BuildNew(beforeStep: true, pending);
		foreach (var component in components) yield return RootBody(entity, component);
	}

	internal static List<Body> JointMembers(IEnumerable<Body> roots)
	{
		var found = new List<Body>();
		var seen = new HashSet<Body>();
		var edges = new Stack<JointEdge>();
		foreach (var root in roots) {
			Visit(root);
			while (edges.TryPop(out var edge)) {
				if (edge.next != null) edges.Push(edge.next);
				Visit(edge.other);
			}
		}
		return found;

		void Visit(Body body)
		{
			if (body == null || body.Type() == BodyType.Static && body.GetFixtureList() == null || !seen.Add(body)) return;
			found.Add(body);
			if (body.GetJointList() is { } next) edges.Push(next);
		}
	}

	private static Vector2 LuaPivot(Body body)
	{
		if (OwnerBodies.Current?.TryBody(body, out var mirror) == true && mirror.LuaRoots != null)
			foreach (var root in mirror.LuaRoots)
				if (root.Applies) return root.OriginPivot;
		if (body.UserData is NoitaEntity entity)
			foreach (var component in entity.Components)
				if (component is PhysicsBodyBehaviour physics && physics.OwnedBody == body) return physics.LuaOriginPivot;
		return Vector2.Zero;
	}

	private static Vector2d ImageOffset(Vector2 pivot, float angle)
	{
		if (pivot == Vector2.Zero) return default;
		var offset = Core.Physics.PhysicsWorld.ImageToMeters(pivot.X, pivot.Y);
		double cosine = Math.Cos(angle), sine = Math.Sin(angle);
		return new Vector2d(offset.X * cosine - offset.Y * sine, offset.X * sine + offset.Y * cosine);
	}

	internal static PhysicsBodyTransform Read(Body body)
	{
		float angle = body.GetAngle();
		var p = body.GetPositionPrecise() - ImageOffset(LuaPivot(body), angle);
		var v = body.GetLinearVelocity();
		return new(new((float)p.X, (float)p.Y), angle, new(v.X, v.Y), body.GetAngularVelocity());
	}

	// Store the resolved Box2D pose in the replay log. Lua uses the native image origin.
	internal static Edit PhysicalPose(Body body, Edit lua)
	{
		var offset = ImageOffset(LuaPivot(body), lua.Angle ?? body.GetAngle());
		return offset.X == 0 && offset.Y == 0 ? lua : lua with { X = lua.X + offset.X, Y = lua.Y + offset.Y };
	}

	internal static void Set(Body body, Edit edit)
	{
		body.SetAwake(true);
		body.SetTransform(new Vector2d(edit.X, edit.Y), edit.Angle ?? body.GetAngle());
		if ((body.UserData as NoitaEntity)?.First<FallingGround>() is { } loose && loose.Body == body)
			loose.ResetPoseTracking();
		var velocity = body.GetLinearVelocity();
		if (edit.Vx.HasValue || edit.Vy.HasValue) body.SetLinearVelocity(new(edit.Vx ?? velocity.X,edit.Vy ?? velocity.Y));
		if (edit.Angular.HasValue) body.SetAngularVelocity(edit.Angular.Value);
	}

	// Message_TransformUpdated writes each component's physical origin in XML order. A single Body1 image
	// is anchored at its pivot; a reused corpse body and Body2 use the supplied origin directly.
	internal static void ApplyPosition(EntityWorld world, Body body, float x, float y, Vector2 pivot)
	{
		float angle = body.GetAngle();
		var position = Core.Physics.PhysicsWorld.ToMetersPrecise(x, y) + ImageOffset(pivot, angle);
		if (!world.IsPrivateCast && CastEvents.Current == null) {
			bool moved = body.GetPositionPrecise() != position;
			body.SetAwake(true);
			body.SetTransform(position, angle);
			if (moved) Cells.BodyCells.Relocated(body);
			return;
		}
		var edit = new Edit(position.X, position.Y, angle, null, null, null);
		if (world is OwnerSpellWorld owner) owner.Bodies.SetLuaBodyTransform(body, edit);
		else ApplyFormal(body, edit);
	}

	internal static void ApplyFormal(Body body, Edit edit)
	{
		using var transform = new CastEvents.Scope(CastEvents.Next(CastEventSite.Body));
		var prior = body.GetPositionPrecise();
		bool moved = prior.X != edit.X || prior.Y != edit.Y || edit.Angle is { } angle && angle != body.GetAngle();
		Set(body, edit);
		if (moved) Cells.BodyCells.Relocated(body);
		CastIslandReplica.Mutation(Cells.PhysicsSystem.World, body, TransformOperation);
	}
}

public sealed partial class TWorld
{
	private sealed record BodyId(int Value);
	private readonly ConditionalWeakTable<Body, BodyId> _bodyIds = new();
	private readonly Dictionary<int, WeakReference<Body>> _bodiesById = new();
	private WeakReference<Core.Physics.PhysicsWorld> _bodyIdWorld;
	private int _nextBodyId;
	private static bool _stampedBodyIdNoted;
	private void BindBodyIdWorld()
	{
		var world = Cells.PhysicsSystem.World;
		if (_bodyIdWorld != null && _bodyIdWorld.TryGetTarget(out var previous)) {
			if (previous == world) return;
			previous.BodyDestroyed -= ForgetBodyId;
		}
		_bodyIds.Clear(); _bodiesById.Clear();
		_bodyIdWorld = world == null ? null : new(world);
		if (world != null) world.BodyDestroyed += ForgetBodyId;
	}
	private void ForgetBodyId(Body body)
	{
		if (_bodyIds.TryGetValue(body, out var id)) _bodiesById.Remove(id.Value);
		_bodyIds.Remove(body);
	}

	public override IReadOnlyList<int> PhysicsBodyIds(NoitaEntity entity, int componentId = 0)
	{
		if (entity == null || !entity.Alive) return Array.Empty<int>();
		BindBodyIdWorld();
		var bodies = PhysicsBodyApi.JointMembers(PhysicsBodyApi.Roots(entity,componentId));
		if (!_stampedBodyIdNoted && entity.Components.Any(c => (componentId == 0 || componentId == c.Id) && c is PhysicsBodyBehaviour { Stamped: true })) {
			_stampedBodyIdNoted = true;
			NoitaWorldMod.Instance?.Logger.Warn("PhysicsBodyID [stamped_body]: a host matter stamp has no Box2D body ID.");
		}
		return bodies.Select(PublicBodyHandle).ToArray();
	}

	internal int PublicBodyHandle(Body body)
	{
		BindBodyIdWorld();
		return _bodyIds.GetValue(body, b => {
			int next = checked(++_nextBodyId);
			if (next >= PhysicsBodyApi.FirstPrivate) throw new InvalidOperationException("public physics body handle range exhausted");
			_bodiesById[next] = new(b);
			return new(next);
		}).Value;
	}

	// A loose fragment without a component or joint cannot be discovered by Lua. Preserve an ID already
	// issued before detachment, while keeping ordinary debris out of the script handle registry.
	internal int IslandBodyHandle(Body body, bool reachable)
	{
		if (reachable) return PublicBodyHandle(body);
		BindBodyIdWorld();
		return _bodyIds.TryGetValue(body, out var known) ? known.Value : 0;
	}

	private Body LiveBody(int id)
	{
		BindBodyIdWorld();
		if (!_bodiesById.TryGetValue(id, out var reference) || !reference.TryGetTarget(out var body)) return null;
		var world = Cells.PhysicsSystem.World?.B2;
		if (world != null) for (var candidate = world.GetBodyList(); candidate != null; candidate = candidate.GetNext())
			if (candidate == body) return body;
		_bodiesById.Remove(id); return null;
	}

	public override PhysicsBodyTransform? PhysicsBodyTransform(int id)
	{
		if (LiveBody(id) is not { } body) return null;
		return PhysicsBodyApi.Read(body);
	}

	public override void SetPhysicsBodyTransform(int id, float x, float y, float? angle, float? vx, float? vy, float? angular)
	{
		if (!Core.Multiplayer.Authority.Write() || LiveBody(id) is not { } body) return;
		PhysicsBodyApi.ApplyFormal(body, PhysicsBodyApi.PhysicalPose(body, new(x, y, angle, vx, vy, angular)));
	}
}
