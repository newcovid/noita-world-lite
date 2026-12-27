using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Shots and blasts against rigid bodies. In Noita a body is cells in the world: a projectile meets it like the
/// ground, and an explosion eats the cells it can break, which "modifies" the body. Here:
/// <list type="bullet">
/// <item>a shot stops at a dynamic body (<see cref="Ray"/>) and pushes it by its physics_impulse_coeff (<see cref="Push"/>);</item>
/// <item>an explosion eats the body pixels inside it whose material it can break (<see cref="Blast"/>). The body is made
/// again from what is left: a piece cut off falls on as debris (itself cut again by later blasts), a joint whose anchor
/// pixel went lets go. A body that lost
/// some is modified: its joints with break_on_body_modified let go (a shot lantern falls), its
/// script_physics_body_modified runs (and catches fire), and once its entity's root body has lost
/// physics_body_destruction_required of its pixels, each further loss kills it at physics_body_modified_death_probability.</item>
/// </list>
/// </summary>
public static class BodyDamage
{
	private sealed class Wear
	{
		public int Lost, Total;
		public bool Dead, Wreck;
	}

	private static readonly ConditionalWeakTable<NoitaEntity, Wear> Worn = new();

	/// <summary>Bodies modified, and pushes shots gave bodies, so far (tests).</summary>
	public static int Modified, Pushed;

	private static readonly HashSet<string> Noted = new();

	/// <summary>One log line the first time an approximation here is used.</summary>
	internal static void Note(string key, string what)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Warn($"BodyDamage [{key}]: {what}.");
	}

	private static NoitaEntity EntityOf(Body b) => b.UserData as NoitaEntity;

	/// <summary>The entity a body belongs to, if any.</summary>
	internal static NoitaEntity OwnerOf(Body b) => b == null ? null : EntityOf(b);

	/// <summary>
	/// Classifies a live Box2D body for unified player interaction rules (<see cref="RigidBodyInteractionRules"/>):
	/// Telekinetic Kick, normal Kick, and Pickaxe/Drill mining.
	/// </summary>
	internal static RigidBodyDescriptor Describe(Body body, bool heldByOther = false)
	{
		if (body == null || OwnerOf(body) is not { Alive: true, Parent: null, Host: null } owner)
			return default;
		bool isDynamic = body.Type() == BodyType.Dynamic;
		bool hasJoints = body.GetJointList() != null;
		float mass = body.GetMass();
		var loose = owner.First<FallingGround>();
		bool isFallingGround = loose != null && loose.Body == body;
		bool isCorpse = isFallingGround && EdibleRagdolls.IsCorpse(loose);
		bool isActorOrMinion = owner is NpcProxy or PlayerProxy ||
			Perks.LitePerkCompanions.OwnerOf(owner) != null ||
			Perks.LitePerkMatter.CorpseOwner(owner) != null ||
			owner.First<NecromancyCorpseBehaviour>(includeDisabled: true) != null;
		bool isItem = owner.First("ItemComponent", includeDisabled: true) != null;
		bool isTablet = isItem && LiteItemAcquisition.IsTablet(owner.FilePath);
		return new RigidBodyDescriptor(
			IsDynamic: isDynamic,
			HasJoints: hasJoints,
			Mass: mass,
			IsAliveRoot: true,
			IsFallingGround: isFallingGround,
			IsCorpse: isCorpse,
			IsActorOrMinion: isActorOrMinion,
			IsItem: isItem,
			IsTablet: isTablet,
			HeldByOther: heldByOther);
	}

	/// <summary>The image shapes one of the entity's bodies is made of: the shape, its pixels now, the image pixel at the body origin, material.</summary>
	internal static IEnumerable<(PhysicsImageShapeBehaviour shape, bool[,] mask, Vector2 pivot, string material)> Shapes(NoitaEntity e, Body body)
	{
		if (BodyRig.Of(e) != null) {
			foreach (PhysicsImageShapeBehaviour s in e.Components.OfType<PhysicsImageShapeBehaviour>())
				if (s.Body == body && s.Mask is { } m)
					yield return (s, m, s.Pivot, s.S("material"));
		}
		else if (e.First<PhysicsBodyBehaviour>() is { Body: { } b, ImageShape: { Mask: { } mask } shape } pb && b == body)
			yield return (shape, mask, pb.ImagePivot, shape.S("material"));
	}

	private static int Durability(string material)
	{
		ushort m = Cells.Matter.Id(material);
		return m != 0 && Cells.MatterSystem.Rules is { } rules ? rules.Durability[m] : 255;
	}

	private static System.Numerics.Vector2 ToPx(Vector2 world) => new(world.X / NoitaScale.Px, world.Y / NoitaScale.Px);

	// ---- shots ---------------------------------------------------------------------------------------------------------

	private static NoitaEntity _shot;
	private static string _tag;
	private static string _excludedTag;
	private static bool _collideWithEntities = true;
	private static bool _fromPlayer;
	private static readonly Func<Body, bool> StopsShot = Stops;

	/// <summary>
	/// Select the continuous fallback for bodies whose collision is outside the native corpse pixel ray.
	/// </summary>
	private static bool Stops(Body b) => !SpellTerrain.IsProjectileCorpse(b) && Stops(b, true);
	private static bool Stops(Body b, bool recordRead)
	{
		if (EntityOf(b) is not { Alive: true } e || e.Root == _shot.Root || e.Host != null)
			return false;
		bool canCollideEntities = _collideWithEntities && _tag is not { Length: 0 };
		bool hasExcluded = !string.IsNullOrEmpty(_excludedTag);
		if (OwnerBodies.Current is { } owner && owner.TryBody(b, out var rigid)) {
			if (rigid.Hosted) return false;
			if (canCollideEntities && rigid.Mortal && e is CastActor actor && !actor.Combat.Has(CastCombatProfile.Traits.Dead)) {
				// A pending payload uses the authority's entity-hit birth before its terrain-hit birth.
				bool worldOwnedProp = actor.ProjectilePartsReady && actor.Registration == rigid.Registration &&
					rigid.PersistentId != Guid.Empty && actor.PersistentId == rigid.PersistentId &&
					actor.Combat?.Has(CastCombatProfile.Traits.WorldOwnedProp) == true &&
					!_shot.Components.OfType<ProjectileBehaviour>().Any(static shot => shot.Enabled && shot.HasPendingContactPayload);
				bool sameTeam = _fromPlayer && (actor.HasTag("projectile_player") || actor.HasTag("summon_player"));
				bool hasHitbox = actor.First("HitboxComponent") != null || !actor.ProjectilePartsReady && actor.Collider.HasParts;
				if (!worldOwnedProp && hasHitbox &&
					(!actor.ProjectilePartsReady || actor.HasTag(_tag ?? "hittable") && (!hasExcluded || !actor.HasTag(_excludedTag))) &&
					(!sameTeam || actor.First("ExplodeOnDamageComponent", includeDisabled: true) != null)) return false;
			}
			if (canCollideEntities && rigid.Mortal && e is OwnerBodies.Mirror)
				throw new PredictionTerrainUnavailableException((int)(rigid.X / 4), (int)(rigid.Y / 4));
		}
		// World props and hitboxless rigid bodies (such as TNT boxes and thrown potions) stop projectiles
		// through the body sweep; only hostless mortals with an enabled HitboxComponent defer to FindEntityHit.
		if (canCollideEntities && (!hasExcluded || !e.HasTag(_excludedTag)) &&
			e.First<MortalBehaviour>() is { } m && m.HittableBy(_shot, _tag, _fromPlayer) &&
			e.First("HitboxComponent") != null && !NaturalPropState.IsWorldOwned(e))
			return false;
		if (recordRead) OwnerBodies.Current?.ReadBody(b);
		return true;
	}

	private const float OwnedBodyBoxCoordLimit = 4_000_000f;
	private static readonly IntBoxSpatialIndex OwnedBodyBoxIndex = new(cellShift: 5);
	private static int _ownedBodySnapshotVersion = -1;
	private static long _ownedBodyBoxFrame = long.MinValue;
	private static PhysicsWorld _ownedBodyBoxWorld;
	private static bool _ownedBodyBoxHasExtreme;

	internal static void PrepareOwnedBodyBounds(long frame)
	{
		var pw = Cells.PhysicsSystem.World;
		_ownedBodyBoxWorld = pw;
		_ownedBodyBoxFrame = frame;
		_ownedBodyBoxHasExtreme = false;
		if (pw == null || pw.OwnedBodies.Count == 0) {
			_ownedBodySnapshotVersion = pw?.BodySetVersion ?? -1;
			OwnedBodyBoxIndex.Clear();
			return;
		}
		var owned = pw.OwnedBodies;
		_ownedBodySnapshotVersion = pw.BodySetVersion;
		OwnedBodyBoxIndex.BeginBuild(owned.Count);
		float pxPerM = PhysicsWorld.PxPerMeter;
		for (int i = 0; i < owned.Count; i++) {
			Body b = owned[i];
			if (SpellTerrain.IsProjectileCorpse(b)) continue;
			var xf = b.GetTransform();
			float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
			float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
			bool any = false;
			for (var f = b.GetFixtureList(); f != null; f = f.GetNext()) {
				int children = f.Shape.GetChildCount();
				for (int c = 0; c < children; c++) {
					f.Shape.ComputeAABB(out var box, xf, c);
					minX = MathF.Min(minX, box.LowerBound.X * pxPerM);
					minY = MathF.Min(minY, box.LowerBound.Y * pxPerM);
					maxX = MathF.Max(maxX, box.UpperBound.X * pxPerM);
					maxY = MathF.Max(maxY, box.UpperBound.Y * pxPerM);
					any = true;
				}
			}
			if (!any) continue;
			minX -= 1f; minY -= 1f; maxX += 1f; maxY += 1f;
			if (!float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY) ||
				MathF.Abs(minX) > OwnedBodyBoxCoordLimit || MathF.Abs(minY) > OwnedBodyBoxCoordLimit ||
				MathF.Abs(maxX) > OwnedBodyBoxCoordLimit || MathF.Abs(maxY) > OwnedBodyBoxCoordLimit) {
				_ownedBodyBoxHasExtreme = true;
				OwnedBodyBoxIndex.Clear();
				return;
			}
			OwnedBodyBoxIndex.Add(
				(int)Math.Floor((double)minX), (int)Math.Floor((double)minY),
				(int)Math.Ceiling((double)maxX), (int)Math.Ceiling((double)maxY));
		}
		OwnedBodyBoxIndex.EndBuild();
	}

	internal static bool AnyOwnedBodyInBoxFast(long frame, Vector2 fromWorld, Vector2 toWorld)
	{
		var pw = Cells.PhysicsSystem.World;
		if (pw == null || pw.OwnedBodies.Count == 0)
			return false;
		if (OwnerBodies.Current != null || _ownedBodyBoxHasExtreme || !ReferenceEquals(_ownedBodyBoxWorld, pw) ||
			_ownedBodyBoxFrame != frame || _ownedBodySnapshotVersion != pw.BodySetVersion)
			return true;
		if (OwnedBodyBoxIndex.Count == 0)
			return false;
		float minX = MathF.Min(fromWorld.X, toWorld.X) / NoitaScale.Px;
		float maxX = MathF.Max(fromWorld.X, toWorld.X) / NoitaScale.Px;
		float minY = MathF.Min(fromWorld.Y, toWorld.Y) / NoitaScale.Px;
		float maxY = MathF.Max(fromWorld.Y, toWorld.Y) / NoitaScale.Px;
		if (!float.IsFinite(minX) || !float.IsFinite(minY) || !float.IsFinite(maxX) || !float.IsFinite(maxY) ||
			MathF.Abs(minX) > OwnedBodyBoxCoordLimit || MathF.Abs(minY) > OwnedBodyBoxCoordLimit ||
			MathF.Abs(maxX) > OwnedBodyBoxCoordLimit || MathF.Abs(maxY) > OwnedBodyBoxCoordLimit)
			return true;
		return OwnedBodyBoxIndex.Overlaps(
			(int)Math.Floor((double)minX), (int)Math.Floor((double)minY),
			(int)Math.Ceiling((double)maxX), (int)Math.Ceiling((double)maxY));
	}

	/// <summary>The first rigid body a shot meets between two world points: where (world px), the surface normal, the body.</summary>
	public static bool Ray(NoitaEntity shot, string collideWithTag, bool fromPlayer, Vector2 from, Vector2 to, out Vector2 at, out Vector2 normal, out Body body)
	{
		at = to;
		normal = Vector2.Zero;
		body = null;
		var owner = OwnerBodies.Current;
		if (owner != null) { owner.Require(from, to); owner.CommitCuts(); }
		_shot = shot;
		_tag = collideWithTag;
		if (shot?.FastProjectileComponent is ProjectileBehaviour pb) {
			_collideWithEntities = pb.CollideWithEntitiesCached;
			_excludedTag = pb.ExcludedTagCached;
		}
		else if (shot?.FastProjectileComponent is { } projComp) {
			_collideWithEntities = projComp.B("collide_with_entities", true);
			_excludedTag = projComp.S("dont_collide_with_tag");
		}
		else {
			_collideWithEntities = true;
			_excludedTag = null;
		}
		_fromPlayer = fromPlayer;
		try {
			bool hit = false;
			if (Cells.PhysicsSystem.World is { OwnedBodies.Count: > 0 } pw &&
				pw.RayCast(ToPx(from), ToPx(to), StopsShot, out body, out var p, out var n, includeStatic: true)) {
				hit = true; at = new Vector2(p.X, p.Y) * NoitaScale.Px; normal = new Vector2(n.X, n.Y);
			}
			owner?.ReadSweep(from, at, static m => Stops(m.Body, false));
			return hit;
		}
		finally {
			_shot = null;
			_excludedTag = null;
			_collideWithEntities = true;
		}
	}

	/// <summary>The fixture chose the body. Use its first occupied cell for the force when the same sweep reaches it.</summary>
	internal static Vector2 ProjectileForcePoint(Body body, Vector2 from, Vector2 to, Vector2 contact, bool clipped)
	{
		var grid = Cells.MatterSystem.World;
		bool local = TerrainPrediction.Simulating;
		Action<CellWorld.MatterRayRead> read = OwnerCastReconciliation.ReadingTerrain ? OwnerCastReconciliation.MatterRayRead : null;
		Body blocker = null;
		bool Open(int x, int y, bool endpointOnly)
		{
			const int px = WorldScale.WorldPixelsPerNoitaPixel;
			// A discrete step can reach beyond the end. An earlier terrain hit bounds this lookup.
			if (clipped && TileRay.SegmentBox(from, to, new Rectangle(x * px, y * px, px, px)) < 0 ||
				grid?.BlocksProjectile(x, y, endpointOnly, read) == true ||
				TileRay.SolidPixelAt(NoitaScale.ToWorld(x, y), local, outsideIsSolid: false)) return false;
			if (!SpellTerrain.TryBodyPixel(x, y, out var occupied, out ushort material) ||
				endpointOnly && BodyPlatform.Type(grid?.Rules?.Defs[material]) != 1) return true;
			blocker = occupied;
			return false;
		}

		float scale = NoitaScale.Px;
		bool blocked = CellRay.Walk(from.X / scale, from.Y / scale, to.X / scale, to.Y / scale,
			(Func<int, int, bool, bool>)Open, static (open, x, y, endpointOnly) => open(x, y, endpointOnly),
			out _, out _, out int cellX, out int cellY);
		return blocked && blocker != null && blocker == body ? NoitaScale.ToWorld(cellX, cellY) : contact;
	}

	/// <summary>A shot that hit an entity with a body (a crate or a lantern it hits as an entity) pushes that body too.</summary>
	public static void Push(NoitaEntity e, Vector2 atWorld, Vector2 velocity, float coeff, float mass) =>
		PushEntity(e, atWorld, velocity, coeff, mass, accumulate: false);

	internal static void PushProjectile(NoitaEntity e, Vector2 atWorld, Vector2 velocity, float coeff, float mass) =>
		PushEntity(e, atWorld, velocity, coeff, mass, accumulate: true);

	/// <summary>
	/// Native ExplosionSystem throws only dynamic bodies whose grid cells were struck by blast rays; primitive/fixtureless
	/// PhysicsCreature bodies (such as Kolmi, Forgotten, Meat Boss, Limbs Boss) have no grid cells and take zero blast throw.
	/// </summary>
	internal static bool CanBlastThrow(Body body)
	{
		if (body == null) return false;
		if (OwnerOf(body) is not { } owner) return true;
		if (owner.First<FallingGround>() != null || Shapes(owner, body).Any()) return true;
		return owner is not NpcProxy and not PlayerProxy;
	}

	private static void PushEntity(NoitaEntity e, Vector2 atWorld, Vector2 velocity, float coeff, float mass, bool accumulate)
	{
		if (e is NpcProxy or PlayerProxy)
			return;
		if ((BodyRig.Of(e)?.Root ?? e.First<PhysicsBodyBehaviour>()?.Body ?? OwnerBodies.Current?.Target(e)?.Body) is { } body && body.Type() == BodyType.Dynamic)
			Push(body, atWorld, velocity, coeff, mass, accumulate);
	}

	/// <summary>
	/// A shot pushes the body it hit, at a world point, with Noita's force for one step (<see cref="BodyCellRule.ShotForce"/>;
	/// velocity in Noita px/s, <paramref name="mass"/> the shot's VelocityComponent mass), scaled to our body as script
	/// forces are (<see cref="BodyCellRule.ForceScale"/>).
	/// </summary>
	public static void Push(Body body, Vector2 atWorld, Vector2 velocity, float coeff, float mass) =>
		Push(body, atWorld, velocity, coeff, mass, accumulate: false);

	internal static void PushProjectile(Body body, Vector2 atWorld, Vector2 velocity, float coeff, float mass) =>
		Push(body, atWorld, velocity, coeff, mass, accumulate: true);

	internal static bool HasShotForce(Vector2 velocity, float coeff, float mass) =>
		!(coeff <= 0 || mass <= 0 || velocity == Vector2.Zero);

	private static void Push(Body body, Vector2 atWorld, Vector2 velocity, float coeff, float mass, bool accumulate)
	{
		if (!HasShotForce(velocity, coeff, mass) || EntityOf(body) is not { } e)
			return;
		Pushed++;
		var (fx, fy) = BodyCellRule.ShotForce(velocity.X, velocity.Y, coeff, mass);
		float k = BodyCellRule.ForceScale(BodyRig.StandsFor(e, Shapes(e, body).Select(s => s.shape).FirstOrDefault()), PhysicsWorld.PxPerMeter);
		System.Numerics.Vector2 at = ToPx(atWorld) / PhysicsWorld.PxPerMeter;
		if (accumulate) {
			Cells.PhysicsSystem.World.ApplyForce(body, new System.Numerics.Vector2(fx * k, fy * k), at);
		}
		else {
			Note("push", "a shot pushes a body with Noita's force for one step; vanilla's spark bolt was seen not to move a crate, which this gives 0.46 units/s");
			k *= NoitaScale.Dt;
			Cells.PhysicsSystem.World.ApplyImpulse(body, new System.Numerics.Vector2(fx * k, fy * k), at);
		}
	}

	// ---- blasts --------------------------------------------------------------------------------------------------------

	/// <summary>
	/// The body pixels over the cells round a blast (centre and radius in Noita px), with their hp and durability, for the
	/// blast's rays (<see cref="Core.Cells.CellWorld.CastBlast"/>): in Noita a body's cells are in the grid and spend the
	/// rays as ground does. Null when no body is near.
	/// </summary>
	internal static Core.Cells.BodyCellAt PixelsNear(float x, float y, float radius)
	{
		if (OwnerBodies.Current is { } owner) return owner.Resistance;
		var laid = BlastPixels(x, y, radius);
		if (laid == null) return null;
		return (int cx, int cy, out int hp, out int durability) => {
			bool there = laid.TryGetValue(CellKey(cx, cy), out var cell);
			(hp, durability) = cell;
			return there;
		};
	}

	private static (int Hp, int Durability) MaterialStatsOf(Core.Cells.NoitaMaterials rules, string material) =>
		Cells.Matter.Id(material) is var m and > 0 && m < rules.Hp.Length ? (rules.Hp[m], rules.Durability[m]) : (100, 0);

	internal static bool TryPixelAt(int x, int y, out int hp, out int durability)
	{
		hp = durability = 0;
		if (Cells.PhysicsSystem.World is not { OwnedBodies.Count: > 0 } world || Cells.MatterSystem.Rules is not { } rules)
			return false;
		if (!Cells.BodyCells.TryImagePixel(x, y, out var body, out var source, out var local, out _) ||
			!world.Owns(body) || EntityOf(body) is not { Alive: true, Host: null })
			return false;
		var (ix, iy) = local;
		if (source is FallingGround loose) {
			if (loose.Body != body || loose.Mask is not { } lMask ||
				(uint)ix >= (uint)lMask.GetLength(0) || (uint)iy >= (uint)lMask.GetLength(1) || !lMask[ix, iy])
				return false;
			int w = lMask.GetLength(0);
			int idx = iy * w + ix;
			ushort m = loose.MaterialAt(ix, iy);
			var whole = MaterialStatsOf(rules, loose.Material);
			if (loose.Material.Length == 0)
				whole.Durability = Hardness(loose);
			hp = loose.PixelHp?[idx] ?? (loose.PixelMaterials != null ? rules.Hp[m] : whole.Hp);
			durability = loose.PixelHardness?[idx] ?? (loose.PixelMaterials != null ? rules.Durability[m] : whole.Durability);
			return true;
		}
		if (source is PhysicsImageShapeBehaviour shape) {
			if (shape.Mask is not { } sMask ||
				(uint)ix >= (uint)sMask.GetLength(0) || (uint)iy >= (uint)sMask.GetLength(1) || !sMask[ix, iy])
				return false;
			int w = sMask.GetLength(0);
			int idx = iy * w + ix;
			var whole = MaterialStatsOf(rules, shape.S("material"));
			ushort m = shape.PixelMaterials?[idx] ?? 0;
			hp = (m != 0 ? rules.Hp[m] : whole.Hp) - shape.HpLost(ix, iy);
			durability = m != 0 ? rules.Durability[m] : whole.Durability;
			return true;
		}
		return false;
	}

	private static void ProjectLocalSubRect(
		double anchorX, double anchorY, double angle, Vector2 pivot, int width, int height,
		float wx0, float wy0, float wx1, float wy1,
		out int ix0, out int iy0, out int ix1, out int iy1)
	{
		(double sin, double cos) = Math.SinCos(angle);
		double invAxis = 1.0 / NormalImageProjection.AxisRatio;
		double minIx = double.PositiveInfinity, minIy = double.PositiveInfinity;
		double maxIx = double.NegativeInfinity, maxIy = double.NegativeInfinity;
		Span<(double X, double Y)> corners = [
			(wx0 - 2.0, wy0 - 2.0),
			(wx1 + 3.0, wy0 - 2.0),
			(wx0 - 2.0, wy1 + 3.0),
			(wx1 + 3.0, wy1 + 3.0)
		];
		for (int c = 0; c < 4; c++) {
			double dx = corners[c].X - anchorX;
			double dy = (corners[c].Y - anchorY) * invAxis;
			double lx = dx * cos + dy * sin + pivot.X - 0.5;
			double ly = -dx * sin + dy * cos + pivot.Y - 0.5;
			if (lx < minIx) minIx = lx;
			if (lx > maxIx) maxIx = lx;
			if (ly < minIy) minIy = ly;
			if (ly > maxIy) maxIy = ly;
		}
		ix0 = Math.Clamp((int)Math.Floor(minIx) - 2, 0, width - 1);
		ix1 = Math.Clamp((int)Math.Ceiling(maxIx) + 2, 0, width - 1);
		iy0 = Math.Clamp((int)Math.Floor(minIy) - 2, 0, height - 1);
		iy1 = Math.Clamp((int)Math.Ceiling(maxIy) + 2, 0, height - 1);
	}

	private static Dictionary<long, (int hp, int durability)> BlastPixels(float x, float y, float radius)
	{
		if (Cells.PhysicsSystem.World is not { OwnedBodies.Count: > 0 } world || radius <= 0 ||
			Cells.MatterSystem.Rules is not { } rules || !Cells.BodyCells.HasCells)
			return null;
		Dictionary<long, (int hp, int durability)> laid = null;
		float reach = radius + 2, r2 = reach * reach;
		float minWX = x - reach, maxWX = x + reach, minWY = y - reach, maxWY = y + reach;
		var owned = world.OwnedBodies;
		for (int bIdx = 0; bIdx < owned.Count; bIdx++) {
			Body body = owned[bIdx];
			if (!Cells.BodyCells.TryPlacedWorldBounds(body, out var position, out double angle, out int bx0, out int by0, out int bx1, out int by1))
				continue;
			if (bx1 < minWX || bx0 > maxWX || by1 < minWY || by0 > maxWY)
				continue;
			if (EntityOf(body) is not { Alive: true, Host: null } entity)
				continue;
			var anchor = PhysicsWorld.ToPixelsPrecise(position);
			float subWX0 = MathF.Max(bx0, minWX), subWX1 = MathF.Min(bx1, maxWX);
			float subWY0 = MathF.Max(by0, minWY), subWY1 = MathF.Min(by1, maxWY);
			if (entity.First<FallingGround>() is { } loose && loose.Body == body) {
				if (loose.Mask is { } mask)
					CollectLooseBlast(mask, loose, anchor.X, anchor.Y, angle, subWX0, subWY0, subWX1, subWY1);
			}
			else if (BodyRig.Of(entity) != null) {
				foreach (var s in entity.ComponentsOf<PhysicsImageShapeBehaviour>())
					if (s.Body == body && s.Mask is { } m)
						CollectShapeBlast(m, s, s.Pivot, anchor.X, anchor.Y, angle, subWX0, subWY0, subWX1, subWY1);
			}
			else if (entity.First<PhysicsBodyBehaviour>() is { Body: { } pbBody, ImageShape: { Mask: { } pbMask } pbShape } pb && pbBody == body) {
				CollectShapeBlast(pbMask, pbShape, pb.ImagePivot, anchor.X, anchor.Y, angle, subWX0, subWY0, subWX1, subWY1);
			}

			void CollectLooseBlast(bool[,] mask, FallingGround part, double ax, double ay, double ang, float wx0, float wy0, float wx1, float wy1)
			{
				int width = mask.GetLength(0), height = mask.GetLength(1);
				if (width == 0 || height == 0) return;
				var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(ax, ay, ang, part.Pivot.X, part.Pivot.Y));
				ProjectLocalSubRect(ax, ay, ang, part.Pivot, width, height, wx0, wy0, wx1, wy1, out int ix0, out int iy0, out int ix1, out int iy1);
				var whole = MaterialStatsOf(rules, part.Material);
				if (part.Material.Length == 0)
					whole.Durability = Hardness(part);
				int[] pHp = part.PixelHp, pHard = part.PixelHardness;
				ushort[] pMat = part.PixelMaterials;
				for (int iy = iy0; iy <= iy1; iy++) {
					var row = transform.RowTerms(iy);
					for (int ix = ix0; ix <= ix1; ix++) {
						if (!mask[ix, iy]) continue;
						var at = transform.Cell(transform.ColumnTerms(ix), row);
						if ((at.X - x) * (at.X - x) + (at.Y - y) * (at.Y - y) > r2 ||
							!Cells.BodyCells.TryCell(at.X, at.Y, out var owner, out _) || owner != body) continue;
						int idx = iy * width + ix;
						ushort m = part.MaterialAt(ix, iy);
						int hpVal = pHp != null ? pHp[idx] : (pMat != null ? rules.Hp[m] : whole.Hp);
						int durVal = pHard != null ? pHard[idx] : (pMat != null ? rules.Durability[m] : whole.Durability);
						(laid ??= new())[CellKey(at.X, at.Y)] = (hpVal, durVal);
					}
				}
			}

			void CollectShapeBlast(bool[,] mask, PhysicsImageShapeBehaviour shape, Vector2 pivot, double ax, double ay, double ang, float wx0, float wy0, float wx1, float wy1)
			{
				int width = mask.GetLength(0), height = mask.GetLength(1);
				if (width == 0 || height == 0) return;
				var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(ax, ay, ang, pivot.X, pivot.Y));
				ProjectLocalSubRect(ax, ay, ang, pivot, width, height, wx0, wy0, wx1, wy1, out int ix0, out int iy0, out int ix1, out int iy1);
				var whole = MaterialStatsOf(rules, shape.S("material"));
				ushort[] materials = shape.PixelMaterials;
				for (int iy = iy0; iy <= iy1; iy++) {
					var row = transform.RowTerms(iy);
					for (int ix = ix0; ix <= ix1; ix++) {
						if (!mask[ix, iy]) continue;
						var at = transform.Cell(transform.ColumnTerms(ix), row);
						if ((at.X - x) * (at.X - x) + (at.Y - y) * (at.Y - y) > r2 ||
							!Cells.BodyCells.TryCell(at.X, at.Y, out var owner, out _) || owner != body) continue;
						ushort m = materials != null ? materials[iy * width + ix] : (ushort)0;
						int hpVal = (m != 0 ? rules.Hp[m] : whole.Hp) - shape.HpLost(ix, iy);
						int durVal = m != 0 ? rules.Durability[m] : whole.Durability;
						(laid ??= new())[CellKey(at.X, at.Y)] = (hpVal, durVal);
					}
				}
			}
		}
		return laid;
	}

	/// <summary>
	/// A body's pixel masks with the hp and durability of each pixel's cell: its images' by their material, a piece of
	/// collapsed ground's by the cell each pixel was.
	/// </summary>
	internal static IEnumerable<(bool[,] mask, Vector2 pivot, Func<int, int, (int hp, int durability)> cell)> Pixels(NoitaEntity e, Body body, Core.Cells.NoitaMaterials rules)
	{
		(int, int) Of(string material) => Cells.Matter.Id(material) is var m and > 0 && m < rules.Hp.Length ? (rules.Hp[m], rules.Durability[m]) : (100, 0);
		if (e.First<FallingGround>() is { } loose && loose.Body == body) {
			if (loose.Mask is not { } mask)
				yield break;
			int w = mask.GetLength(0);
			(int hp, int durability) whole = Of(loose.Material);
			if (loose.Material.Length == 0)
				whole.durability = Hardness(loose);
			int[] hp = loose.PixelHp, hard = loose.PixelHardness;
			yield return (mask, loose.Pivot, (ix, iy) => {
				ushort m = loose.MaterialAt(ix, iy);
				return (hp?[iy * w + ix] ?? (loose.PixelMaterials != null ? rules.Hp[m] : whole.hp),
					hard?[iy * w + ix] ?? (loose.PixelMaterials != null ? rules.Durability[m] : whole.durability));
			});
			yield break;
		}
		foreach (var (shape, mask, pivot, material) in Shapes(e, body)) {
			(int, int) whole = Of(material);
			ushort[] materials = shape.PixelMaterials; int width = mask.GetLength(0);
			yield return (mask, pivot, (x, y) => {
				ushort m = materials?[y * width + x] ?? 0;
				return ((m != 0 ? rules.Hp[m] : whole.Item1) - shape.HpLost(x, y), m != 0 ? rules.Durability[m] : whole.Item2);
			});
		}
	}

	/// <summary>Can a body have pixels within <paramref name="radius"/> of a point (Noita px): its fixtures' box, grown by it.</summary>
	private static bool Near(Body body, System.Numerics.Vector2 at, float radius)
	{
		System.Numerics.Vector2 p = at / PhysicsWorld.PxPerMeter;
		float r = (radius + 1) / PhysicsWorld.PxPerMeter;
		for (var f = body.GetFixtureList(); f != null; f = f.GetNext()) {
			f.Shape.ComputeAABB(out var box, body.GetTransform(), 0);
			if (p.X >= box.LowerBound.X - r && p.X <= box.UpperBound.X + r && p.Y >= box.LowerBound.Y - r && p.Y <= box.UpperBound.Y + r)
				return true;
		}
		return false;
	}

	/// <summary>Where a body's pixel (ix, iy) is now, in Noita px (its centre).</summary>
	internal static System.Numerics.Vector2 WorldPixel(Body body, int ix, int iy, Vector2 pivot) =>
		body.GetWorldPoint(new System.Numerics.Vector2(ix + 0.5f - pivot.X, iy + 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter) * PhysicsWorld.PxPerMeter;

	/// <summary>
	/// An explosion (centre and radius in Noita px) breaks body pixels as Noita's hole loop breaks any cell: inside the
	/// radius, reached by their ray (<paramref name="rays"/>, cast over the bodies too), no harder than
	/// <paramref name="maxDurability"/>, and with no hp left once the ray's strength is taken off. Every body that loses
	/// some is made again from what is left of it and is modified (<see cref="Damage"/>).
	/// </summary>
	public static void Blast(float x, float y, float radius, int maxDurability) =>
		Blast(x, y, radius, maxDurability, Cells.Matter.CastBlast(new Vector2(x, y) * NoitaScale.Px, radius, maxDurability, Core.Cells.Blast.DefaultRayEnergy));

	/// <inheritdoc cref="Blast(float, float, float, int)"/>
	public static void Blast(float x, float y, float radius, int maxDurability, Core.Cells.Blast rays)
	{
		if (BlastVisitor(rays, x, y, radius, maxDurability) is not { } visit) return;
		int size = (int)Math.Ceiling(radius) + 1, left = (int)MathF.Floor(x), top = (int)MathF.Floor(y);
		for (int dy = -size; dy <= size; dy++)
			for (int dx = -size; dx <= size; dx++) {
				rays.BeginPixel();
				visit(left + dx, top + dy);
			}
	}

	internal static Func<int, int, bool> BlastVisitor(Core.Cells.Blast rays, ushort createMaterial, int createPercent) =>
		BlastVisitor(rays, rays.X, rays.Y, rays.Radius, rays.MaxDurability, createMaterial, createPercent);

	private static Func<int, int, bool> BlastVisitor(Core.Cells.Blast rays, float x, float y, float radius, int maxDurability,
		ushort createMaterial = 0, int createPercent = 0)
	{
		var owner = OwnerBodies.Current;
		if (rays == null || owner == null && Cells.PhysicsSystem.World is not { OwnedBodies.Count: > 0 }) return null;
		var pixels = PixelsNear(x, y, radius);
		CellWorld matter = Cells.MatterSystem.World;
		if (pixels == null) {
			float outer = rays.MaterialScanRadius;
			int x0 = (int)MathF.Floor(x) - (int)outer - 1, y0 = (int)MathF.Floor(y) - (int)outer - 1;
			int x1 = (int)MathF.Floor(x) + (int)outer + 1, y1 = (int)MathF.Floor(y) + (int)outer + 1;
			if (owner != null) {
				if (matter?.RigidCells is not { Count: > 0 }) return null;
			}
			else if (!Cells.BodyCells.AnyInBox(x0, y0, x1, y1)) {
				return null;
			}
		}
		// The native pass removes the cells currently in the world. Body and loose pixels share the y/x visit order, the
		// blast RNG and its last resolved gore material.
		return (cx, cy) => {
			// The stain margin can reach projected body cells beyond the ray's HP lookup.
			if (pixels == null || !pixels(cx, cy, out int hp, out int durability))
				return owner != null ? matter?.RigidAt(cx, cy) != null : Cells.BodyCells.TryCell(cx, cy, out _, out _);
			if (durability > maxDurability || !rays.Reaches(cx, cy, out int strength)) return true;
			if (hp > strength) {
				if (strength > 0) LoseBodyHp(cx, cy, strength);
				return true;
			}
			ushort material = 0;
			if (matter?.Rules != null && (owner != null ? (material = matter.RigidAt(cx, cy)?.Material ?? 0) != 0 : Cells.BodyCells.TryCell(cx, cy, out _, out material))) {
				var force = CellWorld.PixelForce(rays, cx - (int)MathF.Floor(rays.X), cy - (int)MathF.Floor(rays.Y));
				var chip = CellWorld.ShardVelocity(rays, force, false);
				uint colour = matter.RigidAt(cx, cy)?.Colour ?? matter.MadeColourOf(material, (ushort)cx | (uint)(ushort)cy << 16);
				matter.AddBrokenPixel(cx, cy, material, chip, colour);
				var (effect, target) = CellWorld.GoreEffect(rays, material, matter.Rules.CollisionMaterial[material]);
				if (effect != CellWorld.BlastGore.Ordinary) {
					if (effect == CellWorld.BlastGore.Hole) ConsumeGridCell(cx, cy, out _);
					else LoseBodyHp(cx, cy, strength, matter.M.Color[target]);
					matter.EmitBlastGore(rays, cx, cy, target, force);
					return true;
				}
			}
			// The native pass samples ordinary replacements after computing the broken pixel's impulse.
			if (ConsumeGridCell(cx, cy, out _) && createMaterial != 0 && rays.Rand() % 101 < createPercent)
				matter?.MakeBlastCell(rays, cx, cy, createMaterial);
			return true;
		};
	}

	private static void LoseBodyHp(int x, int y, int amount, uint? colour = null)
	{
		if (OwnerBodies.Current is { } owner) { owner.Damaged(x, y, amount, colour); return; }
		if (!Cells.BodyCells.TryImagePixel(x, y, out var body, out var source, out var local, out _)) return;
		CastIslandReplica.Mutation(Cells.PhysicsSystem.World, body, 3);
		if (source is FallingGround loose) loose.LoseHp(local.X, local.Y, amount);
		else if (source is PhysicsImageShapeBehaviour shape) shape.LoseHp(local.X, local.Y, amount);
		if (colour is uint tint) BodyStains.SetPixelColour(source, local.X, local.Y, tint);
	}

	/// <summary>The key of a grid cell in <see cref="PixelsNear"/>'s and <see cref="CutCells"/>' sets.</summary>
	internal static long CellKey(int x, int y) => (long)x << 32 | (uint)y;

	/// <summary>
	/// A laser's or boring shot's cut (Noita's beam and dig take a body's cells as any cell): the body pixels over
	/// <paramref name="cells"/> (<see cref="CellKey"/>) go, near (x, y) within <paramref name="radius"/> (Noita px).
	/// </summary>
	public static void CutCells(HashSet<long> cells, float x, float y, float radius)
	{
		if (cells.Count == 0 || radius <= 0 || Cells.PhysicsSystem.World is not { } pw || Cells.MatterSystem.Rules == null)
			return;
		var centre = new System.Numerics.Vector2(x, y);
		foreach (Body body in pw.OwnedBodies.ToArray()) {
			if (EntityOf(body) is not { Alive: true, Host: null } entity || !Near(body, centre, radius)) continue;
			if (RebuildCutBody(pw, entity, body, (_, pivot, ix, iy) => {
				var at = WorldPixel(body, ix, iy, pivot);
				return cells.Contains(CellKey((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y)));
			})) CastIslandReplica.Mutation(pw, body, 2);
		}
	}

	private sealed record GridCut(Body Body)
	{
		public readonly Dictionary<NoitaComponent, HashSet<(int X, int Y)>> Pixels = new();
		public byte Origin;
		public bool Environment;
		public HashSet<CastEventKey> Casts;
		public CastEventKey? Source;
	}

	private static readonly List<GridCut> GridCuts = new();
	internal static void ClearGridCuts() => GridCuts.Clear();
	internal static bool HasPendingGridCut(Body body) => GridCuts.Any(cut => cut.Body == body);
	/// <summary>A save captures rebuilt bodies and their released matter at the same owner-thread boundary.</summary>
	internal static void CompleteGridCuts()
	{
		while (GridCuts.Count != 0) ApplyGridCuts();
	}

	/// <summary>Physics components read changed body cells on their next update, after the grid writer.</summary>
	internal static void ApplyGridCuts()
	{
		var pending = GridCuts.ToArray();
		GridCuts.Clear();
		foreach (var cut in pending) {
			// Body modification callbacks run here, after the grid writer's protection scopes have ended.
			using var origin = CellOrigin.Enter((byte)(CellOrigin.Flags | cut.Origin));
			using var terrain = TerrainProtection.Enter(null, cut.Environment);
			using var cause = new CastEvents.Scope(cut.Source);
			if (Cells.PhysicsSystem.World is { } pw && Cells.MatterSystem.Rules != null &&
				EntityOf(cut.Body) is { Alive: true, Host: null } entity && pw.OwnedBodies.Contains(cut.Body))
				RebuildCutBody(pw, entity, cut.Body, (source, _, ix, iy) =>
					cut.Pixels.TryGetValue(source, out var removed) && removed.Contains((ix, iy)));
			if (cut.Casts != null) foreach (var key in cut.Casts) CastIslandReplica.Commit(key, rebuilt: true);
		}
	}

	/// <summary>The grid cell disappears immediately; all removals of the same body are rebuilt together next step.</summary>
	internal static bool ConsumeGridCell(int x, int y, out ushort material)
	{
		if (OwnerBodies.Current != null) {
			var cells = Cells.MatterSystem.World;
			material = cells.RigidAt(x, y)?.Material ?? 0;
			return material != 0 && cells.ChangeRigid(x, y, 0);
		}
		// The native pass excludes the actual cell object. Other pixels can share its projected coordinates.
		if (!Cells.BodyCells.TryImagePixel(x, y, out var body, out var source, out var local, out material)) return false;
		var cut = GridCuts.FirstOrDefault(c => c.Body == body);
		if (cut == null) { cut = new(body); GridCuts.Add(cut); }
		if (!cut.Pixels.TryGetValue(source, out var pixels))
			cut.Pixels.Add(source, pixels = new());
		if (pixels.Add(local)) {
			if (CastIslandReplica.Mutation(Cells.PhysicsSystem.World, body, 2, deferred: true) is { } key) {
				cut.Source ??= key;
				(cut.Casts ??= new()).Add(key);
			}
			cut.Origin |= CellOrigin.Flags;
			cut.Environment |= TerrainProtection.FromEnvironment;
		}
		Cells.BodyCells.RemoveCell(body, x, y);
		return true;
	}

	internal static int ConsumeCorpse(TWorld world, FallingGround corpse, int x, int y)
	{
		bool[,] left = (bool[,])corpse.Mask.Clone();
		Core.Physics.BodyOutline.ShareValues(corpse.Mask, left);
		int eaten = 0;
		for (int j = -2; j <= 2; j++)
			for (int i = -2; i <= 2; i++)
				if (i * i + j * j <= 5 && Cells.BodyCells.TryCorpsePixel(x + i, y + j, out var part, out int ix, out int iy) &&
					ReferenceEquals(part, corpse) && left[ix, iy]) {
					left[ix, iy] = false;
					eaten++;
				}
		if (eaten == 0) return 0;
		Body body = corpse.Body;
		var pieces = PhysicsWorld.Pieces(left);
		bool[,] retained = pieces.Count > 0 ? pieces[0].mask : null;
		Cells.BodyCells.RetainCorpsePixels(body, retained);
		if (retained == null) world.Kill(corpse.Entity);
		else {
			int width = left.GetLength(0);
			Fall(body, pieces, width, left.GetLength(1), (ix, iy) => corpse.Pixels[iy * width + ix], corpse.SourceFile,
				corpse.Material, corpse.Hardness, corpse.Pivot, corpse.PixelHardness, corpse.PixelHp, minimum: 1, corpse: true, firePixels: corpse.FirePixels);
			corpse.Keep(retained);
		}
		return eaten;
	}

	/// <summary>Cell eater pass deletes occupied grid cells; body shape/lifecycle reads follow on the next physics update.</summary>
	internal static void Eaten(NoitaComponent eater, System.Func<ushort, bool> accepts)
	{
		bool limited = eater.B("limited_materials");
		if (!limited && eater.B("only_stain")) return;
		bool moving = eater.B("eat_dynamic_physics_bodies", true);
		if (Cells.PhysicsSystem.World is not { } pw) return;
		float radius = eater.F("radius", 10), r2 = radius * radius;
		if (radius <= 0) return;
		int x = (int)eater.Entity.X, y = (int)eater.Entity.Y, probability = eater.I("eat_probability", 100);
		foreach (Body body in pw.OwnedBodies) {
			// Static image cells retain the ordinary cell-eater eligibility of their former matter stamp.
			if (!limited && !moving && body.Type() != BodyType.Static) continue;
			var cells = Cells.BodyCells.CellsOf(body);
			foreach (var p in cells)
				if ((p.x-x)*(p.x-x)+(p.y-y)*(p.y-y) < r2 && SpellTerrain.BodyRoll(p.x, p.y) < probability &&
					Cells.BodyCells.TryCell(p.x,p.y,out _,out ushort m) && accepts(m) && ConsumeGridCell(p.x,p.y,out _))
					CellEaterParticles.Emit(p.x, p.y, m);
		}
	}

	/// <summary>Rebuilds the affected images and their body from the pixels remaining after a cut.</summary>
	private static bool RebuildCutBody(PhysicsWorld physics, NoitaEntity entity, Body body,
		Func<NoitaComponent, Vector2, int, int, bool> wasCut)
	{
		if (entity.First<FallingGround>() is { } loose && loose.Body == body) {
			bool[,] rest = (bool[,])loose.Mask.Clone();
			BodyOutline.ShareValues(loose.Mask, rest);
			if (Eat(rest, (ix, iy) => wasCut(loose, loose.Pivot, ix, iy)) == 0) return false;
			Cut(entity, loose, rest);
			return true;
		}
		int lost = 0;
		bool shattered = false;
		foreach (var (shape, mask, pivot, material) in Shapes(entity, body).ToArray()) {
			bool[,] left = (bool[,])mask.Clone();
			BodyOutline.ShareValues(mask, left);
			int n = Eat(left, (ix, iy) => wasCut(shape, pivot, ix, iy));
			if (n == 0) continue;
			lost += n;
			if (Shatters(material)) {
				shattered = true;
				shape.Keep(left);
				Shatter(entity, body);
				break;
			}
			Split(entity, body, shape, left, pivot);
		}
		if (lost == 0) return false;
		if (!Reshape(physics, entity, body, gridDamage: true, shattered: shattered))
			Damage(entity, body);
		return true;
	}

	/// <summary>Body pixels a crack walker broke off so far (tests).</summary>
	public static int CrackedOff;

	/// <summary>
	/// A crack walker died off the edge of a body it cracked: every cracked pixel of the body comes off as a cosmetic
	/// particle in its shown colour at ±7.5 px/s; it carries no material cell. The body is made again from what is
	/// left as after a blast (the crack line cuts it into pieces; glass shatters).
	/// </summary>
	internal static void CrackOff(NoitaEntity e, Body body)
	{
		if (Cells.PhysicsSystem.World is not { } pw)
			return;
		if (e.First<FallingGround>() is { } loose && loose.Body == body) {
			bool[,] left = (bool[,])loose.Mask.Clone();
			BodyOutline.ShareValues(loose.Mask, left);
			ushort material = Cells.Matter.Id(loose.Material);
			bool glow = Particles.GridMaterialLook(loose.Material).authoredGlow;
			int count = 0;
			for (int y = 0; y < left.GetLength(1); y++)
				for (int x = 0; x < left.GetLength(0); x++) {
					if (!left[x, y] || !loose.IsCracked(x, y)) continue;
					ushort own = loose.MaterialAt(x, y);
					EmitCrackPixel(body, loose.Pivot, x, y, loose.ShownColour(x, y), own,
						loose.PixelMaterials == null ? glow : Particles.GridMaterialLook(Cells.MatterSystem.Rules.Table.Name(own)).authoredGlow);
					left[x, y] = false;
					count++;
				}
			if (count == 0) return;
			CastIslandReplica.Mutation(pw, body, 8u);
			CrackedOff += count;
			if (Shatters(loose.Material)) {
				loose.Keep(left);
				Shatter(e, body);
				TWorld.Instance?.Kill(e);
			}
			else Cut(e, loose, left);
			return;
		}
		int lost = 0;
		bool shattered = false;
		foreach (var (shape, mask, pivot, material) in Shapes(e, body).ToList()) {
			if (shape.DamagedPixels is not { } cracked)
				continue;
			bool[,] left = (bool[,])mask.Clone();
			Core.Physics.BodyOutline.ShareValues(mask, left);
			ushort m = Cells.Matter.Id(material);
			bool authoredGlow = Particles.GridMaterialLook(material).authoredGlow;
			int n = 0;
			for (int y = 0; y < left.GetLength(1) && y < cracked.GetLength(1); y++)
				for (int x = 0; x < left.GetLength(0) && x < cracked.GetLength(0); x++) {
					if (!left[x, y] || !cracked[x, y])
						continue;
					left[x, y] = false;
					n++;
					ushort own = shape.MaterialAt(x, y);
					EmitCrackPixel(body, pivot, x, y, shape.ShownColour(x, y), own,
						shape.PixelMaterials == null ? authoredGlow : Particles.GridMaterialLook(Cells.MatterSystem.Rules.Table.Name(own)).authoredGlow);
				}
			if (n == 0)
				continue;
			if (lost == 0) CastIslandReplica.Mutation(pw, body, 8u);
			lost += n;
			CrackedOff += n;
			if (Shatters(material)) {
				shattered = true;
				shape.Keep(left);
				Shatter(e, body);
				break;
			}
			Split(e, body, shape, left, pivot);
		}
		if (lost > 0 && !Reshape(pw, e, body, shattered: shattered))
			Damage(e, body);
	}

	internal static void EmitCrackPixel(Body body, Vector2 pivot, int x, int y, uint colour, ushort material, bool glow, SpellWorld world = null)
	{
		var local = new System.Numerics.Vector2(x + .5f - pivot.X, y + .5f - pivot.Y) / PhysicsWorld.PxPerMeter;
		var at = body.GetWorldPoint(local) * PhysicsWorld.PxPerMeter;
		var velocity = new Vector2(CastEvents.UnitRandom() * 15 - 7.5f, CastEvents.UnitRandom() * 15 - 7.5f) / NoitaScale.TicksPerSecondF * NoitaScale.Px;
		if (material == 0) return;
		(world ?? TWorld.Instance)?.Particles.Emit(new Vector2(at.X, at.Y) * NoitaScale.Px, velocity,
			new Color { PackedValue = colour }, (5 + CastEvents.UnitRandom() * 5) * NoitaScale.TicksPerSecondF,
			NoitaScale.GravityToTick(100f), glow: glow, fade: false, noitaAlpha: true,
			drawOnGrid: SpellTerrain.Roll(100) >= 75,
			appearance: GridParticleGlow.Classify(glow, renderBack: false, ultrabright: false),
			cellType: Cells.ParticleContactGrid.MaterialType(material));
	}

	internal static void RetainStaticPiece(Body body, string material, List<(bool[,] mask, int count)> pieces)
	{
		if (body.Type() == BodyType.Static && Cells.Matter.Id(material) is var id and > 0 &&
			Cells.MatterSystem.Rules.Defs[id].F("solid_static_type") == 5)
			StaticBodyRetention.RetainTop(pieces);
	}

	/// <summary>Takes the pixels <paramref name="breaks"/> says go out of <paramref name="mask"/>; how many went.</summary>
	private static int Eat(bool[,] mask, Func<int, int, bool> breaks)
	{
		int n = 0;
		for (int iy = 0; iy < mask.GetLength(1); iy++)
			for (int ix = 0; ix < mask.GetLength(0); ix++)
				if (mask[ix, iy] && breaks(ix, iy)) {
					mask[ix, iy] = false;
					n++;
				}
		return n;
	}

	/// <summary>The fewest pixels a piece keeps as a body: Noita deletes a lone cell with the blasted ones.</summary>
	public const int SmallestPiece = PhysicsWorld.SmallestGridPiece;

	/// <summary>Pieces cut off bodies so far (tests).</summary>
	public static int PiecesCut;

	/// <summary>
	/// An image retains its material's static piece, or its largest piece; other pieces fall as debris with the image's
	/// colours and the body's motion. Noita rebuilds the body from its remaining cells, one body per connected piece.
	/// </summary>
	private static void Split(NoitaEntity e, Body body, PhysicsImageShapeBehaviour shape, bool[,] left, Vector2 pivot)
	{
		var pieces = PhysicsWorld.SplitGridBody(left);
		RetainStaticPiece(body, shape.S("material"), pieces);
		var raw = new uint[left.Length];
		// Only additional bodies need an original-colour handoff; Keep retains the source's own colours.
		var made = pieces.Count > 1 ? new uint[left.Length] : null;
		int width = left.GetLength(0), height = left.GetLength(1);
		for (int y = 0; y < height; y++) for (int x = 0; x < width; x++) {
			raw[y * width + x] = shape.SourceColour(x, y);
			if (made != null) made[y * width + x] = shape.MadeColour(x, y);
		}
		int[] hp = null;
		if (shape.DamagedPixels != null && Cells.Matter.Id(shape.S("material")) is var id and > 0) {
			hp = new int[left.Length];
			for (int y = 0; y < height; y++) for (int x = 0; x < width; x++)
				hp[y * width + x] = Cells.MatterSystem.Rules.Hp[shape.MaterialAt(x, y)] - shape.HpLost(x, y);
		}
		NormalImageSurface surface = shape.MakeNormalSurface(width, height, raw);
		shape.Keep(pieces.Count > 0 ? pieces[0].mask : new bool[left.GetLength(0), left.GetLength(1)]);
		if (pieces.Count < 2 || NoitaRuntime.Image(shape.S("image_file")) is not { } img)
			return;
		Note("pieces", "a cut body retains its native static-type piece or largest piece; other pieces fall without its components, and lone pixels vanish");
		Fall(body, pieces, width, height, (x, y) => raw[y * width + x], e.FilePath, shape.S("material"), -1, pivot,
			pixelHp: hp, surface: surface, made: made, pixelMaterials: shape.PixelMaterials, firePixels: shape.FirePixels);
	}

	/// <summary>
	/// A loose piece (debris or fallen ground, <see cref="FallingGround"/>) a blast took pixels of: as a body, it keeps the
	/// material's static piece or largest piece, the other pieces fall, and with nothing left it is gone.
	/// </summary>
	private static void Cut(NoitaEntity e, FallingGround loose, bool[,] left)
	{
		var pieces = PhysicsWorld.SplitGridBody(left);
		if (pieces.Count == 0) {
			TWorld.Instance?.Kill(e);
			return;
		}
		Body body = loose.Body;
		RetainStaticPiece(body, loose.Material, pieces);
		uint[] rgba = loose.Pixels;
		uint[] made = loose.MadeColours == null ? null : (uint[])loose.MadeColours.Clone();
		NormalImageSurface surface = loose.Surface;
		int w = left.GetLength(0), h = left.GetLength(1);
		loose.Keep(pieces[0].mask);
		Modified++;
		Fall(body, pieces, w, h, (x, y) => rgba[y * w + x], loose.SourceFile, loose.Material, loose.Hardness, loose.Pivot, loose.PixelHardness, loose.PixelHp,
			corpse: EdibleRagdolls.IsCorpse(loose), surface: surface, style: loose.NormalStyle, made: made, pixelMaterials: loose.PixelMaterials, sourceClearance: loose.SourceClearance, firePixels: loose.FirePixels);
	}

	/// <summary>Noita's solid_on_break_explode (of the vanilla materials, glass): losing a cell shatters the whole body.</summary>
	private static bool Shatters(string material)
	{
		ushort m = Cells.Matter.Id(material);
		return m != 0 && Cells.MatterSystem.Rules is { } rules && rules.Defs[m].B("solid_on_break_explode");
	}

	/// <summary>
	/// A body whose material shatters (Noita's DestroyPhysicsGlassImpl): every pixel left of it becomes a cell of its
	/// material's solid_break_to_type where it is (broken glass), and the body is gone, without pieces or a blast.
	/// </summary>
	private static void Shatter(NoitaEntity e, Body body)
	{
		if (e.First<FallingGround>() is { } loose && loose.Body == body) {
			ushort material = Cells.Matter.Id(loose.Material), to = Cells.MatterSystem.Rules.SolidBreakTo[material];
			var cells = new List<(int, int)>();
			for (int y = 0; y < loose.Mask.GetLength(1); y++)
				for (int x = 0; x < loose.Mask.GetLength(0); x++)
					if (loose.Mask[x, y]) {
						var at = WorldPixel(body, x, y, loose.Pivot);
						cells.Add(((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y)));
					}
			Cells.Matter.Place(cells, to);
			Shattered += cells.Count;
			loose.Keep(new bool[loose.Mask.GetLength(0), loose.Mask.GetLength(1)]);
			return;
		}
		foreach (var (shape, mask, pivot, material) in Shapes(e, body).ToList()) {
			ushort to = Cells.MatterSystem.Rules is { } rules && Cells.Matter.Id(material) is var m and > 0 ? rules.SolidBreakTo[m] : (ushort)0;
			var cells = new List<(int, int)>();
			for (int y = 0; y < mask.GetLength(1); y++)
				for (int x = 0; x < mask.GetLength(0); x++)
					if (mask[x, y]) {
						var local = new System.Numerics.Vector2(x + 0.5f - pivot.X, y + 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter;
						System.Numerics.Vector2 at = body.GetWorldPoint(local) * PhysicsWorld.PxPerMeter;
						cells.Add(((int)MathF.Floor(at.X), (int)MathF.Floor(at.Y)));
					}
			Cells.Matter.Place(cells, to);
			Shattered += cells.Count;
			shape.Keep(new bool[mask.GetLength(0), mask.GetLength(1)]);
		}
	}

	/// <summary>Pixels of shattering bodies turned into their break material so far (tests).</summary>
	public static int Shattered;

	/// <summary>Pieces after the first fall on as loose bodies with their colours and the body's velocity and spin.</summary>
	internal static void Fall(Body body, List<(bool[,] mask, int count)> pieces, int width, int height, Func<int, int, uint> color, string source, string material,
		int hardness, Vector2 pivot, int[] pixelHardness = null, int[] pixelHp = null, int minimum = SmallestPiece, bool corpse = false,
		NormalImageSurface surface = null, NormalBodyStyle style = default, uint[] made = null, ushort[] pixelMaterials = null,
		NoitaWorld.Core.Multiplayer.MatterClearance sourceClearance = null, Core.Cells.BodyFirePixels firePixels = null)
	{
		SpellWorld world = OwnerBodies.Current != null ? OwnerCastRuntime.World : TWorld.Instance;
		if (pieces.Count < 2 || world == null) return;
		System.Numerics.Vector2 origin = body.GetPosition() * PhysicsWorld.PxPerMeter;
		string cue = GetSplitSound(pieces[0].mask, width, material, pixelMaterials);
		System.Numerics.Vector2 newOrigins = default;
		float newMass = 0;
		int madeBodies = 0;
		foreach (var (piece, count) in pieces.Skip(1)) {
			if (count < minimum)
				continue;
			var rgba = new uint[width * height];
			string pieceMaterial = material; bool foundMaterial = false;
			for (int y = 0; y < height && y < piece.GetLength(1); y++)
				for (int x = 0; x < width && x < piece.GetLength(0); x++)
					if (piece[x, y]) {
						if (!foundMaterial && pixelMaterials != null) {
							pieceMaterial = Cells.MatterSystem.Rules.Table.Name(pixelMaterials[y * width + x]); foundMaterial = true;
						}
						rgba[y * width + x] = color(x, y);
					}
			System.Numerics.Vector2 v = body.GetLinearVelocity() * PhysicsWorld.PxPerMeter;
			var key = CastEvents.Next(CastEventSite.LoadEntity);
			if (key is { } birth && world is OwnerSpellWorld owner && owner.Bodies.HasBirth(birth)) continue;
			var debris = new NoitaEntity { X = origin.X, Y = origin.Y };
			var parentFalling = (body.UserData as NoitaEntity)?.First<FallingGround>();
			var falling = new FallingGround(piece, rgba, surface?.Keep(piece), made) {
				SourceFile = source, Material = pieceMaterial, PixelMaterials = pixelMaterials, SourceClearance = sourceClearance, RetainedSleepConversion = Cells.PhysicsSystem.World?.ConvertsOnSleep(body) == true,
				IsCorpse = corpse, Hardness = hardness, PixelHardness = pixelHardness, PixelHp = pixelHp, Pivot = pivot, Angle = body.GetAngle(), Velocity = new Vector2(v.X, v.Y),
				FirePixels = firePixels?.Copy(piece) ?? new(),
				CellReactions = parentFalling?.CellReactions ?? true,
				AutoFreezeStatic = parentFalling?.AutoFreezeStatic == true,
				CreatedFrame = body.Type() == BodyType.Static ? -1 : parentFalling?.EffectiveCreatedFrame ?? -1,
				Spin = body.GetAngularVelocity(),
				AngularDamping = body.GetAngularDamping(),
				CollisionGroup = body.GetFixtureList()?.FilterData.groupIndex ?? 0,
				NormalFlags = style.Flags, NormalColor = style.Color,
				Origin = (byte)(OriginOf(body) | Core.Cells.CellOrigin.Flags),
				EnvironmentSource = parentFalling?.EnvironmentSource == true,
			};
			world.RegisterFallingBody(debris, falling, key);
			if (!world.IsPrivateCast) PiecesCut++;
			if (cue != null && falling.Body is { } madeBody) {
				newOrigins += madeBody.GetPosition() * PhysicsWorld.PxPerMeter;
				newMass += (float)madeBody.GetMass();
				madeBodies++;
			}
		}
		if (madeBodies != 0)
			PlaySplitSound(cue, newOrigins / madeBodies, newMass);
	}

	private static string GetSplitSound(bool[,] retained, int width, string fallback, ushort[] materials)
	{
		if (!NativeAudioSystem.CanPublish || Cells.MatterSystem.Rules is not { } rules)
			return null;
		ushort material = rules.Id(fallback);
		if (materials != null) {
			for (int y = 0; y < retained.GetLength(1); y++) {
				for (int x = 0; x < retained.GetLength(0); x++) {
					if (retained[x, y]) {
						ushort first = materials[y * width + x];
						return BreakCue(first < rules.Defs.Count ? rules.Defs[first] : null);
					}
				}
			}
		}
		return BreakCue(rules.Defs[material]);
	}

	private static string BreakCue(MaterialDef material) => material?.S("audio_materialbreakaudio_type") switch {
		"WOOD" => "collision/wood_break",
		"CHAIN" => "collision/chain_break",
		_ => null,
	};

	private static void PlaySplitSound(string cue, System.Numerics.Vector2 at, float mass)
	{
		const string key = "AUDIO_PHYSICS_BREAK_MASS_MULTIPLIER", bank = "data/audio/Desktop/materials.bank";
		float multiplier = NoitaComponent.ToFloat(NoitaApi.MagicNumber(NoitaRuntime.Vfs, key), 5f);
		float scaled = mass * multiplier, intensity = scaled * scaled;
		if (!(intensity > .2f) || !float.IsFinite(intensity))
			return;
		if (!NativeSoundReplica.TryQueueEvent(bank, cue, at.X, at.Y, intensity: intensity))
			NativeAudioSystem.TryPlayAtIntensity(bank, cue, at.X, at.Y, intensity, null);
	}

	private static byte OriginOf(Body body) => OwnerOf(body) is { } owner
		? (byte)((owner.First<FallingGround>()?.Origin ?? 0) | (TerrainProtection.FromEnemy(owner) ? Core.Cells.CellChunk.EnemyMatter : 0)) : (byte)0;

	/// <summary>The durability a blast must break for a loose piece: ground's hardest cell, else its material's.</summary>
	private static int Hardness(FallingGround loose) => loose.Hardness >= 0 ? loose.Hardness : Durability(loose.Material);

	/// <summary>A body made again from its images' pixels now; with none left it is gone (a rig's part, or the entity). Returns true when body-modified damage was already dispatched.</summary>
	private static bool Reshape(PhysicsWorld pw, NoitaEntity e, Body body, bool gridDamage = false, bool shattered = false)
	{
		var images = Shapes(e, body).Where(s => Count(s.mask) > 0).Select(s => (s.mask, s.pivot.X, s.pivot.Y, Cells.BodyContacts.Carries(s.material))).ToList();
		BodyRig rig = BodyRig.Of(e);
		if (images.Count == 0) {
			if (rig == null && KillsEntity(e) && e.First<MortalBehaviour>() is { } mortal &&
				(mortal.Dead ? mortal.Exploding : gridDamage) && RetireExplosiveCrateRoot(e, body)) {
				// An already-dead crate can lose its root while pending or during the ready batch.
				// Its existing EOD request keeps its original deadline and must never be re-submitted.
				if (!mortal.Dead) mortal.Die();
				return false;
			}
			bool damaged = false;
			// Non-shattering 100% pixel removal delivers Message_PhysicsBodyModified before tearing down the
			// entity or watched rig root, so ExplodeOnDamageComponent-only props detonate instead of vanishing.
			if (!shattered && e.Alive && body == Watched(e)) {
				Damage(e, body);
				damaged = true;
			}
			if (!e.Alive)
				return damaged;
			if (rig != null)
				rig.RemovePart(body);
			else if (e.First<MortalBehaviour>() is { Dead: true } deadMortal) {
				if (deadMortal.Exploding)
					e.Components.OfType<PhysicsBodyBehaviour>().FirstOrDefault(pb => pb.Body == body)?.RetireSingleBody(body);
			}
			else if (KillsEntity(e))
				TWorld.Instance?.Kill(e);
			return damaged;
		}
		// Noita rebuilds the remaining pixels as polygons using the first surviving cell's material, even when the
		// original fixture was a circle.
		var surviving = Shapes(e, body).First(s => Count(s.mask) > 0);
		ushort bridgeMaterial = Cells.Matter.Id(surviving.material);
		for (int y = 0; y < surviving.mask.GetLength(1); y++) {
			bool found = false;
			for (int x = 0; x < surviving.mask.GetLength(0); x++) if (surviving.mask[x, y]) { bridgeMaterial = surviving.shape.MaterialAt(x, y); found = true; break; }
			if (found) break;
		}
		foreach (var (shape, _, _, _) in Shapes(e, body)) shape.SetBridgeMaterial(bridgeMaterial);
		Cells.BodyCells.ObserveMaterial(body, bridgeMaterial);
		string material = Cells.MatterSystem.Rules.Table.Name(bridgeMaterial);
		var (friction, restitution) = pw.Surface(Cells.Matter.Id(material));
		pw.Reshape(body, images, rig?.Group ?? body.GetFixtureList()?.FilterData.groupIndex ?? 0,
			(BodyCellRule.FixtureDensity(BodyRig.DensityOf(Cells.Matter.Id(material))), friction, restitution));
		BodyRig.SetCollisionFilter(body, material, e.First("PhysicsBody2Component") ?? e.First("PhysicsBodyComponent"));
		RefreshCharacterImages(pw, e, body);
		rig?.AnchorsCut(body, Shapes(e, body).Select(s => (s.mask, s.pivot)).ToList());
		return false;
	}

	internal static void RefreshCharacterImages(PhysicsWorld physics, NoitaEntity entity, Body body)
	{
		var shapes = Shapes(entity, body).ToArray();
		if (shapes.Length == 0) { physics.SetCharacterImages(body, null); return; }
		physics.SetCharacterImages(body, shapes.Where(s => s.shape.CarriesCharacters)
			.Select(s => (s.shape.CharacterMask, s.pivot.X, s.pivot.Y)).ToArray());
	}

	/// <summary>
	/// Whether the entity dies with its body: Noita kills it on Message_PhysicsBodyDestroyed when its
	/// PhysicsBody2Component's kill_entity_if_body_destroyed (PhysicsBodyComponent: kills_entity) is set, as by default.
	/// </summary>
	private static bool KillsEntity(NoitaEntity e) => e.First<PhysicsBodyBehaviour>() is not { } pb ||
		pb.B(pb.TypeName == "PhysicsBody2Component" ? "kill_entity_if_body_destroyed" : "kills_entity", true);

	/// <summary>The body the entity's ExplodeOnDamageComponent watches: its root body (a rig's), else its one body.</summary>
	private static Body Watched(NoitaEntity e) => BodyRig.Of(e)?.Root ?? e.First<PhysicsBodyBehaviour>()?.Body;

	internal const string ExplosiveCrateFile = "data/entities/props/physics_box_explosive.xml";

	private static PhysicsBodyBehaviour ExplosiveCrateBody(NoitaEntity e) =>
		e?.FilePath == ExplosiveCrateFile ? DeathBlastBody(e) : null;

	private static PhysicsBodyBehaviour DeathBlastBody(NoitaEntity e) =>
		e is { Alive: true, Dying: false, Parent: null, Host: null, FilePath: ExplosiveCrateFile or NaturalPropState.TankPath } &&
		e.First<PhysicsBodyBehaviour>() is { TypeName: "PhysicsBody2Component", Body: not null } physics ? physics : null;

	internal static bool HasExplosiveCrateRoot(NoitaEntity e) =>
		ExplosiveCrateRoot(e) != null;

	internal static Body ExplosiveCrateRoot(NoitaEntity e) =>
		ExplosiveCrateBody(e)?.Body is { } root && root.GetFixtureList() != null && BodyRig.Of(e) == null ? root : null;

	private static bool RetireExplosiveCrateRoot(NoitaEntity e, Body expected)
	{
		return ExplosiveCrateBody(e) is { Body: { } root } physics &&
			expected == root && physics.RetireSingleBody(root);
	}

	internal static void RetireDeathBlastRoot(NoitaEntity e)
	{
		// The native pass dispatches Message_Explosion to the source before the blast traces the tank's stamped shell.
		if (DeathBlastBody(e) is { Body: { } root } physics)
			physics.RetireSingleBody(root);
	}

	private static Wear Measure(NoitaEntity e)
	{
		int total = 0;
		if (Watched(e) is { } root)
			foreach (var (shape, _, _, _) in Shapes(e, root))
				if (PhysicsBodyBehaviour.MaskOf(shape.S("image_file")) is { } whole)
					total += Count(whole);
		return new Wear { Total = total };
	}

	/// <summary>An entity that died leaving its bodies (<see cref="Die"/>): the stash and the save keep it as pieces (<see cref="BodyKeep"/>).</summary>
	public static bool IsWreck(NoitaEntity e) => e.Alive && Worn.TryGetValue(e, out Wear w) && w.Wreck;

	internal static int Count(bool[,] mask)
	{
		int n = 0;
		foreach (bool b in mask)
			if (b)
				n++;
		return n;
	}

	/// <summary>
	/// One of the entity's bodies lost pixels. Its joints with break_on_body_modified let
	/// go, whichever body it is. The rest follows Noita's Message_PhysicsBodyModified, sent for the watched body only: its
	/// script_physics_body_modified runs, and once the share of its pixels lost reaches physics_body_destruction_required,
	/// every further loss dies at physics_body_modified_death_probability (exploding at explode_on_death_percent).
	/// </summary>
	private static void Damage(NoitaEntity e, Body body)
	{
		Modified++;
		BodyRig.Of(e)?.PartModified(body);
		Wear wear = Worn.GetValue(e, Measure);
		if (wear.Dead || e.First<MortalBehaviour>() is { Dead: true } || body != Watched(e))
			return;
		// Noita compares the body's cells now with those it started with: pieces cut off count as lost
		wear.Lost = wear.Total - Shapes(e, body).Sum(s => Count(s.mask));
		float lost = wear.Total > 0 ? Math.Clamp(wear.Lost / (float)wear.Total, 0f, 1f) : 1f;
		foreach (NoitaComponent c in e.ComponentsOf("LuaComponent").ToList())
			(c as LuaScriptComponent)?.PhysicsBodyModified(lost >= 1f);
		if (!e.Alive || e.First("ExplodeOnDamageComponent") is not { } eod)
			return;
		if (lost < eod.F("physics_body_destruction_required", 0.5f) ||
			!Explosion.RollDamageProbability(e.World, eod.F("physics_body_modified_death_probability")))
			return;
		wear.Dead = true;
		if (e.First<MortalBehaviour>() is { } mortal)
			mortal.BodyDestroyed();
		else if (e.World is SpellWorld world) {
			if (Explosion.RollDamageProbability(world, eod.F("explode_on_death_percent", 1))) {
				Explosion.Do(world, e.X, e.Y, eod, "config_explosion", e, 1f);
				Exploded(e);
			}
			else
				Die(e);
		}
	}

	/// <summary>
	/// An entity whose ExplodeOnDamageComponent exploded is removed along with all of its bodies (a small lantern killed
	/// by damage or by losing half its glass leaves no body cells regardless of explosion hole carving; without the
	/// component its body remains).
	/// </summary>
	internal static void Exploded(NoitaEntity e)
	{
		Note("exploded", "an entity that explodes on death is removed together with its rigid bodies");
		e.World?.Kill(e);
	}

	/// <summary>Called as an entity becomes a wreck (tests: what killed it).</summary>
	internal static System.Action<NoitaEntity> Wrecked = null;

	/// <summary>
	/// Death of an entity with bodies that did not explode. Noita's PhysicsBody2Component leaves the bodies in the world
	/// when its entity dies (destroy_body_if_entity_destroyed, off by default): they fall on as a wreck, without the
	/// entity's light, flame and scripts (a chain torch whose chain was shot, a harmless box shot to death).
	/// </summary>
	internal static void Die(NoitaEntity e)
	{
		if (!e.Alive)
			return;
		bool left = BodyRig.Of(e) is { } rig ? rig.Parts.Any() : Watched(e) is { } root && Shapes(e, root).Any(s => Count(s.mask) > 0);
		bool keeps = e.First("PhysicsBody2Component", includeDisabled: true) is { } b2 && !b2.B("destroy_body_if_entity_destroyed") && left;
		if (!keeps) {
			e.World?.Kill(e);
			return;
		}
		Wrecked?.Invoke(e);
		Wear worn = Worn.GetValue(e, Measure);
		worn.Dead = worn.Wreck = true;
		e.Wreck = true;
		// The retained body does not run Kill's cleanup, but its actual death still spends the inventory.
		foreach (var inventory in e.Components.OfType<MaterialInventoryBehaviour>())
			TWorld.SafeCall(inventory, inventory.SpillDeathInventory);
		foreach (NoitaComponent c in e.Components)
			if (!c.TypeName.StartsWith("Physics", StringComparison.Ordinal) && c.TypeName != "VelocityComponent")
				c.Enabled = false;
	}
}
