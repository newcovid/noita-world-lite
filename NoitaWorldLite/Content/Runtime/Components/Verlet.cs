using System;
using System.Collections.Generic;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// VerletPhysicsComponent: a chain of num_points points resting_distance apart. Point 0 follows the entity; the
/// rest are Verlet-integrated (velocity_dampening, optional gravity) under stiffness-weighted distance constraints
/// and stop at blocks and solid matter. Drawn as a tapered line in the chain's colour. A launched VERLET weapon
/// anchors to its physical parent and publishes its last point as the projectile tip.
/// </summary>
public sealed class VerletPhysicsBehaviour() : NoitaComponent("VerletPhysicsComponent"), IOrdered, IEntityDrawable
{
	internal const string RevengeTentacle = "data/entities/misc/perks/revenge_tentacle_tentacle.xml";
	public int Order => 41; // after the projectile moved the entity

	public Vector2[] Points { get; private set; } = Array.Empty<Vector2>(); // Noita px
	public Vector2[] Previous { get; private set; } = Array.Empty<Vector2>();
	private float _rest;
	private bool _init, _spritesReady, _launched;
	private Color _color = new(122, 60, 150);
	private readonly List<SpriteBehaviour> _segmentSprites = new();
	private float[] _masses = Array.Empty<float>();
	private float[] _inverseMass = Array.Empty<float>();
	internal bool FinishingLaunch => _launched && Entity is { Alive: true, Parent: null } && World is SpellWorld world && world.IsMarkedForRemoval(Entity);
	internal bool Launched => Entity.Parent?.First<ProjectileBehaviour>(true)?.VerletChain == this || FinishingLaunch;

	public bool Glow => false;

	/// <summary>The projectile this chain belongs to (its own entity, or the one it hangs from).</summary>
	public ProjectileBehaviour Projectile
	{
		get {
			for (NoitaEntity e = Entity; e != null; e = e.Parent)
				if (e.First<ProjectileBehaviour>() is { } pb)
					return pb;
			return null;
		}
	}

	internal void RegisterMasses(SpellWorld world)
	{
		int points = Math.Clamp(I("num_points", 2), 0, 160);
		int width = Math.Clamp(I("width", 1), 1, 160);
		int initialized = points / width * width;
		int count = Math.Clamp(points, 2, 64);
		_masses = new float[count];
		_inverseMass = new float[count];
		Array.Fill(_masses, 1f);
		Array.Fill(_inverseMass, 1f);
		float min = F("mass_min", .8f), max = F("mass_max", 1f);
		// The native pass initializes masses at registration, even when the authored range is constant.
		for (int i = 0; i < initialized; i++) {
			float mass = world.RollEngineUnit() * (max - min) + min;
			if (i < count) {
				_masses[i] = Math.Max(.01f, mass);
				_inverseMass[i] = 1f / _masses[i];
			}
		}
	}

	private void Init(Vector2? launch = null)
	{
		_init = true;
		int n = Math.Clamp(I("num_points", 2), 2, 64);
		_rest = Math.Max(0.5f, F("resting_distance", 2));
		Points = new Vector2[n];
		Previous = new Vector2[n];
		if (_inverseMass.Length < n) {
			int registered = _inverseMass.Length;
			Array.Resize(ref _masses, n);
			Array.Resize(ref _inverseMass, n);
			Array.Fill(_masses, 1f, registered, n - registered);
			Array.Fill(_inverseMass, 1f, registered, n - registered);
		}
		Vector2 root = new(Entity.X, Entity.Y);
		if (launch.HasValue && Entity.Parent is { } shot) {
			Vector2 travel = launch.Value;
			var origin = shot.Parent ?? shot;
			Vector2 birth = World is SpellWorld world ? world.NativePlayerAnchor(origin) : new(origin.X, origin.Y);
			for (int i = 0; i < n; i++) {
				Points[i] = birth;
				Previous[i] = birth - travel;
			}
		}
		else {
			for (int i = 0; i < n; i++) {
				Points[i] = root + Vector2.UnitY * (_rest * i * 0.25f);
				Previous[i] = Points[i] - Vector2.UnitY * (_rest * 0.6f * i / n);
			}
		}
		if (S("colors") is { Length: > 0 } cols && uint.TryParse(cols.Split(',')[0], out uint c0))
			_color = new Color { PackedValue = c0 | 0xFF000000 };
	}

	public override void Update()
	{
		if (Launched) {
			StepWeapon();
			return;
		}
		if (!_init)
			Init();
		int n = Points.Length;
		float damp = Math.Clamp(F("velocity_dampening", 0.99f), 0.2f, 1f);
		float gravity = B("simulate_gravity", true) ? NoitaScale.NoitaGravityToTick(600f) * 0.5f : 0f; // Noita px / frame²
		bool collide = B("collide_with_cells", true);
		Points[0] = new Vector2(Entity.X, Entity.Y);
		Previous[0] = Points[0];
		for (int i = 1; i < n; i++) {
			Vector2 p = Points[i];
			Vector2 v = (p - Previous[i]) * damp;
			v.Y += gravity;
			Previous[i] = p;
			Vector2 next = p + v;
			if (collide && Blocked(next))
				next = p;
			Points[i] = next;
		}
		float stiff = Math.Clamp(F("stiffness", 1), 0.05f, 1f);
		for (int iter = 0; iter < 4; iter++) {
			for (int i = 1; i < n; i++) {
				Vector2 d = Points[i] - Points[i - 1];
				float len = d.Length();
				if (len < 1e-4f)
					continue;
				Vector2 fix = d * ((len - _rest) / len) * stiff;
				if (i == 1) {
					Points[i] -= fix; // point 0 is pinned
				}
				else {
					Points[i] -= fix * 0.5f;
					Points[i - 1] += fix * 0.5f;
				}
			}
			Points[0] = new Vector2(Entity.X, Entity.Y);
		}
		PlaceSegmentSprites();
	}

	internal void Launch(Vector2 step)
	{
		_launched = true;
		Init(step);
	}

	internal void ScaleLaunchStep(float multiplier)
	{
		if (multiplier == 1) return;
		for (int i = 0; i < Previous.Length; i++)
			Previous[i] = Points[i] + (Previous[i] - Points[i]) * multiplier;
	}

	private void StepWeapon()
	{
		var weapon = Entity.Parent;
		var holder = weapon ?? Entity;
		Vector2 anchor = new(holder.X, holder.Y);
		if (weapon?.Parent is { } parent) {
			var hand = World.GetHotspot(parent, "hand", transformed: true, includeDisabled: true);
			anchor = new Vector2(hand.X, hand.Y);
		}
		(Entity.X, Entity.Y) = (anchor.X, anchor.Y);
		// The native launcher seeds every point with the sampled launch step. The integrated anchor
		// participates in both weighted constraint passes before its visible position is pinned again.
		Points[0] = anchor;
		float damp = F("velocity_dampening", .99f);
		bool collide = B("collide_with_cells", true);
		float liquidDamping = F("liquid_damping", .7f);
		const float elapsedSquared = NoitaScale.EntityDelta * NoitaScale.EntityDelta;
		var world = (SpellWorld)World;
		for (int i = 0; i < Points.Length; i++) {
			Vector2 current = Points[i];
			Vector2 force = world.VerletForceAt(current);
			float mass = _masses[i];
			Vector2 displacement = (current - Previous[i]) * damp +
				new Vector2(force.X / mass, force.Y / mass) * .5f * elapsedSquared;
			Vector2 next = current + displacement;
			if (collide) {
				switch (ReadWeaponCell((int)next.X, (int)MathF.Ceiling(next.Y))) {
					case WeaponCell.Liquid:
						next = current + displacement * liquidDamping;
						break;
					case WeaponCell.Platform:
						// The native pass retries a platform endpoint at half-step and publishes that point if open.
						next = (current + next) * .5f;
						int x = (int)next.X, y = (int)MathF.Ceiling(next.Y);
						if (ReadWeaponCell(x, y) == WeaponCell.Platform) {
							if (ReadWeaponCell(x, y - 1) is WeaponCell.Liquid or WeaponCell.Other)
								current.Y -= 1f;
							next = current;
						}
						break;
				}
			}
			Previous[i] = current;
			Points[i] = next;
		}
		// The native pass halves the component stiffness before both calls to.
		float stiffness = F("stiffness", .99f) * .5f;
		for (int step = 0; step < 2; step++)
			for (int i = 1; i < Points.Length; i++) {
				Vector2 delta = Points[i - 1] - Points[i];
				float length = delta.Length();
				float separation = (_rest - length) / Math.Max(.01f, length);
				float prior = stiffness * (_inverseMass[i - 1] / (_inverseMass[i - 1] + _inverseMass[i]));
				Points[i - 1] += delta * prior * separation;
				Points[i] -= delta * (stiffness - prior) * separation;
			}
		Points[0] = anchor;
		PlaceSegmentSprites();
		float opacity = WeaponOpacity();
		foreach (var sprite in _segmentSprites)
			if (sprite.F("alpha", 1f) != opacity) sprite.Set("alpha", opacity);
	}

	private void PlaceSegmentSprites()
	{
		if (!_spritesReady) {
			_spritesReady = true;
			foreach (var component in Entity.Components)
				if (component is SpriteBehaviour sprite && !sprite.B("update_transform", true) && sprite.Def != null)
					_segmentSprites.Add(sprite);
			if (_segmentSprites.Count != Points.Length - 1)
				_segmentSprites.Clear();
		}
		Vector2 anchor = new(Entity.X, Entity.Y);
		bool pixelate = B("pixelate_sprite_transforms");
		bool stretch = B("scale_sprite_x", true);
		for (int i = 0; i < _segmentSprites.Count; i++) {
			var sprite = _segmentSprites[i];
			Vector2 first = Points[i], second = Points[i + 1];
			if (pixelate) {
				first = anchor + new Vector2((int)(first.X - anchor.X), (int)(first.Y - anchor.Y));
				second = anchor + new Vector2((int)(second.X - anchor.X), (int)(second.Y - anchor.Y));
			}
			Vector2 offset = second - first;
			sprite.DrawAt = first * NoitaScale.Px;
			sprite.DrawRotation = offset.ToRotation();
			sprite.AbsoluteDrawScale = Vector2.One;
			if (stretch && i < _segmentSprites.Count - 1 && !sprite.B("has_special_scale")) {
				int width = sprite.ResourceAnimation?.FrameWidth ?? 0;
				if (width <= 0 && sprite.Def?.ImageFile is { } file) width = NoitaRuntime.Image(file)?.Width ?? 0;
				if (width > 0) sprite.AbsoluteDrawScale = new Vector2(offset.Length() * 1.3f / width, 1f);
			}
		}
	}

	private enum WeaponCell : byte { Empty, Platform, Liquid, Other }

	private static WeaponCell ReadWeaponCell(int x, int y)
	{
		if (!WorldGen.InWorld(x >> WorldScale.TileBits, y >> WorldScale.TileBits, 2))
			return WeaponCell.Platform;
		if (Cells.MatterSystem.World is not { } cells)
			return TileRay.SolidPixelAt(NoitaScale.ToWorld(x, y)) ? WeaponCell.Platform : WeaponCell.Empty;
		bool occupied = true;
		ushort material;
		bool rigid;
		if (Multiplayer.TerrainPrediction.Simulating) {
			material = cells.RigidAt(x, y) is { RemoveRequested: false } pixel ? pixel.Material : (ushort)0;
			rigid = material != 0;
		}
		else
			rigid = Cells.BodyCells.TryCell(x, y, out _, out material);
		if (!rigid)
			material = cells.MaterialAt(x, y, out occupied);
		if (!occupied)
			return WeaponCell.Empty;
		if (material == 0)
			return WeaponCell.Platform;
		if (cells.Rules is not { } rules)
			return cells.M.Kind[material] == CellKind.Solid ? WeaponCell.Platform : WeaponCell.Other;
		if (rigid)
			return BodyPlatform.Type(rules.Defs[material]) == 1 ? WeaponCell.Platform : WeaponCell.Other;
		if (rules.Sand[material])
			return cells.Get(x, y) == 0 || cells.BlocksProjectile(x, y, endpointOnly: true)
				? WeaponCell.Platform : WeaponCell.Other;
		return rules.LiquidCell[material] && !cells.M.Static[material]
			? WeaponCell.Liquid : WeaponCell.Other;
	}

	private static bool Blocked(Vector2 noitaPos)
	{
		Vector2 w = noitaPos * NoitaScale.Px;
		if (TileRay.SolidAt(w))
			return true;
		return Cells.MatterSystem.World is { } cw && cw.BlocksAt((int)MathF.Floor(noitaPos.X), (int)MathF.Floor(noitaPos.Y));
	}

	private float WeaponOpacity()
	{
		if (Projectile is not { } shot || (Entity.First<VerletWeaponBehaviour>() ?? shot.Entity.First<VerletWeaponBehaviour>()) is not { } weapon)
			return 1f;
		int fade = weapon.I("fade_duration_frames", 10);
		int left = shot.I("lifetime", 60);
		float fraction = fade > 0 && left < fade ? left / (float)fade : 1f;
		return fraction * fraction;
	}

	public void Draw(IDrawTarget target, float intensity)
	{
		if (Points.Length < 2 || _segmentSprites.Count > 0)
			return;
		float fade = WeaponOpacity();
		for (int i = 1; i < Points.Length; i++) {
			Vector2 a = Points[i - 1] * NoitaScale.Px, b = Points[i] * NoitaScale.Px;
			Vector2 d = b - a;
			float len = d.Length();
			if (len < 0.01f)
				continue;
			float thick = MathHelper.Lerp(2f, 0.75f, i / (float)Points.Length) * NoitaScale.Px; // Noita px
			target.Quad(a, d.ToRotation(), new Vector2(0, 0.5f), new Vector2(len + 0.5f, thick), _color * intensity * fade, true);
		}
	}
}

/// <summary>
/// VerletWeaponComponent: every point of the entity's Verlet chain hurts what it touches (damage_radius) by its speed:
/// damage_coeff × step² for a launched weapon, with damage_min_step, damage_max and impulse_coeff.
/// </summary>
public sealed class VerletWeaponBehaviour() : NoitaComponent("VerletWeaponComponent"), IOrdered
{
	public int Order => 42;
	private readonly Dictionary<int, long> _hitAt = new();
	private readonly List<Body> _bodies = new();
	private Box2D.NetStandard.Dynamics.World.World.QueryCallback _collectBodies;

	public override void Update()
	{
		VerletPhysicsBehaviour chain = Entity.First<VerletPhysicsBehaviour>();
		foreach (NoitaEntity child in Entity.Children)
			chain ??= child.First<VerletPhysicsBehaviour>();
		if (chain is not { Points.Length: > 1 } || World == null)
			return;
		var pb = chain.Projectile;
		if (pb?.VerletChain == chain) {
			// The native pass publishes the preceding solve. Projectile pass has already tested its old position.
			(Entity.X, Entity.Y) = (chain.Points[^1].X, chain.Points[^1].Y);
			DamageWeaponChain(chain, pb);
			return;
		}
		Player owner = Damage.OwnerOf(pb?.Entity ?? Entity);
		float radius = F("damage_radius", 5) * NoitaScale.Px;
		float coeff = F("damage_coeff", 1), max = F("damage_max", 1), minStep = F("damage_min_step", 0.01f);
		long frame = World.Frame;
		for (int i = 2; i < chain.Points.Length; i++) {
			Vector2 vNoita = (chain.Points[i] - chain.Previous[i]) * NoitaScale.TicksPerSecondF;
			float dmg = Math.Min(max, coeff * vNoita.LengthSquared());
			if (dmg < minStep)
				continue;
			Vector2 at = chain.Points[i] * NoitaScale.Px;
			var box = new Rectangle((int)(at.X - radius), (int)(at.Y - radius), (int)(radius * 2), (int)(radius * 2));
			foreach (NPC npc in Main.ActiveNPCs) {
				if (TWorld.IsTargetProxy(npc) || npc.life <= 0 || npc.dontTakeDamage || (npc.friendly && !npc.CountsAsACritter) || !npc.Hitbox.Intersects(box))
					continue;
				if (_hitAt.TryGetValue(npc.whoAmI, out long last) && frame - last < 10)
					continue;
				_hitAt[npc.whoAmI] = frame;
				Vector2 dir = vNoita == Vector2.Zero ? Vector2.UnitX : Vector2.Normalize(vNoita);
				Damage.HitNpc(npc, dmg * Balance.NoitaDamageUnit * (pb?.DamageScale ?? 1f), owner, dir, false, false,
					Math.Min(10, F("impulse_coeff", 1) * 4), playerSpell: Damage.IsPlayerProjectile(pb));
			}
		}
	}

	private void DamageWeaponChain(VerletPhysicsBehaviour chain, ProjectileBehaviour projectile)
	{
		if (World is not SpellWorld world) return;
		int fade = I("fade_duration_frames", 10);
		if (fade > 0 && projectile.I("lifetime") / (float)fade <= .02f) return;
		float radius = F("damage_radius", 5f);
		float coefficient = F("damage_coeff", 1f), maximum = F("damage_max", 1f);
		float minimum = F("damage_min_step", .01f), impulse = F("impulse_coeff", 1f);
		float physicsImpulse = F("physics_impulse_coeff", 1f);
		float physicsRadius = F("physics_force_radius", 3f);
		var owner = world as OwnerSpellWorld;
		var physics = owner != null ? owner.Bodies.Physics : Cells.PhysicsSystem.World;
		var extent = PhysicsWorld.ImageToMeters(physicsRadius, physicsRadius);
		if (owner != null && chain.Points.Length > 0) {
			Vector2 lo = chain.Points[0], hi = lo;
			foreach (var point in chain.Points) { lo = Vector2.Min(lo,point); hi = Vector2.Max(hi,point); }
			owner.Bodies.Require((lo - new Vector2(physicsRadius)) * NoitaScale.Px, (hi + new Vector2(physicsRadius)) * NoitaScale.Px);
		}
		world.VerletTargets.Update(world);
		var boxes = world.VerletTargets.Mortals;
		int playerCooldown = I("mPlayerCooldownEnd", -1);
		// The native pass handles velocity, melee messages, then body impulses independently for each point.
		for (int i = 0; i < chain.Points.Length; i++) {
			Vector2 point = chain.Points[i];
			Vector2 step = point - chain.Previous[i];
			float distanceSquared = step.LengthSquared();
			if (distanceSquared > 100f && Vector2.Dot(chain.Points[0] - point, step) > 0f)
				world.VerletTargets.Whip(point, radius, step, projectile);

			float amount = Math.Min(maximum, coefficient * distanceSquared);
			if (amount < minimum) amount = 0;
			var blow = new Damage.Blow(step * impulse, 1, 1, point);
			for (int j = 0; j < boxes.Count; j++) {
				var box = boxes[j];
				if (point.X + radius < box.Min.X || point.X - radius > box.Max.X ||
					point.Y + radius < box.Min.Y || point.Y - radius > box.Max.Y) continue;
				var target = box.Entity;
				if (!target.Alive || target.Dying || target == projectile.Shooter || target == projectile.Entity) continue;
				if (target is NpcProxy npc && (npc.Npc.immortal || !npc.Npc.active ||
					npc.Npc.ModNPC is not (NoitaCreature or PhysicsCreature) && !projectile.CanHitNpc(npc.Npc))) continue;
				if (target is CastActor { PlayerActor:false, HostSlot:>=0 } sample &&
					(sample.Combat.Has(CastCombatProfile.Traits.Absent | CastCombatProfile.Traits.Immortal) || !sample.NativeNpc && !projectile.CanHitSample(sample))) continue;
				if (target.HasTag("player_unit")) {
					if (world.Frame < playerCooldown) continue;
					playerCooldown = (int)world.Frame + 20;
					Set("mPlayerCooldownEnd", playerCooldown);
				}
				NativeDamage.Apply(target, amount * projectile.DamageScale, "melee", projectile.DamageSource,
					cause: "$damage_melee", blow: blow);
			}
			if (physics is not { BodyCount: > 0 }) continue;
			var center = PhysicsWorld.ToMetersPrecise(point.X, point.Y);
			_bodies.Clear();
			physics.B2.QueryAABB(_collectBodies ??= CollectBody, new AABB(center - extent, center + extent));
			foreach (var body in _bodies) {
				var difference = new System.Numerics.Vector2(step.X, step.Y) - body.GetLinearVelocity();
				physics.ApplyImpulse(body, difference * body.GetMass() * physicsImpulse / NoitaScale.TicksPerSecondF * 10f);
			}
		}
		_bodies.Clear();
	}

	// The native passes collects each body once even when a point overlaps several fixtures.
	private bool CollectBody(Fixture fixture)
	{
		var body = fixture.Body;
		if (body.Type() == BodyType.Dynamic && !_bodies.Contains(body)) _bodies.Add(body);
		return true;
	}
}
