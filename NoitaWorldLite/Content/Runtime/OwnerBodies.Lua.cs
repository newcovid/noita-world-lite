using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerSpellWorld
{
	internal override NoitaEntity LuaPoseTarget(int id) => GetPose(id) ?? Bodies.LuaEntity(id);
	internal override NoitaEntity LuaTransformTarget(int id) => GetForQuery(id, "@node") ?? Bodies.LuaEntity(id);
	public override IReadOnlyList<int> PhysicsBodyIds(int entityId, int componentId) => Bodies.LuaIds(GetPose(entityId),entityId,componentId);
	public override IReadOnlyList<int> PhysicsBodyIds(NoitaEntity entity, int componentId = 0) =>
		entity == null ? Array.Empty<int>() : Bodies.LuaIds(entity,entity.Id,componentId);
	public override PhysicsBodyTransform? PhysicsBodyTransform(int id) => Bodies.LuaTransform(id);
	public override void SetPhysicsBodyTransform(int id, float x, float y, float? angle, float? vx, float? vy, float? angular) =>
		Bodies.SetLuaTransform(id,new(x,y,angle,vx,vy,angular));
}

internal sealed partial class OwnerBodies
{
	private readonly record struct BirthSlot(CastEventKey Birth, int Slot);
	private sealed record LuaAlias(int Original, BirthSlot? Birth, Guid Generation);
	private readonly Dictionary<int,Mirror> _publicLua = new();
	private readonly Dictionary<BirthSlot,Mirror> _birthLua = new();
	private readonly Dictionary<BirthSlot,int> _issuedBirthLua = new();
	private readonly Dictionary<int,LuaAlias> _privateLua = new();
	private readonly Dictionary<int,int> _localHandles = new();
	private static int _nextPrivateLua = PhysicsBodyApi.FirstPrivate;
	private readonly Dictionary<int,(int Registration, Guid Generation)> _knownPublicLua = new();
	private readonly List<(int X,int Y)> _oldLuaPixels = new();
	private readonly HashSet<(int X,int Y)> _newLuaPixels = new();

	private void IndexLua(Mirror m)
	{
		if (m.LuaPublic != 0 && !_publicLua.TryAdd(m.LuaPublic,m)) throw new InvalidDataException("duplicate rigid Lua handle");
		if (m.Birth is { } birth && !_birthLua.TryAdd(new(birth,m.Slot),m)) throw new InvalidDataException("duplicate rigid birth and slot");
	}
	private void ForgetLua(Mirror m)
	{
		if (m.LuaPublic != 0) _publicLua.Remove(m.LuaPublic);
		if (m.Birth is { } birth) _birthLua.Remove(new(birth,m.Slot));
	}

	internal NoitaEntity LuaEntity(int registration)
	{
		if (!_byOwner.TryGetValue(registration, out var group) || group.Count == 0) return null;
		var root = group.FirstOrDefault(m => m.RootBody) ?? group[0];
		return root.Body.UserData as NoitaEntity ?? root;
	}

	internal bool ApplyMirrorPosition(NoitaEntity entity, float x, float y)
	{
		if (entity is not (Mirror or CastSampleNode)) return false;
		int registration = entity is Mirror mirror ? mirror.Registration : entity.Id;
		if (!_byOwner.TryGetValue(registration, out var group)) {
			if (entity.Components.Any(c => c.TypeName is "PhysicsBodyComponent" or "PhysicsBody2Component"))
				throw new InvalidOperationException("Lua body transform is outside the sampled island");
			return false;
		}
		var roots = group.Where(m => m.PersistentId == entity.PersistentId)
			.SelectMany(m => (m.LuaRoots ?? Array.Empty<PhysicsBodyApi.Root>()).Where(r => r.Applies).Select(r => (m.Body, Root: r)))
			.OrderBy(r => r.Root.Rank & (PhysicsBodyApi.FirstPrivate - 1));
		foreach (var row in roots) PhysicsBodyApi.ApplyPosition(_world, row.Body, x, y, row.Root.OriginPivot);
		return true;
	}

	internal IReadOnlyList<int> LuaIds(NoitaEntity entity, int entityId, int component)
	{
		if (entityId <= 0 || component < 0 || entity is { Alive: false }) return Array.Empty<int>();
		IEnumerable<Body> roots;
		if (entity is { } local && local is not Mirror and not CastSampleNode) {
			if (local.World != _world) return Array.Empty<int>();
			roots = PhysicsBodyApi.Roots(local,component,Pending);
		} else {
			int registration = entity is Mirror mirror ? mirror.Registration : entityId;
			if (!_byOwner.TryGetValue(registration,out var group)) {
				if (entity is CastSampleNode sampled && sampled.Components.Any(c => c.TypeName is "PhysicsBodyComponent" or "PhysicsBody2Component"))
					throw new InvalidOperationException("Lua physics body is outside the sampled island");
				return Array.Empty<int>();
			}
			roots = group.Where(m => entity == null || m.PersistentId == entity.PersistentId)
				.SelectMany(m => (m.LuaRoots ?? Array.Empty<PhysicsBodyApi.Root>()).Where(r => r.Handle && (component == 0 || component == r.Component))
					.Select(r => (r.Rank,m.Body))).OrderBy(r => r.Rank).Select(r => r.Body);
		}
		var members = PhysicsBodyApi.JointMembers(roots);
		if (members.Count == 0) return Array.Empty<int>();
		var handles = new int[members.Count];
		for (int i = 0; i < members.Count; i++) {
			if (!TryBody(members[i],out var member)) throw new InvalidOperationException("Lua joint member is outside the sampled island");
			ReadBody(member.Body);
			handles[i] = LuaHandle(member);
		}
		return handles;
	}

	private int LuaHandle(Mirror m)
	{
		BirthSlot? birth = m.Birth is { } source ? new(source,m.Slot) : null;
		if (birth is { } known && _issuedBirthLua.TryGetValue(known,out int existing)) return existing;
		if (m.LuaPublic != 0) {
			RememberPublic(m);
			return m.LuaPublic;
		}
		if (m.BodyId >= 0) throw new InvalidOperationException("Lua physics handle is unavailable in this island");
		if (_localHandles.TryGetValue(m.BodyId, out int handle)) return handle;
		handle = System.Threading.Interlocked.Increment(ref _nextPrivateLua);
		if (handle <= PhysicsBodyApi.FirstPrivate) throw new InvalidOperationException("private physics body handle range exhausted");
		_localHandles.Add(m.BodyId, handle);
		_privateLua.Add(handle,new(m.BodyId,birth,m.PersistentId));
		if (birth is { } born) _issuedBirthLua.Add(born,handle);
		return handle;
	}

	private void RememberPublic(Mirror body)
	{
		var identity = (body.Registration,body.PersistentId);
		if (_knownPublicLua.TryGetValue(body.LuaPublic,out var previous) && previous != identity)
			throw new InvalidDataException("Lua physics handle changed body generation");
		_knownPublicLua[body.LuaPublic] = identity;
	}

	private Mirror LuaBody(int handle)
	{
		Mirror m;
		if (handle <= 0) return null;
		if (handle < PhysicsBodyApi.FirstPrivate) {
			if (!_publicLua.TryGetValue(handle,out m)) {
				if (CastEvents.Current.HasValue && _knownPublicLua.ContainsKey(handle))
					throw new InvalidOperationException("Lua physics handle is outside the current island");
				return null;
			}
			RememberPublic(m);
		} else {
			if (!_privateLua.TryGetValue(handle,out var alias)) return null;
			if (!(alias.Birth is { } birth && _birthLua.TryGetValue(birth,out m)) &&
				(!_bodies.TryGetValue(alias.Original,out m) || m.PersistentId != alias.Generation)) {
				if (alias.Birth.HasValue && CastEvents.Current.HasValue)
					throw new InvalidOperationException("Lua physics birth is outside the current island");
				return null;
			}
		}
		if (m.Birth is { } key && _awaitingBirth.ContainsKey(key)) throw new InvalidOperationException("Lua physics handle is awaiting its authoritative birth");
		ReadBody(m.Body);
		return m;
	}

	internal PhysicsBodyTransform? LuaTransform(int id) => LuaBody(id) is { } owner ? PhysicsBodyApi.Read(owner.Body) : null;

	internal void SetLuaTransform(int id, PhysicsBodyApi.Edit edit)
	{
		if (CastEvents.Current == null || LuaBody(id) is not { } owner) return;
		SetLuaBodyTransform(owner.Body, PhysicsBodyApi.PhysicalPose(owner.Body, edit));
	}

	internal void SetLuaBodyTransform(Body body, PhysicsBodyApi.Edit edit)
	{
		if (CastEvents.Current == null || !TryBody(body, out var owner)) return;
		ReadBody(body);
		Require(Position(body),new Vector2((float)edit.X,(float)edit.Y) * (PhysicsWorld.PxPerMeter * NoitaScale.Px));
		using var transform = new CastEvents.Scope(CastEvents.Next(CastEventSite.Body));
		if (CastIslandReplica.Mutation(Physics,owner.Body,PhysicsBodyApi.TransformOperation) is not { } key) return;
		ApplyLuaPose(owner,edit,key);
		Note(owner,new(key,_world.Frame,owner.BodyId,default,null,false,Pose:edit));
	}

	private void ApplyLuaPose(Mirror owner, PhysicsBodyApi.Edit edit, CastEventKey key)
	{
		var body = owner.Body;
		var before = body.GetPositionPrecise();
		var priorTransform = body.GetTransform();
		bool moved = before.X != edit.X || before.Y != edit.Y || edit.Angle is { } angle && angle != body.GetAngle();
		if (moved && owner.Images.Count > 0) {
			_oldLuaPixels.Clear();
			Collect(false);
		}
		PhysicsBodyApi.Set(body,edit);
		if (!moved) return;
		if (owner.Images.Count == 0) RememberPrimitivePose(owner, priorTransform, key);
		else {
			_newLuaPixels.Clear();
			Collect(true);
			foreach (var pixel in _oldLuaPixels) if (!_newLuaPixels.Contains(pixel)) _vacant.Add(pixel.X,pixel.Y,key);
		}
		_layoutDirty = true;

		void Collect(bool after)
		{
			foreach (var image in owner.Images) {
				int width = image.Mask.GetLength(0);
				var position = PhysicsWorld.ToPixelsPrecise(body.GetPositionPrecise());
				var grid = new ImageGridTransform(NormalImageProjection.FromAnchor(position.X, position.Y,
					body.GetAnglePrecise(), image.Pivot.X, image.Pivot.Y));
				for (int i=0; i<image.Pixels.Length; i++) {
					if (image.Pixels[i] is not { Removed: false, RemoveRequested: false }) continue;
					var cell = grid.Cell(i % width,i / width);
					if (after) _newLuaPixels.Add(cell);
					else _oldLuaPixels.Add(cell);
				}
			}
		}
	}

	private void CloseLua()
	{
		_publicLua.Clear(); _birthLua.Clear(); _issuedBirthLua.Clear(); _privateLua.Clear();
		_localHandles.Clear(); _knownPublicLua.Clear();
	}
}
