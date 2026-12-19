using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// An entity made of several rigid bodies held together by joints: chain torches, chandeliers, lanterns nailed
/// to the wall, giant mushrooms welded to the floor, minecarts on their wheels. Noita describes them three ways:
/// <list type="bullet">
/// <item>PhysicsBody2Component with PhysicsImageShapeComponents (each image makes its own body; body_id selects the
/// first matching image for a joint; offset_x/y places
/// each image relative to the entity, its top-left or, centered, its centre) and PhysicsJoint2Components (anchors relative to the entity; the
/// *_ATTACH_TO_NEARBY_SURFACE types hook a body to the ground found along a short ray, default 10 px up);</item>
/// <item>PhysicsBodyComponents (uid = the body_id of their shapes; offset_x/y is the image's pivot pixel) with a
/// PhysicsJointComponent (nail_to_wall pins the body to the world at pos_x/y);</item>
/// <item>Lua: PhysicsAddBodyImage (offsets are the image's top-left) and PhysicsAddJoint (body -1 is the world).</item>
/// </list>
/// Every body is created with its origin at the entity's origin, so all offsets in a file share one frame. The entity
/// follows its root body (the is_root shape, at root_offset inside it; else the first body). A joint breaks as Noita's
/// do (<see cref="Limit"/>): its load past break_force × its bodies' mass, its anchors past break_distance apart, its
/// bodies turned past break_on_shear_angle_deg; one hooked to nearby ground also lets go when that ground is gone.
/// </summary>
public sealed partial class BodyRig
{
	private static readonly ConditionalWeakTable<NoitaEntity, BodyRig> Rigs = new();
	internal static void ClearWorld()
	{
		Rigs.Clear();
		Active.Clear();
	}

	public static BodyRig Of(NoitaEntity e) => Rigs.TryGetValue(e, out BodyRig r) ? r : null;

	public static BodyRig For(NoitaEntity e) => Rigs.GetValue(e, _ => new BodyRig());

	/// <summary>
	/// The force a joint breaks at, per unit of break_force and of the two bodies' Noita mass (joint creation): 160
	/// for a joint between bodies, 400 for one to the ground cells (a hook), that one at least 200 in all.
	/// </summary>
	private const float BreakPerMass = 160f, GridBreakPerMass = 400f, GridBreakAtLeast = 200f;



	private static readonly HashSet<BodyRig> Active = new();

	/// <summary>The rigs alive now (tests count the mines' jointed props).</summary>
	public static IReadOnlyCollection<BodyRig> All => Active;

	/// <summary>Default break force for a breakable PhysicsJointComponent.</summary>
	public const float DefaultBreakForce = 4f;

	/// <summary>Stable save keys: the first image retains its body_id; repeated IDs use reserved internal keys.</summary>
	public readonly Dictionary<int, Body> Bodies = new();
	private readonly HashSet<int> _imageIds = new();
	private readonly Dictionary<int, int> _sourceIds = new();
	private int _nextPartKey = int.MinValue;
	public readonly List<PhysicsWorld.Link> Links = new();
	public Body Root { get; private set; }
	public bool Built { get; private set; }

	private Vector2 _rootLocal, _origin;
	private bool _transferBuild;
	internal (int Id, Vector2 Local) TransferRoot => (Bodies.FirstOrDefault(p => p.Value == Root).Key, _rootLocal);
	internal void RestoreTransferRoot(int id, Vector2 local) { Root = Bodies.GetValueOrDefault(id); _rootLocal = local; }
	private Vector2? _body1Pivot;
	private readonly Dictionary<PhysicsBodyBehaviour, Vector2> _body1Pivots = new();
	private readonly Dictionary<Body, Vector2> _unrotatedBodyPositions = new();
	private PhysicsBodyBehaviour _main;
	internal PhysicsBodyBehaviour BuildSource => _main;
	private float _angle;
	private PhysicsWorld _world;
	private NoitaEntity _entity;
	private short _group;
	private int _nextLuaId = 1000;
	private readonly List<(int a, int b, float x, float y, bool hasAt, bool weld, bool breakable)> _luaJoints = new();
	private readonly HashSet<Body> _scaled = new();
	/// <summary>
	/// One Box2D density unit represents material density 10, shared by all entities. Polygon fixtures therefore have
	/// density material / 10 and circles density 1, preserving mass ratios when different entities collide.
	/// </summary>
	public const float ReferenceDensity = 1f / BodyCellRule.DensityScale;
	private const float _ref = ReferenceDensity;
	private readonly List<(PhysicsWorld.Link link, NoitaComponent mutator)> _mutators = new();
	private readonly List<(PhysicsWorld.Link link, NoitaComponent component)> _joint1Motors = new();
	private readonly List<(PhysicsWorld.Link link, Body a, Body b)> _breakOnModified = new();

	/// <summary>Whether an entity is built as a rig (several bodies or joints) rather than as one body.</summary>
	public static bool Wanted(NoitaEntity e)
	{
		if (Of(e) != null)
			return true;
		int bodies = 0, images = 0;
		bool body2 = false;
		var ids = new HashSet<int>();
		foreach (NoitaComponent c in e.Components)
			switch (c.TypeName) {
				case "PhysicsJoint2Component" or "PhysicsJointComponent":
					return true;
				case "PhysicsBodyComponent" or "PhysicsBody2Component":
					bodies++;
					body2 |= c.TypeName == "PhysicsBody2Component";
					// Noita loads a PhysicsBody2Component's image with its init_offset pixel at the entity, then the entity
					// follows the root shape's root_offset point: a temple statue's (11, 29) at its spot, then the entity at
					// (8, 8) of its image, 22 px above the floor it stands on (vanilla 2026-10-30); the rig does both
					if (c.TypeName == "PhysicsBody2Component" && (c.F("init_offset_x") != 0 || c.F("init_offset_y") != 0 || c.F("root_offset_x") != 0 || c.F("root_offset_y") != 0))
						return true;
					// Static Body2 ground escape moves a physical root, then publishes it on the next update.
					if (c.TypeName == "PhysicsBody2Component" && c.B("is_static") && c.B("hax_fix_going_through_ground"))
						return true;
					break;
				case "PhysicsImageShapeComponent":
					images++;
					ids.Add(c.I("body_id"));
					break;
			}
		return bodies > 1 || ids.Count > 1 || body2 && images > 1;
	}

	// ---- building ------------------------------------------------------------------------------------------------------

	public void Build(PhysicsWorld pw, NoitaEntity e, bool transfer = false, PhysicsBodyBehaviour builder = null)
	{
		_transferBuild = transfer;
		Built = true;
		_world = pw;
		_entity = e;
		// Native fixtures use their material categories and group 0; connected joints suppress their own pair.
		_group = 0;
		var bodyComps = builder == null ? e.Components.OfType<PhysicsBodyBehaviour>().ToList() : new List<PhysicsBodyBehaviour> { builder };
		PhysicsBodyBehaviour main = bodyComps.Count == 0 ? null : bodyComps[0];
		bool body2 = main?.TypeName == "PhysicsBody2Component";
		_main = main;
		_angle = e.Rotation;
		_origin = new Vector2(e.X, e.Y);
		if (body2)
			_origin -= Dir(main.F("init_offset_x"), main.F("init_offset_y"));
		var images = e.Components.OfType<PhysicsImageShapeBehaviour>().ToList();
		// Body1 mutates the entity to the first image's top-left before building subsequent components. Keep our
		// centre-based body frame while tracking the successive native image origins.
		if (!body2 && main?.B("update_entity_transform", true) == true) {
			var mainImage = images.FirstOrDefault(s => !s.LuaAdded && s.I("body_id") == main.ShapeId);
			if (mainImage?.Mask is { } mm) {
				_body1Pivot = PhysicsBodyBehaviour.Pivot(mainImage, mm.GetLength(0), mm.GetLength(1), false);
				_origin = PhysicsBodyBehaviour.Body1Position(_origin, _body1Pivot.Value, false);
			}
		}
		if (_body1Pivot is { } mainPivot) {
			Vector2 imageOrigin = _origin - mainPivot;
			foreach (var component in bodyComps) {
				if (component != main && component.B("update_entity_transform", true) &&
					images.FirstOrDefault(s => !s.LuaAdded && s.I("body_id") == component.ShapeId) is { Mask: { } pixels } image) {
					Vector2 ownPivot = PhysicsBodyBehaviour.Pivot(image, pixels.GetLength(0), pixels.GetLength(1), false);
					imageOrigin = new Vector2((int)(imageOrigin.X - ownPivot.X), (int)(imageOrigin.Y - ownPivot.Y));
				}
				_body1Pivots[component] = _origin - imageOrigin;
			}
		}
		foreach (var image in images)
			_imageIds.Add(image.I("body_id"));
		var boundIds = new HashSet<int>();
		foreach (var shape in images) {
			int id = shape.I("body_id");
			PhysicsBodyBehaviour owner = body2 ? main : bodyComps.FirstOrDefault(b => b.ShapeId == id);
			// The native pass creates a separate Body2 for every image, including duplicate body_id values. Body1 takes only
			// the first matching image; Lua images are independent bodies.
			if (!body2 && !shape.LuaAdded && (owner == null && bodyComps.Count > 0 || !boundIds.Add(id)))
				continue;
			AddShape(id, shape, owner ?? main, body2);
		}
		if (Bodies.Count == 0)
			return;
		foreach (PhysicsBodyBehaviour b in bodyComps)
			if (!transfer && !body2 && Bodies.TryGetValue(b.ShapeId, out Body own))
				PhysicsBodyBehaviour.StartVelocity(b, own);
		if (e.World is not OwnerSpellWorld) Active.Add(this);
		// the root: the is_root shape (at root_offset inside it), else the main component's body, else the first
		PhysicsImageShapeBehaviour rootShape = body2 ? e.Components.OfType<PhysicsImageShapeBehaviour>().FirstOrDefault(s => s.B("is_root") && s.Body != null) : null;
		if (rootShape != null) {
			Root = rootShape.Body;
			bool[,] rm = rootShape.Mask;
			_rootLocal = PhysicsBodyBehaviour.Body2Anchor(main, rootShape, rm?.GetLength(0) ?? 0, rm?.GetLength(1) ?? 0) - rootShape.Pivot;
		}
		else {
			Root = (!body2 && main != null && Bodies.TryGetValue(main.ShapeId, out Body b) ? b : null)
				?? Bodies.OrderBy(p => _sourceIds.GetValueOrDefault(p.Key, p.Key)).First().Value;
			// no is_root image: the entity stays where it was put, on the first body
			System.Numerics.Vector2 here = Root.GetLocalPoint(new System.Numerics.Vector2(e.X, e.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;
			_rootLocal = body2 ? new Vector2(here.X, here.Y) : Vector2.Zero;
		}
		foreach (NoitaComponent j in e.Components.Where(c => c.TypeName == "PhysicsJoint2Component").ToList())
			JoinFromJoint2(j);
		foreach (NoitaComponent j in e.Components.Where(c => c.TypeName == "PhysicsJointComponent").ToList())
			JoinFromJoint1(j);
		foreach (var (a, b, x, y, hasAt, weld, breakable) in _luaJoints)
			JoinLua(a, b, x, y, hasAt, weld, breakable);
		_luaJoints.Clear();
		// Body2 publishes its root anchor during initialization, before its first physics step.
		if (body2) SyncTransform(e);
	}

	private void AddShape(int id, PhysicsImageShapeBehaviour shape, PhysicsBodyBehaviour owner, bool topLeft)
	{
		int key = id;
		if (Bodies.ContainsKey(key)) {
			// Reserve all source IDs before assigning duplicate keys, so an unusual negative body_id cannot alias a part.
			while (_imageIds.Contains(_nextPartKey) || Bodies.ContainsKey(_nextPartKey)) _nextPartKey++;
			key = _nextPartKey++;
		}
		var type = owner?.B("is_static") == true ? BodyType.Static : owner?.B("is_kinematic") == true ? BodyType.Kinematic : BodyType.Dynamic;
		if (shape.LuaAdded)
			type = !shape.B("is_circle") && Cells.MatterSystem.Rules?.Defs[Cells.Matter.Id(shape.S("material"))]?.F("solid_static_type") > 0
				? BodyType.Static : BodyType.Dynamic;
		// a PhysicsBody2Component body's origin is its image's top-left, where Noita puts the image
		// (PhysicsBodyBehaviour.Body2TopLeft); a script's body is at the entity's origin
		Vector2? first = topLeft && !shape.LuaAdded && shape.Mask is { } original ? TopLeft(shape, original) : null;
		Vector2 at = first is { } tl0 ? new Vector2(_entity.X, _entity.Y) + Dir(tl0.X - _entity.X, tl0.Y - _entity.Y) : _origin;
		bool nativeBody1 = !topLeft && _body1Pivot.HasValue && !shape.LuaAdded;
		if ((nativeBody1 || shape.LuaAdded) && IsCircle(shape)) at += new Vector2(0.5f);
		Body b = _world.CreateEmpty(at.X, at.Y, _angle, type, _entity);
		NormalBodyVisual.Register(b, _entity);
		Cells.BodyCells.ObserveMaterial(b, shape.BridgeMaterial);
		_unrotatedBodyPositions[b] = at;
		bool added = false;
		if (shape.Mask is { } mask) { // the pixels it has left, when a kept entity comes back (BodyKeep)
			Vector2 pivot = first is { } origin && !shape.LuaAdded ? origin - TopLeft(shape, mask)
				: nativeBody1 ? _body1Pivots.GetValueOrDefault(owner, _body1Pivot.Value)
				: PhysicsBodyBehaviour.Pivot(shape, mask.GetLength(0), mask.GetLength(1), topLeft || shape.LuaAdded);
			if (shape.LuaAdded) {
				// PhysicsAddBodyImage truncates the entity and each offset separately.
				float ox = shape.B("centered") ? mask.GetLength(0) / 2f : shape.F("offset_x");
				float oy = shape.B("centered") ? mask.GetLength(1) / 2f : shape.F("offset_y");
				pivot = at - new Vector2((int)_entity.X + (int)ox, (int)_entity.Y + (int)oy);
				// The Lua circle's body starts at +0.5, while bridge cells retain their own half-cell centres.
				if (shape.B("is_circle")) pivot -= new Vector2(.5f);
			}
			shape.Body = b;
			if (_transferBuild) pivot = shape.Pivot;
			else if (shape.RestoredPivot is { } restoredPivot) pivot = restoredPivot;
			shape.Pivot = pivot;
			if (shape.Live == null || BodyDamage.Count(mask) != 0) {
				ushort m = shape.BridgeMaterial;
				var (friction, restitution) = _world.Surface(m);
				bool circle = IsCircle(shape);
				float fixtureHalf = shape.LuaAdded && circle ? .5f : 0;
				_world.AddImage(b, mask, pivot.X + fixtureHalf, pivot.Y + fixtureHalf, circle ? 1d : DensityOf(shape) > 1 ? (double)DensityOf(shape) * BodyCellRule.DensityScale : DensityOf(shape),
					circle ? CircleFriction : friction, circle ? .3f : restitution,
					_group, Cells.BodyContacts.Carries(shape.S("material")), circle);
				added = true;
				if (_scaled.Add(b))
					b.SetGravityScale(ImageGravityScale(shape));
			}
		}
		if (!added)
			_world.AddCircle(b, 2, group: _group);
		SetCollisionFilter(b, shape.BridgeMaterialName, owner);
		if (owner != null) {
			// The native pass gives Lua-added images a fresh PhysicsBodyComponent with the usual moving-body requests.
			if (!shape.LuaAdded && owner.B("force_add_update_areas", owner.TypeName == "PhysicsBody2Component"))
				_world.ForceUpdateAreas(b);
			b.SetFixedRotation(owner.B("fixed_rotation"));
			b.SetBullet(owner.B("is_bullet"));
			b.SetLinearDampling(owner.F("linear_damping"));
			b.SetAngularDamping(owner.F("angular_damping", 0.1f));
		}
		Bodies[key] = b;
		_sourceIds[key] = id;
		BodyDamage.RefreshCharacterImages(_world, _entity, b);
	}

	// The native pass starts at the first image on every lookup; duplicate save keys are never joint IDs.
	private Body Joint2Body(int id) => _entity.Components.OfType<PhysicsImageShapeBehaviour>()
		.FirstOrDefault(s => !s.LuaAdded && s.I("body_id") == id)?.Body;

	private Vector2 TopLeft(PhysicsImageShapeBehaviour s, bool[,] mask) =>
		PhysicsBodyBehaviour.Body2TopLeft(_main, s, mask.GetLength(0), mask.GetLength(1), _entity.X, _entity.Y);

	private Vector2 At(float x, float y)
	{
		float c = MathF.Cos(_angle), s = MathF.Sin(_angle);
		return _origin + new Vector2(x * c - y * s, x * s + y * c);
	}

	private Vector2 Dir(float x, float y)
	{
		float c = MathF.Cos(_angle), s = MathF.Sin(_angle);
		return new Vector2(x * c - y * s, x * s + y * c);
	}

	/// <summary>The distinct Box2D bodies (welded parts share one).</summary>
	public IEnumerable<Body> Parts => Bodies.Values.Distinct();

	/// <summary>
	/// A motor's max torque in Noita's units (its masses × units² a second²) as ours, for the joint's body
	/// reference density: the common force scale × the length of a unit, so the motor turns it as
	/// Noita's turns it (<see cref="BodyCellRule.ForceScale"/>).
	/// </summary>
	private float MotorTorque(float noita) =>
		noita * BodyCellRule.ForceScale(_ref, PhysicsWorld.PxPerMeter) * (BodyCellRule.PxPerUnit / PhysicsWorld.PxPerMeter);

	private const float CircleFriction = 0.7f;

	/// <summary>
	/// The reaction force (ours) a joint of <paramref name="a"/> and <paramref name="b"/> (null: the world) breaks at, as
	/// Noita's: (Noita mass of a + b) × 160 × break_force, or for a joint to the ground cells (<paramref name="grid"/>)
	/// the larger of that sum × 400 and 200, × break_force; in our units by the rig's force scale (<see cref="_ref"/>).
	/// </summary>
	private float Limit(float breakForce, Body a, Body b, bool grid)
	{
		if (breakForce <= 0)
			return 0;
		float d = _ref, perMeter = BodyCellRule.PxPerUnit / PhysicsWorld.PxPerMeter;
		// a mass in Noita's units is ours × 0.1 × the reference density / (a unit in meters)²
		float noitaMass = (a.GetMass() + (b?.GetMass() ?? 0)) * BodyCellRule.DensityScale * d / (perMeter * perMeter);
		float noita = grid ? Math.Max(noitaMass * GridBreakPerMass, GridBreakAtLeast) : noitaMass * BreakPerMass;
		return noita * breakForce * BodyCellRule.ForceScale(d, PhysicsWorld.PxPerMeter);
	}

	/// <summary>A PhysicsJoint2Component's native break_distance scalar and break_on_shear_angle_deg on its joint.</summary>
	private static void Gives(PhysicsWorld.Link link, NoitaComponent j)
	{
		link.BreakDistance = j.F("break_distance");
		link.BreakShear = j.F("break_on_shear_angle_deg") * MathF.PI / 180f;
	}

	private void JoinFromJoint2(NoitaComponent j)
	{
		if (Joint2Body(j.I("body1_id")) is not { } a)
			return;
		string type = j.S("type", "REVOLUTE_JOINT");
		bool weld = type.StartsWith("WELD", StringComparison.Ordinal);
		float breakForce = j.F("break_force", 1.3f);
		// The native pass creates the revolute joint without a motor. Its mutator is applied in the later component phase.
		NoitaComponent mutator = j.I("joint_id") is var jid and > 0
			? _entity.Components.FirstOrDefault(c => c.TypeName == "PhysicsJoint2MutatorComponent" && c.I("joint_id") == jid) : null;
		Vector2 at = At(j.F("offset_x"), j.F("offset_y"));
		if (type.EndsWith("ATTACH_TO_NEARBY_SURFACE", StringComparison.Ordinal)) {
			// hung from (or stood on) the ground along the ray: nothing there, nothing to hold it
			Vector2 ray = Dir(j.F("ray_x", 0), j.F("ray_y", -10));
			if (!GroundAlong(at, ray))
				return;
			Hook(j, a, at, ray, weld, Limit(breakForce, a, null, grid: true));
			return;
		}
		if (Joint2Body(j.I("body2_id")) is not { } b || b == a)
			return;
		// The native pass builds each endpoint from joint offset minus that body's image offset. Image placement rounds
		// polygons separately; a shared world anchor would bake that rounding into the joint.
		PhysicsWorld.Link link = _world.Join(a, b, at.X, at.Y, weld, Limit(breakForce, a, b, grid: false), userData: _entity,
			localAnchorA: Joint2Anchor(a, j), localAnchorB: Joint2Anchor(b, j));
		Gives(link, j);
		link.Source = _entity.Components.IndexOf(j);
		Links.Add(link);
		if (mutator != null)
			_mutators.Add((link, mutator));
		if (j.B("break_on_body_modified"))
			_breakOnModified.Add((link, a, b));
	}

	private System.Numerics.Vector2? Joint2Anchor(Body body, NoitaComponent joint)
	{
		var shape = _entity.Components.OfType<PhysicsImageShapeBehaviour>().FirstOrDefault(s => s.Body == body);
		if (shape?.Mask is not { } mask) return null;
		Vector2 offset = shape.B("centered")
			? new Vector2(-((mask.GetLength(0) + 1) / 2), -((mask.GetLength(1) + 1) / 2))
			: new Vector2(shape.F("offset_x"), shape.F("offset_y"));
		var delta = new System.Numerics.Vector2(joint.F("offset_x") - offset.X, joint.F("offset_y") - offset.Y) / PhysicsWorld.PxPerMeter;
		// The native pass retains the offset in double precision while subtracting the body origin. Adding a large float
		// origin here rounded banner_01's 0.3 anchor to 0.30004883.
		return body.GetLocalVector(in delta);
	}

	/// <summary>An ATTACH_TO_NEARBY_SURFACE joint's hook of part <paramref name="a"/> to the ground at a world point (Noita px).</summary>
	private PhysicsWorld.Link Hook(NoitaComponent j, Body a, Vector2 at, Vector2 ray, bool weld, float limit)
	{
		PhysicsWorld.Link hook = _world.Join(a, null, at.X, at.Y, weld, limit, () => GroundAlong(at, ray * 1.5f), _entity);
		Gives(hook, j);
		(hook.HookX, hook.HookY, hook.HookRayX, hook.HookRayY) = (at.X, at.Y, ray.X * 1.5f, ray.Y * 1.5f);
		hook.Source = _entity.Components.IndexOf(j);
		Links.Add(hook);
		if (j.B("break_on_body_modified"))
			_breakOnModified.Add((hook, a, null));
		return hook;
	}

	/// <summary>
	/// A kept rig made again (<see cref="BodyKeep"/>) where its root lay, its parts put back: a hook to the ground that
	/// held when it was kept is made again at the world point it held (made where the rig was first made, it may have
	/// found no ground, or another place). <paramref name="made"/> is the hook the rebuild made of it, or null.
	/// </summary>
	internal PhysicsWorld.Link Rehook(int source, PhysicsWorld.Link made, float x, float y, float rayX, float rayY, bool weld)
	{
		if (source < 0 || source >= _entity.Components.Count || _entity.Components[source] is not { TypeName: "PhysicsJoint2Component" } j
			|| Joint2Body(j.I("body1_id")) is not { } a)
			return null;
		if (made != null) {
			_world.Unjoin(made);
			Links.Remove(made);
			_breakOnModified.RemoveAll(t => t.link == made);
		}
		return Hook(j, a, new Vector2(x, y), new Vector2(rayX, rayY) / 1.5f, weld, Limit(j.F("break_force", 1.3f), a, null, grid: true));
	}

	/// <summary>A part lost cells (<see cref="BodyDamage"/>): its joints with break_on_body_modified let go.</summary>
	public void PartModified(Body part)
	{
		for (int i = _breakOnModified.Count - 1; i >= 0; i--) {
			var (link, a, b) = _breakOnModified[i];
			if (link.Broken || a == part || b == part) {
				_world?.Unjoin(link);
				_breakOnModified.RemoveAt(i);
			}
		}
	}

	private void JoinFromJoint1(NoitaComponent j)
	{
		Body a = Bodies.TryGetValue(j.I("body1_id"), out Body b1) ? b1 : Root;
		Body other = Bodies.GetValueOrDefault(j.I("body2_id"));
		// The component that completes the pair becomes native joint A; its unrotated image origin + pos is the anchor.
		// Stored local anchors use this host A/B order.
		Body anchorBody = a;
		if (!j.B("nail_to_wall") && other != null && other != a) {
			var order = Bodies.Values.ToList();
			if (order.IndexOf(other) > order.IndexOf(a)) anchorBody = other;
		}
		Vector2 pivot = _entity.Components.OfType<PhysicsImageShapeBehaviour>().FirstOrDefault(s => s.Body == anchorBody)?.Pivot ?? Vector2.Zero;
		System.Numerics.Vector2 origin = anchorBody.GetWorldPoint(new System.Numerics.Vector2(-pivot.X, -pivot.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;
		if (_body1Pivot.HasValue) {
			// Body1 circle images begin half a pixel past the main image's rounded origin.
			// Use this body's actual creation position before adding the joint's local pixel fields.
			Vector2 createdAt = _unrotatedBodyPositions.GetValueOrDefault(anchorBody, _origin);
			origin = new(createdAt.X - pivot.X, createdAt.Y - pivot.Y);
		}
		Vector2 at = new(origin.X + j.F("pos_x"), origin.Y + j.F("pos_y"));
		float limit = j.B("breakable") ? Limit(DefaultBreakForce, a, other != a ? other : null, j.B("grid_joint")) : 0;
		PhysicsWorld.Link link;
		if (j.B("nail_to_wall"))
			// The native pass creates the revolute joint with default motor settings; the component update applies its motor
			// after the first physical step (native logos_air / logos_motor_gate).
			link = _world.Join(a, null, at.X, at.Y, weld: false, limit, null, _entity);
		else if (other == null || other == a)
			return;
		else
			link = _world.Join(a, other, at.X, at.Y, j.S("type").StartsWith("WELD", StringComparison.Ordinal), limit, null, _entity);
		link.Source = _entity.Components.IndexOf(j);
		Links.Add(link);
		if (link.Joint is Box2D.NetStandard.Dynamics.Joints.Revolute.RevoluteJoint)
			_joint1Motors.Add((link, j));
	}

	/// <summary>
	/// A script's joint (PhysicsAddJoint): a breakable one gives at Noita's limit for a break_force of 1 and native
	/// break_distance √2 (√20 px separation); an unbreakable one (the seventh argument false: the rope bridge's
	/// planks) never gives.
	/// </summary>
	private void JoinLua(int a, int b, float x, float y, bool hasAt, bool weld, bool breakable)
	{
		if (a == -1)
			(a, b) = (b, a);
		if (!Bodies.TryGetValue(a, out Body ba))
			return;
		Body bb = null;
		if (b != -1 && (!Bodies.TryGetValue(b, out bb) || bb == ba))
			return;
		Vector2 at;
		if (hasAt)
			at = At(x, y);
		else {
			// Noita takes the centre of the intersection of the two pixel bounds, even when they do not overlap. A world
			// endpoint has the entity's bounds ±5.
			var ca = PixelBounds(ba);
			var cb = bb == null ? (_origin - new Vector2(5), _origin + new Vector2(5)) : PixelBounds(bb);
			at = (Vector2.Max(ca.min, cb.Item1) + Vector2.Min(ca.max, cb.Item2)) * 0.5f;
		}
		// Pixel-backed joints use the integer grid point; raw joints retain the floating-point anchor. The raw-joint
		// record leaves its check flag clear; only pixel-backed joints enable it.
		bool pixelBacked = PixelAt(ba, at) || bb != null && PixelAt(bb, at);
		if (pixelBacked) at = new Vector2((int)at.X, (int)at.Y);
		bool checks = breakable && pixelBacked;
		PhysicsWorld.Link link = _world.Join(ba, bb, at.X, at.Y, weld, checks ? Limit(1f, ba, bb, grid: false) : 0, null, _entity);
		link.BreakDistance = checks ? MathF.Sqrt(2f) : 0;
		Links.Add(link);
	}

	private bool PixelAt(Body body, Vector2 at)
	{
		foreach (var (_, mask, pivot, _) in BodyDamage.Shapes(_entity, body))
			for (int y = 0; y < mask.GetLength(1); y++)
				for (int x = 0; x < mask.GetLength(0); x++) {
					if (!mask[x, y]) continue;
					var p = body.GetWorldPoint(new System.Numerics.Vector2(x + 0.5f - pivot.X, y + 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;
					if ((int)MathF.Floor(p.X) == (int)at.X && (int)MathF.Floor(p.Y) == (int)at.Y) return true;
				}
		return false;
	}

	private (Vector2 min, Vector2 max) PixelBounds(Body body)
	{
		Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
		foreach (var (_, mask, pivot, _) in BodyDamage.Shapes(_entity, body))
			for (int y = 0; y < mask.GetLength(1); y++)
				for (int x = 0; x < mask.GetLength(0); x++) {
					if (!mask[x, y]) continue;
					min = Vector2.Min(min, new Vector2(x - pivot.X, y - pivot.Y));
					max = Vector2.Max(max, new Vector2(x + 1 - pivot.X, y + 1 - pivot.Y));
				}
		if (!float.IsFinite(min.X)) return (_origin - new Vector2(5), _origin + new Vector2(5));
		Vector2 worldMin = new(float.PositiveInfinity), worldMax = new(float.NegativeInfinity);
		foreach (var corner in new[] { min, new Vector2(min.X, max.Y), max, new Vector2(max.X, min.Y) }) {
			var p = body.GetWorldPoint(new System.Numerics.Vector2(corner.X, corner.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;
			worldMin = Vector2.Min(worldMin, new(p.X, p.Y));
			worldMax = Vector2.Max(worldMax, new(p.X, p.Y));
		}
		return (worldMin, worldMax);
	}

	// ---- Lua: PhysicsAddBodyImage / PhysicsAddJoint ------------------------------------------------------------------

	/// <summary>A body from an image, offsets = the image's top-left relative to the entity. Returns its body id.</summary>
	public int AddBody(SpellWorld world, NoitaEntity e, string image, string material, float ox, float oy, bool centered,
		bool isCircle = false, string materialImage = "", bool useImageColours = true)
	{
		int id = _nextLuaId++;
		BodyDamage.Note("script_body", "a body a script adds is an image shape in the entity's component list (Noita adds a PhysicsBodyComponent with uid from 1000 and no image shape); pushes and joints treat it as Noita's");
		var shape = new PhysicsImageShapeBehaviour { LuaAdded = true };
		shape.Set("image_file", image);
		shape.Set("material", material ?? "");
		shape.Set("body_id", id);
		shape.Set("offset_x", ox);
		shape.Set("offset_y", oy);
		shape.Set("centered", centered);
		shape.Set("is_circle", isCircle);
		shape.Set("material_image_file", materialImage ?? "");
		shape.Set("use_image_as_colors", useImageColours);
		world.AddComponent(e, shape);
		if (Built) {
			_entity = e;
			AddShape(id, shape, e.Components.OfType<PhysicsBodyBehaviour>().FirstOrDefault(), false);
		}
		return id;
	}
	internal void ReserveLuaId(int uid) => _nextLuaId = Math.Max(_nextLuaId, checked(uid + 1));

	public void AddJoint(int a, int b, float x, float y, bool hasAt, bool weld, bool breakable = true)
	{
		if (Built)
			JoinLua(a, b, x, y, hasAt, weld, breakable);
		else
			_luaJoints.Add((a, b, x, y, hasAt, weld, breakable));
	}

	// ---- running -------------------------------------------------------------------------------------------------------

	/// <summary>A material's Noita density, before the fixture constructor's density conversion.</summary>
	public static float DensityOf(ushort m) =>
		m != 0 && Cells.MatterSystem.Rules is { } rules && m < rules.Table.Density.Length && rules.Table.Density[m] > 0 ? rules.Table.Density[m] : 1f;

	/// <summary>
	/// An image's density expressed as material density: its material's, or for an is_circle image one circle of Noita
	/// density 1 (Noita's fixture, friction 0.7; vanilla 2026-10-30: a bomb cart's wheel of radius 3.5 px weighs
	/// 0.3848, π × 0.35², a minecart's of 2.5 px 0.19635). Polygon density follows the fixture constructor's threshold
	/// (<see cref="BodyCellRule.FixtureDensity"/>).
	/// </summary>
	public static float DensityOf(NoitaComponent shape) =>
		shape == null ? 1f : IsCircle(shape) ? 1f / BodyCellRule.DensityScale : DensityOf(shape is PhysicsImageShapeBehaviour image ? image.BridgeMaterial : Cells.Matter.Id(shape.S("material")));

	/// <summary>The shared material density represented by one fixture density unit.</summary>
	public static float StandsFor(NoitaEntity e, NoitaComponent shape) => ReferenceDensity;

	/// <summary>Native fixture categories: sand-traversing bodies only meet category-1 ground;</summary>
	/// <remarks>solid_collide_with_self=0 bodies meet ground and ordinary bodies, but not each other.</remarks>
	internal static void SetCollisionFilter(Body body, string material, NoitaComponent owner)
	{
		// Image-cell material filters. Noita's category8 selector is unused by its caller; primitive shapes separately
		// write category8/mask13 (Physics.cs).
		ushort m = Cells.Matter.Id(material ?? "");
		var d = Cells.MatterSystem.Rules is { } rules && m < rules.Defs.Count ? rules.Defs[m] : null;
		ushort category = 2, mask = ushort.MaxValue;
		if (d?.B("solid_collide_with_self", true) == false) { category = 16; mask = 7; }
		else if (d?.B("liquid_static") == true || d?.F("solid_static_type") == 1) category = 1;
		if (d?.B("solid_go_through_sand") == true || owner?.B("go_through_sand") == true) { category = 32; mask = 1; }
		for (var f = body.GetFixtureList(); f != null; f = f.GetNext()) {
			var filter = f.FilterData;
			filter.categoryBits = category;
			filter.maskBits = mask;
			f.FilterData = filter;
		}
	}

	/// <summary>An image Noita makes one circle of (is_circle), including images added through Lua.</summary>
	public static bool IsCircle(NoitaComponent shape) => shape.B("is_circle") && (shape is not PhysicsImageShapeBehaviour image || image.Live == null ||
		BodyDamage.Count(image.Live) == BodyDamage.Count(PhysicsBodyBehaviour.MaskOf(image.S("image_file"))));

	// The native pass use a default BodyDef for image circles, bypassing material solid_gravity_scale.
	public static float ImageGravityScale(NoitaComponent shape) => shape.B("is_circle") ? 1f : GravityScaleOf(shape.S("material"));

	/// <summary>The gravity scale of a body of this material (solid_gravity_scale, default 1).</summary>
	public static float GravityScaleOf(string material) =>
		material != null && Cells.Matter.Id(material) is var m and > 0 && Cells.MatterSystem.Rules is { } rules && m < rules.GravityScale.Length ? rules.GravityScale[m] : 1f;

	/// <summary>
	/// Noita's PhysicsApplyForce on this entity: the whole force at the centre of every body component's body, each
	/// PhysicsBodyComponent's and the PhysicsBody2Component's root (a minecart's box and both wheels). A body a script
	/// added is a PhysicsBodyComponent of its own in Noita (PhysicsAddBodyImage adds one, uid from 1000 on, vanilla
	/// 2026-10-30) and is pushed too: a chain torch's three links with the torch. Each force is scaled so the body
	/// speeds up as Noita's would (<see cref="BodyCellRule.ForceScale"/>, by the rig's reference density).
	/// </summary>
	public void ApplyForce(float fx, float fy)
	{
		if (Root == null || _entity == null)
			return;
		var pushed = new HashSet<Body>();
		void Push(Body b)
		{
			if (b == null || !pushed.Add(b))
				return;
			float k = BodyCellRule.ForceScale(_ref, PhysicsWorld.PxPerMeter);
			_world.ApplyForce(b, new System.Numerics.Vector2(fx * k, fy * k));
		}
		foreach (PhysicsBodyBehaviour c in _entity.Components.OfType<PhysicsBodyBehaviour>())
			Push(c.TypeName == "PhysicsBody2Component" ? Root : c.OwnedBody);
		foreach (PhysicsImageShapeBehaviour s in _entity.Components.OfType<PhysicsImageShapeBehaviour>())
			if (s.LuaAdded)
				Push(Bodies.TryGetValue(s.I("body_id"), out Body added) ? added : null);
	}

	/// <summary>A force in Noita's units at a point (Noita px) on the root body, scaled as <see cref="ApplyForce"/>.</summary>
	public void ApplyForceAt(float fx, float fy, Vector2 at)
	{
		if (Root == null)
			return;
		float k = BodyCellRule.ForceScale(_ref, PhysicsWorld.PxPerMeter);
		_world.ApplyForce(Root, new System.Numerics.Vector2(fx * k, fy * k), PhysicsWorld.ToMeters(at.X, at.Y));
	}

	/// <summary>Joints follow their PhysicsJoint2MutatorComponents: destroy breaks one, a revolute motor takes the speed.</summary>
	private void UpdateMutators()
	{
		for (int i = _mutators.Count - 1; i >= 0; i--) {
			var (link, mutator) = _mutators[i];
			if (link.Broken) {
				_mutators.RemoveAt(i);
				continue;
			}
			if (!mutator.Enabled) continue;
			if (mutator.B("destroy")) {
				_world.Unjoin(link);
				_mutators.RemoveAt(i);
				continue;
			}
			if (link.Joint is Box2D.NetStandard.Dynamics.Joints.Revolute.RevoluteJoint r) {
				float speed = mutator.F("motor_speed"), authoredTorque = mutator.F("motor_max_torque", 1);
				// The native pass compares max torque against the last authored speed, then applies torque before speed.
				if (authoredTorque != link.MotorSpeed) {
					link.MotorTorque = MotorTorque(authoredTorque);
					r.SetMaxMotorTorque(link.MotorTorque);
				}
				bool enabled = speed != 0;
				if (speed != link.MotorSpeed || r.IsMotorEnabled != enabled) {
					r.SetMotorSpeed(speed);
					r.EnableMotor(enabled);
					link.MotorSpeed = speed;
				}
			}
		}
	}

	/// <summary>The entity follows its root body.</summary>
	public void Sync(NoitaEntity e, VelocityBehaviour vel)
	{
		if (Root == null)
			return;
		if (_mutators.Count > 0)
			UpdateMutators();
		foreach (var (link, component) in _joint1Motors) {
			if (link.Broken || !component.Enabled || link.Joint is not Box2D.NetStandard.Dynamics.Joints.Revolute.RevoluteJoint motor) continue;
			bool enabled = component.B("mMotorEnabled");
			if (motor.IsMotorEnabled != enabled) motor.EnableMotor(enabled);
			if (!enabled) continue;
			// The native pass writes both fields and wakes both bodies every update.
			float torque = MotorTorque(component.F("mMaxMotorTorque")), speed = component.F("mMotorSpeed");
			motor.SetMaxMotorTorque(torque); motor.SetMotorSpeed(speed);
			link.MotorTorque = torque; link.MotorSpeed = speed;
		}
		SyncTransform(e);
		System.Numerics.Vector2 bv = Root.GetLinearVelocity() * PhysicsWorld.PxPerMeter;
		var now = new Vector2(bv.X, bv.Y);
		if (vel != null)
			vel.Velocity = now;
	}

	internal void SyncTransform(NoitaEntity e)
	{
		if (Root == null) return;
		var local = PhysicsWorld.ImageToMeters(_rootLocal.X, _rootLocal.Y);
		if (_main?.TypeName == "PhysicsBody2Component") local = new((float)local.X, (float)local.Y); // native root handle
		System.Numerics.Vector2 p = PhysicsWorld.ToPixels(Root.GetWorldPointPrecise(local));
		e.X = p.X;
		e.Y = p.Y;
		e.Rotation = Root.GetAngle();
	}

	public void Destroy()
	{
		foreach (Body b in Parts.ToList())
			_world?.Destroy(b);
		Bodies.Clear();
		Links.Clear();
		Root = null;
		Active.Remove(this);
		if (_entity != null)
			Rigs.Remove(_entity);
	}

	/// <summary>The watched Body2 root is gone. Its other bodies outlive that component and entity.</summary>
	internal void ReleaseBodies()
	{
		foreach (var shape in _entity.Components.OfType<PhysicsImageShapeBehaviour>())
			if (shape.Body != null && Bodies.ContainsValue(shape.Body)) { shape.Body = null; shape.Enabled = false; }
		Bodies.Clear(); Links.Clear(); Root = null;
		Active.Remove(this);
		Rigs.Remove(_entity);
	}

	/// <summary>Parts destroyed by explosions so far (tests).</summary>
	public static int PartsDestroyed;

	/// <summary>The native collision group (0); material masks and connected joints decide which parts collide.</summary>
	internal short Group => _group;

	/// <summary>
	/// A part made again after a blast took pixels (<see cref="BodyDamage"/>): a joint holds while the part keeps a pixel
	/// at its anchor (Noita re-creates a joint after cutting a body only while both its anchor cells are left).
	/// </summary>
	internal void AnchorsCut(Body part, IReadOnlyList<(bool[,] mask, Vector2 pivot)> images)
	{
		foreach (PhysicsWorld.Link link in Links.ToList()) {
			if (link.Broken)
				continue;
			Body a = link.Joint.GetBodyA(), b = link.Joint.GetBodyB();
			if (a != part && b != part)
				continue;
			System.Numerics.Vector2 anchor = a == part ? link.Joint.GetAnchorA : link.Joint.GetAnchorB;
			System.Numerics.Vector2 local = part.GetLocalPoint(anchor) * PhysicsWorld.PxPerMeter;
			if (!images.Any(i => Near(i.mask, local.X + i.pivot.X, local.Y + i.pivot.Y)))
				_world.Unjoin(link);
		}
	}

	/// <summary>An opaque pixel within 1.5 px of an image point (the cell nearest the anchor).</summary>
	private static bool Near(bool[,] mask, float x, float y)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		for (int iy = (int)MathF.Floor(y - 1.5f); iy <= (int)MathF.Floor(y + 1.5f); iy++)
			for (int ix = (int)MathF.Floor(x - 1.5f); ix <= (int)MathF.Floor(x + 1.5f); ix++)
				if (ix >= 0 && iy >= 0 && ix < w && iy < h && mask[ix, iy] && (ix + 0.5f - x) * (ix + 0.5f - x) + (iy + 0.5f - y) * (iy + 0.5f - y) <= 2.25f)
					return true;
		return false;
	}

	/// <summary>A part with no pixels left is gone; the entity goes on with what is left of it, or dies with its last part.</summary>
	internal void RemovePart(Body body, bool killLast = true)
	{
		PartsDestroyed++;
		foreach (PhysicsImageShapeBehaviour s in _entity.Components.OfType<PhysicsImageShapeBehaviour>())
			if (s.Body == body) {
				s.Body = null;
				s.Enabled = false;
			}
		_world.Destroy(body);
		foreach (int id in Bodies.Where(kv => kv.Value == body).Select(kv => kv.Key).ToList())
			Bodies.Remove(id);
		if (Root != body)
			return;
		if (Bodies.Count == 0) {
			Root = null;
			if (killLast) _entity.World?.Kill(_entity);
			return;
		}
		Root = Bodies.OrderBy(p => _sourceIds.GetValueOrDefault(p.Key, p.Key)).First().Value;
		_rootLocal = Vector2.Zero;
	}

	/// <summary>Joints still holding.</summary>
	public int Holding => Links.Count(l => !l.Broken);

	// ---- box bodies (PhysicsAddBodyCreateBox) --------------------------------------------------------------------------

	/// <summary>The synthetic image a box body is drawn and shaped from: "box:material:WxH".</summary>
	public static string BoxSpec(string material, float w, float h) =>
		$"box:{material}:{Math.Max(1, (int)MathF.Round(w))}x{Math.Max(1, (int)MathF.Round(h))}";

	/// <summary>
	/// A box of a material: its Noita texture tiled (wood for a bridge's planks), else its colour; its cells (all of the
	/// box, or <paramref name="cells"/> once a blast took some) take the material's pixel_* edge colours, as a body Noita
	/// makes from a material grid does (<see cref="Core.Cells.BodyEdgeColours"/>).
	/// </summary>
	public static Core.Data.PngImage BoxImage(string spec, bool[,] cells = null)
	{
		string[] parts = spec.Split(':');
		if (parts.Length < 3 || parts[2].Split('x') is not [var ws, var hs] || !int.TryParse(ws, out int w) || !int.TryParse(hs, out int h))
			return null;
		w = Math.Clamp(w, 1, 1024);
		h = Math.Clamp(h, 1, 1024);
		var img = new Core.Data.PngImage(w, h);
		ushort m = Cells.Matter.Id(parts[1]);
		Core.Data.PngImage tex = null;
		uint colour = 0xFF966400;
		if (m != 0 && Cells.MatterSystem.Rules is { } rules) {
			if (m < rules.Defs.Count && rules.Defs[m]?.Graphics?.Attribute("texture_file")?.Value is { Length: > 0 } file)
				tex = NoitaRuntime.Image(file);
			if (m < rules.Table.Color.Length && rules.Table.Color[m] != 0)
				colour = rules.Table.Color[m];
		}
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				int o = (y * w + x) * 4;
				if (tex != null && tex.Width > 0 && tex.Height > 0) {
					int t = ((y % tex.Height) * tex.Width + x % tex.Width) * 4;
					img.Rgba[o] = tex.Rgba[t];
					img.Rgba[o + 1] = tex.Rgba[t + 1];
					img.Rgba[o + 2] = tex.Rgba[t + 2];
				}
				else {
					img.Rgba[o] = (byte)(colour >> 16);
					img.Rgba[o + 1] = (byte)(colour >> 8);
					img.Rgba[o + 2] = (byte)colour;
				}
				img.Rgba[o + 3] = 255;
			}
		if (global::NoitaWorld.Content.World.NoitaTileRenderer.BodyEdges(m) is { } edges) {
			var rgba = new uint[w * h];
			bool Cell(int x, int y) => cells == null || x < cells.GetLength(0) && y < cells.GetLength(1) && cells[x, y];
			uint Own(int x, int y) => img.GetPixel(x, y);
			Core.Cells.BodyEdgeColours.Apply(edges, w, h, Cell, Own, rgba);
			for (int y = 0; y < h; y++)
				for (int x = 0; x < w; x++)
					if (Cell(x, y)) {
						uint c = rgba[y * w + x];
						int o = (y * w + x) * 4;
						img.Rgba[o] = (byte)c;
						img.Rgba[o + 1] = (byte)(c >> 8);
						img.Rgba[o + 2] = (byte)(c >> 16);
					}
		}
		return img;
	}

	// ---- the ground ----------------------------------------------------------------------------------------------------

	/// <summary>Is there ground (a solid tile or solid matter) at a Noita pixel?</summary>
	public static bool Solid(float x, float y)
	{
		if (TileRay.SolidAt(NoitaScale.ToWorld(x, y)))
			return true;
		if (Cells.MatterSystem.World is { } w && Cells.MatterSystem.Rules is { } rules) {
			ushort m = w.Get((int)MathF.Floor(x), (int)MathF.Floor(y));
			return m != 0 && m < rules.Table.Kind.Length && rules.Table.Kind[m] == CellKind.Solid;
		}
		return false;
	}

	/// <summary>Ground somewhere along a ray from a point (Noita px).</summary>
	public static bool GroundAlong(Vector2 from, Vector2 ray)
	{
		int steps = Math.Max(1, (int)MathF.Ceiling(ray.Length()));
		for (int i = 0; i <= steps; i++) {
			Vector2 p = from + ray * (i / (float)steps);
			if (Solid(p.X, p.Y))
				return true;
		}
		return false;
	}
}
