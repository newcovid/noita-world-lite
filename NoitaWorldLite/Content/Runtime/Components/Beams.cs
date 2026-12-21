using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.Utilities;

namespace NoitaWorld.Content.Runtime;

/// <summary>Shared helpers for drawing beams and jagged particle lines.</summary>
public static class Beam
{
	/// <summary>Draws a lightning-like jagged polyline with particles (world coordinates).</summary>
	public static void Jagged(TWorld w, Vector2 a, Vector2 b, Color color, float jitter, int life, float density = 0.5f)
	{
		float len = Vector2.Distance(a, b);
		if (len < 1)
			return;
		Vector2 dir = (b - a) / len, n = new(-dir.Y, dir.X);
		int segs = Math.Clamp((int)(len / (12 * NoitaScale.Px)), 1, 40); // a kink every 12 Noita px
		Vector2 prev = a;
		for (int s = 1; s <= segs; s++) {
			Vector2 next = s == segs ? b : a + dir * (len * s / segs) + n * Main.rand.NextFloat(-jitter, jitter);
			Line(w, prev, next, color, life, density);
			prev = next;
		}
	}

	public static void Line(SpellWorld w, Vector2 a, Vector2 b, Color color, int life, float density = 0.5f)
	{
		float len = Vector2.Distance(a, b);
		int n = Math.Max(1, (int)(len * density / NoitaScale.Px)); // density: particles a Noita px
		for (int i = 0; i <= n; i++)
			w.Particles.Emit(Vector2.Lerp(a, b, i / (float)n), Vector2.Zero, color, life, 0, glow: true, fade: true);
	}
}

/// <summary>
/// LaserEmitterComponent: a beam from the entity (angle = rotation + laser_angle_add_rad) up to max_length. Each frame it
/// stops at the first cell in its way and cuts the ground pixel by pixel as Noita's does (<see cref="LaserCut"/>,
/// <see cref="TerrainCut"/>), and hurts what it passes through.
/// </summary>
public sealed class LaserEmitterBehaviour() : NoitaComponent("LaserEmitterComponent"), IOrdered
{
	public int Order => 75;
	private List<NoitaComponent> _contacts;
	private UnifiedRandom _personalLaserRandom;

	public override void Update()
	{
		if (World is not SpellWorld w)
			return;
		int until = I("emit_until_frame", -1);
		if (!B("is_emitting", true) && !(until >= 0 && w.Frame <= until)) {
			RobotLaserAudio.Forget(this);
			return;
		}
		float angle = Entity.Rotation + F("laser_angle_add_rad");
		Vector2 dir = new(MathF.Cos(angle), MathF.Sin(angle));
		Vector2 a = new(Entity.X, Entity.Y);
		float length = OF("laser", "max_length", 128);
		float beamRadius = OF("laser", "beam_radius", 1.5f);
		Vector2 b = a + dir * length;
		int max = (int)OF("laser", "max_cell_durability_to_destroy", 0), damage = (int)OF("laser", "damage_to_cells", 0);
		int effectiveMax = max + (Entity.Root.First<ProjectileBehaviour>()?.DurabilityBonus ?? 0);
		bool cut = max > 0 && damage > 0 && NoitaWorldConfig.TerrainDestruction && (w.IsPrivateCast || Core.Multiplayer.Authority.Write());
		using var operation = SpellTerrain.Begin();
		var terrain = new TerrainCut(Entity, cutAxe: cut, axeMaxDurability: cut ? effectiveMax : -1);
		terrain.Near(a.X, a.Y, b.X, b.Y);
		bool personal = Entity.HasTag("personal_laser");
		var cells = Cells.MatterSystem.World;
		ushort material = Cells.Matter.Id(OS("laser", "beam_particle_type"));
		if (material == 0) material = Cells.Matter.Id("spark_green_bright");
		int chance = (int)OF("laser", "beam_particle_chance");
		float fade = OF("laser", "beam_particle_fade", 1f);
		bool reverse = OB("laser", "beam_particle_fade_reverse");
		Vector2 across = new(-dir.Y * beamRadius, dir.X * beamRadius);
		uint rayRandom = unchecked((uint)w.Frame) ^ 12u;
		Action<int, int> sample = Visit;
		if (personal) {
			_personalLaserRandom ??= new(CastEvents.Current is { } cast ? unchecked((int)cast.RandomSeed(0)) : Random.Shared.Next());
			sample = BeamSparks(w.Particles, this, dir, _personalLaserRandom, a);
		}
		bool blocked = LaserCut.Fire(terrain, a.X, a.Y, dir.X, dir.Y, length, beamRadius,
			effectiveMax, damage, cut, out float hx, out float hy, sample);
		terrain.Finish();
		if (blocked) b = new(hx, hy);
		float scale = Entity.Root.First<ProjectileBehaviour>()?.DamageScale ?? 1f;
		DamageAlong(w, a, b, dir, OF("laser", "damage_to_entities") * scale);
		RobotLaserAudio.Observe(this, new(a.X, a.Y), new(b.X, b.Y), blocked);
		if (personal) {
			if (!blocked) return;
			Vector2 hit = b * NoitaScale.Px;
			float shake = 1f - Math.Min(1f, Vector2.Distance(a, b) / 100f);
			if (shake > .1f) Cosmetics.Shake(hit, shake);
			if (_personalLaserRandom.Next(101) < OF("laser", "hit_particle_chance"))
				EmitPersonalContact(w.Particles, terrain, hit, dir, _personalLaserRandom);
			return;
		}
		if (blocked && NoitaRandom.EngineRoll15(ref rayRandom) % 101 < OF("laser", "hit_particle_chance"))
			EmitContact(w, cells, b, dir, material, ref rayRandom);

		void Visit(int x, int y)
		{
			if (SamplePoint(ref rayRandom, a, new(x, y), across, length, chance, fade, reverse, out Vector2 point))
				EmitPoint(w.Particles, cells, material, point, Vector2.Zero, BeamPoint.Ray);
		}
	}

	protected override void OnEnabledChanged(bool enabled)
	{
		if (!enabled) RobotLaserAudio.Forget(this);
	}
	public override void OnUnloaded() => RobotLaserAudio.Forget(this);

	// The native pass uses a per-ray stream for the chance, distance fade, and cross-beam offset.
	private static bool SamplePoint(ref uint random, Vector2 origin, Vector2 cell, Vector2 across, float length,
		int chance, float fade, bool reverse, out Vector2 point)
	{
		point = default;
		if (NoitaRandom.EngineRoll15(ref random) % 101 >= chance) return false;
		float distance = Vector2.Distance(origin, cell);
		float half = length * .5f;
		if (length > 0 && reverse && distance < half &&
			NoitaRandom.EngineUnit(ref random) >= MathF.Sqrt(distance / length) * fade)
			return false;
		if (length > 0 && !reverse && distance > half &&
			NoitaRandom.EngineUnit(ref random) >= 1f - MathF.Sqrt((distance - half) / (length - half)) * fade)
			return false;
		point = cell + across * (NoitaRandom.EngineUnit(ref random) * 2f - 1f);
		return true;
	}

	private void DamageAlong(SpellWorld world, Vector2 start, Vector2 end, Vector2 direction, float damage)
	{
		if (!(world.IsPrivateCast || Core.Multiplayer.Authority.Write()) || !(damage > 0))
			return;
		var ray = new TileRay.HitboxRay(start, end);
		var hits = _contacts ??= new();
		// The native pass tests the original segment in tag order and overwrites its output point with the last accepted entry.
		foreach (var target in world.WithTag("hittable")) {
			if (target.Dying || world.IsMarkedForRemoval(target)) continue;
			foreach (var hitbox in target.Components) {
				if (!hitbox.Enabled || hitbox.TypeName != "HitboxComponent" || ray.Clip(hitbox, out Vector2 entry) < 0)
					continue;
				hits.Add(hitbox);
				end = entry;
				break;
			}
		}

		NoitaEntity parent = Entity.Parent;
		NoitaEntity responsible = OB("laser", "root_entity_is_responsible_for_damage") ? Entity.Root : null;
		bool useHitboxMultiplier = OB("laser", "damage_apply_hitbox_dmg_multiplier");
		Vector2 span = end - start;
		float length = span.Length();
		Vector2 axis = length > 0 ? span / length : span;
		try {
			foreach (var hitbox in hits) {
				NoitaEntity target = hitbox.Entity;
				if (target == Entity || target == parent || target == parent?.Parent) continue;
				float amount = useHitboxMultiplier ? damage * hitbox.F("damage_multiplier", 1) : damage;
				Vector2 center = new(target.X, target.Y);
				if (target.First("HitboxComponent") is { } primary) {
					TileRay.HitboxBounds(target, primary, out Vector2 min, out Vector2 max);
					center = (min + max) * .5f;
				}
				float along = Math.Clamp(Vector2.Dot(center - start, axis), 0, length);
				var blow = new Damage.Blow(direction * .05f, 1, 1, start + axis * along);
				NativeDamage.ApplyAttributed(target, amount, "projectile", responsible, "$damage_plasmabeam", blow, dpsSource: Entity.Root);
			}
		}
		finally {
			hits.Clear();
		}
	}

	private enum BeamPoint { Ray, Wall, Spark }

	private static void EmitPoint(Particles particles, CellWorld cells, ushort material, Vector2 at, Vector2 velocity, BeamPoint kind)
	{
		if (cells?.Rules == null || material == 0) return;
		bool moving = kind == BeamPoint.Spark;
		bool bounded = kind != BeamPoint.Wall;
		bool glow = cells.Rules.Glow[material] > 0;
		var appearance = GridParticleGlow.Classify(glow, renderBack: !bounded, ultrabright: !moving);
		Vector2 origin = at * NoitaScale.Px;
		if (!particles.CanEmitMaterial(origin, appearance, bounded)) return;

		// The native pass constructs the admitted slot. The native pass and the wall constructor use its pool stream for life and raster.
		ref double random = ref cells.MaterialParticleRandom;
		NoitaRandom.Step(ref random);
		var (lifeMin, lifeMax) = kind switch {
			BeamPoint.Ray => (.01f, .05f),
			BeamPoint.Wall => (.1f, .2f),
			_ => (1f, 2f),
		};
		float life = NoitaRandom.RangeF(ref random, lifeMin, lifeMax);
		bool drawOnGrid = NoitaRandom.Range(ref random, 0, 100) >= 75 || !moving;
		Color color = new() { PackedValue = Cells.MatterRenderer.CellColor(material, (int)at.X, (int)at.Y) };
		particles.EmitAdmittedMaterial((at + new Vector2(.5f)) * NoitaScale.Px, NoitaScale.VelToWorld(velocity), color, NoitaScale.SecondsToTicks(life),
			moving ? NoitaScale.GravityToTick(120f) : 0f, glow: glow, fade: kind == BeamPoint.Ray, collide: bounded,
			drawLong: moving, drawOnGrid: drawOnGrid, appearance: appearance, cellType: Cells.ParticleContactGrid.MaterialType(material));
	}

	private static void EmitContact(SpellWorld world, CellWorld cells, Vector2 hit, Vector2 direction, ushort material, ref uint rayRandom)
	{
		// The native pass pays these draws after the damage callbacks, independently of particle capacity.
		float spread = world.RollEngineUnit() * MathHelper.TwoPi;
		float radius = world.RollEngineUnit() * 2f;
		Vector2 point = hit + new Vector2((float)Math.Cos(spread), (float)Math.Sin(spread)) * radius;
		EmitPoint(world.Particles, cells, material, point, Vector2.Zero, BeamPoint.Wall);

		var (_, nx, ny, _) = world.SurfaceNormal(hit.X, hit.Y, 5f, 16);
		float speed = 50f + world.RollEngineUnit() * 20f;
		float angle = (float)Math.Atan2(ny, nx) + (NoitaRandom.EngineUnit(ref rayRandom) * .6f - .3f);
		Vector2 velocity = -new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * speed;
		EmitPoint(world.Particles, cells, Cells.Matter.Id("spark"), hit, velocity, BeamPoint.Spark);

		Vector2 smoke = hit - direction * (world.RollEngineUnit() * 2f);
		if (world.IsPrivateCast || Core.Multiplayer.Authority.Write()) Cells.Matter.CreateAt(smoke * NoitaScale.Px, Cells.Matter.Id("smoke"), overGasAndFire: false);

		float distance;
		if (Main.dedServ) {
			distance = 100f;
			foreach (var (x, y) in Cells.MatterSystem.Cameras())
				distance = MathF.Min(distance, Vector2.Distance(hit, new(x, y)));
		}
		else {
			Vector2 camera = (Main.screenPosition + new Vector2(Main.screenWidth, Main.screenHeight) * .5f) / NoitaScale.Px;
			distance = Vector2.Distance(hit, camera);
		}
		float shake = 1f - distance / 100f;
		if (shake > .1f) Cosmetics.Shake(hit * NoitaScale.Px, shake);
	}

	private void EmitPersonalContact(Particles particles, TerrainCut terrain, Vector2 hit, Vector2 direction, UnifiedRandom random)
	{
		string material = OS("laser", "beam_particle_type");
		if (NoitaRuntime.Materials?[material] == null)
			return;
		var (color, glow, _) = Particles.GridMaterialLook(material);
		byte type = Particles.MaterialCellType(material);
		// The native pass creates a stationary surface spark, then a longer-lived spark projected out of the surface.
		float spread = random.NextFloat(MathHelper.TwoPi);
		Vector2 point = hit + (new Vector2(.5f) + new Vector2(MathF.Cos(spread), MathF.Sin(spread)) * random.NextFloat(2f)) * NoitaScale.Px;
		particles.Emit(point, Vector2.Zero, color, random.NextFloat(6f, 12f), glow: glow, fade: false, collide: false,
			noitaAlpha: true, drawOnGrid: true, appearance: GridParticleAppearance.Ultrabright, cellType: type);
		Vector2 normal = ContactNormal(terrain, hit / NoitaScale.Px);
		float angle = MathF.Atan2(normal.Y, normal.X) + random.NextFloat(-.3f, .3f);
		Vector2 velocity = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * random.NextFloat(50f, 70f);
		var (spark, sparkGlow, _) = Particles.GridMaterialLook("spark");
		particles.Emit(hit, NoitaScale.VelToWorld(velocity), spark, random.NextFloat(60f, 120f), NoitaScale.GravityToTick(120f),
			glow: sparkGlow, fade: false, noitaAlpha: true, drawLong: true, drawOnGrid: random.Next(101) >= 75,
			cellType: Particles.MaterialCellType("spark"));
		if (World.IsPrivateCast || Core.Multiplayer.Authority.Write()) {
			// The native grid write places one real smoke cell up to two pixels back along the ray, without replacing a cell.
			Vector2 smoke = hit - direction * (random.NextFloat(2f) * NoitaScale.Px);
			Cells.Matter.CreateAt(smoke, Cells.Matter.Id("smoke"), overGasAndFire: false);
		}
	}

	private static Vector2 ContactNormal(ILaserTarget terrain, Vector2 hit)
	{
		Vector2 normal = Vector2.Zero;
		// The native pass estimates the contact normal from sixteen five-pixel probes.
		for (int i = 0; i < 16; i++) {
			float angle = MathHelper.TwoPi * i / 16;
			Vector2 direction = new(MathF.Cos(angle), MathF.Sin(angle));
			Vector2 end = hit + direction * 5;
			if (CellRay.Walk(hit.X, hit.Y, end.X, end.Y, (x, y) => !terrain.Stops(x, y), out _, out _))
				normal -= direction;
		}
		return normal;
	}

	// The local held perk replica owns its visual random stream.
	internal static Action<int, int> BeamSparks(Particles particles, NoitaComponent emitter, Vector2 direction, UnifiedRandom random, Vector2? origin = null)
	{
		float radius = emitter.OF("laser", "beam_radius");
		int chance = (int)emitter.OF("laser", "beam_particle_chance");
		string material = emitter.OS("laser", "beam_particle_type");
		if (chance <= 0 || NoitaRuntime.Materials?[material] == null)
			return null;
		var (color, glow, _) = Particles.GridMaterialLook(material);
		byte type = Particles.MaterialCellType(material);
		Vector2 across = new(-direction.Y * radius, direction.X * radius);
		float length = emitter.OF("laser", "max_length"), half = length * .5f;
		float fade = emitter.OF("laser", "beam_particle_fade", 1f);
		bool reverse = emitter.OB("laser", "beam_particle_fade_reverse");
		return (x, y) => {
			if (random.Next(101) >= chance)
				return;
			Vector2 cell = new(x, y);
			if (origin is { } start && length > 0) {
				float distance = Vector2.Distance(start, cell);
				if (reverse && distance < half && random.NextFloat() >= MathF.Sqrt(distance / length) * fade)
					return;
				if (!reverse && distance > half && random.NextFloat() >= 1f - MathF.Sqrt((distance - half) / half) * fade)
					return;
			}
			Vector2 at = (cell + across * random.NextFloat(-1f, 1f)) * NoitaScale.Px;
			particles.Emit(at, Vector2.Zero, color, random.NextFloat(0.6f, 3f), glow: glow, noitaAlpha: true,
				drawOnGrid: true, appearance: GridParticleAppearance.Ultrabright, cellType: type);
		};
	}

}

/// <summary>Lightning pass trails scan cells, then explode once on contact or the projectile's last live frame.</summary>
public sealed class LightningBehaviour() : NoitaComponent("LightningComponent"), IOrdered
{
	public int Order => 36; // native lightning pass observes the position/lifetime left by the previous projectile update
	private static readonly Color Bolt = new(170, 210, 255);
	private Vec2 _last;
	private bool _struck;

	public override void OnAdded() => _last = new(Entity.X, Entity.Y);

	public override void Update()
	{
		if (World is not SpellWorld w || _struck) return;
		Vec2 now = new(Entity.X, Entity.Y);
		ProjectileBehaviour pb = Entity.First<ProjectileBehaviour>();
		bool touch = Trace(w, _last, now, out Vec2 hit);
		_last = now;
		Cosmetics.Light(NoitaScale.ToWorld(Entity), new Vector3(.5f, .7f, 1));
		if (!B("is_projectile") || pb == null || !touch && pb.I("lifetime") != 1) return;
		_struck = true;
		Entity.X = hit.X; Entity.Y = hit.Y;
		if (w is TWorld official && official.ElectricTerminals.TryHold(this, () => {
			SetObjectField("config_explosion", "electricity_count", 5);
			Action blast = Explosion.PrepareTerminal(World, hit.X, hit.Y, this, pb.Shooter ?? Entity,
				pb.DamageScale, pb.DurabilityBonus, pb.B("explosion_dont_damage_shooter"));
			return () => {
				Entity.X = hit.X;
				Entity.Y = hit.Y;
				blast?.Invoke();
				World.Kill(Entity);
			};
		})) return;
		Burst(pb);
		World.Kill(Entity);
	}

	/// <summary>Arc pass uses the same trace/explosion but does not consume its source entity.</summary>
	public void Link(Vec2 a, Vec2 b)
	{
		if (World is SpellWorld w && Trace(w, a, b, out Vec2 hit)) {
			float x = Entity.X, y = Entity.Y;
			try { Entity.X = hit.X; Entity.Y = hit.Y; Burst(Entity.First<ProjectileBehaviour>()); }
			finally { Entity.X = x; Entity.Y = y; }
		}
	}

	private bool Trace(SpellWorld w, Vec2 a, Vec2 b, out Vec2 hit) => LightningTrace.Cast(a, b, () => R.Float(0, 1),
		(x, y) => {
			if (Cells.MatterSystem.World is not { } cells) return TileRay.SolidTile(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
			ushort material = cells.MaterialAt(x, y, out bool occupied);
			if (occupied && (material == 0 || cells.M.Kind[material] is not (Core.Cells.CellKind.Gas or Core.Cells.CellKind.Fire)))
				return true;
			return cells.InBounds(x, y) && SpellTerrain.TryBodyPixel(x, y, out _);
		}, (from, to) => Beam.Line(w, NoitaScale.ToWorld(from), NoitaScale.ToWorld(to), Bolt, 6), out hit);

	private void Burst(ProjectileBehaviour pb)
	{
		SetObjectField("config_explosion", "electricity_count", 5);
		Explosion.Do(World, Entity.X, Entity.Y, this, "config_explosion", pb?.Shooter ?? Entity, pb?.DamageScale ?? 1,
			durabilityBonus: pb?.DurabilityBonus ?? 0, dontDamageShooter: pb?.B("explosion_dont_damage_shooter") ?? false);
	}
}

/// <summary>Arc pass follows mArcTarget. Material arcs create cells; lightning arcs use LightningComponent's cell trace.</summary>
public sealed class ArcBehaviour() : NoitaComponent("ArcComponent"), IOrdered
{
	public int Order => 37; // native arc pass runs before projectile pass so freshly drawn sand/gunpowder arcs block the same tick's trailing shot

	public override void Update()
	{
		int life = I("lifetime");
		int targetId = I("mArcTarget");
		if (life < 0 || targetId == 0) return;
		// The native pass skips a marked endpoint even while its handle resolves, then spends one lifetime tick.
		if (World.Get(targetId) is { Alive: true } target &&
			(World is not SpellWorld host || !host.IsMarkedForRemoval(target))) {
			Vec2 a = new(Entity.X, Entity.Y), b = new(target.X, target.Y);
			if (R.Int(0, 1) == 0) (a, b) = (b, a);
			if (S("type") == "LIGHTNING") Entity.First<LightningBehaviour>()?.Link(a, b);
			else if ((World.IsPrivateCast || Core.Multiplayer.Authority.Write()) && Cells.MatterSystem.World is { } cells) {
				ushort material = Cells.Matter.Id(S("material"));
				if (material > 0) CellRay.Walk(a.X, a.Y, b.X, b.Y, (x, y) => {
					ushort old = cells.MaterialAt(x, y, out bool occupied);
					if (occupied && old != material) return false;
					cells.Set(x, y, material);
					return true;
				}, out _, out _);
			}
		}
		Set("lifetime", life - 1);
	}
}
