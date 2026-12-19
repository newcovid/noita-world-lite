using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// VelocityComponent as Noita's velocity pass (<see cref="EntityVelocity"/>): gravity where the cell below lets it
/// act, air friction, the liquid it moves through (counted, dragged by, thrown aside), terminal velocity.
/// Projectiles move in ProjectileBehaviour; others move here.
/// </summary>
public sealed partial class VelocityBehaviour() : NoitaComponent("VelocityComponent"), IOrdered
{
	public int Order => 35;
	public override bool UsesTerrainScope => false;
	private int _prevX = int.MinValue, _prevY = int.MinValue;
	// an inventory throw reaches movement this frame, after the disabled Velocity update has passed.
	internal long ThrownFrame = long.MinValue;
	private uint _nonConfigWrites;
	private uint _paramsStamp = uint.MaxValue;
	private EntityVelocity.Params _cachedParams;
	private bool _displaceLiquid = true;
	private bool _affectPhysicsBodies;
	private float _mass = 0.05f;
	private uint _velocitySyncVersion = uint.MaxValue;
	private Vector2 _velocity;
	private bool _hasUnboxedVelocity, _velocityBagDirty;
	private int _cachedLatestLiquidHitCount, _cachedAverageLiquidHitCount;
	private uint _latestLiquidHitConfigStamp = uint.MaxValue;
	private bool _hasLatestLiquidHitCount, _hasAverageLiquidHitCount, _latestLiquidHitBagDirty, _avgLiquidHitBagDirty;
	private static readonly object[] BoxedLiquidHits = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

	private uint _physicsProbeStateVersion = uint.MaxValue;
	private bool _hasNoPhysicsBody;

	public override bool TryGetFastVelocity(out float x, out float y)
	{
		if (!_hasUnboxedVelocity || (HasDirectFieldBagAccess && _velocitySyncVersion != FieldVersion)) {
			_velocity = base.Get("mVelocity") is Vec2 v ? new Vector2(v.X, v.Y) : Vector2.Zero;
			_velocitySyncVersion = FieldVersion;
			_hasUnboxedVelocity = true;
			_velocityBagDirty = false;
		}
		x = _velocity.X;
		y = _velocity.Y;
		return true;
	}

	public override bool TrySetFastVelocity(float x, float y)
	{
		if (HasDirectFieldBagAccess) {
			Set("mVelocity", new Vec2(x, y));
			return true;
		}
		_velocity = new Vector2(x, y);
		_hasUnboxedVelocity = true;
		_velocityBagDirty = true;
		_velocitySyncVersion = FieldVersion;
		return true;
	}

	protected override void OnBeforeFieldBagRead() => FlushVelocity();

	public override object Get(string field)
	{
		if (!HasDirectFieldBagAccess) {
			if (field == "mVelocity" && _hasUnboxedVelocity)
				return new Vec2(_velocity.X, _velocity.Y);
			if (field == "mLatestLiquidHitCount" && _latestLiquidHitBagDirty)
				return (uint)_cachedLatestLiquidHitCount < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[_cachedLatestLiquidHitCount] : _cachedLatestLiquidHitCount;
			if (field == "mAverageLiquidHitCount" && _avgLiquidHitBagDirty)
				return (uint)_cachedAverageLiquidHitCount < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[_cachedAverageLiquidHitCount] : _cachedAverageLiquidHitCount;
		}
		else if (field == "mVelocity" && _velocityBagDirty) {
			return new Vec2(_velocity.X, _velocity.Y);
		}
		return base.Get(field);
	}

	internal void FlushVelocity()
	{
		if (_velocityBagDirty) {
			_velocityBagDirty = false;
			_nonConfigWrites++;
			base.Set("mVelocity", new Vec2(_velocity.X, _velocity.Y));
			_velocitySyncVersion = FieldVersion;
		}
		if (_latestLiquidHitBagDirty) {
			_latestLiquidHitBagDirty = false;
			_nonConfigWrites++;
			int hits = _cachedLatestLiquidHitCount;
			base.Set("mLatestLiquidHitCount", (uint)hits < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[hits] : hits);
			_latestLiquidHitConfigStamp = unchecked(FieldVersion - _nonConfigWrites);
		}
		if (_avgLiquidHitBagDirty) {
			_avgLiquidHitBagDirty = false;
			_nonConfigWrites++;
			int avg = _cachedAverageLiquidHitCount;
			base.Set("mAverageLiquidHitCount", (uint)avg < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[avg] : avg);
		}
	}

	public override void OnUnloaded()
	{
		FlushVelocity();
		base.OnUnloaded();
	}

	public override void Set(string field, object value)
	{
		if (field is "mVelocity" or "mLatestLiquidHitCount" or "mAverageLiquidHitCount" or "mPrevVelocity")
			_nonConfigWrites++;
		base.Set(field, value);
		if (field == "mVelocity") {
			_velocity = value is Vec2 v ? new Vector2(v.X, v.Y) : Vector2.Zero;
			_hasUnboxedVelocity = true;
			_velocityBagDirty = false;
			_velocitySyncVersion = FieldVersion;
		}
		else if (!HasDirectFieldBagAccess && field == "mLatestLiquidHitCount") {
			_cachedLatestLiquidHitCount = value is int i ? i : I("mLatestLiquidHitCount");
			_latestLiquidHitConfigStamp = unchecked(FieldVersion - _nonConfigWrites);
			_hasLatestLiquidHitCount = true;
			_latestLiquidHitBagDirty = false;
		}
		else if (!HasDirectFieldBagAccess && field == "mAverageLiquidHitCount") {
			_cachedAverageLiquidHitCount = value is int i ? i : I("mAverageLiquidHitCount");
			_hasAverageLiquidHitCount = true;
			_avgLiquidHitBagDirty = false;
		}
	}

	private ref readonly EntityVelocity.Params Params()
	{
		uint stamp = unchecked(FieldVersion - _nonConfigWrites);
		if (!HasDirectFieldBagAccess && _paramsStamp == stamp)
			return ref _cachedParams;
		_cachedParams = new EntityVelocity.Params {
			GravityX = F("gravity_x"),
			GravityY = F("gravity_y", 400),
			AirFriction = F("air_friction", 0.55f),
			TerminalVelocity = F("terminal_velocity", 1000),
			LiquidDrag = F("liquid_drag", 1),
			ApplyTerminalVelocity = B("apply_terminal_velocity", true),
			UpdatesVelocity = B("updates_velocity", true),
			LimitToMaxVelocity = B("limit_to_max_velocity", true),
			LiquidDeathThreshold = I("liquid_death_threshold"),
		};
		_displaceLiquid = B("displace_liquid", true);
		_affectPhysicsBodies = B("affect_physics_bodies");
		_mass = F("mass", 0.05f);
		if (!HasDirectFieldBagAccess)
			_paramsStamp = stamp;
		return ref _cachedParams;
	}

	internal float GravityXCached { get { Params(); return _cachedParams.GravityX; } }
	internal float GravityYCached { get { Params(); return _cachedParams.GravityY; } }
	internal float TerminalVelocityCached { get { Params(); return _cachedParams.TerminalVelocity; } }
	internal bool ApplyTerminalVelocityCached { get { Params(); return _cachedParams.ApplyTerminalVelocity; } }
	internal bool LimitToMaxVelocityCached { get { Params(); return _cachedParams.LimitToMaxVelocity; } }
	internal float MassCached { get { Params(); return _mass; } }
	internal int AverageLiquidHitCountCached => !HasDirectFieldBagAccess && _hasAverageLiquidHitCount ? _cachedAverageLiquidHitCount : I("mAverageLiquidHitCount");

	/// <summary>mVelocity in Noita px/s.</summary>
	public Vector2 Velocity
	{
		get {
			TryGetFastVelocity(out float x, out float y);
			return new Vector2(x, y);
		}
		set => TrySetFastVelocity(value.X, value.Y);
	}

	/// <summary>
	/// One frame of the velocity at the entity's place (<see cref="EntityVelocity.Integrate"/>); whether the liquid it is in
	/// killed it (liquid_death_threshold).
	/// </summary>
	public Vector2 Integrate(Vector2 v) => Integrate(v, out _);

	public Vector2 Integrate(Vector2 v, out bool drowned)
	{
		ref readonly var p = ref Params();
		int x = (int)Entity.X, y = (int)Entity.Y, hits = 0;
		ushort material = 0;
		bool occupied = false;
		EntityVelocity.Cell below;
		var cells = Cells.MatterSystem.World;
		if (!Multiplayer.TerrainPrediction.Simulating &&
			(cells == null || !cells.HasSolidOrLiquidInCellBounds(x - 1, y - 1, x + 1, y + 1)) &&
			IsHostAirAndDry(x - 1, y - 1, x + 1, y + 1)) {
			below = EntityVelocity.Cell.Air;
			(_prevX, _prevY) = (x, y);
		}
		else {
			below = CellAt(x, y + 1, out material, out occupied);
			if (x != _prevX || y != _prevY) {
				hits = LiquidRound(x, y, v);
				(_prevX, _prevY) = (x, y);
			}
		}
		float vx = v.X, vy = v.Y;
		// a biome's high or low gravity (entity_gravity_y_multiplier, by the biome the entity is in)
		float gravity = Content.World.NoitaBiomeModifiers.AtNoita(Entity.X, Entity.Y).Gravity;
		drowned = EntityVelocity.Integrate(ref vx, ref vy, p, below, hits, gravity, NoitaScale.EntityDelta);
		ProjectileBehaviour proj = Entity.FastProjectileComponent as ProjectileBehaviour;
		if (Diagnostics.RuntimeTestHooks.CastFlightVelocity is { } sample && proj != null)
			sample(Entity, new(x, y + 1, material, below.ToString(), occupied, hits, v.X, v.Y, vx, vy));
		if (Diagnostics.RuntimeDiagnostics.Observer is { } observer && proj != null &&
			Multiplayer.CastPredictionBridge.TryKey(Entity, out var eventKey)) {
			var page = cells?.ResidentChunk(x >> CellChunk.Bits, (y + 1) >> CellChunk.Bits);
			observer.Event("cast_chain_velocity", new { owner = World.IsPrivateCast, tick = World.Frame, entity = Entity.Id, eventId = eventKey.PathLow,
				x, y = y + 1, below, material, occupied, loose = page?.ReadMaterial(((y + 1) & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)), source = cells?.CastSourceAt(x, y + 1),
				liquidHits = hits, gravity, p.GravityY, fromX = v.X, fromY = v.Y, toX = vx, toY = vy,
				page = (World as OwnerSpellWorld)?.Matter.PageObservation(x, y + 1) });
		}
		// The rolling projectile sprite uses the greater of the latest two liquid samples.
		if (!HasDirectFieldBagAccess) {
			if (proj != null && proj.VelocityUpdatesAnimationCached > 0f) {
				int prevLatest = _hasLatestLiquidHitCount ? _cachedLatestLiquidHitCount : I("mLatestLiquidHitCount");
				_cachedAverageLiquidHitCount = Math.Max(prevLatest, hits);
				_hasAverageLiquidHitCount = true;
				_avgLiquidHitBagDirty = true;
			}
			_cachedLatestLiquidHitCount = hits;
			_hasLatestLiquidHitCount = true;
			_latestLiquidHitBagDirty = true;
			_latestLiquidHitConfigStamp = unchecked(FieldVersion - _nonConfigWrites);
		}
		else {
			if (proj != null && proj.VelocityUpdatesAnimationCached > 0f) {
				int avgHits = Math.Max(I("mLatestLiquidHitCount"), hits);
				Set("mAverageLiquidHitCount", (uint)avgHits < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[avgHits] : avgHits);
			}
			Set("mLatestLiquidHitCount", (uint)hits < (uint)BoxedLiquidHits.Length ? BoxedLiquidHits[hits] : hits);
		}
		return new Vector2(vx, vy);
	}

	internal bool PrepareForParallel(long frame)
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess)
			return false;
		if (!(_hasNoPhysicsBody && _physicsProbeStateVersion == Entity.ComponentStateVersion)) {
			if ((Entity.First("PhysicsBodyComponent") ?? Entity.First("PhysicsBody2Component")) != null)
				return false;
			_hasNoPhysicsBody = true;
			_physicsProbeStateVersion = Entity.ComponentStateVersion;
		}
		if (ThrownFrame == frame)
			return true;
		if (Entity.FastProjectileComponent is ProjectileBehaviour proj && proj.VelocityUpdatesAnimationCached > 0f)
			return false;
		Params();
		TryGetFastVelocity(out _, out _);
		return true;
	}

	internal bool CanParallelAirStep(long frame)
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess)
			return false;
		if (!_hasNoPhysicsBody || _physicsProbeStateVersion != Entity.ComponentStateVersion)
			return false;
		if (ThrownFrame == frame)
			return true;
		if (Entity.FastProjectileComponent is ProjectileBehaviour proj && proj.VelocityUpdatesAnimationCached > 0f)
			return false;
		int x = (int)Entity.X, y = (int)Entity.Y;
		var cells = Cells.MatterSystem.World;
		return !Multiplayer.TerrainPrediction.Simulating &&
			(cells == null || (cells.LoadPage == null && !cells.HasSolidOrLiquidInCellBounds(x - 1, y - 1, x + 1, y + 1))) &&
			IsHostAirAndDry(x - 1, y - 1, x + 1, y + 1);
	}

	internal bool TryComputeParallelAirStep(long frame, float curVx, float curVy, out float nextVx, out float nextVy,
		out int nextPrevX, out int nextPrevY, out bool commitAir)
	{
		nextVx = curVx;
		nextVy = curVy;
		nextPrevX = _prevX;
		nextPrevY = _prevY;
		commitAir = false;
		if (!LifecycleAdded || HasDirectFieldBagAccess)
			return false;
		if (!_hasNoPhysicsBody || _physicsProbeStateVersion != Entity.ComponentStateVersion)
			return false;
		if (ThrownFrame == frame)
			return true;
		if (Entity.FastProjectileComponent is ProjectileBehaviour proj && proj.VelocityUpdatesAnimationCached > 0f)
			return false;
		uint stamp = unchecked(FieldVersion - _nonConfigWrites);
		if (_paramsStamp != stamp)
			return false;
		int x = (int)Entity.X, y = (int)Entity.Y;
		var cells = Cells.MatterSystem.World;
		if (Multiplayer.TerrainPrediction.Simulating ||
			(cells != null && (cells.LoadPage != null || cells.HasSolidOrLiquidInCellBounds(x - 1, y - 1, x + 1, y + 1))) ||
			!IsHostAirAndDry(x - 1, y - 1, x + 1, y + 1))
			return false;
		float vx = curVx, vy = curVy;
		float gravity = Content.World.NoitaBiomeModifiers.AtNoita(Entity.X, Entity.Y).Gravity;
		bool drowned = EntityVelocity.Integrate(ref vx, ref vy, in _cachedParams, EntityVelocity.Cell.Air, 0, gravity, NoitaScale.EntityDelta);
		if (drowned)
			return false;
		nextVx = vx;
		nextVy = vy;
		nextPrevX = x;
		nextPrevY = y;
		commitAir = true;
		return true;
	}

	internal void CommitParallelAirStep(int prevX, int prevY)
	{
		(_prevX, _prevY) = (prevX, prevY);
		_cachedLatestLiquidHitCount = 0;
		_hasLatestLiquidHitCount = true;
		_latestLiquidHitBagDirty = true;
		_latestLiquidHitConfigStamp = unchecked(FieldVersion - _nonConfigWrites);
	}

	internal bool TryParallelAirStep(long frame)
	{
		if (!PrepareForParallel(frame))
			return false;
		TryGetFastVelocity(out float curVx, out float curVy);
		if (!TryComputeParallelAirStep(frame, curVx, curVy, out float nextVx, out float nextVy, out int nextPrevX, out int nextPrevY, out bool commitAir))
			return false;
		if (commitAir) {
			CommitParallelAirStep(nextPrevX, nextPrevY);
			TrySetFastVelocity(nextVx, nextVy);
		}
		return true;
	}

	private static bool IsHostAirAndDry(int minCellX, int minCellY, int maxCellX, int maxCellY)
	{
		int minTx = minCellX >> WorldScale.TileBits, maxTx = maxCellX >> WorldScale.TileBits;
		int minTy = minCellY >> WorldScale.TileBits, maxTy = maxCellY >> WorldScale.TileBits;
		if (Main.tile.Width == 0 || Main.tile.Height == 0 || !WorldGen.InWorld(minTx, minTy, 2) || !WorldGen.InWorld(maxTx, maxTy, 2))
			return false;
		for (int ty = minTy; ty <= maxTy; ty++) {
			for (int tx = minTx; tx <= maxTx; tx++) {
				Tile t = Main.tile[tx, ty];
				if ((t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) || t.LiquidAmount != 0)
					return false;
			}
		}
		return true;
	}

	/// <summary>The matter layer's cell at Noita pixel (x, y) as the velocity system sees it (a tile is its ground).</summary>
	private static EntityVelocity.Cell CellAt(int x, int y, out ushort material, out bool occupied)
	{
		material = 0;
		if (Cells.MatterSystem.World is not { Rules: { } r } w) {
			int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
			occupied = TileRay.SolidTile(i, j);
			return occupied ? EntityVelocity.Cell.Other : EntityVelocity.Cell.Air;
		}
		ushort m = material = w.MaterialAt(x, y, out occupied);
		if (m == 0)
			return occupied ? EntityVelocity.Cell.Other : EntityVelocity.Cell.Air;
		if (r.LiquidCell[m] && !r.Sand[m])
			return EntityVelocity.Cell.Liquid;
		return w.M.Kind[m] == CellKind.Gas ? EntityVelocity.Cell.Gas : EntityVelocity.Cell.Other;
	}

	/// <summary>
	/// The liquid cells that aren't a sand among the 3×3 round (x, y), counted; with displace_liquid each is thrown out of
	/// the grid with chance 75 / 101 as a cell particle (the server's), flying back off the entity's velocity
	/// <paramref name="v"/> (<see cref="EntityVelocity.Splash"/>). A static liquid is counted and stays.
	/// </summary>
	private int LiquidRound(int x, int y, Vector2 v)
	{
		if (Cells.MatterSystem.World is not { Rules: { } r } w)
			return 0;
		var runtime = World as SpellWorld;
		bool displace = runtime != null && _displaceLiquid && (World.IsPrivateCast || Core.Multiplayer.Authority.Write()) &&
			(Entity.First("CharacterDataComponent") is not { } character || character.B("is_on_ground"));
		bool player = displace && Entity.HasTag("player_unit"), viewsReady = false;
		int hits = 0;
		for (int cy = y - 1; cy <= y + 1; cy++)
			for (int cx = x - 1; cx <= x + 1; cx++) {
				ushort m = w.MaterialAt(cx, cy);
				if (m == 0 || !r.LiquidCell[m] || r.Sand[m])
					continue;
				hits++;
				// The native pass pays the chance before the player's lower-cell check and Noita's view check.
				if (!displace || runtime.RollEngine15() % 101 >= EntityVelocity.DisplacePercent ||
					(player && !LiquidContact.PlainLiquid(w, w.MaterialAt(cx, cy + 1))))
					continue;
				var (sx, sy) = EntityVelocity.Splash(v.X, v.Y, runtime.RollEngineUnit());
				if (!viewsReady) {
					w.Particles.RefreshViews();
					viewsReady = true;
				}
				if (LiquidContact.TakeCell(w, cx, cy, m, out var source))
					w.Particles.Splash(cx, cy, sx * NoitaScale.Dt, sy * NoitaScale.Dt, m, source, drawLong: false);
			}
		return hits;
	}

	public override void Update()
	{
		// velocity pass feeds script edits back into PhysicsBodyComponent as a delta, preserving acceleration accumulated
		// by the physics step since mPrevVelocity was read.
		if (!(_hasNoPhysicsBody && _physicsProbeStateVersion == Entity.ComponentStateVersion)) {
			if ((Entity.First("PhysicsBodyComponent") ?? Entity.First("PhysicsBody2Component")) is PhysicsBodyBehaviour physics) {
				_hasNoPhysicsBody = false;
				var body = physics.OwnedBody;
				if (physics.TypeName == "PhysicsBodyComponent" && body != null) {
					Params();
					Vec2 previous = V("mPrevVelocity");
					TryGetFastVelocity(out float curX, out float curY);
					Vector2 delta = new Vector2(curX - previous.X, curY - previous.Y);
					if (_affectPhysicsBodies && previous != default && delta != Vector2.Zero)
						body.SetLinearVelocity(body.GetLinearVelocity() + new System.Numerics.Vector2(delta.X, delta.Y) / Core.Physics.PhysicsWorld.PxPerMeter);
					System.Numerics.Vector2 current = body.GetLinearVelocity() * Core.Physics.PhysicsWorld.PxPerMeter;
					TrySetFastVelocity(current.X, current.Y);
					Set("mPrevVelocity", new Vec2(current.X, current.Y));
				}
				if (physics.Driven || physics.Stamped || Entity.First("ProjectileComponent") == null) return;
			}
			else {
				_hasNoPhysicsBody = true;
				_physicsProbeStateVersion = Entity.ComponentStateVersion;
			}
		}
		TryGetFastVelocity(out float vx, out float vy);
		if (ThrownFrame == World.Frame)
			return;
		Vector2 v = Integrate(new Vector2(vx, vy), out bool drowned);
		if (drowned) {
			World.Kill(Entity);
			return;
		}
		TrySetFastVelocity(v.X, v.Y);
	}
}

/// <summary>The native pass advances a free entity with its incoming velocity, before velocity pass applies forces.</summary>
public sealed class SimplePhysicsBehaviour() : NoitaComponent("SimplePhysicsComponent"), IOrdered
{
	public int Order => 34;

	public override void Update()
	{
		if (Entity.CachedVelocity is not VelocityBehaviour velocity ||
			Entity.First("PhysicsBodyComponent") != null || Entity.First("PhysicsBody2Component") != null)
			return;
		var from = new Vector2(Entity.X, Entity.Y);
		velocity.TryGetFastVelocity(out float vx, out float vy);
		Vector2 to = from + new Vector2(vx, vy) * NoitaScale.EntityDelta;
		if (!WorldGen.InWorld((int)(to.X / WorldScale.NoitaPixelsPerTile), (int)(to.Y / WorldScale.NoitaPixelsPerTile), 2))
			return;
		using var reads = OwnerCastReconciliation.MotionReads(Entity);
		if (TileRay.SimplePhysicsContact(from, to, out Vector2 open, out Point cell)) {
			velocity.TrySetFastVelocity(0f, 0f);
			to = from;
			if (B("can_go_up", true)) {
				to = open;
				for (int height = 1; height <= 2; height++) {
					if (TileRay.OccupiedPixel(cell.X, cell.Y - height)) continue;
					to = new Vector2(cell.X, cell.Y - height);
					break;
				}
			}
		}
		Entity.X = to.X;
		Entity.Y = to.Y;
	}
}

/// <summary>SetStartVelocityComponent: initial velocity (+ random angle / speed) applied once.</summary>
public sealed class SetStartVelocityBehaviour() : NoitaComponent("SetStartVelocityComponent"), IOrdered
{
	public int Order => 1;

	public override void OnAdded()
	{
		// The native pass writes the two sampled ranges in order, then unregisters the one-shot component.
		if (World is SpellWorld world && Entity.First<VelocityBehaviour>() is { } velocity) {
			Vec2 basis = V("velocity"), angleRange = V("randomize_angle"), speedRange = V("randomize_speed");
			float angle = Sample(angleRange, world.RollEngineUnit());
			float speed = Sample(speedRange, world.RollEngineUnit());
			velocity.Velocity = new Vector2(basis.X + (float)Math.Cos(angle) * speed, basis.Y + (float)Math.Sin(angle) * speed);
		}
		World.RemoveComponent(this);
	}

	private static float Sample(Vec2 range, float roll) => Math.Min(range.X, range.Y) + Math.Abs(range.X - range.Y) * roll;
}

/// <summary>DieIfSpeedBelowComponent.</summary>
public sealed class DieIfSpeedBelowBehaviour() : NoitaComponent("DieIfSpeedBelowComponent"), IOrdered
{
	public int Order => 33;
	private uint _minSpeedSqVersion = uint.MaxValue;
	private float _minSpeedSq;

	public override void OnAdded()
	{
		float minimum = F("min_speed", 1);
		Set("mMinSpeedSquared", minimum * minimum);
	}

	public override void Update()
	{
		if (HasDirectFieldBagAccess || _minSpeedSqVersion != FieldVersion) {
			_minSpeedSq = F("mMinSpeedSquared");
			if (!HasDirectFieldBagAccess) _minSpeedSqVersion = FieldVersion;
		}
		// The native pass marks a speed below the registered threshold, including on the first update.
		if (World is SpellWorld world && Entity.CachedVelocity is VelocityBehaviour velocity) {
			velocity.TryGetFastVelocity(out float vx, out float vy);
			if (vx * vx + vy * vy < _minSpeedSq)
				world.RetireComponentOwner(Entity, Entity);
		}
	}
}

/// <summary>InheritTransformComponent: follow the parent (or root) entity, plus a local offset.</summary>
public sealed class InheritTransformBehaviour() : NoitaComponent("InheritTransformComponent"), IOrdered
{
	public int Order => 5;
	internal long FollowFromFrame { get; set; } = long.MinValue;

	internal static bool UsesNativePlayerAnchor(string file) => Perks.LitePerkMovement.IsMutationLimb(file) ||
		file is "data/entities/misc/effect_confusion.xml" or
		"data/entities/misc/effect_regeneration.xml" or "data/entities/misc/effect_charm.xml" or
		"data/entities/misc/effect_farts.xml" or "data/entities/misc/effect_rainbow_farts.xml" or
		Perks.LitePerkPlayer.RepulsionFieldFile or Perks.LitePerkPlayer.RepulsionParticlesFile or
		Perks.LitePerkPlayer.SlowFieldFile or Perks.LitePerkPlayer.SlowParticlesFile or
		Perks.LitePerkPlayer.RepulsionSectorFile or Perks.LitePerkPlayer.EaterSectorFile or
		Perks.LitePerkPlayer.CriticalParticlesFile or Perks.LitePerkPlayer.RiskyCriticalFile or
		Perks.LitePerkPlayer.ShieldFile or Perks.LitePerkPlayer.ContactDamageFile or Perks.LitePerkTactics.DodgeFieldFile or
		Perks.LitePerkWandRecovery.KillManaEffect or Perks.LitePerkMatter.FungalAuraFile;

	internal static Vector2 NativePlayerPosition(PlayerProxy player) => NativePlayerPosition(player.Player);

	internal static Vector2 NativePlayerPosition(Player player)
	{
		// The stock player settles an integral number of cells above the floor at the effect's attachment point.
		float feet = MathF.Ceiling(WitchCostume.Sprite?.FeetBelowHotspot ?? 2.1f);
		return player.Center / NoitaScale.Px + new Vector2(0, (player.height / (2f * NoitaScale.Px) - feet) * player.gravDir);
	}

	public override void OnAdded() => Update();

	public override void Update()
	{
		NoitaEntity parent = B("use_root_parent") ? Entity.Root : Entity.Parent;
		if (parent == null || parent == Entity || World.Frame < FollowFromFrame)
			return;
		Vector2 position = new(parent.X, parent.Y);
		float rotation = parent.Rotation;
		if (parent is PlayerProxy player) {
			if (UsesNativePlayerAnchor(Entity.FilePath))
				position = NativePlayerPosition(player);
			if (Entity.FilePath == Perks.LitePerkMatter.IngestionVomitFile && S("parent_hotspot_tag") == "hand") {
				position = Perks.LitePerkMatter.IngestionVomitHand(player.Player);
				Entity.ScaleX = player.Player.direction;
				Entity.ScaleY = player.Player.gravDir;
			}
			// The native owner turns with aim even while standing still.
			if (Entity.FilePath == TripEyes.EntityFile) {
				float aimX = PlayerAim.Of(player.Player).X - player.Player.Center.X;
				Entity.ScaleX = aimX < 0f || (aimX == 0f && player.Player.direction < 0) ? -1f : 1f;
			}
		}
		if (parent.Host is Content.Creatures.NoitaCreature creature &&
			creature.TryWormSpriteTransform(I("parent_sprite_id", -1), out var spritePosition, out float spriteRotation)) {
			position = spritePosition;
			rotation = spriteRotation;
		}
		float ox = OF("Transform", "position.x"), oy = OF("Transform", "position.y");
		if (B("only_position")) {
			Entity.X = position.X + ox;
			Entity.Y = position.Y + oy;
			return;
		}
		float c = MathF.Cos(rotation), s = MathF.Sin(rotation);
		Entity.X = position.X + ox * c - oy * s;
		Entity.Y = position.Y + ox * s + oy * c;
		Entity.Rotation = rotation + OF("Transform", "rotation");
		if (B("rotate_based_on_x_scale")) {
			// The native transform keeps the offset and selects an absolute bearing from the inherited X scale.
			Entity.ScaleX = parent.ScaleX * OF("Transform", "scale.x", 1f);
			Entity.Rotation = Entity.ScaleX < 0 ? MathHelper.Pi : 0f;
		}
	}
}

/// <summary>homing pass: apply steering within range before velocity integration.</summary>
public sealed class HomingBehaviour() : NoitaComponent("HomingComponent"), IOrdered
{
	public int Order => 30;
	public override bool UsesTerrainScope => false;
	internal bool SearchesGroundWands { get; set; }

	private struct HomingConfig
	{
		internal uint Version;
		internal float Range, MaxTurnRate, VelocityMultiplier, TargetingCoeff;
		internal int PredefinedTarget;
		internal bool TargetWhoShot, RootsOnly, JustRotateTowardsTarget;
		internal string TargetTag;
	}
	private HomingConfig _cfg = new() { Version = uint.MaxValue };

	private ref readonly HomingConfig Config()
	{
		if (!HasDirectFieldBagAccess && _cfg.Version == FieldVersion)
			return ref _cfg;
		_cfg.Range = F("detect_distance", 150);
		_cfg.PredefinedTarget = I("predefined_target");
		_cfg.TargetWhoShot = B("target_who_shot");
		_cfg.TargetTag = S("target_tag", "homing_target");
		_cfg.RootsOnly = B("look_for_root_entities_only");
		_cfg.JustRotateTowardsTarget = B("just_rotate_towards_target");
		_cfg.MaxTurnRate = F("max_turn_rate", 0.05f);
		_cfg.VelocityMultiplier = F("homing_velocity_multiplier", 0.9f);
		_cfg.TargetingCoeff = F("homing_targeting_coeff", 160);
		if (!HasDirectFieldBagAccess)
			_cfg.Version = FieldVersion;
		return ref _cfg;
	}

	private int _cachedDirectTargetId;
	private NoitaEntity _cachedDirectTarget;
	private EntityWorld _cachedDirectTargetWorld;

	// Native direct references reject pending removal even while the entity ID still resolves.
	private NoitaEntity DirectTarget(int id) =>
		id != 0 && World.Get(id) is { Alive: true } target && (World is not SpellWorld world || !world.IsMarkedForRemoval(target)) ? target : null;

	private NoitaEntity ResolveCachedDirectTarget(int targetId, ProjectileBehaviour proj)
	{
		if (targetId == 0)
			return null;
		EntityWorld world = World;
		if (world is not OwnerSpellWorld &&
			_cachedDirectTargetId == targetId &&
			ReferenceEquals(_cachedDirectTargetWorld, world) &&
			_cachedDirectTarget is { Alive: true } cached &&
			cached.Id == targetId &&
			(world is not SpellWorld sw || !sw.IsMarkedForRemoval(cached)))
			return cached;
		NoitaEntity resolved = proj != null ? proj.ResolveDirectTarget(world, targetId) : DirectTarget(targetId);
		if (world is not OwnerSpellWorld) {
			_cachedDirectTargetId = targetId;
			_cachedDirectTargetWorld = world;
			_cachedDirectTarget = resolved;
		}
		return resolved;
	}

	private long _parallelPreparedFrame = long.MinValue;
	private bool _parallelEligible;
	private int _parallelWhoShotId;
	private int _parallelDirectTargetId;

	internal bool PrepareForParallel(SpellWorld spells, long frame)
	{
		_parallelEligible = false;
		_parallelPreparedFrame = frame;
		_parallelWhoShotId = 0;
		_parallelDirectTargetId = 0;
		if (!LifecycleAdded || HasDirectFieldBagAccess || SearchesGroundWands)
			return false;
		var vel = (Entity.CachedVelocity ?? Entity.Root.CachedVelocity) as VelocityBehaviour;
		if (vel == null || vel.HasDirectFieldBagAccess || vel.Entity != Entity)
			return false;
		ref readonly var cfg = ref Config();
		if (!(cfg.Range > 0f)) {
			_parallelEligible = true;
			return true;
		}
		if (Entity.FilePath == Perks.LitePerkPlayer.RiskyCriticalFile)
			return false;
		if (cfg.TargetTag is not ("homing_target" or "player_unit"))
			return false;
		if (cfg.TargetTag == "player_unit" && (LiteSpellAdaptations.InstrumentShooter(Entity) != null || Entity.Root is NpcProxy))
			return false;

		int whoShotId = 0;
		NoitaEntity directTarget = cfg.PredefinedTarget != 0 ? ResolveCachedDirectTarget(cfg.PredefinedTarget, null) : null;
		if ((Entity.FastProjectileComponent ?? Entity.First("ProjectileComponent")) is ProjectileBehaviour p) {
			whoShotId = p.WhoShotIdCached;
			if (directTarget == null && cfg.TargetWhoShot && whoShotId != 0)
				directTarget = ResolveCachedDirectTarget(whoShotId, p);
		}
		if (directTarget != null) {
			spells.FreezeHomingDirectTarget(directTarget);
			_parallelDirectTargetId = directTarget.Id;
		}
		_parallelWhoShotId = whoShotId;
		_parallelEligible = true;
		return true;
	}

	internal bool CanRunParallel(SpellWorld spells) =>
		_parallelEligible && _parallelPreparedFrame == spells.Frame && !HasDirectFieldBagAccess && _cfg.Version == FieldVersion;

	internal bool TryComputeParallelVelocity(SpellWorld spells, float curVx, float curVy, out float nextVx, out float nextVy, out bool modified)
	{
		nextVx = curVx;
		nextVy = curVy;
		modified = false;
		if (!CanRunParallel(spells))
			return false;
		float range = _cfg.Range;
		if (!(range > 0f))
			return true;
		NoitaEntity self = Entity;
		SpellWorld.HomingCandidateSnapshot snap;
		if (_parallelDirectTargetId != 0) {
			if (!spells.TryGetFrozenHomingTarget(_parallelDirectTargetId, out snap) || !snap.Active)
				return false;
		}
		else {
			if (!spells.TryFindClosestHomingTargetReadOnly(self, self.X, self.Y, range, _cfg.TargetTag, _parallelWhoShotId, _cfg.RootsOnly,
				out snap))
				return false;
			if (snap.Entity == null)
				return true;
		}
		Vector2 displacement = new(snap.X - self.X + snap.CenterOffset.X, snap.Y - self.Y + snap.CenterOffset.Y);
		float distSq = displacement.LengthSquared();
		if (!(distSq < range * range))
			return true;
		float distance = MathF.Sqrt(distSq);
		Vector2 v = new(curVx, curVy);
		if (_cfg.JustRotateTowardsTarget) {
			float cur = MathF.Atan2(v.Y, v.X), want = MathF.Atan2(displacement.Y, displacement.X);
			float delta = MathHelper.WrapAngle(want - cur), max = _cfg.MaxTurnRate;
			cur += Math.Clamp(delta, -max, max);
			float speed = v.Length();
			nextVx = MathF.Cos(cur) * speed;
			nextVy = MathF.Sin(cur) * speed;
			modified = true;
			return true;
		}
		float scale = _cfg.TargetingCoeff * NoitaScale.Dt * (1f - distance / range);
		nextVx = v.X * _cfg.VelocityMultiplier + displacement.X * scale;
		nextVy = v.Y * _cfg.VelocityMultiplier + displacement.Y * scale;
		modified = true;
		return true;
	}

	internal bool TryParallelStep(SpellWorld spells)
	{
		if (!CanRunParallel(spells))
			return false;
		var vel = (Entity.CachedVelocity ?? Entity.Root.CachedVelocity) as VelocityBehaviour;
		if (vel == null || vel.HasDirectFieldBagAccess || vel.Entity != Entity)
			return false;
		vel.TryGetFastVelocity(out float vx, out float vy);
		if (!TryComputeParallelVelocity(spells, vx, vy, out float nextVx, out float nextVy, out bool modified))
			return false;
		if (modified)
			vel.TrySetFastVelocity(nextVx, nextVy);
		return true;
	}

	public override void Update()
	{
		var vel = (Entity.CachedVelocity ?? Entity.Root.CachedVelocity) as VelocityBehaviour;
		if (vel == null)
			return;
		ref readonly var cfg = ref Config();
		float range = cfg.Range;
		if (!(range > 0f))
			return;
		NoitaEntity self = vel.Entity;
		// The native pass resolves the stored firing entity for both return and tag exclusion.
		NoitaEntity target = cfg.PredefinedTarget != 0 ? ResolveCachedDirectTarget(cfg.PredefinedTarget, null) : null;
		int whoShotId = 0;
		ProjectileBehaviour proj = null;
		if (target == null && (self.FastProjectileComponent as ProjectileBehaviour) is { } p) {
			proj = p;
			whoShotId = p.WhoShotIdCached;
			if (cfg.TargetWhoShot)
				target = ResolveCachedDirectTarget(whoShotId, p);
		}
		Vector2? ground = null;
		Vector2 targetCenterOffset = Vector2.Zero;
		bool hasCenterOffset = false;
		if (target == null) {
			string tag = cfg.TargetTag;
			bool rootsOnly = cfg.RootsOnly;
			if (World is SpellWorld spells) {
				target = spells.FindClosestHomingTarget(self, self.X, self.Y, range, tag, whoShotId, rootsOnly, out targetCenterOffset);
				hasCenterOffset = true;
				if (SearchesGroundWands && tag == "wand")
					ground = spells.NearestGroundWandOffset(self, range, target);
			}
			else {
				NoitaEntity shooter = proj?.ResolveDirectTarget(World, whoShotId);
				float bestDistSq = float.PositiveInfinity;
				foreach (NoitaEntity t in World.InRadiusWithTag(self.X, self.Y, range, tag)) {
					if (t == shooter || !t.Alive || (rootsOnly && t.Parent != null) ||
						(t is NpcProxy np && (np.Npc.friendly || np.Npc.dontTakeDamage)))
						continue;
					float dx = t.X - self.X, dy = t.Y - self.Y;
					float d2 = dx * dx + dy * dy;
					if (target == null || d2 < bestDistSq) {
						target = t;
						bestDistSq = d2;
					}
				}
			}
		}
		if (ground == null && target == null)
			return;
		Vector2 displacement = ground ?? new Vector2(target.X - self.X, target.Y - self.Y);
		if (ground == null) {
			if (hasCenterOffset)
				displacement += targetCenterOffset;
			else if (World is SpellWorld spellsWorld)
				displacement += spellsWorld.GetHomingTargetCenterOffset(target);
			else if (target.First("HitboxComponent") is { } hitbox) {
				displacement.X += (hitbox.F("aabb_min_x") + hitbox.F("aabb_max_x")) * .5f + hitbox.F("offset.x") * target.ScaleX;
				displacement.Y += (hitbox.F("aabb_min_y") + hitbox.F("aabb_max_y")) * .5f + hitbox.F("offset.y") * target.ScaleY;
			}
		}
		float distSq = displacement.LengthSquared();
		if (!(distSq < range * range))
			return;
		float distance = MathF.Sqrt(distSq);
		vel.TryGetFastVelocity(out float vx, out float vy);
		Vector2 v = new(vx, vy);
		if (cfg.JustRotateTowardsTarget) {
			float cur = MathF.Atan2(v.Y, v.X), want = MathF.Atan2(displacement.Y, displacement.X);
			float delta = MathHelper.WrapAngle(want - cur), max = cfg.MaxTurnRate;
			cur += Math.Clamp(delta, -max, max);
			float speed = v.Length();
			vel.TrySetFastVelocity(MathF.Cos(cur) * speed, MathF.Sin(cur) * speed);
			return;
		}
		float scale = cfg.TargetingCoeff * NoitaScale.Dt * (1f - distance / range);
		vel.TrySetFastVelocity(v.X * cfg.VelocityMultiplier + displacement.X * scale,
			v.Y * cfg.VelocityMultiplier + displacement.Y * scale);
	}
}

/// <summary>LifetimeComponent: kill self (or parents) after lifetime frames.</summary>
public sealed partial class LifetimeBehaviour() : NoitaComponent("LifetimeComponent"), IOrdered
{
	public int Order => 90;
	public override bool RunsInEntityBatch => false;
	public override bool UsesTerrainScope => false;
	internal long? HeldCastFrame { private get; set; }
	// Retained for existing entity-transfer snapshots; expiry uses the current component fields.
	private int _left = -1;
	private uint _expiryCacheVersion = uint.MaxValue;
	private int _cachedLifetime = -1;
	private long _cachedKillFrame;
	private double _cachedKillFrameDouble;
	private bool _hasLongKillFrame;
	private long _unboxedCreationFrame, _unboxedKillFrame;
	private bool _hasUnboxedCreationFrame, _creationBagDirty;
	private bool _hasUnboxedKillFrame, _killBagDirty;
	private uint _nonExpiryWrites;

	protected override void OnBeforeFieldBagRead()
	{
		if (_creationBagDirty) {
			_creationBagDirty = false;
			_nonExpiryWrites++;
			base.Set("creation_frame", _unboxedCreationFrame);
		}
		if (_killBagDirty) {
			_killBagDirty = false;
			_nonExpiryWrites++;
			base.Set("kill_frame", _unboxedKillFrame);
		}
	}

	public override void OnUnloaded()
	{
		OnBeforeFieldBagRead();
		base.OnUnloaded();
	}

	public override object Get(string field)
	{
		if (!HasDirectFieldBagAccess) {
			if (field == "kill_frame" && _hasUnboxedKillFrame) return _unboxedKillFrame;
			if (field == "creation_frame" && _hasUnboxedCreationFrame) return _unboxedCreationFrame;
		}
		return base.Get(field);
	}

	public override void Set(string field, object value)
	{
		if (!HasDirectFieldBagAccess) {
			if (field == "creation_frame" && value is long cf) {
				_unboxedCreationFrame = cf;
				_hasUnboxedCreationFrame = true;
				_creationBagDirty = true;
				return;
			}
			if (field == "kill_frame" && value is long kf) {
				_unboxedKillFrame = kf;
				_hasUnboxedKillFrame = true;
				_killBagDirty = true;
				_cachedKillFrame = kf;
				_hasLongKillFrame = true;
				return;
			}
		}
		if (field == "creation_frame") {
			_hasUnboxedCreationFrame = false;
			_creationBagDirty = false;
		}
		else if (field == "kill_frame") {
			_hasUnboxedKillFrame = false;
			_killBagDirty = false;
		}
		base.Set(field, value);
	}

	private void RefreshExpiryCache()
	{
		uint stamp = unchecked(FieldVersion - _nonExpiryWrites);
		if (!HasDirectFieldBagAccess && _expiryCacheVersion == stamp)
			return;
		_cachedLifetime = I("lifetime", -1);
		if (!HasDirectFieldBagAccess && _hasUnboxedKillFrame) {
			_hasLongKillFrame = true;
			_cachedKillFrame = _unboxedKillFrame;
		}
		else {
			object rawKill = Get("kill_frame");
			if (rawKill is long deadline) {
				_hasLongKillFrame = true;
				_cachedKillFrame = deadline;
			}
			else {
				_hasLongKillFrame = false;
				_cachedKillFrameDouble = rawKill is null ? 0.0 : D("kill_frame");
			}
		}
		if (!HasDirectFieldBagAccess)
			_expiryCacheVersion = stamp;
	}

	internal bool TryFastSkipExpired(long frame)
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess)
			return false;
		RefreshExpiryCache();
		return _cachedLifetime < 0 || (_hasLongKillFrame ? frame < _cachedKillFrame : frame < _cachedKillFrameDouble);
	}

	public override void OnAdded()
	{
		int lifetime = I("lifetime", -1);
		// The native pass consumes the engine stream even when both lifetime offsets are equal.
		int roll = lifetime >= 0 ? ((SpellWorld)World).RollEngine15() : 0;
		long creationFrame = HeldCastFrame ?? World.Frame;
		HeldCastFrame = null;
		LifetimeClock.Initialize(this, creationFrame, roll);
		if (lifetime >= 0) _left = (int)(_hasUnboxedKillFrame ? _unboxedKillFrame - creationFrame : (long)Get("kill_frame") - creationFrame);
	}

	public override void Update()
	{
		if (!LifetimeClock.Expired(this, World.Frame))
			return;
		NoitaEntity victim = B("kill_all_parents") ? Entity.Root : B("kill_parent") && Entity.Parent != null ? Entity.Parent : Entity;
		((SpellWorld)World).RetireComponentOwner(Entity, victim);
	}
}

/// <summary>
/// PixelSceneComponent: the generation stamps the scene of an entity its spawn calls load (the entity's position plus
/// the offsets, as Noita queues it), so the entity's coming back into the world adds nothing. One loaded otherwise while
/// the world runs (a script's) is not stamped.
/// </summary>
public sealed class PixelSceneBehaviour() : NoitaComponent("PixelSceneComponent")
{
	public override void OnAdded()
	{
		if (Content.World.NoitaSpawnReplay.Loading == 0)
			Content.World.NoitaBiomeModifiers.Note("pixel_scene", $"the pixel scene of {Entity.FilePath} is unavailable in Lite; terrain pixel scenes have no runtime placement adapter");
	}
}

/// <summary>LoadEntitiesComponent: spawn entity_file (count times) after timeout_frames, optionally killing itself.</summary>
public sealed class LoadEntitiesBehaviour() : NoitaComponent("LoadEntitiesComponent"), IOrdered
{
	public int Order => 80;

	public override void OnAdded()
	{
		int timeout = I("timeout_frames");
		if (I("mTimerTriggerFrame", -1) == -1 && timeout > 0) {
			Set("mTimerTriggerFrame", World.Frame + timeout);
			return;
		}
		Fire();
	}

	public override void Update()
	{
		if (World.Frame >= D("mTimerTriggerFrame", -1))
			Fire();
	}

	private void Fire()
	{
		if (World is not SpellWorld world)
			return;
		string file = S("entity_file");
		if (file.Length > 0) {
			Vec2 count = V("count");
			int n = world.RollEngineRange((int)count.X, (int)count.Y);
			for (int i = 0; i < n; i++)
				world.Spawn(file, Entity.X, Entity.Y);
		}
		// The native pass retires either the entity or its loader.
		if (B("kill_entity", true))
			world.RequestLuaRemoval(Entity);
		else
			world.RemoveComponent(this);
	}
}
