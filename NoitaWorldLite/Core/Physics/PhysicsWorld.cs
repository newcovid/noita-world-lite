using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints;
using Box2D.NetStandard.Dynamics.Joints.Revolute;
using Box2D.NetStandard.Dynamics.Joints.Weld;
using Box2D.NetStandard.Dynamics.World;
using Box2D.NetStandard.Dynamics.World.Callbacks;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Noita's rigid bodies on Box2D.NetStandard. Positions are in cells (Noita px); Box2D works in metres at Noita's
/// own scale, 10 px per metre. Terrain is built per 64×64-cell chunk (Noita's worker tile) from the terrain values
/// its cells had when last scanned, as Noita builds its own: exact cell-boundary contours, each segment a thin
/// polygon (<see cref="CollectGround"/>, <see cref="CollectSand"/>). As in Noita, a tile's values are scanned only
/// on request: moving bodies ask for the tiles under them and two frames ahead, bodies with force_add_update_areas
/// every step, and a body made from cells clears its tiles at once. A tile honours a request at most every 10 steps
/// and is rebuilt the step after its values changed.
/// </summary>
public sealed partial class PhysicsWorld
{
	/// <summary>Nominal Noita pixels per physics unit; the measured reference conversion below retains its native rounding.</summary>
	public const float PxPerMeter = 10f;
	// Reference Noita viewport 431x242; native precision rules.
	private static readonly double NativeRateX = NormalImageProjection.RateX, NativeRateY = NormalImageProjection.RateY;
	private static readonly double NativeShiftX = WorldScale.HalfPhysicsViewWidthD / NativeRateX, NativeShiftY = WorldScale.HalfPhysicsViewHeightD / NativeRateY;
	private static Box2D.NetStandard.Numerics.Vector2d TerrainPosition(int cx, int cy) => new(
		((float)((cx << CellChunk.Bits) - WorldScale.HalfPhysicsViewWidthD) / (float)NativeRateX) + NativeShiftX,
		((float)((cy << CellChunk.Bits) - WorldScale.HalfPhysicsViewHeightD) / (float)NativeRateY) + NativeShiftY);


	public readonly World B2;
	public int BodySetVersion { get; private set; }
	public event Action<Body> BodyDestroyed;
	public event Action<Body, Vector2, Vector2?, bool> ForceApplied;
	public event Action<Body, float, bool> AngularApplied;

	public void ApplyTorque(Body body, float torque)
	{
		body.ApplyTorque(torque, true);
		AngularApplied?.Invoke(body, torque, true);
	}

	public void AddAngularVelocity(Body body, float delta)
	{
		body.SetAngularVelocity(body.GetAngularVelocity() + delta);
		AngularApplied?.Invoke(body, delta, false);
	}

	public void ApplyImpulse(Body body, Vector2 impulse, Vector2? point = null)
	{
		if (point is { } at) body.ApplyLinearImpulse(impulse, at, true);
		else body.ApplyLinearImpulseToCenter(impulse, true);
		ForceApplied?.Invoke(body, impulse, point, false);
	}

	public void ApplyForce(Body body, Vector2 force, Vector2? point = null)
	{
		if (point.HasValue) body.ApplyForce(force, point.Value, true);
		else body.ApplyForceToCenter(force, true);
		ForceApplied?.Invoke(body, force, point, true);
	}
	private readonly CellWorld _cells;
	private readonly Dictionary<long, Terrain> _terrain = new();
	private readonly Dictionary<Body, long> _terrainKeyByBody = new();
	private readonly List<long> _pendingTerrain = new();
	private readonly List<(long Order, long Key)> _changedTerrain = new();
	private static readonly Comparison<(long Order, long Key)> CompareChangedTerrainOrder =
		static (a, b) => a.Order.CompareTo(b.Order);
	private long _nextTerrainOrder;
	private readonly List<Body> _dynamic = new();
	private readonly List<Body> _ownedBodies = new();
	private readonly HashSet<Body> _ownedBodySet = new();
	private readonly HashSet<Body> _nearSeen = new();
	private long _step;
	/// <summary>Each body's transform when it last asked for its tiles (physics bridge).</summary>
	private readonly Dictionary<Body, (Vector2 at, float angle)> _placed = new();
	private readonly Dictionary<Body, List<Box2D.NetStandard.Numerics.Vector2d[]>> _characterImages = new();
	private readonly HashSet<Body> _sleepConversion = new();
	/// <summary>Bodies with force_add_update_areas: their fixtures ask for their tiles every step.</summary>
	private readonly HashSet<Body> _forceAreas = new();

	/// <summary>One contour segment (cell corners inside the chunk), whether its quad is the thin kind, and whether it is resting sand's.</summary>
	/// <summary>A terrain segment in chunk cells; <c>seam</c> 1 or 2: resting sand's joint to the chunk border from its left or right border point.</summary>
	private readonly record struct TerrainEdge(int x0, int y0, int x1, int y1, bool thin, bool sand, byte seam = 0);

	private sealed class Terrain
	{
		public Body Body;
		public long Order;
		/// <summary>Rebuilds so far.</summary>
		public int Version;
		public long BuiltAt, UsedAt;

		/// <summary>A scan is asked for (worker); <see cref="LastFull"/>: the step it was last scanned; <see
		/// cref="LastRan"/>: the step its cells last ran. Both −100 at first.</summary>
		public bool Pending;
		public bool InPendingQueue;
		public long LastFull = -100, LastRan = -100;
		/// <summary>The last scan changed a value (worker): rebuilt next step.</summary>
		public bool Changed;
		public bool InChangedQueue;

		/// <summary>
		/// The material whose surface each terrain value's quads take: the last cell of that value a scan read (Noita's
		/// worker keeps a material per value beside its box2d array, host tiles are 0, the defaults).
		/// </summary>
		public readonly ushort[] Material = new ushort[3];

		/// <summary>The chunk's contour segments (cell coordinates inside the chunk) and their quad fixtures.</summary>
		public readonly Dictionary<TerrainEdge, Fixture> Edges = new();
		public readonly Dictionary<Fixture, TerrainEdge> EdgesByFixture = new();

		/// <summary>The chunk's terrain values (<see cref="TerrainValue"/>), row-major: the only input its contours read.</summary>
		public readonly byte[] Values = new byte[CellChunk.Size * CellChunk.Size];
	}

	private int _terrainEdgeCount;
	private readonly FixtureDef _edgeFixtureDef = new();
	private readonly HashSet<TerrainEdge> _edgeScratch = new();
	private readonly HashSet<Body> _wakeSleepers = new();
	private readonly World.QueryCallback _collectSleepers;
	private readonly World.QueryCallback _wake;
	private readonly List<TerrainEdge> _goneScratch = new();

	/// <summary>A tile honours a scan request only when more than this many steps passed since its last scan (frame >
	/// LastFull + 10).</summary>
	public const int ScanEvery = 10;

	/// <summary>More than this many steps since a tile's last scan and a request wakes it and the scan covers the
	/// whole tile; otherwise only the cells its last cell step updated.</summary>
	public const int WholeAfter = 20;

	/// <summary>Request boxes look this many frames ahead along gravity plus velocity (= 2.0).</summary>
	public const float LookAhead = 2f;

	/// <summary>Terrain chunks built in the last step, and in all steps (diagnostics).</summary>
	public int LastTerrainBuilds { get; private set; }
	public long TotalTerrainBuilds { get; private set; }

	public int BodyCount => _dynamic.Count;

	// ---- joints --------------------------------------------------------------------------------------------------------

	/// <summary>
	/// A joint and when it gives, as Noita's per-step check: reaction force (at 60 steps a second) above <see
	/// cref="Limit"/> (Box2D newtons; 0 = never), its anchor separation exceeding the native <see
	/// cref="BreakDistance"/> check, the two bodies' angles more than <see cref="BreakShear"/> (radians) apart, or its
	/// world anchor's ground gone (<see cref="Hold"/> false).
	/// </summary>
	public sealed class Link
	{
		public Joint Joint;
		public float Limit;
		/// <summary>Native break_distance scalar (squared Box2D separation × 10 is compared to its square), and shear in radians; 0 disables a check.</summary>
		public float BreakDistance, BreakShear;
		/// <summary>For a joint to the world: still something to hang on (checked every few steps).</summary>
		public Func<bool> Hold;
		public object UserData;
		public bool Broken;
		/// <summary>The largest reaction force seen (newtons; tests and calibration).</summary>
		public float PeakForce;
		/// <summary>How it was made (<see cref="Join"/>), for keeping it with its bodies: a weld, the revolute motor.</summary>
		public bool Weld;
		public float MotorSpeed, MotorTorque;
		public float ReferenceAngle;
		/// <summary>A hook to the world held while there is ground along this ray from its anchor (Noita px; zero: none).</summary>
		public float HookX, HookY, HookRayX, HookRayY;
		/// <summary>What made it, for the host to keep it with its bodies (the host's own numbering; −1 none).</summary>
		public int Source = -1;
	}

	private readonly List<Link> _links = new();
	private Body _ground;

	/// <summary>Joints broken so far (diagnostics, tests).</summary>
	public int JointsBroken { get; private set; }

	public IReadOnlyList<Link> Links => _links;

	/// <summary>Called when a joint breaks (after it is gone from Box2D).</summary>
	public event Action<Link> Broke;

	/// <summary>A static body without a shape at the origin: the other end of joints to the world.</summary>
	public Body Ground => _ground ??= B2.CreateBody(new BodyDef { type = BodyType.Static, position = Vector2.Zero });

	/// <summary>
	/// Joins two bodies at a point (Noita px): a revolute joint (they turn about it) or a weld (they move as one).
	/// <paramref name="b"/> null joins <paramref name="a"/> to the world.
	/// </summary>
	public Link Join(Body a, Body b, float xPx, float yPx, bool weld, float limit = 0, Func<bool> hold = null, object userData = null,
		float motorSpeed = 0, float maxMotorTorque = 0, Vector2? localAnchorA = null, Vector2? localAnchorB = null, float? referenceAngle = null)
	{
		b ??= Ground;
		var at = new Box2D.NetStandard.Numerics.Vector2d((double)xPx/NativeRateX,(double)yPx/NativeRateY);
		JointDef def;
		if (weld) {
			// what Box2D WeldJointDef initialization does (this build has none)
			var w = new WeldJointDef { bodyA = a, bodyB = b, localAnchorA = localAnchorA is { } aa ? (Box2D.NetStandard.Numerics.Vector2d)aa : a.GetLocalPointPrecise(at), localAnchorB = localAnchorB is { } bb ? (Box2D.NetStandard.Numerics.Vector2d)bb : b.GetLocalPointPrecise(at),
				referenceAngle = referenceAngle ?? b.GetAngle() - a.GetAngle() };
			def = w;
		}
		else {
			var r = new RevoluteJointDef();
			r.Initialize(a, b, at);
			if (localAnchorA is { } la) r.localAnchorA = la;
			if (localAnchorB is { } lb) r.localAnchorB = lb;
			if (referenceAngle is { } ra) r.referenceAngle = ra;
			// a motor at speed 0 holds the joint against up to its torque (a mushroom's stalk)
			if (maxMotorTorque != 0) {
				r.enableMotor = true;
				r.motorSpeed = motorSpeed;
				r.maxMotorTorque = maxMotorTorque;
			}
			def = r;
		}
		def.collideConnected = false;
		var link = new Link { Joint = B2.CreateJoint(def), Limit = limit, Hold = hold, UserData = userData, Weld = weld, MotorSpeed = motorSpeed, MotorTorque = maxMotorTorque,
			ReferenceAngle = referenceAngle ?? b.GetAngle() - a.GetAngle() };
		// this Box2D port does not take the motor's torque from the definition: set it on the joint
		if (!weld && maxMotorTorque != 0 && link.Joint is RevoluteJoint rj) {
			rj.EnableMotor(true);
			rj.SetMaxMotorTorque(maxMotorTorque);
			rj.SetMotorSpeed(motorSpeed);
		}
		_links.Add(link);
		return link;
	}

	/// <summary>Restore a saved joint's body-local endpoints while retaining the link used by its motor and break checks.</summary>
	public void RestoreAnchors(Link link, Vector2 a, Vector2 b, float referenceAngle)
	{
		if (link.Broken) return;
		var replacement = Join(link.Joint.GetBodyA(), link.Joint.GetBodyB(), 0, 0, link.Weld, link.Limit, link.Hold, link.UserData,
			link.MotorSpeed, link.MotorTorque, a, b, referenceAngle);
		B2.DestroyJoint(link.Joint);
		link.Joint = replacement.Joint;
		link.ReferenceAngle = referenceAngle;
		_links.Remove(replacement);
	}

	public void Unjoin(Link link)
	{
		if (link.Broken)
			return;
		link.Broken = true;
		_links.Remove(link);
		link.Joint.GetBodyA().SetAwake(true);
		link.Joint.GetBodyB().SetAwake(true);
		B2.DestroyJoint(link.Joint);
	}

	/// <summary>Joints over their limit, or whose world anchor lost its ground, break (after a step).</summary>
	private void BreakJoints(float dt)
	{
		List<Link> broke = null;
		bool checkHold = _step % 10 == 0;
		foreach (Link l in _links) {
			float f = l.Joint.GetReactionForce(1 / dt).Length();
			if (f > l.PeakForce)
				l.PeakForce = f;
			// The native pass multiplies the squared separation in native units by 10, not by 10². Thus the default sqrt(2)
			// breaks at sqrt(20) pixels, rather than sqrt(2) pixels.
			bool apart = l.BreakDistance > 0 && Vector2.DistanceSquared(l.Joint.GetAnchorA, l.Joint.GetAnchorB)
				* (PxPerMeter * PxPerMeter / BodyCellRule.PxPerUnit) > l.BreakDistance * l.BreakDistance;
			bool sheared = l.BreakShear > 0 && MathF.Abs(l.Joint.GetBodyA().GetAngle() - l.Joint.GetBodyB().GetAngle()) > l.BreakShear;
			if ((l.Limit > 0 && f > l.Limit) || apart || sheared || (checkHold && l.Hold != null && !l.Hold()))
				(broke ??= new List<Link>()).Add(l);
		}
		if (broke == null)
			return;
		foreach (Link l in broke) {
			Unjoin(l);
			JointsBroken++;
			Broke?.Invoke(l);
		}
	}

	/// <summary>
	/// An explosion throws the bodies around it (Noita's physics_throw_enabled). This scalar overload retains the
	/// host's zero-at-edge falloff; native ConfigExplosion supplies both endpoints through BlastRange.
	/// </summary>
	public int Blast(float xPx, float yPx, float radiusPx, float power = 1) => BlastRange(xPx, yPx, radiusPx, 0, power);

	/// <summary>Native power range interpolates from max at the centre to min at the edge, without another random draw.</summary>
	public int BlastRange(float xPx, float yPx, float radiusPx, float powerMin, float powerMax,
		Func<Body, Vector2, float, bool> filter = null)
	{
		if (radiusPx < 1)
			return 0;
		int n = 0;
		var c = new Vector2(xPx, yPx);
		foreach (Body b in _dynamic) {
			Vector2 p = b.GetWorldCenter() * PxPerMeter;
			Vector2 d = p - c;
			float dist = d.Length();
			if (dist >= radiusPx)
				continue;
			Vector2 dir = dist < 0.01f ? new Vector2(0, -1) : d / dist;
			if (filter != null && !filter(b, dir, dist))
				continue;
			// Native ExplosionSystem caps the mass factor at min(1, mass) so light props fly freely while multi-kilogram bodies resist blast throw.
			float power = powerMin + (powerMax - powerMin) * (1 - dist / radiusPx);
			float speed = BlastSpeed * power * MathF.Sqrt(radiusPx / 60f);
			ApplyImpulse(b, dir * speed * MathF.Min(1f, b.GetMass()));
			n++;
		}
		return n;
	}

	/// <summary>Speed (m/s) an explosion gives a body at its centre, for a bomb-sized blast.</summary>
	public const float BlastSpeed = 14f;

	/// <summary>Native BOX2D_THREAD_MAX_WAIT_IN_MS threshold (ms) above which the worst stuck TOI body is frozen static.</summary>
	public const double FreezeStuckStepThresholdMs = 12.0;

	/// <summary>When enabled by the runtime host, freezes the highest-TOI dynamic body after a step exceeding <see cref="FreezeStuckStepThresholdMs"/> (native BOX2D_FREEZE_STUCK_BODIES).</summary>
	public bool FreezeStuckBodies { get; set; }

	/// <summary>Optional host guard restricting which dynamic bodies may be frozen by <see cref="FreezeStuckBodies"/>.</summary>
	public Func<Body, bool> CanFreezeStuck { get; set; }

	/// <summary>Dynamic bodies frozen static by the stuck-body safeguard (diagnostics, tests).</summary>
	public int StuckBodiesFrozen { get; private set; }

	/// <summary>Last step's main-thread allocations (bytes): terrain upkeep, and Box2D's own step (diagnostics).</summary>
	public long LastTerrainBytes { get; private set; }
	public long LastSolveBytes { get; private set; }

	/// <summary>Last step's time (ms): terrain upkeep, and Box2D's own step.</summary>
	public double LastTerrainMs { get; private set; }
	public double LastSolveMs { get; private set; }
	public IReadOnlyList<Body> Dynamic => _dynamic;
	/// <summary>Created bodies of all motion types, excluding generated terrain and the joint anchor.</summary>
	public IReadOnlyList<Body> OwnedBodies => _ownedBodies;
	/// <summary>Whether <paramref name="body"/> is a live owned body in this physics world (O(1)).</summary>
	public bool Owns(Body body) => body != null && _ownedBodySet.Contains(body);
	public int AwakeCount { get; private set; }
	public int TerrainChunks => _terrain.Count;
	public int TerrainEdges => _terrainEdgeCount;

	/// <summary>
	/// Noita's gravity on rigid bodies, px/s²: a falling crate or brimstone goes 2 px/s faster each frame (vanilla
	/// 2026-10-28; 12 Box2D units/s²), well under the 400 of entities' VelocityComponent.
	/// </summary>
	public const float Gravity = 120f;

	/// <param name="gravityPx">Noita px / s².</param>
	public PhysicsWorld(CellWorld cells, float gravityPx = Gravity)
	{
		_cells = cells;
		_collectSleepers = f => {
			if (f.Body.Type() == BodyType.Dynamic && !f.Body.IsAwake())
				_wakeSleepers.Add(f.Body);
			return true;
		};
		_wake = f => {
			if (f.Body.Type() == BodyType.Dynamic && !f.Body.IsAwake()) {
				f.Body.SetAwake(true);
				_wakeSleepers.Remove(f.Body);
			}
			return true;
		};
		B2 = new World(new Vector2(0, gravityPx / PxPerMeter));
		B2.SetContactListener(new Contacts(this));
	}

	private Dictionary<Body, float> _contactSpeed = new();
	private Dictionary<Body, float> _previousContactSpeed = new();

	/// <summary>
	/// The relative speed (Noita px/s) at a body's last contact in the last step, before the solver acts on it; 0 when it
	/// touched nothing. Noita records the same for PhysicsBodyCollisionDamageComponent (the bodies' velocities at the contact
	/// point, linear and from the turn, in its PreSolve), when its first manifold point is newly added.
	/// </summary>
	public float ContactSpeed(Body b) => b != null && _contactSpeed.TryGetValue(b, out float s) ? s : 0f;

	/// <summary>Component collision messages consume the preceding step, before the current native physics job.</summary>
	public float PreviousContactSpeed(Body b) => b != null && _previousContactSpeed.TryGetValue(b, out float s) ? s : 0f;

	private readonly Dictionary<Body, (Vector2 at, Vector2 velocity, Vector2 linear)> _touches = new();

	/// <summary>
	/// The bodies that touched something in the last step, each with its fastest contact: the point (px) and the body's
	/// velocity there relative to the other body (px/s), and the body's own linear velocity then (px/s, before the solver
	/// acts on the contact). Noita's collision handler gets a vector per body of a contact.
	/// </summary>
	public IReadOnlyDictionary<Body, (Vector2 at, Vector2 velocity, Vector2 linear)> Touches => _touches;

	/// <summary>New manifold-point contacts in solve order; velocities belong to each body at the contact point.</summary>
	public readonly record struct NewContact(Body A, Body B, Vector2 At, Vector2 VelocityA, Vector2 VelocityB);
	private readonly List<NewContact> _newContacts = new();
	private int _contactRecords;
	public IReadOnlyList<NewContact> NewContacts => _newContacts;

	private sealed class Contacts(PhysicsWorld world) : ContactListener(transientManifold: true)
	{
		public override bool WantsPostSolve => world.HasGroundWatchers;
		public override void BeginContact(in Contact contact) { }
		public override void EndContact(in Contact contact) { }
		public override void PostSolve(in Contact contact, in ContactImpulse impulse) => world.RecordGroundContact(contact);

		public override void PreSolve(in Contact contact, in Box2D.NetStandard.Collision.Manifold oldManifold)
		{
			if (!contact.IsTouching()) return;
			bool dispatch = world._contactRecords < 4096;
			if (dispatch) world._contactRecords++;
			if (!BodyContact.NewPoint(contact, oldManifold, out Vector2 p))
				return;
			Fixture fa = contact.GetFixtureA(), fb = contact.GetFixtureB();
			Body a = fa.Body, b = fb.Body;
			Vector2 va = a.GetLinearVelocityFromWorldPoint(p);
			Vector2 vb = b.GetLinearVelocityFromWorldPoint(p);
			Vector2 rel = (va - vb) * PxPerMeter;
			float speed = rel.Length();
			world._contactSpeed[a] = speed;
			world._contactSpeed[b] = speed;
			Vector2 at = p * PxPerMeter;
			// The native pass caps the queue at 4096 records, including persistent contacts.
			if (dispatch) world._newContacts.Add(new(a, b, at, va * PxPerMeter, vb * PxPerMeter));
			if (!world._touches.TryGetValue(a, out var ta) || ta.velocity.LengthSquared() < speed * speed)
				world._touches[a] = (at, rel, a.GetLinearVelocity() * PxPerMeter);
			if (!world._touches.TryGetValue(b, out var tb) || tb.velocity.LengthSquared() < speed * speed)
				world._touches[b] = (at, -rel, b.GetLinearVelocity() * PxPerMeter);
		}
	}

	public static Vector2 ToMeters(float xPx, float yPx) => new(xPx / PxPerMeter, yPx / PxPerMeter);

	/// <summary>Absolute game position in this translated physics world, retaining the native double conversion.</summary>
	public static Box2D.NetStandard.Numerics.Vector2d ToMetersPrecise(float xPx, float yPx) => new((double)xPx / NativeRateX, (double)yPx / NativeRateY);

	/// <summary>The native pass cast only after the per-axis coordinate conversion.</summary>
	public static Vector2 ToPixels(Box2D.NetStandard.Numerics.Vector2d at) => new(
		(float)((at.X - NativeShiftX) * NativeRateX + WorldScale.HalfPhysicsViewWidthD), (float)((at.Y - NativeShiftY) * NativeRateY + WorldScale.HalfPhysicsViewHeightD));

	/// <summary>Retain the native grid projection's subpixel precision until the final floor.</summary>
	public static Box2D.NetStandard.Numerics.Vector2d ToPixelsPrecise(Box2D.NetStandard.Numerics.Vector2d at) => new(
		(at.X - NativeShiftX) * NativeRateX + WorldScale.HalfPhysicsViewWidthD, (at.Y - NativeShiftY) * NativeRateY + WorldScale.HalfPhysicsViewHeightD);

	/// <summary>Image-local pixels use the horizontal physics scale on both axes.</summary>
	public static Box2D.NetStandard.Numerics.Vector2d ImageToMeters(float xPx, float yPx) => new((double)xPx / NativeRateX, (double)yPx / NativeRateX);

	// PhysicsAI deliberately uses float positions after removing the native screen offset. Keep that rounding origin
	// even though our Box2D world is translated.
	internal static Vector2 NativeFloatPosition(Box2D.NetStandard.Numerics.Vector2d translated) => new(
		(float)(translated.X - NativeShiftX), (float)(translated.Y - NativeShiftY));
	internal static Vector2 NativeFloatPosition(Vector2 pixels) => new(
		(float)((double)pixels.X - WorldScale.HalfPhysicsViewWidthD) / (float)NativeRateX, (float)((double)pixels.Y - WorldScale.HalfPhysicsViewHeightD) / (float)NativeRateY);
	internal static Vector2 PixelsFromNativeFloat(Vector2 at) => new(
		(float)(at.X * NativeRateX) + WorldScale.HalfPhysicsViewWidth, (float)(at.Y * NativeRateY) + WorldScale.HalfPhysicsViewHeight);

	/// <summary>A material's fixture friction and restitution when it sets none (Noita's CellData defaults).</summary>
	public const float DefaultFriction = 0.3f, DefaultRestitution = 0.2f;

	/// <summary>The friction and restitution of fixtures made of a material (solid_friction, solid_restitution).</summary>
	public (float friction, float restitution) Surface(ushort material) =>
		_cells.Rules is { } r && material != 0 && material < r.Friction.Length ? (r.Friction[material], r.Restitution[material]) : (DefaultFriction, DefaultRestitution);

	/// <summary>
	/// Fixture user data of a shape characters pass through (<see cref="BodyPlatform"/>): <see cref="BoxesNear"/> leaves it out.
	/// </summary>
	public static readonly object PassThrough = new();

	/// <summary>
	/// A body from an image's opaque pixels, one fixture per polygon of Noita's outline (<see cref="BodyOutline"/>).
	/// (ox, oy) is the image pixel at the body origin. <paramref name="carries"/>: characters stand on it (<see cref="BodyPlatform"/>).
	/// </summary>
	public Body CreateBody(bool[,] mask, float ox, float oy, float xPx, float yPx, float angle, BodyType type,
		double density = 1f, float friction = DefaultFriction, float restitution = DefaultRestitution, object userData = null, bool carries = true,
		bool circle = false, short group = 0, bool clearTerrain = true)
	{
		Body b = B2.CreateBody(new BodyDef { type = type, position = new Box2D.NetStandard.Numerics.Vector2d((double)xPx / NativeRateX, (double)yPx / NativeRateY), angle = angle, userData = userData });
		_ownedBodies.Add(b);
		_ownedBodySet.Add(b);
		BodySetVersion++;
		foreach (Shape shape in ImageShapes(mask, ox, oy, circle)) {
			var def = new FixtureDef { shape = shape, density = density, friction = friction, restitution = restitution, userData = carries ? null : PassThrough };
			def.filter.groupIndex = group;
			b.CreateFixture(def);
		}
		if (type == BodyType.Dynamic)
			_dynamic.Add(b);
		RequestImageTerrain(b, clearTerrain);
		return b;
	}

	/// <summary>A body without shapes yet (add them with <see cref="AddImage"/>): the parts of a jointed entity.</summary>
	public Body CreateEmpty(float xPx, float yPx, float angle, BodyType type, object userData = null)
	{
		Body b = B2.CreateBody(new BodyDef { type = type, position = new Box2D.NetStandard.Numerics.Vector2d((double)xPx / NativeRateX, (double)yPx / NativeRateY), angle = angle, userData = userData });
		_ownedBodies.Add(b);
		_ownedBodySet.Add(b);
		BodySetVersion++;
		if (type == BodyType.Dynamic)
			_dynamic.Add(b);
		return b;
	}

	/// <summary>
	/// PhysicsBodyComponent / PhysicsBody2Component force_add_update_areas: the body's fixtures ask for their terrain
	/// every step, moving or not (Noita's bosses, lukki, wands and other bodies without pixels in the grid).
	/// </summary>
	public void ForceUpdateAreas(Body b)
	{
		if (b != null)
			_forceAreas.Add(b);
	}

	/// <summary>
	/// An image's opaque pixels as fixtures of a body, one per polygon of Noita's outline (<see cref="BodyOutline"/>);
	/// (ox, oy) is the image pixel at the body origin. A negative <paramref name="group"/> keeps the fixtures of one
	/// jointed entity from colliding with each other.
	/// </summary>
	public void AddImage(Body b, bool[,] mask, float ox, float oy, double density = 1f, float friction = DefaultFriction, float restitution = DefaultRestitution, short group = 0,
		bool carries = true, bool circle = false)
	{
		foreach (Shape shape in ImageShapes(mask, ox, oy, circle)) {
			var def = new FixtureDef { shape = shape, density = density, friction = friction, restitution = restitution, userData = carries ? null : PassThrough };
			def.filter.groupIndex = group;
			b.CreateFixture(def);
		}
		RequestImageTerrain(b);
	}

	// The native pass makes the forced request while the new image is being inserted.
	private void RequestImageTerrain(Body body, bool forced = true)
	{
		// Natural prop generation also builds fixtures in a geometry-only world.
		if (_cells != null && FixtureBox(body, out Vector2 lo, out Vector2 hi))
			Request(lo - Vector2.One, hi + Vector2.One, forced: forced);
	}

	/// <summary>
	/// An image's Box2D shapes: its outline polygons, or for an <c>is_circle</c> image one circle as Noita's
	/// PhysicsBody2Component makes it: centred in the box of the opaque pixels (from the first to the last pixel index
	/// on each axis), radius a quarter of the box's two spans plus half a pixel.
	/// </summary>
	private static IEnumerable<Shape> ImageShapes(bool[,] mask, float ox, float oy, bool circle)
	{
		if (!circle) {
			foreach (PolygonShape shape in OutlineShapes(mask, ox, oy))
				yield return shape;
			yield break;
		}
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
		for (int x = 0; x < mask.GetLength(0); x++)
			for (int y = 0; y < mask.GetLength(1); y++)
				if (mask[x, y]) {
					x0 = Math.Min(x0, x);
					x1 = Math.Max(x1, x);
					y0 = Math.Min(y0, y);
					y1 = Math.Max(y1, y);
				}
		if (x1 < x0)
			yield break;
		float r = ((x1 - x0) * 0.5f + (y1 - y0) * 0.5f) * 0.5f + 0.5f;
		// The native pass keeps the image centre in double, but rounds the radius back to float.
		yield return new CircleShape { Radius = (float)(r / NativeRateX), Center = new Box2D.NetStandard.Numerics.Vector2d(
			(x0 + (x1 - x0) * .5d - ox) / NativeRateX, (y0 + (y1 - y0) * .5d - oy) / NativeRateX) };
	}

	/// <summary>A mask's outline polygons as Box2D shapes, vertex = (p − (ox, oy)) / <see cref="PxPerMeter"/>.</summary>
	private static IEnumerable<PolygonShape> OutlineShapes(bool[,] mask, float ox, float oy)
	{
		var origin = new Vector2(ox, oy);
		var polygons = BodyOutline.PolygonsCached(mask, out bool pixelBoxes);
		for (int pIdx = 0; pIdx < polygons.Length; pIdx++) {
			Vector2[] poly = polygons[pIdx];
			PolygonShape shape;
			if (pixelBoxes) {
				// Native fallback rectangles use SetAsBox, whose first vertex is the
				// top-left. Set(vertices) instead rotates the hull's starting vertex.
				Vector2 v0 = (poly[0] - origin) / PxPerMeter;
				Vector2 v2 = (poly[2] - origin) / PxPerMeter;
				Vector2 centre = (v0 + v2) * .5f, half = (v2 - v0) * .5f;
				shape = new NativePolygonShape();
				shape.SetAsBox(half.X, half.Y, in centre, 0);
			}
			else shape = OutlinePolygon(poly, origin);
			yield return shape;
		}
	}

	/// <summary>Keep the native double-precision hull's straight edges before converting image pixels to float metres.</summary>
	internal static PolygonShape OutlinePolygon(Vector2[] polygon, Vector2 origin)
	{
		// The native pass rejects the nearer point when the double cross product is exactly zero. libtess can leave a
		// point on a convex face's edge. Scaling its integer coordinates to float metres first can turn that straight
		// edge into two different contact normals.
		int start = 0;
		for (int i = 1; i < polygon.Length; i++)
			if (polygon[i].X > polygon[start].X || polygon[i].X == polygon[start].X && polygon[i].Y < polygon[start].Y) start = i;
		Span<Vector2> stackPoints = polygon.Length <= 64 ? stackalloc Vector2[polygon.Length] : new Vector2[polygon.Length];
		int count = 0;
		int current = start;
		do {
			stackPoints[count++] = polygon[current];
			int next = 0;
			for (int i = 1; i < polygon.Length; i++) {
				if (next == current) { next = i; continue; }
				double rx = (double)polygon[next].X - polygon[current].X, ry = (double)polygon[next].Y - polygon[current].Y;
				double vx = (double)polygon[i].X - polygon[current].X, vy = (double)polygon[i].Y - polygon[current].Y;
				double cross = rx * vy - ry * vx;
				if (cross < 0 || cross == 0 && vx * vx + vy * vy > rx * rx + ry * ry) next = i;
			}
			current = next;
		} while (current != start && count < polygon.Length);
		// Keep the dependency's existing fallback for degenerate inputs.
		ReadOnlySpan<Vector2> chosen = count < 3 ? polygon : stackPoints[..count];
		Span<Box2D.NetStandard.Numerics.Vector2d> vertices = chosen.Length <= 64
			? stackalloc Box2D.NetStandard.Numerics.Vector2d[chosen.Length]
			: new Box2D.NetStandard.Numerics.Vector2d[chosen.Length];
		for (int i = 0; i < chosen.Length; i++)
			vertices[i] = new((chosen[i].X - (double)origin.X) / NativeRateX, (chosen[i].Y - (double)origin.Y) / NativeRateX);
		PolygonShape shape = new NativePolygonShape();
		shape.Set((ReadOnlySpan<Box2D.NetStandard.Numerics.Vector2d>)vertices);
		return shape;
	}

	/// <summary>
	/// A body's shapes made again from its images as they are now (pixels a blast took are gone): every fixture goes and
	/// each image's opaque pixels are added back, as <see cref="AddImage"/> does; mass and centre follow.
	/// </summary>
	public void Reshape(Body b, IEnumerable<(bool[,] mask, float ox, float oy)> images, short group = 0) =>
		Reshape(b, images.Select(i => (i.mask, i.ox, i.oy, true)), group);

	/// <summary>As above, each image saying whether characters stand on it.</summary>
	public void Reshape(Body b, IEnumerable<(bool[,] mask, float ox, float oy, bool carries)> images, short group = 0,
		(float density, float friction, float restitution)? material = null)
	{
		var old = new List<Fixture>();
		for (Fixture f = b.GetFixtureList(); f != null; f = f.GetNext())
			old.Add(f);
		// the pieces keep the material's surface and density
		float friction = old.Count > 0 ? old[0].m_friction : DefaultFriction, restitution = old.Count > 0 ? old[0].Restitution : DefaultRestitution,
			density = old.Count > 0 ? old[0].Density : 1f;
		if (material is { } surface)
			(density, friction, restitution) = surface;
		Filter filter = old.Count > 0 ? old[0].FilterData : new Filter();
		filter.groupIndex = group;
		foreach (Fixture f in old)
			b.DestroyFixture(f);
		foreach (var (mask, ox, oy, carries) in images)
			AddImage(b, mask, ox, oy, density, friction, restitution, group, carries);
		for (Fixture f = b.GetFixtureList(); f != null; f = f.GetNext())
			f.FilterData = filter;
		b.SetAwake(true);
	}

	/// <summary>
	/// All four-connected pieces of an image, including isolated pixels, in descending size and then scan order.
	/// </summary>
	public static List<(bool[,] mask, int count)> Pieces(bool[,] mask) =>
		ConnectedPieces(mask, minimum: 1).OrderByDescending(piece => piece.count).ToList();

	internal const int SmallestGridPiece = 2;

	/// <summary>A body cut swaps the first largest piece with entry zero. The other pieces stay in scan order, and
	/// individual cells do not become bodies.</summary>
	internal static List<(bool[,] mask, int count)> SplitGridBody(bool[,] mask)
	{
		var pieces = ConnectedPieces(mask, SmallestGridPiece);
		int largest = 0;
		for (int i = 1; i < pieces.Count; i++)
			if (pieces[i].count > pieces[largest].count)
				largest = i;
		if (largest != 0)
			(pieces[0], pieces[largest]) = (pieces[largest], pieces[0]);
		return pieces;
	}

	[ThreadStatic] private static Stack<(int x, int y)> t_pieceStack;
	[ThreadStatic] private static List<(int x, int y)> t_piecePixels;

	private static List<(bool[,] mask, int count)> ConnectedPieces(bool[,] mask, int minimum)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var seen = new bool[w, h];
		var pieces = new List<(bool[,] mask, int count)>();
		var stack = t_pieceStack ??= new Stack<(int x, int y)>(256);
		var pixels = t_piecePixels ??= new List<(int x, int y)>(256);
		stack.Clear();
		for (int y0 = 0; y0 < h; y0++)
			for (int x0 = 0; x0 < w; x0++) {
				if (!mask[x0, y0] || seen[x0, y0])
					continue;
				pixels.Clear();
				seen[x0, y0] = true;
				stack.Push((x0, y0));
				while (stack.Count > 0) {
					var (x, y) = stack.Pop();
					pixels.Add((x, y));
					for (int ni = 0; ni < Neighbours.Length; ni++) {
						var (dx, dy) = Neighbours[ni];
						int nx = x + dx, ny = y + dy;
						if ((uint)nx < (uint)w && (uint)ny < (uint)h && mask[nx, ny] && !seen[nx, ny]) {
							seen[nx, ny] = true;
							stack.Push((nx, ny));
						}
					}
				}
				int n = pixels.Count;
				if (n >= minimum) {
					var piece = new bool[w, h];
					for (int pi = 0; pi < n; pi++) {
						var (px, py) = pixels[pi];
						piece[px, py] = true;
					}
					pieces.Add((piece, n));
				}
			}
		pixels.Clear();
		return pieces;
	}

	private static readonly (int, int)[] Neighbours = { (1, 0), (-1, 0), (0, 1), (0, -1) };

	public void AddCircle(Body b, float radiusPx, float density = 1f, short group = 0)
	{
		var def = new FixtureDef { shape = new CircleShape { Radius = Math.Max(0.05f, radiusPx / PxPerMeter) }, density = density, friction = 0.5f, restitution = 0.1f };
		def.filter.groupIndex = group;
		b.CreateFixture(def);
	}

	/// <summary>A round body (radius in px), for things without an image.</summary>
	public Body CreateCircle(float radiusPx, float xPx, float yPx, BodyType type, float density = 1f, float friction = 0.5f,
		float restitution = 0.1f, object userData = null, bool carries = true)
	{
		Body b = B2.CreateBody(new BodyDef { type = type, position = new Box2D.NetStandard.Numerics.Vector2d((double)xPx / NativeRateX, (double)yPx / NativeRateY), userData = userData });
		_ownedBodies.Add(b);
		_ownedBodySet.Add(b);
		BodySetVersion++;
		b.CreateFixture(new FixtureDef { shape = new CircleShape { Radius = Math.Max(0.05f, radiusPx / PxPerMeter) }, density = density, friction = friction, restitution = restitution, userData = carries ? null : PassThrough });
		if (type == BodyType.Dynamic)
			_dynamic.Add(b);
		return b;
	}

	/// <summary>A primitive box, with half extents in Noita pixels.</summary>
	public Body CreateBox(float radiusX, float radiusY, float xPx, float yPx, float angle, BodyType type,
		float density = 1f, float friction = .75f, float restitution = .1f, object userData = null, bool carries = true)
	{
		var body = CreateEmpty(xPx, yPx, angle, type, userData);
		PolygonShape shape = new NativePolygonShape();
		shape.SetAsBox(radiusX / PxPerMeter, radiusY / PxPerMeter);
		body.CreateFixture(new FixtureDef { shape = shape, density = density, friction = friction, restitution = restitution, userData = carries ? null : PassThrough });
		return body;
	}

	public void Destroy(Body b)
	{
		if (b == null)
			return;
		_characterImages.Remove(b);
		_sleepConversion.Remove(b);
		// Box2D destroys its joints with it
		_links.RemoveAll(l => {
			if (l.Joint.GetBodyA() != b && l.Joint.GetBodyB() != b)
				return false;
			l.Broken = true;
			l.Joint.GetBodyA().SetAwake(true);
			l.Joint.GetBodyB().SetAwake(true);
			return true;
		});
		_dynamic.Remove(b);
		if (_ownedBodySet.Remove(b)) {
			_ownedBodies.Remove(b);
			BodySetVersion++;
		}
		_placed.Remove(b);
		_forceAreas.Remove(b);
		B2.DestroyBody(b);
		BodyDestroyed?.Invoke(b);
	}

	public void SetStatic(Body body, bool isStatic)
	{
		body.SetType(isStatic ? BodyType.Static : BodyType.Dynamic);
		if (isStatic) _dynamic.Remove(body);
		else if (!_dynamic.Contains(body)) _dynamic.Add(body);
		body.SetAwake(true);
	}

	private float _nearX0, _nearY0, _nearX1, _nearY1;
	private bool _nearIncludePassThrough;
	private List<(Body, float, float, float, float)> _nearFound;
	private World.QueryCallback _nearHit;

	/// <summary>
	/// The created bodies' fixtures overlapping a box (cells / Noita px), as tight axis-aligned boxes in Noita px: what
	/// players and creatures stand on or bump into (not the shapes they pass through, <see cref="PassThrough"/>).
	/// </summary>
	public List<(Body body, float x0, float y0, float x1, float y1)> BoxesNear(float x0, float y0, float x1, float y1, bool includePassThrough = false)
	{
		var found = new List<(Body, float, float, float, float)>();
		if (_ownedBodies.Count == 0)
			return found;
		const float pad = 2f;
		var query = new Box2D.NetStandard.Collision.AABB(
			ToMetersPrecise(x0 - pad, y0 - pad),
			ToMetersPrecise(x1 + pad, y1 + pad));
		_nearX0 = x0; _nearY0 = y0; _nearX1 = x1; _nearY1 = y1;
		_nearIncludePassThrough = includePassThrough;
		_nearFound = found;
		_nearSeen.Clear();
		_nearHit ??= CollectNearFixture;
		try {
			B2.QueryAABB(_nearHit, query);
		}
		finally {
			_nearFound = null;
			_nearSeen.Clear();
		}
		return found;
	}

	private bool CollectNearFixture(Fixture fixture)
	{
		Body b = fixture.Body;
		if (!_ownedBodySet.Contains(b) || !_nearSeen.Add(b))
			return true;
		if (!_nearIncludePassThrough && _characterImages.TryGetValue(b, out var images)) {
			foreach (var polygon in images) {
				float minX = float.PositiveInfinity, minY = float.PositiveInfinity, maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
				foreach (var point in polygon) {
					var at = ToPixelsPrecise(b.GetWorldPointPrecise(point));
					minX = MathF.Min(minX, (float)at.X); minY = MathF.Min(minY, (float)at.Y);
					maxX = MathF.Max(maxX, (float)at.X); maxY = MathF.Max(maxY, (float)at.Y);
				}
				if (maxX > _nearX0 && minX < _nearX1 && maxY > _nearY0 && minY < _nearY1)
					_nearFound.Add((b, minX, minY, maxX, maxY));
			}
			return true;
		}
		Transform xf = b.GetTransform();
		for (Fixture f = b.GetFixtureList(); f != null; f = f.GetNext()) {
			if (!_nearIncludePassThrough && f.UserData == PassThrough)
				continue;
			f.Shape.ComputeAABB(out var box, xf, 0);
			float bx0 = box.LowerBound.X * PxPerMeter, by0 = box.LowerBound.Y * PxPerMeter;
			float bx1 = box.UpperBound.X * PxPerMeter, by1 = box.UpperBound.Y * PxPerMeter;
			if (bx1 > _nearX0 && bx0 < _nearX1 && by1 > _nearY0 && by0 < _nearY1)
				_nearFound.Add((b, bx0, by0, bx1, by1));
		}
		return true;
	}

	/// <summary>Native bridge stays enabled after any material enables it, and fragments inherit that flag.</summary>
	public void RememberSleepConversion(Body body, bool enabled)
	{
		if (body != null && enabled) _sleepConversion.Add(body);
	}
	public bool ConvertsOnSleep(Body body) => body != null && _sleepConversion.Contains(body);

	/// <summary>Cell-material character polygons; leaves the actual Box2D fixtures, mass and contact filters intact.</summary>
	public void SetCharacterImages(Body body, IReadOnlyList<(bool[,] Mask, float PivotX, float PivotY)> images)
	{
		if (images == null) { _characterImages.Remove(body); return; }
		var polygons = new List<Box2D.NetStandard.Numerics.Vector2d[]>();
		foreach (var image in images)
			foreach (var polygon in BodyPlatform.CharacterPolygons(image.Mask)) {
				var points = new Box2D.NetStandard.Numerics.Vector2d[polygon.Length];
				for (int i = 0; i < points.Length; i++) points[i] = ImageToMeters(polygon[i].X - image.PivotX, polygon[i].Y - image.PivotY);
				polygons.Add(points);
			}
		_characterImages[body] = polygons;
	}

	private Func<Body, bool> _rayAccept;
	private Body _rayBody;
	private bool _rayIncludeStatic;
	private float _rayFraction;
	private Vector2 _rayPoint, _rayNormal;
	private World.RayCastCallback _rayHit;

	/// <summary>
	/// The first dynamic body a segment (Noita px) meets among those <paramref name="accept"/> takes, optionally including
	/// created static/kinematic bodies: where it meets it
	/// (Noita px) and the surface normal there. A segment that starts inside a fixture does not meet that fixture.
	/// </summary>
	public bool RayCast(Vector2 fromPx, Vector2 toPx, Func<Body, bool> accept, out Body body, out Vector2 atPx, out Vector2 normal, bool includeStatic = false)
	{
		_rayBody = null;
		_rayIncludeStatic = includeStatic;
		if ((_dynamic.Count > 0 || includeStatic && _ownedBodies.Count > 0) && Vector2.DistanceSquared(fromPx, toPx) > 1e-6f) {
			_rayAccept = accept;
			_rayFraction = 2f;
			_rayHit ??= (fixture, point, n, fraction) => {
				Body b = fixture.Body;
				if (fraction < _rayFraction && (b.Type() == BodyType.Dynamic || _rayIncludeStatic && _ownedBodySet.Contains(b)) && _rayAccept(b)) {
					_rayFraction = fraction;
					_rayBody = b;
					_rayPoint = point;
					_rayNormal = n;
				}
			};
			Vector2 a = fromPx / PxPerMeter, z = toPx / PxPerMeter;
			B2.RayCast(_rayHit, a, z);
			_rayAccept = null;
		}
		body = _rayBody;
		atPx = _rayPoint * PxPerMeter;
		normal = _rayNormal;
		_rayBody = null;
		return body != null;
	}

	/// <summary>Opaque pixels as few axis-aligned boxes: runs per row, stacked while identical.</summary>
	public static List<(int x, int y, int w, int h)> Boxes(bool[,] mask)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var open = new List<(int x, int y, int w, int h)>();
		var done = new List<(int x, int y, int w, int h)>();
		for (int y = 0; y < h; y++) {
			var runs = new List<(int x0, int len)>();
			for (int x = 0; x < w;) {
				if (!mask[x, y]) {
					x++;
					continue;
				}
				int x0 = x;
				while (x < w && mask[x, y])
					x++;
				runs.Add((x0, x - x0));
			}
			var next = new List<(int x, int y, int w, int h)>();
			foreach (var r in runs) {
				int k = open.FindIndex(o => o.x == r.x0 && o.w == r.len);
				if (k >= 0) {
					var o = open[k];
					next.Add((o.x, o.y, o.w, o.h + 1));
					open.RemoveAt(k);
				}
				else {
					next.Add((r.x0, y, r.len, 1));
				}
			}
			done.AddRange(open);
			open = next;
		}
		done.AddRange(open);
		return done;
	}

	/// <summary>Fixture AABBs, in cell chunks, without allocating cells or changing the physics world.</summary>
	public static (int x0, int y0, int x1, int y1) CoveredChunks(Body body, int margin = 0)
	{
		Vector2 lo = body.GetPosition() * PxPerMeter, hi = lo;
		var transform = body.GetTransform();
		for (Fixture f = body.GetFixtureList(); f != null; f = f.GetNext()) {
			f.Shape.ComputeAABB(out var box, transform, 0);
			lo = Vector2.Min(lo, box.LowerBound * PxPerMeter);
			hi = Vector2.Max(hi, box.UpperBound * PxPerMeter);
		}
		return ((int)MathF.Floor(lo.X - margin) >> CellChunk.Bits, (int)MathF.Floor(lo.Y - margin) >> CellChunk.Bits,
			(int)MathF.Floor(hi.X + margin) >> CellChunk.Bits, (int)MathF.Floor(hi.Y + margin) >> CellChunk.Bits);
	}

	public sealed record TerrainRead(int X, int Y, int? Version, int? SolidVersion, long? BuiltAt, int Edges);

	/// <summary>Pure diagnostic read; an absent collision chunk stays absent.</summary>
	public TerrainRead ReadTerrain(int cx, int cy)
	{
		_terrain.TryGetValue(Key(cx, cy), out var t);
		return new(cx, cy, t?.Version, _cells.GetChunk(cx, cy)?.SolidVersion, t?.BuiltAt, t?.Edges.Count ?? 0);
	}

	/// <summary>A chunk's terrain segments (cells inside the chunk), for tests; empty when it has no terrain.</summary>
	public List<(int x0, int y0, int x1, int y1)> ReadSegments(int cx, int cy) =>
		_terrain.TryGetValue(Key(cx, cy), out var t) ? t.Edges.Keys.Select(e => (e.x0, e.y0, e.x1, e.y1)).ToList() : new();

	public sealed record ContactRead(int ChunkX, int ChunkY, int X0, int Y0, int X1, int Y1, int Version, int? SolidVersion);

	/// <summary>Touching terrain edges from the last solve; reading them does not wake or rebuild anything.</summary>
	public List<ContactRead> ReadContacts(Body body)
	{
		var result = new List<ContactRead>();
		for (var ce = body.GetContactList(); ce != null; ce = ce.next) {
			var contact = ce.contact;
			if (!contact.IsTouching()) continue;
			Fixture a = contact.GetFixtureA(), b = contact.GetFixtureB();
			Fixture other = a.Body == body ? b : a;
			if (_terrainKeyByBody.TryGetValue(other.Body, out long key) && _terrain.TryGetValue(key, out Terrain t) &&
				t.EdgesByFixture.TryGetValue(other, out TerrainEdge e)) {
				int cx = (int)(key >> 32), cy = (int)key;
				var hit = new ContactRead(cx, cy, cx * 64 + e.x0, cy * 64 + e.y0, cx * 64 + e.x1, cy * 64 + e.y1, t.Version, _cells.GetChunk(cx, cy)?.SolidVersion);
				if (!result.Contains(hit)) result.Add(hit);
			}
		}
		return result;
	}

	/// <summary>
	/// Freezes the dynamic body with the highest TOI iteration count from the preceding over-budget step, matching
	/// native stuck-body protection when Box2D exceeds <see cref="FreezeStuckStepThresholdMs"/>.
	/// </summary>
	internal Body FreezeWorstStuckBody()
	{
		Body worst = null;
		int maxIter = 0;
		for (int i = 0; i < _dynamic.Count; i++) {
			Body b = _dynamic[i];
			if (b.Type() != BodyType.Dynamic)
				continue;
			int iter = b.LastToiIteration;
			if (iter > maxIter && (CanFreezeStuck == null || CanFreezeStuck(b))) {
				maxIter = iter;
				worst = b;
			}
		}
		if (worst == null)
			return null;
		SetStatic(worst, true);
		worst.ResetToiIteration();
		StuckBodiesFrozen++;
		return worst;
	}

	public void Step(float dt = WorldScale.FixedDeltaSeconds)
	{
		long bytes0 = GC.GetAllocatedBytesForCurrentThread(), t0 = System.Diagnostics.Stopwatch.GetTimestamp();
		_step++;
		LastTerrainBuilds = 0;
		if (FreezeStuckBodies && LastSolveMs > FreezeStuckStepThresholdMs)
			FreezeWorstStuckBody();
		// the tiles asked for last step scan their cells (Noita writes the values in the worker update that follows
		// the request), and the ones whose values changed are rebuilt (Noita: next frame, before the workers run)
		ScanRequested();
		if (_changedTerrain.Count > 0) {
			if (_changedTerrain.Count > 1)
				_changedTerrain.Sort(CompareChangedTerrainOrder);
			for (int i = 0; i < _changedTerrain.Count; i++) {
				long k = _changedTerrain[i].Key;
				if (_terrain.TryGetValue(k, out Terrain t)) {
					t.InChangedQueue = false;
					if (t.Changed)
						Rebuild((int)(k >> 32), (int)k, t);
				}
			}
			_changedTerrain.Clear();
		}
		int awake = 0;
		Vector2 ahead = B2.GetGravity() * PxPerMeter;
		foreach (Body b in _dynamic) {
			if (!b.IsAwake())
				continue;
			awake++;
			// placed again only when it moved: its box ± 1 px, and that box two frames ahead along gravity plus velocity
			var at = (b.GetPosition(), b.GetAngle());
			if (_placed.TryGetValue(b, out var was) && was == at)
				continue;
			_placed[b] = at;
			if (!FixtureBox(b, out Vector2 lo, out Vector2 hi))
				continue;
			lo -= Vector2.One;
			hi += Vector2.One;
			Request(lo, hi);
			Vector2 shift = (ahead + b.GetLinearVelocity() * PxPerMeter) * (LookAhead / WorldScale.TicksPerSecondF);
			Request(lo + shift, hi + shift);
		}
		// force_add_update_areas: each fixture's box ahead, every step (physicsbody2_system)
		foreach (Body b in _forceAreas) {
			Vector2 shift = (ahead + b.GetLinearVelocity() * PxPerMeter) * (dt * LookAhead);
			Transform xf = b.GetTransform();
			for (Fixture f = b.GetFixtureList(); f != null; f = f.GetNext()) {
				f.Shape.ComputeAABB(out var box, xf, 0);
				Request(box.LowerBound * PxPerMeter + shift, box.UpperBound * PxPerMeter + shift);
			}
		}
		AwakeCount = awake;
		if (_step % 120 == 0)
			EvictTerrain();
		long bytes1 = GC.GetAllocatedBytesForCurrentThread(), t1 = System.Diagnostics.Stopwatch.GetTimestamp();
		(_previousContactSpeed, _contactSpeed) = (_contactSpeed, _previousContactSpeed);
		_contactSpeed.Clear();
		_touches.Clear();
		_newContacts.Clear();
		_contactRecords = 0;
		// Noita's physics job steps with 6 velocity and 2 position iterations (Box2D World.Step)
		B2.Step(dt, 6, 2);
		if (_links.Count > 0)
			BreakJoints(dt);
		LastTerrainBytes = bytes1 - bytes0;
		LastSolveBytes = GC.GetAllocatedBytesForCurrentThread() - bytes1;
		LastTerrainMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
		LastSolveMs = System.Diagnostics.Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
	}

	private const int DistantTerrainIdleSteps = 300;
	private readonly List<long> _evictCandidates = new();
	private readonly HashSet<long> _evictHeld = new();

	/// <summary>
	/// Noita keeps a tile's terrain while its chunk is loaded. Here a tile's terrain goes with its freed cell chunk, or when
	/// outside the active simulation window and idle with no contacts/joints, unless an owned body lies near it.
	/// </summary>
	private void EvictTerrain()
	{
		_evictCandidates.Clear();
		foreach (var (k, t) in _terrain) {
			int cx = (int)(k >> 32), cy = (int)k;
			bool freed = _cells.GetChunk(cx, cy) == null;
			bool distantIdle = !freed && !_cells.IsSimulated(cx, cy) &&
				!t.Pending && !t.Changed && _step - t.UsedAt > DistantTerrainIdleSteps &&
				t.Body.GetContactList() == null && t.Body.GetJointList() == null;
			if (freed || distantIdle)
				_evictCandidates.Add(k);
		}
		if (_evictCandidates.Count == 0)
			return;
		_evictHeld.Clear();
		for (int i = 0; i < _ownedBodies.Count; i++) {
			var box = CoveredChunks(_ownedBodies[i], 2);
			for (int cy = box.y0; cy <= box.y1; cy++)
				for (int cx = box.x0; cx <= box.x1; cx++)
					_evictHeld.Add(Key(cx, cy));
		}
		for (int i = 0; i < _evictCandidates.Count; i++) {
			long k = _evictCandidates[i];
			if (_evictHeld.Contains(k))
				continue;
			if (_terrain.Remove(k, out Terrain removed)) {
				_terrainEdgeCount -= removed.Edges.Count;
				_terrainKeyByBody.Remove(removed.Body);
				B2.DestroyBody(removed.Body);
			}
		}
		_evictCandidates.Clear();
		_evictHeld.Clear();
	}

	private static long Key(int cx, int cy) => (long)cx << 32 | (uint)cy;

	/// <summary>The box (px) round a body's fixtures; false when it has none.</summary>
	private static bool FixtureBox(Body b, out Vector2 lo, out Vector2 hi)
	{
		lo = new Vector2(float.MaxValue);
		hi = new Vector2(float.MinValue);
		Transform xf = b.GetTransform();
		bool any = false;
		for (Fixture f = b.GetFixtureList(); f != null; f = f.GetNext()) {
			f.Shape.ComputeAABB(out var box, xf, 0);
			lo = Vector2.Min(lo, box.LowerBound * PxPerMeter);
			hi = Vector2.Max(hi, box.UpperBound * PxPerMeter);
			any = true;
		}
		return any;
	}

	internal void RequestNativeShelf(Vector2 lo, Vector2 hi) => Request(lo, hi);

	/// <summary>
	/// A FullUpdate request over a box (px): every tile it touches is asked to scan. When the tile's cells last ran
	/// more than <see cref="WholeAfter"/> steps after its last scan, the request wakes them over the box, so its next
	/// cell step runs; otherwise the scan waits for the cells' next run. <paramref name="forced"/> (a body made from
	/// cells): the tile's terrain goes at once and its values are cleared, so the next scan covers the whole tile and
	/// rebuilds it.
	/// </summary>
	private void Request(Vector2 lo, Vector2 hi, bool forced = false)
	{
		int x0 = (int)MathF.Floor(lo.X), y0 = (int)MathF.Floor(lo.Y), x1 = (int)MathF.Ceiling(hi.X), y1 = (int)MathF.Ceiling(hi.Y);
		for (int cy = y0 >> CellChunk.Bits; cy <= y1 >> CellChunk.Bits; cy++)
			for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits; cx++) {
				if (!_cells.InBounds(cx << CellChunk.Bits, cy << CellChunk.Bits))
					continue;
				CellChunk c = _cells.GetOrCreateWallChunk(cx, cy);
				if (c == null)
					continue;
				long k = Key(cx, cy);
				if (!_terrain.TryGetValue(k, out Terrain t)) {
					var terrainBody = B2.CreateBody(new BodyDef { type = BodyType.Static, position = TerrainPosition(cx, cy) });
					_terrain[k] = t = new Terrain { Body = terrainBody, Order = ++_nextTerrainOrder };
					_terrainKeyByBody[terrainBody] = k;
					if (c.RanStamp != 0)
						t.LastRan = _step - ((ushort)(_cells.Frame % 65535 + 1) - c.RanStamp + 65535) % 65535;
				}
				t.UsedAt = _step;
				t.Pending = true;
				if (!t.InPendingQueue) {
					t.InPendingQueue = true;
					_pendingTerrain.Add(k);
				}
				if (forced) {
					t.LastFull = -100;
					ClearTerrain(t);
				}
				// Host solids arrive lazily through FillSolids, without the cell writes which activate a native
				// loaded tile. Its first requested scan must run before relying on the worker's idle cadence.
				if (c.RanStamp == 0 || Math.Abs(t.LastRan - t.LastFull) > WholeAfter) {
					int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
					c.MarkNext(x0 - ox, y0 - oy, x1 - ox, y1 - oy);
				}
			}
	}

	/// <summary>A forced request's clearing: every terrain fixture of the tile goes now (the bodies they held wake, as
	/// Box2D wakes the bodies of a destroyed touching contact) and the values go to 0.</summary>
	private void ClearTerrain(Terrain t)
	{
		for (var ce = t.Body.GetContactList(); ce != null; ce = ce.next)
			if (ce.contact.IsTouching() && ce.other.Type() == BodyType.Dynamic)
				ce.other.SetAwake(true);
		_terrainEdgeCount -= t.Edges.Count;
		foreach (Fixture f in t.Edges.Values)
			t.Body.DestroyFixture(f);
		t.Edges.Clear();
		t.EdgesByFixture.Clear();
		Array.Clear(t.Values);
		t.Changed = false;
	}

	/// <summary>
	/// Requested tiles whose cells ran in the last cell step (Noita honours the request in the worker's update) take
	/// each scanned cell's terrain value: the whole tile when more than <see cref="WholeAfter"/> steps passed since its
	/// last scan, else the cells that run updated. At most every <see cref="ScanEvery"/> steps.
	/// </summary>
	private void ScanRequested()
	{
		ushort ranStamp = (ushort)(_cells.Frame % 65535 + 1);
		var activeChunks = _cells.LastActiveChunkList;
		for (int i = 0; i < activeChunks.Count; i++) {
			CellChunk ac = activeChunks[i];
			if (ac.RanStamp == ranStamp && _terrain.TryGetValue(Key(ac.CX, ac.CY), out Terrain at))
				at.LastRan = _step;
		}
		int writeIdx = 0;
		for (int pIdx = 0; pIdx < _pendingTerrain.Count; pIdx++) {
			long k = _pendingTerrain[pIdx];
			if (!_terrain.TryGetValue(k, out Terrain t) || !t.Pending) {
				if (t != null) t.InPendingQueue = false;
				continue;
			}
			int cx = (int)(k >> 32), cy = (int)k;
			CellChunk c = _cells.GetChunk(cx, cy);
			if (c == null || c.RanStamp != ranStamp) {
				_pendingTerrain[writeIdx++] = k;
				continue;
			}
			t.LastRan = _step;
			if (_step <= t.LastFull + ScanEvery) {
				_pendingTerrain[writeIdx++] = k;
				continue;
			}
			int x0 = 0, y0 = 0, x1 = CellChunk.Mask, y1 = CellChunk.Mask;
			if (Math.Abs(_step - t.LastFull) <= WholeAfter)
				(x0, y0, x1, y1) = (c.ScanX0, c.ScanY0, c.ScanX1, c.ScanY1);
			t.Pending = false;
			t.InPendingQueue = false;
			t.LastFull = _step;
			for (int y = Math.Max(0, y0); y <= Math.Min(CellChunk.Mask, y1); y++)
				for (int x = Math.Max(0, x0); x <= Math.Min(CellChunk.Mask, x1); x++) {
					byte v = TerrainValue(c, x, y);
					int i = y << CellChunk.Bits | x;
					if (v != 0)
						t.Material[v] = c.IsSolidAt(x, y) ? (ushort)0 : c.Mat[i];
					if (t.Values[i] != v) {
						t.Values[i] = v;
						t.Changed = true;
					}
				}
			if (t.Changed && !t.InChangedQueue) {
				t.InChangedQueue = true;
				_changedTerrain.Add((t.Order, k));
			}
		}
		if (writeIdx < _pendingTerrain.Count)
			_pendingTerrain.RemoveRange(writeIdx, _pendingTerrain.Count - writeIdx);
	}

	/// <summary>
	/// Incrementally updates terrain contours over a freshly carved world-cell rectangle [x0..x1] x [y0..y1] without
	/// wiping untouched floor/wall fixtures or waking sleeping bodies elsewhere in the same 64x64 chunks.
	/// </summary>
	public void SyncTerrainArea(int x0, int y0, int x1, int y1)
	{
		if (_cells == null || x1 < x0 || y1 < y0)
			return;
		int ax0 = x0 - 1, ay0 = y0 - 1, ax1 = x1 + 1, ay1 = y1 + 1;
		for (int cy = ay0 >> CellChunk.Bits; cy <= ay1 >> CellChunk.Bits; cy++) {
			for (int cx = ax0 >> CellChunk.Bits; cx <= ax1 >> CellChunk.Bits; cx++) {
				if (!_cells.InBounds(cx << CellChunk.Bits, cy << CellChunk.Bits))
					continue;
				CellChunk c = _cells.GetOrCreateWallChunk(cx, cy);
				if (c == null)
					continue;
				long k = Key(cx, cy);
				bool created = false;
				if (!_terrain.TryGetValue(k, out Terrain t)) {
					var terrainBody = B2.CreateBody(new BodyDef { type = BodyType.Static, position = TerrainPosition(cx, cy) });
					_terrain[k] = t = new Terrain { Body = terrainBody, Order = ++_nextTerrainOrder };
					_terrainKeyByBody[terrainBody] = k;
					created = true;
				}
				t.UsedAt = _step;
				bool fullScan = created || t.LastFull < 0;
				int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
				int lx0 = fullScan ? 0 : Math.Max(0, ax0 - ox);
				int ly0 = fullScan ? 0 : Math.Max(0, ay0 - oy);
				int lx1 = fullScan ? CellChunk.Mask : Math.Min(CellChunk.Mask, ax1 - ox);
				int ly1 = fullScan ? CellChunk.Mask : Math.Min(CellChunk.Mask, ay1 - oy);
				bool changed = fullScan || t.Changed;
				for (int ly = ly0; ly <= ly1; ly++) {
					int row = ly << CellChunk.Bits;
					for (int lx = lx0; lx <= lx1; lx++) {
						int i = row | lx;
						byte v = TerrainValue(c, lx, ly);
						if (v != 0)
							t.Material[v] = c.IsSolidAt(lx, ly) ? (ushort)0 : c.Mat[i];
						if (t.Values[i] != v) {
							t.Values[i] = v;
							changed = true;
						}
					}
				}
				if (fullScan)
					t.LastFull = _step;
				if (changed) {
					t.Changed = false;
					if (UpdateTerrain(c, t) || fullScan) {
						t.Version++;
						t.BuiltAt = _step;
						LastTerrainBuilds++;
						TotalTerrainBuilds++;
					}
				}
			}
		}
	}

	/// <summary>A tile scanned whole and rebuilt now: what one honoured FullUpdate gives (tests of the contours alone).</summary>
	internal void ScanAndBuild(int cx, int cy)
	{
		CellChunk c = _cells.GetOrCreateChunk(cx, cy);
		long k = Key(cx, cy);
		if (!_terrain.TryGetValue(k, out Terrain t)) {
			var terrainBody = B2.CreateBody(new BodyDef { type = BodyType.Static, position = TerrainPosition(cx, cy) });
			_terrain[k] = t = new Terrain { Body = terrainBody, Order = ++_nextTerrainOrder };
			_terrainKeyByBody[terrainBody] = k;
		}
		for (int y = 0; y < CellChunk.Size; y++)
			for (int x = 0; x < CellChunk.Size; x++) {
				byte v = TerrainValue(c, x, y);
				t.Values[y << CellChunk.Bits | x] = v;
				if (v != 0)
					t.Material[v] = c.IsSolidAt(x, y) ? (ushort)0 : c.Mat[y << CellChunk.Bits | x];
			}
		t.LastFull = _step;
		Rebuild(cx, cy, t);
	}

	private void Rebuild(int cx, int cy, Terrain t)
	{
		t.Changed = false;
		CellChunk c = _cells.GetOrCreateChunk(cx, cy);
		if (c == null)
			return;
		if (UpdateTerrain(c, t) || t.Version == 0) {
			t.Version++;
			t.BuiltAt = _step;
			LastTerrainBuilds++;
			TotalTerrainBuilds++;
		}
	}

	/// <summary>
	/// A cell's rigid-body terrain value (Noita's liquid-class, written into a worker's box2d array): 1 for host
	/// tiles, static solid matter and stuck cells; 2 for sand that has rested more than 19 updates (unless its
	/// material says liquid_sand_never_box2d); 0 for anything else.
	/// </summary>
	public byte TerrainValue(CellChunk c, int lx, int ly)
	{
		if (c.IsSolidAt(lx, ly))
			return 1;
		int i = ly << CellChunk.Bits | lx;
		ushort m = c.ReadMaterial(i);
		if (m == 0)
			return 0;
		if (_cells.M.Kind[m] == CellKind.Solid || (c.Flags[i] & CellChunk.Stuck) != 0)
			return 1;
		return _cells.M.Sand[m] && c.Fall[i] == 0 && c.Rest[i] > 19 && _cells.Rules?.SandNeverBox2D[m] != true ? (byte)2 : (byte)0;
	}

	/// <summary>
	/// Brings a chunk's terrain up to date from its values: only the segments that changed are swapped, so bodies resting
	/// elsewhere on the chunk keep their contacts and stay asleep (rebuilding the whole body woke every one of them, again
	/// and again while something burned nearby).
	/// </summary>
	private bool UpdateTerrain(CellChunk c, Terrain t)
	{
		_edgeScratch.Clear();
		CollectGround(t.Values, _edgeScratch);
		CollectSand(t.Values, c.CX << CellChunk.Bits, c.CY << CellChunk.Bits, _edgeScratch);
		_goneScratch.Clear();
		foreach (var e in t.Edges.Keys)
			if (!_edgeScratch.Contains(e))
				_goneScratch.Add(e);
		foreach (var e in _goneScratch) {
			Fixture removed = t.Edges[e];
			t.Body.DestroyFixture(removed);
			t.Edges.Remove(e);
			t.EdgesByFixture.Remove(removed);
			_terrainEdgeCount--;
		}
		// Box2D does not wake a body whose ground fixture goes: wake the dynamic ones at each edge that went
		if (_goneScratch.Count > 0) {
			int ox = c.CX << CellChunk.Bits, oy = c.CY << CellChunk.Bits;
			int ux0 = int.MaxValue, uy0 = int.MaxValue, ux1 = int.MinValue, uy1 = int.MinValue;
			for (int i = 0; i < _goneScratch.Count; i++) {
				var e = _goneScratch[i];
				int ex0 = Math.Min(e.x0, e.x1), ex1 = Math.Max(e.x0, e.x1);
				int ey0 = Math.Min(e.y0, e.y1), ey1 = Math.Max(e.y0, e.y1);
				if (ex0 < ux0) ux0 = ex0;
				if (ey0 < uy0) uy0 = ey0;
				if (ex1 > ux1) ux1 = ex1;
				if (ey1 > uy1) uy1 = ey1;
			}
			_wakeSleepers.Clear();
			var unionBox = new Box2D.NetStandard.Collision.AABB(ToMeters(ox + ux0 - 2, oy + uy0 - 2), ToMeters(ox + ux1 + 2, oy + uy1 + 2));
			B2.QueryDynamicAABB(_collectSleepers, unionBox);
			if (_wakeSleepers.Count > 0) {
				for (int i = 0; i < _goneScratch.Count && _wakeSleepers.Count > 0; i++) {
					var e = _goneScratch[i];
					var box = new Box2D.NetStandard.Collision.AABB(ToMeters(ox + Math.Min(e.x0, e.x1) - 2, oy + Math.Min(e.y0, e.y1) - 2),
						ToMeters(ox + Math.Max(e.x0, e.x1) + 2, oy + Math.Max(e.y0, e.y1) + 2));
					B2.QueryDynamicAABB(_wake, box);
				}
				_wakeSleepers.Clear();
			}
		}
		int addedCount = 0;
		foreach (var e in _edgeScratch)
			if (!t.Edges.ContainsKey(e)) {
				Fixture added = AddEdge(t.Body, e, Surface(t.Material[e.sand ? 2 : 1]));
				t.Edges[e] = added;
				t.EdgesByFixture[added] = e;
				_terrainEdgeCount++;
				addedCount++;
			}
		return _goneScratch.Count > 0 || addedCount > 0;
	}

	/// <summary>A segment shorter than this (cells) gets the thin quad.</summary>
	public const int ShortSegment = 5;

	/// <summary>Quad thickness (cells): Noita's 0.1 Box2D units at its 10 px per unit, and the thin kind's 0.01.</summary>
	public const float QuadThickness = 1f, ThinQuadThickness = 0.1f;

	/// <summary>The quad of a sand joint to the chunk border (cells): Noita's 0.05 Box2D units.</summary>
	public const float SeamQuadThickness = 0.5f;

	/// <summary>How near (cells, on each axis) a moved-in point must be to a ring's border point to be joined to it.</summary>
	private const int SeamReach = 5;

	/// <summary>How far (cells) resting sand's outline is moved in before its top becomes terrain (Clipper's offset, −4).</summary>
	public const int SandInset = 4;

	/// <summary>A sand segment is kept when its normal's angle (atan2) is at least this and below 0: it faces up.</summary>
	private const double SandFacingFrom = -3.1415;

	private const int N = CellChunk.Size, P = N + 1;
	// per grid point: up to two outgoing unit edges (a saddle has two), as target point indices, and the incoming count
	private readonly int[] _out1 = new int[P * P], _out2 = new int[P * P], _in = new int[P * P];
	private readonly List<int> _chain = new();
	private readonly List<int> _corners = new();
	private readonly List<List<int>> _rings = new();
	private readonly Stack<List<int>> _ringPool = new();
	private readonly List<ClipperLib.IntPoint> _sandPolygon = new();
	private readonly List<List<ClipperLib.IntPoint>> _sandOne = new(1) { null };

	/// <summary>
	/// The contours of one terrain value in a chunk as Noita traces them (box2d_terrain): the boundary of the cells
	/// holding that value, read inside the chunk only (the chunk's border closes a region that goes on into the next
	/// chunk, and that border gets segments too), with a vertex at every turn and no simplification; a ring whose
	/// bounds are a single cell is dropped. Each ring is its corners in order, the value's cells on the right (y
	/// down), in <see cref="_rings"/>.
	/// </summary>
	private void TraceRings(byte[] values, byte value)
	{
		for (int i = 0; i < _rings.Count; i++) {
			List<int> ring = _rings[i];
			ring.Clear();
			_ringPool.Push(ring);
		}
		_rings.Clear();
		Array.Fill(_out1, -1);
		Array.Fill(_out2, -1);
		Array.Clear(_in);
		int count = 0;
		bool In(int x, int y) => (uint)x < N && (uint)y < N && values[y * N + x] == value;
		void Link(int x0, int y0, int x1, int y1)
		{
			int a = y0 * P + x0, b = y1 * P + x1;
			if (_out1[a] < 0)
				_out1[a] = b;
			else
				_out2[a] = b;
			_in[b]++;
			count++;
		}
		// unit edges, oriented so the value's cell is on the right (y down): below → east, above → west, left → south, right → north
		for (int y = 0; y <= N; y++)
			for (int x = 0; x < N; x++) {
				bool above = In(x, y - 1), below = In(x, y);
				if (above == below)
					continue;
				if (below)
					Link(x, y, x + 1, y);
				else
					Link(x + 1, y, x, y);
			}
		for (int x = 0; x <= N; x++)
			for (int y = 0; y < N; y++) {
				bool left = In(x - 1, y), right = In(x, y);
				if (left == right)
					continue;
				if (left)
					Link(x, y, x, y + 1);
				else
					Link(x, y + 1, x, y);
			}
		if (count == 0)
			return;
		// every contour is closed: nothing outside the chunk is read
		for (int p = 0; p < P * P; p++)
			while (_out1[p] >= 0)
				if (Trace(p)) {
					List<int> ring = _ringPool.Count > 0 ? _ringPool.Pop() : new List<int>(_corners.Count);
					ring.AddRange(_corners);
					_rings.Add(ring);
				}
	}

	/// <summary>Follows unused unit edges from a point round one closed contour into <see cref="_corners"/>; false when dropped.</summary>
	private bool Trace(int start)
	{
		_chain.Clear();
		_chain.Add(start);
		int at = start, dx = 0, dy = 0;
		while (true) {
			int next = _out1[at];
			if (next < 0)
				break;
			if (_out2[at] >= 0) {
				// a saddle (two solids touching at a corner): take the right turn, keeping the solid regions apart as Noita's
				// tracer does (cases 6 and 9: it turns towards the solid it came along)
				int alt = _out2[at];
				int ndx = next % P - at % P, ndy = next / P - at / P;
				bool rightTurn = dx * ndy - dy * ndx > 0;
				if (!rightTurn && (dx != 0 || dy != 0)) {
					_out2[at] = next;
					next = alt;
				}
				else
					_out2[at] = alt;
				_out1[at] = _out2[at];
				_out2[at] = -1;
			}
			else
				_out1[at] = -1;
			_in[next]--;
			dx = next % P - at % P;
			dy = next / P - at / P;
			_chain.Add(next);
			at = next;
			if (at == start)
				break;
		}
		if (_chain.Count < 3)
			return false;
		// the corners: the start (Noita's tracer emits it too) and every point where the direction turns
		_corners.Clear();
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
		for (int k = 0; k < _chain.Count - 1; k++) {
			int q = _chain[k];
			x0 = Math.Min(x0, q % P);
			x1 = Math.Max(x1, q % P);
			y0 = Math.Min(y0, q / P);
			y1 = Math.Max(y1, q / P);
			if (k == 0) {
				_corners.Add(q);
				continue;
			}
			int prev = _chain[k - 1], next = _chain[k + 1];
			if (q % P - prev % P != next % P - q % P || q / P - prev / P != next / P - q / P)
				_corners.Add(q);
		}
		return x1 - x0 > 1 || y1 - y0 > 1;
	}

	/// <summary>Noita's thin quad: a segment shorter than 5 px, or one with both ends within 4 px (0.4 units) of the chunk's bottom.</summary>
	private static bool Thin(int x0, int y0, int x1, int y1) =>
		MathF.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0)) < ShortSegment || y0 >= N - 4 && y1 >= N - 4;

	/// <summary>Static ground's segments (value 1): every segment of every ring, its quad inside the ground.</summary>
	private void CollectGround(byte[] values, HashSet<TerrainEdge> edges)
	{
		if (values.AsSpan().IndexOf((byte)1) < 0)
			return;
		TraceRings(values, 1);
		foreach (var ring in _rings)
			for (int k = 0; k < ring.Count; k++) {
				int a = ring[k], b = ring[(k + 1) % ring.Count];
				int ax = a % P, ay = a / P, bx = b % P, by = b / P;
				edges.Add(new(ax, ay, bx, by, Thin(ax, ay, bx, by), false));
			}
	}

	/// <summary>
	/// Resting sand's segments (value 2) as Noita makes them (the native pass with its one-way flag): each ring, in
	/// world cells, moved in by 4 on its own with Clipper 5.1.6's OffsetPolygons (square joins, its orientation fix),
	/// the first ring that comes out taking its place; of it the segments that face up (every thin one), each a quad
	/// on top of the moved-in outline: bodies stand a few cells deep in resting sand, and a layer thinner than 8 cells
	/// is no terrain. The moving in leaves a gap at the chunk's border, which Noita closes (its third list): before
	/// the offset it notes the ring's points on a chunk border (x a multiple of 64), the farthest left and the
	/// farthest right (the higher one on a tie); the first moved-in point within 5 cells of each on both axes is
	/// joined to that border x at the lower of the two heights (both joints when one point is both). True when the
	/// chunk has resting sand.
	/// </summary>
	private bool CollectSand(byte[] values, int ox, int oy, HashSet<TerrainEdge> edges)
	{
		if (values.AsSpan().IndexOf((byte)2) < 0)
			return false;
		TraceRings(values, 2);
		if (_rings.Count == 0)
			return true;
		var one = _sandOne;
		var polygon = _sandPolygon;
		for (int rIdx = 0; rIdx < _rings.Count; rIdx++) {
			var ring = _rings[rIdx];
			polygon.Clear();
			for (int k = 0; k < ring.Count; k++) {
				int q = ring[k];
				polygon.Add(new ClipperLib.IntPoint(ox + q % P, oy + q / P));
			}
			ClipperLib.IntPoint left = default, right = default;
			bool hasLeft = false, hasRight = false;
			for (int k = 0; k < polygon.Count; k++) {
				var p = polygon[k];
				if ((p.X & 63) != 0)
					continue;
				if (!hasLeft || p.X < left.X || p.X == left.X && p.Y < left.Y) {
					left = p;
					hasLeft = true;
				}
				if (!hasRight || p.X > right.X || p.X == right.X && p.Y < right.Y) {
					right = p;
					hasRight = true;
				}
			}
			one[0] = polygon;
			var shrunk = ClipperLib.Clipper.OffsetPolygons(one, -SandInset, ClipperLib.JoinType.jtSquare, 0, true);
			if (shrunk.Count == 0)
				continue;
			var moved = shrunk[0];
			void Join(ClipperLib.IntPoint border, ClipperLib.IntPoint p, byte side)
			{
				var edge = new TerrainEdge((int)(border.X - ox), (int)(Math.Max(border.Y, p.Y) - oy), (int)(p.X - ox), (int)(p.Y - oy), false, true, side);
				if (edge.x0 != edge.x1 || edge.y0 != edge.y1)
					edges.Add(edge);
			}
			foreach (var p in moved) {
				if (hasLeft && Math.Abs(left.X - p.X) <= SeamReach && Math.Abs(left.Y - p.Y) <= SeamReach) {
					Join(left, p, 1);
					hasLeft = false;
				}
				if (hasRight && Math.Abs(right.X - p.X) <= SeamReach && Math.Abs(right.Y - p.Y) <= SeamReach) {
					Join(right, p, 2);
					hasRight = false;
				}
			}
			for (int k = 0; k < moved.Count; k++) {
				ClipperLib.IntPoint a = moved[k], b = moved[(k + 1) % moved.Count];
				int ax = (int)a.X - ox, ay = (int)a.Y - oy, bx = (int)b.X - ox, by = (int)b.Y - oy;
				// a thin quad is made without the one-way filter; a full one only when Noita's normal (dy, −dx; its −dx keeps
				// the sign of zero) has an angle in [−3.1415, 0): the segment faces up
				bool thin = Thin(ax, ay, bx, by);
				double angle = Math.Atan2(-(double)(bx - ax), by - ay);
				if (thin || angle >= SandFacingFrom && angle < 0)
					edges.Add(new(ax, ay, bx, by, thin, true));
			}
		}
		one[0] = null;
		return true;
	}

	/// <summary>
	/// A contour segment's fixture as Noita makes it: a four-vertex polygon, the segment and its copy moved by the
	/// quad's thickness along Noita's normal (dy, −dx) of the segment as its lists give it, with no extension past the
	/// ends. Ground's quads lie inside the ground (the traced ring has the ground on its right); sand's lie on top of
	/// the moved-in outline. Friction and restitution are its value's material's.
	/// </summary>
	private static Box2D.NetStandard.Numerics.Vector2d TerrainVertex(Box2D.NetStandard.Numerics.Vector2d at, int x, int y)
	{
		double nativeX = at.X - NativeShiftX, nativeY = at.Y - NativeShiftY;
		double gx = Math.Round(nativeX * NativeRateX + WorldScale.HalfPhysicsViewWidthD), gy = Math.Round(nativeY * NativeRateY + WorldScale.HalfPhysicsViewHeightD);
		return new((float)((float)(gx + x - WorldScale.HalfPhysicsViewWidthD) / (float)NativeRateX - nativeX),
			(float)((float)(gy + y - WorldScale.HalfPhysicsViewHeightD) / (float)NativeRateY - nativeY));
	}

	private Fixture AddEdge(Body body, TerrainEdge edge, (float friction, float restitution) surface)
	{
		float lx = edge.x1 - edge.x0, ly = edge.y1 - edge.y0, len = MathF.Sqrt(lx * lx + ly * ly);
		float thick = (edge.seam != 0 ? SeamQuadThickness : edge.thin ? ThinQuadThickness : QuadThickness) / len;
		// ground: the right-hand normal (y down) points into the ground; sand: Noita's (dy, −dx), up off its top
		float nx = edge.sand ? ly * thick : -ly * thick, ny = edge.sand ? -lx * thick : lx * thick;
		PolygonShape shape = new NativePolygonShape();

		var at = body.GetPositionPrecise();
		var a = TerrainVertex(at, edge.x0, edge.y0); var b = TerrainVertex(at, edge.x1, edge.y1);
		var normal = new Box2D.NetStandard.Numerics.Vector2d(nx * (double).1f, ny * (double).1f);
		Box2D.NetStandard.Numerics.Vector2d RoundedAdd(Box2D.NetStandard.Numerics.Vector2d p) => new((float)(p.X + normal.X), (float)(p.Y + normal.Y));
		Span<Box2D.NetStandard.Numerics.Vector2d> quad = [a, b, RoundedAdd(b), RoundedAdd(a)];
		shape.Set((ReadOnlySpan<Box2D.NetStandard.Numerics.Vector2d>)quad);
		FixtureDef def = _edgeFixtureDef;
		def.shape = shape;
		def.friction = surface.friction;
		def.restitution = surface.restitution;
		// ground 1/ffff, resting sand 4/ffdf (does not meet sand-traversing category 32).
		def.filter = new Filter {
			categoryBits = edge.sand ? (ushort)4 : (ushort)1,
			maskBits = edge.sand ? (ushort)0xffdf : ushort.MaxValue
		};
		Fixture fixture = body.CreateFixture(def);
		def.shape = null;
		def.filter = null;
		return fixture;
	}

}
