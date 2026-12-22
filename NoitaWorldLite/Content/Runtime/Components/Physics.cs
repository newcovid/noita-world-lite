using System;
using System.Linq;
using System.Collections.Generic;
using Box2D.NetStandard.Numerics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Random helpers that accept (min, max) in any order, like Noita's own.</summary>
public static class R
{
	public static int Int(int a, int b)
	{
		if (a == b) return a;
		if (CastEvents.Current == null) return Main.rand.Next(Math.Min(a, b), Math.Max(a, b) + 1);
		int lo = Math.Min(a, b);
		return (int)(lo + (long)(CastEvents.UnitRandom() * ((double)Math.Max(a, b) - lo + 1)));
	}
	// These native sites also consume an integer draw when both authored bounds are the same.
	internal static int IntDraw(int lo,int hi) => CastEvents.Current.HasValue
		? (int)(lo+(long)(CastEvents.UnitRandom()*((double)hi-lo+1))) : Main.rand.Next(lo,hi+1);
	internal static float FloatDraw(float lo,float hi) => CastEvents.Current.HasValue
		? lo+(hi-lo)*CastEvents.UnitRandom() : Main.rand.NextFloat(lo,hi);
	public static bool Bool() => CastEvents.Current.HasValue ? CastEvents.UnitRandom() < .5f : Main.rand.NextBool();
	public static float Float(float a, float b)
	{
		if (a == b) return a;
		if (CastEvents.Current == null) return Main.rand.NextFloat(Math.Min(a, b), Math.Max(a, b));
		return Math.Min(a, b) + MathF.Abs(a - b) * CastEvents.UnitRandom();
	}
}

/// <summary>Something an entity draws (sprites, physics images).</summary>
public interface IEntityDrawable
{
	bool Glow { get; }
	float Depth => 0f;
	void Draw(IDrawTarget target, float intensity);
}

internal readonly record struct Body2StashPose(Vector2d Position, float Angle);

/// <summary>
/// PhysicsBodyComponent / PhysicsBody2Component: image and primitive Box2D bodies, or static matter stamps.
/// The velocity-driven fallback is used when no physical body can be built.
/// </summary>
public sealed partial class PhysicsBodyBehaviour(string type = "PhysicsBodyComponent") : NoitaComponent(type), IOrdered
{
	public int Order => 36;
	private bool _init;
	private float _angVel;

	// ---- phase 2: Box2D (dynamic) or stamped matter (static), when the matter layer runs

	private Box2D.NetStandard.Dynamics.Bodies.Body _body;
	private Core.Physics.PhysicsWorld _world; // the body's own world: a reset (new world, tests) must not destroy it in another
	private Cells.StaticMatterBody _stamp;
	private bool _p2Init;
	internal Body2StashPose? StashPose { private get; set; }
	internal Vector2? ItemThrowVelocity { private get; set; }
	private readonly record struct GunLaunch(Vector2 Velocity, float Spin, float Torque);
	private GunLaunch? _gunLaunch;

	private bool GunBodyHasSpin => Entity.First<ProjectileBehaviour>() != null && Entity.First<VelocityBehaviour>() != null;

	internal void RegisterGunBody(SpellWorld world)
	{
		// The native pass registers a projectile Body1 before the gun's velocity draws. Message_ThrowItem binds it again.
		if (GunBodyHasSpin) world.RollEngine15();
	}

	internal void LaunchFromGun(SpellWorld world, Vector2 aim)
	{
		if (Cells.PhysicsSystem.World == null) return;
		var throwable = Entity.First("PhysicsThrowableComponent");
		Vector2 velocity = aim * (throwable?.F("throw_force_coeff", 1) ?? 1f);
		float length = velocity.Length();
		float limit = throwable?.F("max_throw_speed", 180) ?? float.PositiveInfinity;
		if (length > limit) {
			velocity = velocity / length * limit;
			length = limit;
		}
		// The native pass uses the actual throw vector and places signed torque on the body for its next physics step.
		float spin = GunBodyHasSpin ? world.RollEngineUnit() * 4f - 2f : 0f;
		float minimum = throwable?.F("min_torque", .5f) ?? .5f;
		float maximum = Math.Max(minimum, length * (throwable?.F("max_torque", 8) ?? 8f) / 180f);
		float torque = minimum + world.RollEngineUnit() * (maximum - minimum);
		_gunLaunch = new(velocity, spin, velocity.X < 0 ? -torque : torque);

		bool stepped = world is OwnerSpellWorld owner ? owner.Bodies.PhysicsPhaseFinished : Cells.PhysicsSystem.SteppedThisUpdate;
		if (stepped) FinishGunBirth();
		else world.PendingGunBodies.Add(this);
	}

	internal static void FinishGunBirths(SpellWorld world)
	{
		if (world == null || world.PendingGunBodies.Count == 0) return;
		var births = world.PendingGunBodies;
		foreach (var component in births) {
			if (component.Entity is not { Alive: true } || !component.Enabled || component.World != world)
				continue;
			TWorld.SafeCall(component, component, static c => c.FinishGunBirth());
		}
		births.Clear();
	}

	private void FinishGunBirth()
	{
		if (_gunLaunch is not { } launch) return;
		EnsureBody1Built();
		_gunLaunch = null;
		if (OwnedBody is not { } body) return;

		body.SetLinearVelocity(Core.Physics.PhysicsWorld.ToMetersPrecise(launch.Velocity.X, launch.Velocity.Y));
		if (!B("fixed_rotation")) body.SetAngularVelocity(launch.Spin);
		body.ApplyTorque(launch.Torque, true);
		if (Entity.First<VelocityBehaviour>() is { } carried) carried.Velocity = launch.Velocity;
		if (Entity.First<ProjectileBehaviour>() == null)
			foreach (var script in Entity.ComponentsOf("LuaComponent")) {
				int interval = script.I("execute_every_n_frame", 1);
				int due = unchecked((int)(World.Frame + interval));
				if (interval > 0 && script.I("mTimesExecuted") == 0 && script.I("mNextExecutionTime", due) < due)
					script.Set("mNextExecutionTime", due);
			}
	}

	public Box2D.NetStandard.Dynamics.Bodies.Body Body => _body;
	// Native PhysicsAI repurposes uid after creation. The existing body's shape binding remains unchanged.
	private int? _shapeId;
	internal int ShapeId => _shapeId ?? I("uid");
	internal Box2D.NetStandard.Dynamics.Bodies.Body OwnedBody => _body ?? (TypeName == "PhysicsBody2Component"
		? BodyRig.Of(Entity)?.Root : BodyRig.Of(Entity)?.Bodies.GetValueOrDefault(ShapeId));
	internal PhysicsImageShapeBehaviour ImageShape { get; private set; }
	private Box2D.NetStandard.Numerics.Vector2d? _body1LocalPosition;
	/// <summary>Bind the existing largest corpse body, retaining its fixtures, joints and native load-time damping.</summary>
	internal void AdoptBody(Box2D.NetStandard.Dynamics.Bodies.Body body, PhysicsImageShapeBehaviour shape)
	{
		_world = Cells.PhysicsSystem.World; _body = body; _p2Init = true; _shapeId = I("uid");
		ImageShape = shape; shape.Body = body; shape.Pivot = Pivot(shape, shape.Mask.GetLength(0), shape.Mask.GetLength(1), false);
		BridgeAutoClean = B("auto_clean", true);
		body.SetUserData(Entity);
		// CUSTOM_RAGDOLL_ENTITY copies the reused body's local centre into the body local-centre field. Publishing its
		// image origin would displace the attack hitbox from PhysicsAI's steering centre.
		_body1LocalPosition = body.GetLocalCenterPrecise();
		PublishSingleTransform();
	}

	private bool _freedByAi;
	private bool _cleaned;
	private bool _notifyDestroyed;
	internal bool BridgeAutoClean { get; private set; }

	/// <summary>The grid removed this component's watched body. Its destruction message is handled
	/// at the next component update; cleaned bodies do not trigger ExplodeOnDamage.</summary>
	internal void Cleaned(Box2D.NetStandard.Dynamics.Bodies.Body body, bool notifyDestroyed)
	{
		_cleaned = true;
		_notifyDestroyed |= notifyDestroyed;
		if (_body == body) _body = null;
	}
	public override void Set(string field, object value)
	{
		base.Set(field, value);
		if (field == "is_static") _freedByAi = false;
	}

	internal void FreeFromAi()
	{
		// Native free_if_static changes the physical body without rewriting the component's is_static field.
		_freedByAi = true;
		if (OwnedBody is { } body) Cells.PhysicsSystem.World.SetStatic(body, false);
	}

	/// <summary>The single body's image pixels and the image pixel at the body origin (what a blast can eat, <see cref="BodyDamage"/>).</summary>
	public bool[,] Mask { get; private set; }
	public Vector2 ImagePivot { get; private set; }

	internal void PrepareElectricBoxSavedPivot(Vector2 pivot)
	{
		if (!_p2Init && TypeName == "PhysicsBodyComponent") ImagePivot = pivot;
	}
	// Body2's root handle is body-local in physics units; the image pivot remains independent.
	private Box2D.NetStandard.Numerics.Vector2d _body2RootLocal;
	internal Box2D.NetStandard.Numerics.Vector2d? SingleBody2RootLocal =>
		TypeName == "PhysicsBody2Component" && _body != null ? _body2RootLocal : null;

	public void ApplyTorque(float torque) { if (_body != null) _world.ApplyTorque(_body, torque); }

	/// <summary>True when this body is stamped into the matter layer (its cells draw it; the image doesn't).</summary>
	public bool Stamped => _stamp != null;

	public Cells.StaticMatterBody Stamp => _stamp;

	/// <summary>True when Box2D moves this entity.</summary>
	public bool Driven => _body != null || _rig != null;

	/// <summary>
	/// PhysicsApplyForce from a script on a Box2D body (the rig's root, or the single body), with the same density scaling
	/// as <see cref="BodyRig.ApplyForce"/>. False when this entity has no Box2D body.
	/// </summary>
	public bool ApplyForce(float fx, float fy)
	{
		if (_rig != null) {
			_rig.ApplyForce(fx, fy);
			return true;
		}
		if (_rigPassive)
			return BodyRig.Of(Entity) is { } rig && Apply(rig);
		if (_body == null)
			return false;
		float k = Scale();
		_world.ApplyForce(_body, new System.Numerics.Vector2(fx * k, fy * k));
		return true;

		bool Apply(BodyRig r)
		{
			r.ApplyForce(fx, fy);
			return true;
		}
	}

	/// <summary>
	/// A force in Noita's units at a point (Noita px) on this entity's Box2D body, as Box2D ApplyForce with wake: a
	/// leaking tank's spray (<see cref="ParticleEmitterBehaviour"/>, b2_force). Scaled as <see cref="ApplyForce"/>, which
	/// also keeps the turn it gives the same as Noita's. False when this entity has no Box2D body.
	/// </summary>
	public bool ApplyForceAt(float fx, float fy, Vector2 at)
	{
		if (_rig != null) {
			_rig.ApplyForceAt(fx, fy, at);
			return true;
		}
		if (_rigPassive)
			return BodyRig.Of(Entity) is { } rig && ApplyRig(rig);
		if (_body == null)
			return false;
		float k = Scale();
		_world.ApplyForce(_body, new System.Numerics.Vector2(fx * k, fy * k), Core.Physics.PhysicsWorld.ToMeters(at.X, at.Y));
		return true;

		bool ApplyRig(BodyRig r)
		{
			r.ApplyForceAt(fx, fy, at);
			return true;
		}
	}

	/// <summary>The body of an image of a material: its fixtures take the material's friction and restitution.</summary>
	private Box2D.NetStandard.Dynamics.Bodies.Body CreateFrom(Core.Physics.PhysicsWorld pw, bool[,] mask, float ox, float oy,
		Box2D.NetStandard.Dynamics.Bodies.BodyType type, string material, bool circle, Vector2 at)
	{
		var (friction, restitution) = circle ? (0.7f, .3f) : pw.Surface(Cells.Matter.Id(material));
		float materialDensity = BodyRig.DensityOf(Cells.Matter.Id(material)); double density = circle ? 1d : materialDensity > 1 ? (double)materialDensity * Core.Physics.BodyCellRule.DensityScale : materialDensity;
		return pw.CreateBody(mask, ox, oy, at.X, at.Y, Entity.Rotation, type, density: density, friction: friction, restitution: restitution,
			userData: Entity, carries: Cells.BodyContacts.Carries(material), circle: circle);
	}

	private static void SetFixturelessMass(Box2D.NetStandard.Dynamics.Bodies.Body body)
	{
		if (body.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic)
			body.SetMassData(new Box2D.NetStandard.Collision.Shapes.MassData { mass = 1f, I = 0f });
	}

	/// <summary>
	/// Noita's units of force to ours for the single body (<see cref="Core.Physics.BodyCellRule.ForceScale"/>); a body
	/// without fixtures weighs 1 in both Box2D worlds, so it takes the units' ratio alone.
	/// </summary>
	private float Scale() => _body.GetFixtureList() == null
		? Core.Physics.BodyCellRule.PxPerUnit / Core.Physics.PhysicsWorld.PxPerMeter
		: Core.Physics.BodyCellRule.ForceScale(BodyRig.ReferenceDensity, Core.Physics.PhysicsWorld.PxPerMeter);

	/// <summary>
	/// A body component's initial_velocity (px/s), as Noita's body system starts it: only when it is not zero;
	/// randomize_init_velocity scales each axis by 0.35 + 1.3 × a roll in [0, 1]; then the body turns at a speed drawn
	/// evenly from ±its speed in units/s (the mining lamp's (10, 10): vanilla 2026-10-30, 0.56 and 0.82 units/s
	/// across, −0.97 and −1.42 rad/s).
	/// </summary>
	internal static void StartVelocity(NoitaComponent c, Box2D.NetStandard.Dynamics.Bodies.Body body)
	{
		float vx = c.F("initial_velocity.x"), vy = c.F("initial_velocity.y");
		if (body == null || vx == 0 && vy == 0)
			return;
		if (c.B("randomize_init_velocity")) {
			vx *= 0.35f + 1.3f * CastEvents.UnitRandom();
			vy *= 0.35f + 1.3f * CastEvents.UnitRandom();
		}
		body.SetLinearVelocity(new System.Numerics.Vector2(vx, vy) / Core.Physics.PhysicsWorld.PxPerMeter);
		float speed = MathF.Sqrt(vx * vx + vy * vy) / Core.Physics.BodyCellRule.PxPerUnit;
		if (!c.B("fixed_rotation"))
			body.SetAngularVelocity(-speed + 2 * speed * CastEvents.UnitRandom());
	}

	/// <summary>The entity's bodies and joints when it has several; this component drives it, or another one does.</summary>
	private BodyRig _rig;
	private bool _rigPassive;

	/// <summary>A manual_init body is built once PhysicsBody2InitFromComponents says so.</summary>
	public bool ManualReady;

	/// <summary>
	/// Newly added components. Native Body1 is built before the next physics step; Body2 is built by its first
	/// component update after that step (the native pass and the independent box_phase control).
	/// </summary>
	private static readonly List<PhysicsBodyBehaviour> Unbuilt = new();

	internal Vector2 LuaOriginPivot => TypeName == "PhysicsBodyComponent" && _body != null && _body1LocalPosition == null ? ImagePivot : Vector2.Zero;

	private List<PhysicsBodyBehaviour> Pending => World is OwnerSpellWorld owner ? owner.Bodies.Pending : Unbuilt;
	public override void OnAdded() => Pending.Add(this);

	internal void ApplyLuaPosition(float x, float y)
	{
		if (_cleaned) return;
		bool body1 = TypeName == "PhysicsBodyComponent";
		// Native Body1 already exists when Lua returns from EntityLoad. Lite usually builds it at the next physics step.
		if (body1 && Enabled && !_p2Init) {
			EnsureAdded();
			UpdatePhase2();
		}
		if (OwnedBody is not { } body) return;
		PhysicsBodyApi.ApplyPosition(World, body, x, y, LuaOriginPivot);
	}

	/// <summary>Build Body2 and publish the current physical transform before Lua reads it; velocity feedback stays later.</summary>
	internal void PrepareForScripts()
	{
		if (!Enabled || _cleaned) return;
		if (TypeName == "PhysicsBody2Component" && !_p2Init) {
			EnsureAdded();
			UpdatePhase2();
		}
		// moon ray trace reads this frame's integrated position, not the preceding frame's transform.
		if (_rig != null) { _rig.SyncTransform(Entity);CameraBodies.PublishedPosition(Entity); }
		else if (_body != null && (TypeName == "PhysicsBody2Component" || _body.Type() != Box2D.NetStandard.Dynamics.Bodies.BodyType.Static)) {
			PublishSingleTransform();
			CameraBodies.PublishedPosition(Entity);
		}
	}

	private void PublishSingleTransform()
	{
		var at = TypeName == "PhysicsBody2Component" ? _body.GetWorldPointPrecise(_body2RootLocal) :
			_body1LocalPosition is { } local ? _body.GetWorldPointPrecise(local) : _body.GetPositionPrecise();
		var p = Core.Physics.PhysicsWorld.ToPixels(at);
		Entity.X = p.X; Entity.Y = p.Y; Entity.Rotation = _body.GetAngle();
	}

	/// <summary>Deliver the completed step's contacts before the next physics job and component updates.</summary>
	internal static void DispatchContacts(SpellWorld world = null)
	{
		world ??= TWorld.Instance;
		if (world == null) return;
		var phys = world.PhysicsEntities;
		if (phys.Count == 0 || world.LiveCount == 0) {
			world.PrunePhysicsEntitiesIfNeeded();
			return;
		}
		long maxSerial = world.Live[world.LiveCount - 1].LiveSerial;
		var previous = world.UpdatedEntity;
		var scratch = world.PhysicsBodyScratch;
		try {
			// Births append to the live list. Only the later entity phase compacts dead slots.
			for (int i = 0, count = phys.Count; i < count; i++) {
				var e = phys[i];
				if (e.LiveSerial > maxSerial) break;
				if (!e.Alive || e.First<MortalBehaviour>() is not { Dead: false } ||
					e.First("PhysicsBodyCollisionDamageComponent") == null) continue;
				scratch.Clear();
				foreach (var body in e.ComponentsOf<PhysicsBodyBehaviour>())
					scratch.Add(body);
				if (scratch.Count == 0) continue;
				world.UpdatedEntity = e;
				for (int bi = 0; bi < scratch.Count; bi++) {
					if (!e.Alive) break;
					var body = scratch[bi];
					if (body.Entity == e) TWorld.SafeCall(body, body, static b => b.DispatchContact());
				}
			}
		}
		finally {
			scratch.Clear();
			world.UpdatedEntity = previous;
			world.PrunePhysicsEntitiesIfNeeded();
		}
	}

	private void DispatchContact()
	{
		if (!Enabled || _rigPassive || _cleaned) return;
		var body = _rig?.Root ?? _body;
		if (body == null || body.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static) return;
		MortalBehaviour.Impact(Entity, 0, _world.ContactSpeed(body), Cells.BodyCells.IsInGrid(body));
	}

	/// <summary>Builds pending bodies; the pre-step call leaves Body2 to its component update. Explicit builds include both.</summary>
	internal static void BuildNew(bool beforeStep = false, List<PhysicsBodyBehaviour> pending = null)
	{
		pending ??= Unbuilt;
		if (pending.Count == 0)
			return;
		PhysicsBodyBehaviour[] added = pending.ToArray();
		pending.Clear();
		foreach (PhysicsBodyBehaviour c in added)
			if (!c._p2Init && c.Enabled && c.Entity is { Alive: true } &&
				(!beforeStep || c.TypeName != "PhysicsBody2Component" && !c._gunLaunch.HasValue))
				TWorld.SafeCall(c, c, static b => b.UpdatePhase2());
	}

	/// <summary>
	/// Where an image shape's pivot is (the image pixel at the body origin). Lua's PhysicsAddBodyImage places the image
	/// relative to the entity: offset_x/y is its top-left, or its centre when centered. PhysicsBodyComponent gives the
	/// pivot pixel itself, and centered means the image's centre. PhysicsBody2Component images are placed by
	/// <see cref="Body2TopLeft"/>.
	/// </summary>
	public static Vector2 Pivot(NoitaComponent shape, int w, int h, bool placed)
	{
		Vector2 centre = !shape.B("centered") ? Vector2.Zero : placed ? new Vector2((w + 1) / 2, (h + 1) / 2) : new Vector2(w / 2f, h / 2f);
		if (placed)
			return centre - new Vector2(shape.F("offset_x"), shape.F("offset_y"));
		return shape.B("centered") ? centre : new Vector2(shape.F("offset_x"), shape.F("offset_y"));
	}

	/// <summary>Body1 image origin is truncated toward zero; circles add half a pixel.</summary>
	public static Vector2 Body1Position(Vector2 entity, Vector2 pivot, bool circle) =>
		new Vector2((int)(entity.X - pivot.X), (int)(entity.Y - pivot.Y)) + pivot + (circle ? new Vector2(0.5f) : Vector2.Zero);

	/// <summary>
	/// Where Noita's PhysicsBody2Component puts a shape's image (vanilla 2026-10-30, 67 of the 68 unjointed Body2
	/// entities at frame 1): its top-left at the entity less init_offset plus the shape's offset, where a centred
	/// image's offset is minus its centre rounded up and the XML offset_x/y is not used. The cells go in at whole
	/// pixels, cut towards zero (a value below 0 is lowered by 1 first, and on an axis where the entity is below 0
	/// init_offset is 1 more); an is_circle image keeps the exact place.
	/// </summary>
	public static Vector2 Body2TopLeft(NoitaComponent body2, NoitaComponent shape, int w, int h, float x, float y)
	{
		bool centred = shape.B("centered"), circle = shape.B("is_circle");
		return new Vector2(Axis(x, body2.F("init_offset_x"), centred ? -((w + 1) / 2) : shape.F("offset_x")),
			Axis(y, body2.F("init_offset_y"), centred ? -((h + 1) / 2) : shape.F("offset_y")));

		float Axis(float at, float init, float offset)
		{
			float v = offset + at - (init + (at < 0 ? 1 : 0));
			return circle ? v : (int)(v < 0 ? v - 1 : v);
		}
	}

	/// <summary>The point of a PhysicsBody2Component's is_root image the entity follows: root_offset from the image's top-left, plus a centred image's centre.</summary>
	public static Vector2 Body2Anchor(NoitaComponent body2, NoitaComponent shape, int w, int h) =>
		new Vector2(body2.F("root_offset_x"), body2.F("root_offset_y")) + (shape.B("centered") ? new Vector2((w + 1) / 2, (h + 1) / 2) : Vector2.Zero);

	private static readonly System.Collections.Generic.Dictionary<string, bool[,]> Masks = new();

	public static bool[,] MaskOf(string file)
	{
		lock (Masks) {
			if (Masks.TryGetValue(file ?? "", out bool[,] m))
				return m;
			var img = string.IsNullOrEmpty(file) ? null : NoitaRuntime.Image(file);
			if (img != null) {
				int width = img.Width, height = img.Height;
				byte[] rgba = img.Rgba;
				m = new bool[width, height];
				for (int y = 0; y < height; y++) {
					int alpha = y * width * 4 + 3;
					for (int x = 0; x < width; x++, alpha += 4)
						m[x, y] = rgba[alpha] != 0;
				}
				Core.Physics.BodyOutline.SetRgbaValues(m, rgba);
			}
			return Masks[file ?? ""] = m;
		}
	}

	internal void EnsureBody1Built() => EnsureBody1Built(fromLuaLoad: false);

	internal void EnsureBody1Built(bool fromLuaLoad)
	{
		if (TypeName != "PhysicsBodyComponent" || _p2Init || !Enabled || _cleaned) return;
		EnsureAdded();
		UpdatePhase2(fromLuaLoad);
	}

	private bool UpdatePhase2(bool fromLuaLoad = false)
	{
		if (Cells.PhysicsSystem.World is not { } pw)
			return false;
		var vel = Entity.First<VelocityBehaviour>();
		if (_stamp != null && !B("is_static")) {
			_stamp.Remove();
			_stamp = null;
			_p2Init = false;
		}
		if (!_p2Init) {
			if (B("manual_init") && !ManualReady)
				return true;
			_shapeId ??= I("uid");
			_p2Init = true;
			BridgeAutoClean = B("auto_clean", true);
			// a stashed or saved entity: its images keep the pixels they had (BodyKeep)
			var kept = BodyKeep.Apply(Entity);
			var stashPose = StashPose;
			StashPose = null;
			if (stashPose is { } known) Entity.Rotation = known.Angle;
			bool transfer = kept?.GetBool("complete") == true;
			if (BodyRig.Wanted(Entity)) {
				// several bodies held by joints: the first body component builds and drives them all
				BodyRig rig = BodyRig.For(Entity);
				if (rig.Built)
					_rigPassive = true;
				else {
					rig.Build(pw, Entity, transfer);
					if (kept != null)
						BodyKeep.Built(rig, Entity, kept);
					_rig = rig;
					_world = pw;
					// Noita kills the entity once its bodies exist; they stay in the world without it
					if (!transfer && B("kill_entity_after_initialized"))
						BodyDamage.Die(Entity);
				}
				return true;
			}
			// a PhysicsBodyComponent takes the shapes whose body_id is its uid; with shapes for other ids only, Noita makes
			// no body and the entity stays where it is put: a bed whose image says body 1 under a body of uid 0, a campfire
			// the other way round (vanilla 2026-10-30: no body on either)
			bool byUid = TypeName == "PhysicsBodyComponent";
			NoitaComponent shape = byUid ? Entity.Components.FirstOrDefault(c => c.TypeName == "PhysicsImageShapeComponent" && c.I("body_id") == ShapeId) : Entity.First("PhysicsImageShapeComponent");
			ImageShape = shape as PhysicsImageShapeBehaviour;
			if (byUid && shape == null && Entity.First("PhysicsImageShapeComponent") != null && !Entity.Components.Any(c => c.TypeName == "PhysicsShapeComponent" && c.I("body_id") == ShapeId))
				return true;
			string file = shape?.S("image_file");
			bool[,] mask = (shape as PhysicsImageShapeBehaviour)?.Mask ?? MaskOf(file);
			float ox = 0, oy = 0;
			Vector2 bodyAt = new(Entity.X, Entity.Y);
			Box2D.NetStandard.Numerics.Vector2d? restoredOrigin = null;
			if (mask != null && TypeName == "PhysicsBody2Component") {
				// The physical origin is the image's top-left, rotated about the loading entity as in BodyRig.
				Vector2 tl = Body2TopLeft(this, shape, mask.GetLength(0), mask.GetLength(1), Entity.X, Entity.Y);
				Vector2 offset = tl - bodyAt;
				float c = MathF.Cos(Entity.Rotation), s = MathF.Sin(Entity.Rotation);
				bodyAt += new Vector2(c * offset.X - s * offset.Y, s * offset.X + c * offset.Y);
			}
			else if (mask != null) {
				Vector2 pivot = Pivot(shape, mask.GetLength(0), mask.GetLength(1), false);
				ox = pivot.X;
				oy = pivot.Y;
				if (kept == null && B("update_entity_transform", true)) {
					Vector2 at = Body1Position(new Vector2(Entity.X, Entity.Y), pivot, BodyRig.IsCircle(shape));
					CameraBodies.PositionBody1ForBuild(Entity, at.X, at.Y);
				}
				bodyAt = new(Entity.X, Entity.Y);
			}
			if (TypeName == "PhysicsBody2Component" && kept?.ContainsKey("singleBody2") == true) {
				var root = kept.GetCompound("singleBody2");
				_body2RootLocal = new(root.GetDouble("rootX"), root.GetDouble("rootY"));
				if (!root.ContainsKey("rootX") || !root.ContainsKey("rootY") || !double.IsFinite(_body2RootLocal.X) || !double.IsFinite(_body2RootLocal.Y))
					throw new System.IO.InvalidDataException("single Body2 root handle");
				double c = Math.Cos(Entity.Rotation), s = Math.Sin(Entity.Rotation);
				var rotated = new Box2D.NetStandard.Numerics.Vector2d(c * _body2RootLocal.X - s * _body2RootLocal.Y,
					s * _body2RootLocal.X + c * _body2RootLocal.Y);
				restoredOrigin = stashPose?.Position ?? Core.Physics.PhysicsWorld.ToMetersPrecise(Entity.X, Entity.Y) - rotated;
				var pixels = Core.Physics.PhysicsWorld.ToPixelsPrecise(restoredOrigin.Value);
				bodyAt = new((float)pixels.X, (float)pixels.Y);
			}
			if (transfer) { ox = ImagePivot.X; oy = ImagePivot.Y; }
			var type = B("is_static") ? Box2D.NetStandard.Dynamics.Bodies.BodyType.Static
				: B("is_kinematic") ? Box2D.NetStandard.Dynamics.Bodies.BodyType.Kinematic
				: Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic;
			_world = pw;
			Mask = mask;
			ImagePivot = new Vector2(ox, oy);
			NoitaComponent primitive = Entity.First("PhysicsShapeComponent");
			bool carriesPrimitive = primitive != null && Cells.BodyContacts.Carries(primitive.S("material")) &&
				Entity is not NpcProxy and not PlayerProxy;
			_body = mask != null
				? CreateFrom(pw, mask, ox, oy, type, shape.S("material"), BodyRig.IsCircle(shape), bodyAt)
				: primitive == null ? pw.CreateEmpty(Entity.X, Entity.Y, Entity.Rotation, type, Entity)
				: !primitive.B("is_circle") && primitive.B("is_box", true) && !primitive.B("is_capsule") && !primitive.B("is_based_on_sprite")
				? pw.CreateBox(primitive.F("radius_x", 1), primitive.F("radius_y", 1), Entity.X, Entity.Y, Entity.Rotation, type,
					density: Core.Physics.BodyCellRule.FixtureDensity(primitive.F("density", .75f)), friction: primitive.F("friction", .75f), restitution: primitive.F("restitution", .1f), userData: Entity, carries: carriesPrimitive)
				: pw.CreateCircle(primitive.F("radius_x", 3), Entity.X, Entity.Y, type,
					density: Core.Physics.BodyCellRule.FixtureDensity(primitive.F("density", .75f)), friction: primitive.F("friction", .75f), restitution: primitive.F("restitution", 0.1f), userData: Entity, carries: carriesPrimitive);
			if (TypeName == "PhysicsBody2Component") {
				if (restoredOrigin is { } origin) _body.SetTransform(origin, Entity.Rotation);
				else if (mask != null && shape.B("is_root")) {
					Vector2 root = Body2Anchor(this, shape, mask.GetLength(0), mask.GetLength(1));
					_body2RootLocal = Core.Physics.PhysicsWorld.ImageToMeters(root.X, root.Y);
				}
				else _body2RootLocal = _body.GetLocalPointPrecise(Core.Physics.PhysicsWorld.ToMetersPrecise(Entity.X, Entity.Y));
				if (restoredOrigin == null) _body2RootLocal = new((float)_body2RootLocal.X, (float)_body2RootLocal.Y); // native Body2 root handle
			}
			NormalBodyVisual.Register(_body, Entity);
			if (shape != null) Cells.BodyCells.ObserveMaterial(_body,
				shape is PhysicsImageShapeBehaviour imageShape ? imageShape.BridgeMaterial : Cells.Matter.Id(shape.S("material")));
			if (B("force_add_update_areas", TypeName == "PhysicsBody2Component"))
				pw.ForceUpdateAreas(_body);
			_body.SetFixedRotation(B("fixed_rotation"));
			// SetFixedRotation resets mass. Apply Noita's unit mass for empty dynamic bodies afterwards.
			if (mask == null && primitive == null)
				SetFixturelessMass(_body);
			// The native pass creates image circles with BodyDef's default gravity 1; only polygon images take material
			// gravity. Without image shapes gravity_scale_if_has_no_image_shapes applies (the suns' 0 keeps them where they
			// are).
			_body.SetGravityScale(shape != null ? BodyRig.ImageGravityScale(shape) : F("gravity_scale_if_has_no_image_shapes", 1));
			_body.SetBullet(B("is_bullet"));
			if (mask == null && primitive != null) {
				// The native pass sets primitive FixtureDef.filter categoryBits=8, maskBits=13 directly.
				for (var fixture = _body.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
					var filter = fixture.FilterData;
					filter.categoryBits = 8; filter.maskBits = 13; filter.groupIndex = 0;
					fixture.FilterData = filter;
				}
			}
			else BodyRig.SetCollisionFilter(_body, shape?.S("material"), this);
			_body.SetLinearDampling(F("linear_damping"));
			_body.SetAngularDamping(F("angular_damping", 0.1f));
			Vector2 v = ItemThrowVelocity ?? vel?.Velocity ?? Vector2.Zero;
			// thrown by a wand: at least the phase-1 throw speed, at most PhysicsThrowableComponent.max_throw_speed (rocks
			// just drop in front of the caster, bombs and boxes fly), spinning by its torque range
			NoitaComponent throwable = Entity.First("PhysicsThrowableComponent");
			float coeff = throwable?.F("throw_force_coeff", 1) ?? 1;
			bool thrown = Entity.First<ProjectileBehaviour>() is { Initialized: true } && v != Vector2.Zero;
			if (thrown && ItemThrowVelocity == null) {
				float speed = Math.Max(v.Length(), 300f * coeff);
				if (throwable != null)
					speed = Math.Min(speed, throwable.F("max_throw_speed", 180));
				v = Vector2.Normalize(v) * speed;
			}
			_body.SetLinearVelocity(new System.Numerics.Vector2(v.X, v.Y) / Core.Physics.PhysicsWorld.PxPerMeter);
			// a throw spins it by its torque range; a projectile's body merely loaded spins up to 2 rad/s either way
			// (bombs and eggs loaded in the air spin within roughly ±1.93 rad/s; other bodies start still)
			float spin = 0;
			if (!transfer && !_gunLaunch.HasValue) {
				if (thrown)
					spin = throwable == null ? R.Float(-6, 6) : R.Float(throwable.F("min_torque", 0.5f), throwable.F("max_torque", 8)) * (R.Bool() ? 1 : -1);
				else if (fromLuaLoad && mask != null && vel != null && Entity.First<ProjectileBehaviour>() != null &&
					World is SpellWorld runtime)
					// The native pass advances the shared stream before the native pass gives the image body its initial spin.
					spin = runtime.RollEngineUnit() * 4f - 2f;
				else if (Entity.First("ProjectileComponent", includeDisabled: true) != null && _body.GetFixtureList() != null)
					spin = R.Float(-2, 2);
			}
			_body.SetAngularVelocity(B("fixed_rotation") ? 0 : spin);
			if (!transfer) StartVelocity(this, _body);
			if (kept != null) BodyKeep.Built(_body, kept, restorePosition: stashPose == null);
			if (TypeName == "PhysicsBody2Component") PublishSingleTransform();
			// Noita kills the entity once its body exists (furniture, bones, statues from base_item_physics2): the body
			// stays in the world without it (vanilla 2026-10-30: dead the frame after it was loaded)
			if (!transfer && B("kill_entity_after_initialized"))
				BodyDamage.Die(Entity);
			return true;
		}
		if (_rigPassive) {
			LiftOutOfGround();
			return true;
		}
		if (_rig != null) {
			_rig.Sync(Entity, vel);
			LiftOutOfGround();
			return true;
		}
		if (_stamp != null) {
			if (Main.GameUpdateCount % 10 == 0)
				_stamp.Tick();
			return true;
		}
		if (_body == null)
			return false;
		bool shouldBeStatic = B("is_static") && !_freedByAi;
		if ((_body.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static) != shouldBeStatic && !B("is_kinematic"))
			_world.SetStatic(_body, shouldBeStatic);
		if (_body.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static) {
			if (TypeName == "PhysicsBody2Component") PublishSingleTransform();
			else {
				// a static Body1 follows the entity before the ground-escape correction.
				_body.SetTransform(Core.Physics.PhysicsWorld.ToMetersPrecise(Entity.X, Entity.Y), Entity.Rotation);
			}
			LiftOutOfGround();
			return true;
		}
		System.Numerics.Vector2 bv = _body.GetLinearVelocity() * Core.Physics.PhysicsWorld.PxPerMeter;
		Vector2 prevPos = new(Entity.X, Entity.Y);
		Vector2 prevVel = vel?.Velocity ?? Vector2.Zero;
		PublishSingleTransform();
		LiftOutOfGround();
		var now = new Vector2(bv.X, bv.Y);
		if (vel != null)
			vel.Velocity = now;
		if (Entity.HasTag("tablet") && Core.Multiplayer.Authority.Write() &&
			(_body.IsAwake() || prevVel.LengthSquared() >= 225f) &&
			MathF.Max(now.LengthSquared(), prevVel.LengthSquared()) >= 225f)
			CutTabletTiles(prevPos);
		return true;
	}

	public override void OnEntityDeath()
	{
		if (_body != null && Entity.First<NecromancyCorpseBehaviour>(includeDisabled: true)?.LeaveBody(_body, ImageShape) == true)
			_body = null;
		DestroyBody();
	}

	internal bool RetireSingleBody(Box2D.NetStandard.Dynamics.Bodies.Body body)
	{
		if (body == null || _body != body || _rig != null || ImageShape is not { } shape ||
			(shape.Body != null && shape.Body != body) || !Cells.BodyCells.RetireUnstampedBody(body)) return false;
		shape.Body = null;
		shape.Enabled = false;
		Enabled = false;
		DestroyBody();
		return true;
	}

	private void DestroyBody()
	{
		_rig?.Destroy();
		_rig = null;
		if (_body != null) {
			_world.Destroy(_body);
			_body = null;
		}
		_stamp?.Remove();
		_stamp = null;
	}

	public override void OnUnloaded() => DestroyBody(); // Unloading temporary summons also removes their child corpse bodies.

	/// <summary>
	/// A script adds a body to an entity whose one body is built (PhysicsAddBodyImage on a chain torch, Noita adding a
	/// body to its physics entity): the body gives way to a rig of all of them, built where the entity is now at its next
	/// update, which takes the joints the script adds meanwhile.
	/// </summary>
	public void BecomeRig()
	{
		if (_body == null || _rig != null)
			return;
		_world.Destroy(_body);
		_body = null;
		_p2Init = false;
		Pending.Add(this);
	}

	private float Radius
	{
		get {
			NoitaComponent shape = Entity.First("PhysicsImageShapeComponent");
			var img = shape == null ? null : NoitaRuntime.Image(shape.S("image_file"));
			return img == null ? 3f : Math.Max(1.5f, Math.Min(img.Width, img.Height) / 2f);
		}
	}

	public override void Update()
	{
		if (_cleaned) {
			if (_notifyDestroyed) {
				_notifyDestroyed = false;
				foreach (var script in Entity.ComponentsOf("LuaComponent").OfType<LuaScriptComponent>().ToArray())
					script.PhysicsBodyModified(destroyed: true);
			}
			if (B(TypeName == "PhysicsBody2Component" ? "kill_entity_if_body_destroyed" : "kills_entity", true)) {
				if (TypeName == "PhysicsBody2Component" && World is TWorld world) BodyKeep.ReleaseUnwatched(world, Entity);
				World.Kill(Entity);
			}
			else {
				// Another Body1 may still drive this rig after its watched part has gone.
				if (_rig != null && Entity.Components.OfType<PhysicsBodyBehaviour>().FirstOrDefault(c => c != this && !c._cleaned) is { } next) {
					next._rig = _rig; next._rigPassive = false;
				}
				_rig = null;
				World.RemoveComponent(this);
			}
			return;
		}
		if (UpdatePhase2()) {
			if (Entity.Host is Content.Creatures.PhysicsCreature hostedBoss && (hostedBoss.NPC.boss || hostedBoss.IsKolmi))
				hostedBoss.ClampToPlayableBounds();
			CameraBodies.PublishedPosition(Entity);
			ApplyBuoyancy();
			return;
		}
		var vel = Entity.First<VelocityBehaviour>();
		if (vel == null)
			return;
		Vector2 v = vel.Velocity;
		if (!_init) {
			_init = true;
			float coeff = Entity.First("PhysicsThrowableComponent")?.F("throw_force_coeff", 1) ?? 1;
			if (ItemThrowVelocity is { } itemThrow)
				v = itemThrow;
			else if (Entity.First<ProjectileBehaviour>() is { Initialized: true } && v != Vector2.Zero)
				v = Vector2.Normalize(v) * Math.Max(v.Length(), 300f * coeff);
			_angVel = R.Float(-6, 6);
		}
		v.Y += vel.F("gravity_y", 400) * NoitaScale.Dt;
		v *= Math.Max(0, 1f - F("linear_damping") * NoitaScale.Dt);
		Vector2 from = NoitaScale.ToWorld(Entity), to = from + NoitaScale.VelToWorld(v);
		float rad = Radius * NoitaScale.Px;
		Vector2 dir = to - from;
		Vector2 probeEnd = dir == Vector2.Zero ? to : to + Vector2.Normalize(dir) * rad;
		if (TileRay.Cast(from, probeEnd, out Vector2 hit, out Vector2 normal, out _)) {
			to = hit - (dir == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(dir) * rad) + normal;
			float vn = Vector2.Dot(v, normal);
			MortalBehaviour.Impact(Entity, Math.Abs(vn));
			Vector2 tangent = v - vn * normal;
			v = tangent * 0.75f - vn * normal * 0.3f;
			_angVel = (normal.Y < 0 ? 1 : -1) * tangent.X / Math.Max(1f, Radius);
			if (v.LengthSquared() < 25)
				v = Vector2.Zero;
		}
		else if (TileRay.SolidAt(from + new Vector2(0, rad + 2)) && Math.Abs(v.Y) < 5) {
			v.Y = 0;
			v.X *= 0.96f;
			_angVel = v.X / Math.Max(1f, Radius);
		}
		Entity.X = to.X / NoitaScale.Px;
		Entity.Y = to.Y / NoitaScale.Px;
		if (!B("fixed_rotation"))
			Entity.Rotation += _angVel * NoitaScale.Dt;
		vel.Velocity = v;
	}

	private void ApplyBuoyancy()
	{
		var body = TypeName == "PhysicsBody2Component" ? _rig?.Root ?? _body : OwnedBody;
		float coefficient = F("buoyancy", .7f);
		if (!(coefficient > 0) || body == null || !body.IsAwake() || body.Type() != Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic ||
			Cells.MatterSystem.World is not { Rules: { } rules } cells || Cells.PhysicsSystem.World is not { } physics ||
			!Core.Physics.BodyCellRule.EnvironmentForcesAllowed(World.Frame)) return;
		int x = (int)Entity.X, y = (int)Entity.Y + 8;
		if (Cells.BodyCells.TryCell(x, y, out _, out _)) return;
		ushort material = cells.MaterialAt(x, y);
		if (material == 0 || !rules.LiquidCell[material] || rules.Sand[material]) return;
		var velocity = body.GetLinearVelocity(); var gravity = physics.B2.GetGravity();
		var force = Core.Physics.BodyCellRule.BuoyancyForce(coefficient, body.GetMass(), velocity.X, velocity.Y,
			gravity.X, gravity.Y, body.GetGravityScale());
		// Native does not wake a sleeping body. Normal XML bridges retain INT_MIN; the host has no telekinesis pass.
		body.ApplyForceToCenter(new System.Numerics.Vector2(force.x, force.y), false);
	}

	private void CutTabletTiles(Vector2 prevPos)
	{
		var lo = new System.Numerics.Vector2(float.PositiveInfinity);
		var hi = new System.Numerics.Vector2(float.NegativeInfinity);
		for (var fixture = _body.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
			var bounds = fixture.GetAABB(0);
			lo = System.Numerics.Vector2.Min(lo, bounds.LowerBound);
			hi = System.Numerics.Vector2.Max(hi, bounds.UpperBound);
		}
		if (!float.IsFinite(lo.X) || !float.IsFinite(hi.X)) return;
		float toWorld = Core.Physics.PhysicsWorld.PxPerMeter * NoitaScale.Px;
		float dx = (prevPos.X - Entity.X) * NoitaScale.Px;
		float dy = (prevPos.Y - Entity.Y) * NoitaScale.Px;
		// Include the swept path plus a 1-Noita-px contact margin so solid cuttable tiles (e.g. Rolling Cactus) trigger on impact.
		float margin = NoitaScale.Px;
		float left = MathF.Min(lo.X * toWorld, lo.X * toWorld + dx) - margin;
		float top = MathF.Min(lo.Y * toWorld, lo.Y * toWorld + dy) - margin;
		float right = MathF.Max(hi.X * toWorld, hi.X * toWorld + dx) + margin;
		float bottom = MathF.Max(hi.Y * toWorld, hi.Y * toWorld + dy) + margin;
		NativeSpellTileCuts.CutRegion(Entity, new Rectangle((int)MathF.Floor(left), (int)MathF.Floor(top),
			Math.Max(1, (int)MathF.Ceiling(right - left)), Math.Max(1, (int)MathF.Ceiling(bottom - top))));
	}

	private void LiftOutOfGround()
	{
		// Body1 and Body2: entity origin inside non-body terrain.
		var body = TypeName == "PhysicsBody2Component" ? _rig?.Root ?? _body : OwnedBody;
		if (!B("hax_fix_going_through_ground") || body == null ||
			Cells.MatterSystem.World is not { } cells || Cells.PhysicsSystem.World is not { } physics) return;
		int x = (int)Entity.X, y = (int)Entity.Y;
		if (Cells.BodyCells.TryCell(x, y, out _, out _)) return;
		var chunk = cells.GetChunk(x >> Core.Cells.CellChunk.Bits, y >> Core.Cells.CellChunk.Bits);
		if (chunk == null) return;
		byte terrain = physics.TerrainValue(chunk, x & Core.Cells.CellChunk.Mask, y & Core.Cells.CellChunk.Mask);
		if (terrain != 1 && !(B("hax_fix_going_through_sand") && terrain != 0)) return;
		var lo = new System.Numerics.Vector2(float.PositiveInfinity);
		var hi = new System.Numerics.Vector2(float.NegativeInfinity);
		for (var fixture = body.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
			// The native pass unions each fixture's first proxy AABB, including its current sweep.
			var bounds = fixture.GetAABB(0);
			lo = System.Numerics.Vector2.Min(lo, bounds.LowerBound);
			hi = System.Numerics.Vector2.Max(hi, bounds.UpperBound);
		}
		float lift = Math.Max(3 / Core.Physics.PhysicsWorld.PxPerMeter, Math.Max(hi.X - lo.X, hi.Y - lo.Y));
		if (!float.IsFinite(lift)) return;
		// Preserve both velocities and the entity's already-published transform until the next update.
		body.SetTransform(body.GetPosition() - new System.Numerics.Vector2(0, lift), body.GetAngle());
	}
}

/// <summary>PhysicsImageShapeComponent: the visual (and collision shape) of a physics body.</summary>
public sealed partial class PhysicsImageShapeBehaviour() : NoitaComponent("PhysicsImageShapeComponent"), IEntityDrawable
{
	public bool Glow => false;

	/// <summary>The body this image is part of when the entity is a <see cref="BodyRig"/>, and the image pixel at its origin.</summary>
	public Box2D.NetStandard.Dynamics.Bodies.Body Body;
	public Vector2 Pivot;

	/// <summary>Made by PhysicsAddBodyImage (offsets are the image's top-left relative to the entity).</summary>
	public bool LuaAdded;

	/// <summary>
	/// The image's pixels still on the body once a blast took some (<see cref="BodyDamage"/>), and its picture made from
	/// them; null while it is whole.
	/// </summary>
	public bool[,] Live { get; private set; }
	public RuntimeImage LiveImage { get; private set; }

	/// <summary>The pixels the body has of this image now.</summary>
	public bool[,] Mask => Live ?? PhysicsBodyBehaviour.MaskOf(S("image_file"));

	/// <summary>The body keeps only these pixels of the image: its picture is made again from them.</summary>
	public void Keep(bool[,] pixels)
	{
		bool[,] before = Mask;
		Live = pixels;
		var body = Body ?? Entity?.Components.OfType<PhysicsBodyBehaviour>().FirstOrDefault(b => b.ImageShape == this)?.Body;
		Cells.BodyCells.ImageChanged(body, this, before, pixels);
		Redraw();
	}

	/// <summary>
	/// Pixels with lost cell HP, from explosions or crack walkers. Crack colour is stored separately.
	/// </summary>
	public bool[,] DamagedPixels { get; private set; }
	private Dictionary<int, int> _pixelDamage;
	internal int HpLost(int x, int y) => _pixelDamage?.GetValueOrDefault(y * Mask.GetLength(0) + x) ?? 0;
	/// <summary>Pixels whose colour is no longer the image's: cracked, stained or scorched (index iy × mask width + ix).</summary>
	private Dictionary<int, uint> _colour;
	internal bool HasRecolouredPixels => _colour is { Count: > 0 };

	/// <summary>A crack walker cracks the image's pixel (ix, iy): its colour goes 60 % of the way to white, alpha too.</summary>
	public void Crack(int ix, int iy, int width, int height)
	{
		LoseHp(ix, iy, 1);
		Recolour(ix, iy, (_, c) => Core.Physics.BodyPixels.CrackColour(c));
	}

	internal void LoseHp(int x, int y, int amount)
	{
		if (amount <= 0) return;
		int width = Mask.GetLength(0);
		DamagedPixels ??= new bool[width, Mask.GetLength(1)];
		(_pixelDamage ??= new())[y * width + x] = HpLost(x, y) + amount;
		DamagedPixels[x, y] = true;
	}

	/// <summary>The colour of the image's pixel (ix, iy) now: the image's own, or as cracks, stains and scorch left it.</summary>
	public uint ShownColour(int ix, int iy) =>
		_colour != null && _colour.TryGetValue(iy * Mask.GetLength(0) + ix, out uint c) ? c : MadeColour(ix, iy);

	/// <summary>
	/// Gives the pixel (ix, iy) the colour <paramref name="next"/> makes of (its image colour, its colour now), as a body cell
	/// takes a stain or scorch in Noita's grid; true when it changed (the picture is made again by <see cref="Redraw"/>).
	/// </summary>
	public bool Recolour(int ix, int iy, Func<uint, uint, uint> next)
	{
		uint made = MadeColour(ix, iy), shown = ShownColour(ix, iy), now = next(made, shown);
		if (now == shown)
			return false;
		int k = iy * Mask.GetLength(0) + ix;
		if (now == made)
			_colour?.Remove(k);
		else
			(_colour ??= new Dictionary<int, uint>())[k] = now;
		return true;
	}

	private uint ColourAt(int ix, int iy)
	{
		string file = S("image_file");
		var img = file.StartsWith("box:", StringComparison.Ordinal) ? BodyRig.BoxImage(file, Mask) : NoitaRuntime.Image(file);
		if (img == null || ix >= img.Width || iy >= img.Height)
			return 0xFFFFFFFF;
		int o = (iy * img.Width + ix) * 4;
		return new Color(img.Rgba[o], img.Rgba[o + 1], img.Rgba[o + 2], img.Rgba[o + 3]).PackedValue;
	}

	/// <summary>The picture made again from the pixels the body has and their colours now.</summary>
	public void Redraw()
	{
		_paletteReplica?.Dispose(); _paletteReplica = null;
		LiveImage?.Dispose();
		LiveImage = null;
		bool[,] pixels = Mask;
		string file = S("image_file");
		// a box's cut edges take its material's edge colours, as Noita works them out again when a body loses cells
		var img = file.StartsWith("box:", StringComparison.Ordinal) ? BodyRig.BoxImage(file, pixels) : NoitaRuntime.Image(file);
		if (img == null || pixels == null)
			return;
		var rgba = new uint[img.Width * img.Height];
		LiveImage = new RuntimeImage(img.Width, img.Height, rgba, BuildImageSurface(img, pixels, rgba));
		RememberNormalSource();
	}

	public override void OnEntityDeath()
	{
		_paletteReplica?.Dispose(); _paletteReplica = null;
		LiveImage?.Dispose();
		LiveImage = null;
	}

	public override void OnUnloaded() => OnEntityDeath();

	public void Draw(IDrawTarget target, float intensity)
	{
		PhysicsBodyBehaviour owner = null;
		// In the physical world an image is visible only after a body actually binds it. Body1 ignores additional
		// matching images; an unbound image must not borrow another body's pose or appear before manual initialization.
		if (Body == null) {
			bool hasOwner = false;
			foreach (var component in Entity.Components)
				if (component is PhysicsBodyBehaviour candidate) {
					hasOwner = true;
					if (candidate.ImageShape == this && (candidate.Body != null || candidate.Stamped)) { owner = candidate; break; }
				}
			if (Cells.PhysicsSystem.World != null && hasOwner && owner == null) return;
			owner ??= Entity.First<PhysicsBodyBehaviour>();
		}
		string file = S("image_file");
		var img = NoitaRuntime.Image(file);
		if (img == null)
			return;
		var stamp = Body == null ? Entity.First<PhysicsBodyBehaviour>()?.Stamp : null;
		bool tablet = LiteItemAcquisition.IsTablet(Entity.FilePath);
		// Intact tablets can name their installed picture in the first entity packet. Changed pixels still use
		// the body image channel. This avoids waiting for a separate image transfer just to show the throw.
		bool tabletAsset = tablet && Live == null && _colour == null && !NormalMapped && !FirePixels.HasBurning;
		if (!tabletAsset) EnsureNormalImage();
		Texture2D tex = null;
		if ((tabletAsset || LiveImage == null || stamp != null) && !target.Remote)
			tex = NoitaRuntime.Texture1x(file) is { IsLoaded: true } asset ? asset.Value : null;
		if (tex == null && !target.Remote && (tabletAsset || LiveImage == null))
			return;
		Color tint = Color.White * intensity;
		var scale = new Vector2(NoitaScale.Px);
		if (Body != null) {
			// one of several bodies: drawn where its own body is
			System.Numerics.Vector2 bp = Core.Physics.PhysicsWorld.ToPixels(Body.GetPositionPrecise());
			bool solid = CarriesCharacters;
			if (!tabletAsset && LiveImage != null)
				DrawImage(target, NoitaScale.ToWorld(bp.X, bp.Y), Body.GetAngle(), Pivot, scale, tint, solid, Body);
			else
				target.Image(file, tex, null, NoitaScale.ToWorld(bp.X, bp.Y), Body.GetAngle(), Pivot, scale, SpriteEffects.None, tint, true, solid: solid);
			return;
		}
		if (stamp != null) {
			// stamped into the matter layer: draw the pixels whose cells are still there (broken parts are gone); remote
			// clients see the stamp's cells
			if (target.Remote)
				return;
			foreach (var (x, y, ix, iy) in stamp.IntactPixels())
				target.Image(file, tex, new Rectangle(ix, iy, 1, 1), new Vector2(x * NoitaScale.Px, y * NoitaScale.Px), 0, Vector2.Zero, scale,
					SpriteEffects.None, tint, true);
			return;
		}
		bool body2 = owner?.TypeName == "PhysicsBody2Component";
		// built: the pivot the body was made with; else where it will be
		Vector2 origin = owner?.Body != null && owner.Mask != null ? owner.ImagePivot
			: body2 ? new Vector2(Entity.X, Entity.Y) - PhysicsBodyBehaviour.Body2TopLeft(owner, this, img.Width, img.Height, Entity.X, Entity.Y)
			: PhysicsBodyBehaviour.Pivot(this, img.Width, img.Height, false);
		// Remote players use the same material eligibility for both fixed and moving bodies.
		bool carries = owner?.Body != null && CarriesCharacters;
		Vector2 position = NoitaScale.ToWorld(Entity);
		float rotation = Entity.Rotation;
		if (body2 && owner.Body is { } single) {
			var at = Core.Physics.PhysicsWorld.ToPixels(single.GetPositionPrecise());
			position = NoitaScale.ToWorld(at.X, at.Y); rotation = single.GetAngle();
		}
		if (!tabletAsset && LiveImage != null)
			DrawImage(target, position, rotation, origin, scale, tint, carries, owner?.Body);
		else
			target.Image(file, tex, null, position, rotation, origin, scale, SpriteEffects.None, tint, true, solid: carries);
	}
}
