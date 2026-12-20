using NoitaWorld.Core;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The engine side of GameShootProjectile: instantiates a shot's projectile entities at the wand tip, applies the
/// shot config (modifier "c" state) to them, sets direction/speed (spread, pattern) and wires trigger payloads.
/// </summary>
public static class ShotSpawner
{
	public static int Spawned;
	[ThreadStatic] private static Stack<List<NoitaEntity>> t_spawnListPool;
	[ThreadStatic] private static Stack<List<NoitaComponent>> t_componentListPool;
	private static readonly Action<NoitaEntity> AlignMuzzleLifetimeAction = AlignMuzzleLifetime;
	private static readonly ConcurrentDictionary<string, bool> BaseHasAddedScriptCache = new(StringComparer.Ordinal);

	private static bool BaseHasAddedScript(SpellWorld w, string file)
	{
		if (string.IsNullOrEmpty(file) || file.Contains("$[", StringComparison.Ordinal))
			return true;
		if (BaseHasAddedScriptCache.TryGetValue(file, out bool hasAdded))
			return hasAdded;
		EntityDef def = w.Factory.Xml.Load(file);
		if (def == null)
			return true;
		hasAdded = false;
		List<ComponentDef> comps = def.Components;
		for (int i = 0; i < comps.Count; i++) {
			ComponentDef cd = comps[i];
			if (cd.Type == "LuaComponent" && cd.Attrs.ContainsKey("execute_on_added")) {
				hasAdded = true;
				break;
			}
		}
		BaseHasAddedScriptCache.TryAdd(file, hasAdded);
		return hasAdded;
	}

	private static bool ContainsHomingWand(IReadOnlyList<string> extra)
	{
		for (int i = 0; i < extra.Count; i++) {
			if (extra[i] == "data/entities/misc/homing_wand.xml")
				return true;
		}
		return false;
	}

	private static List<NoitaEntity> AcquireSpawnList() =>
		t_spawnListPool is { Count: > 0 } pool ? pool.Pop() : new List<NoitaEntity>(4);

	private static void ReleaseSpawnList(List<NoitaEntity> list)
	{
		list.Clear();
		(t_spawnListPool ??= new()).Push(list);
	}

	private static List<NoitaComponent> AcquireComponentList() =>
		t_componentListPool is { Count: > 0 } pool ? pool.Pop() : new List<NoitaComponent>(4);

	private static void ReleaseComponentList(List<NoitaComponent> list)
	{
		list.Clear();
		(t_componentListPool ??= new()).Push(list);
	}

	public static void SpawnShot(Shot shot, NoitaEntity shooter, float x, float y, float angle, float damageScale, int durabilityBonus,
		float speedMultiplier = 1f, NoitaEntity parentProjectile = null, Action<NoitaEntity> rootCreated = null,
		OwnerCastMotion? ownerMotion = null, Vector2? rigidAim = null, bool directWand = false)
	{
		var w = (parentProjectile?.World ?? shooter?.World ?? TWorld.Instance) as SpellWorld;
		if (w == null || shot == null)
			return;
		CastEventKey? sequence = parentProjectile == null ? CastEvents.Current : CastEvents.Next(CastEventSite.Payload);
		GunActionConfig c = shot.Config;
		int n = shot.Projectiles.Count;
		float pattern = c?.PatternDegrees ?? 0;
		bool fan = n > 1 && pattern != 0;
		float baseAngle = fan ? angle - MathHelper.ToRadians(pattern) : angle;
		Vector2 aim = baseAngle.ToRotationVector2();
		IReadOnlyList<string> extraEntities = c?.List("extra_entities") as IReadOnlyList<string>;
		bool canBatchExtra = extraEntities is { Count: > 0 } &&
			Diagnostics.RuntimeTestHooks.BirthRandomState == null &&
			!ContainsHomingWand(extraEntities);
		List<NoitaEntity> spawned = AcquireSpawnList();
		try {
			for (int i = 0; i < n; i++) {
				ShotProjectile p = shot.Projectiles[i];
				CastEventKey? key = sequence is { } parent ? OwnerCastReconciliation.Link(parent,
					parent.Child((uint)CastEventSite.Shot, 0, (uint)i)) : null;
				using var launching = new CastEvents.Scope(key);
				bool batchedExtra = canBatchExtra && !BaseHasAddedScript(w, p.EntityFile);
				NoitaEntity e = batchedExtra
					? w.Factory.CreateWithBatch(w, p.EntityFile, extraEntities, x, y)
					: Diagnostics.RuntimeTestHooks.CreateShot(w, new(shooter, parentProjectile, i, p.EntityFile), x, y);
				if (e == null)
					continue;
				ProjectileBehaviour pb = e.First("ProjectileComponent", includeDisabled: true) as ProjectileBehaviour;
				bool wandRoot = directWand && key.HasValue && pb != null;
				if (wandRoot) CastOwnerGround.RegisterWandRoot(key.Value);
				CastEvents.BindTree(e, key);
				if (wandRoot && CastPredictionBridge.Registration(e) is { } registration) registration.WandProjectileRoot = true;
				TerrainProtection.Inherit(e, parentProjectile ?? shooter);
				Spawned++;
				if (w.IsPrivateCast) {
					if (parentProjectile == null) OwnerCastRuntime.Counters.Roots++;
					else OwnerCastRuntime.Counters.Children++;
				}
				spawned.Add(e);
				var gunBody = rigidAim.HasValue ? e.First("PhysicsBodyComponent") as PhysicsBodyBehaviour : null;
				gunBody?.RegisterGunBody(w);
				bool preparedScripts = !batchedExtra && w.PrepareAuthoredShotScripts(e, shooter);
				if (!e.Alive) continue;
				if (preparedScripts)
					pb = e.First("ProjectileComponent", includeDisabled: true) as ProjectileBehaviour;
				if (pb != null && shooter != null) pb.SetWhoShot(shooter.Id, shooter);
				if (pb != null && shooter?.Root is NpcProxy && pb.GetObjectField("damage_critical", "damage_multiplier") == null)
					pb.SetObjectField("damage_critical", "damage_multiplier", 1f);
				ApplyConfig(w, e, c, skipExtraEntities: batchedExtra);
				if (key.HasValue) CastEvents.BindTree(e, key); // Config may have appended components and XML children.
				MagicConvertMaterialBehaviour.SetCaster(e, shooter);
				Damage.InheritDpsOwner(e, shooter);

				var physicalParent = shooter;
				if (pb != null) {
					float curRad = pb.F("direction_random_rad");
					float spreadHalf = ShotPattern.SpreadHalfAngle(c?.SpreadDegrees ?? 0, curRad);
					float nextRad = 2 * spreadHalf;
					if (nextRad != curRad) pb.Set("direction_random_rad", nextRad);
					if (fan) pb.Set("direction_nonrandom_rad", ShotPattern.StepRadians(pattern, n));
					pb.Shooter = shooter;
					pb.Shot = p;
					pb.DamageScale = damageScale;
					pb.HostileStrength = (parentProjectile?.FastProjectileComponent as ProjectileBehaviour)?.HostileStrength ?? Damage.StrengthOfHost(shooter?.Host);
					pb.DurabilityBonus = durabilityBonus;
					pb.ChildSpeedMultiplier = c?.F("child_speed_multiplier") is > 0 and var cs ? cs : 1f;
					pb.Initialized = true;
					if (parentProjectile != null && pb.B("attach_to_parent_trigger")) {
						physicalParent = parentProjectile;
						// The gun's trigger path extends each projectile ancestor. The optional parent on the Lua GameShootProjectile
						// path only anchors the child.
						ProjectileRules.ExtendTriggerAncestors(pb, parentProjectile);
					}
					pb.SetEntityThatShot(parentProjectile?.Id ?? 0);
				}
				rootCreated?.Invoke(e);
				w.ActivateEntity(e, spellAdaptationsApplied: preparedScripts);
				if (!e.Alive) continue;

				string flash = pb?.S("muzzle_flash_file") ?? "";
				if (flash.Length > 0 && i == 0 && w.Spawn(flash, x + 4 * aim.X, y + 4 * aim.Y, AlignMuzzleLifetimeAction) is { } effect) {
					effect.Rotation = baseAngle;
					bool forwarded = false;
					var effectComps = effect.Components;
					for (int ci = 0; ci < effectComps.Count; ci++) {
						if (effectComps[ci] is SpriteBehaviour sprite) {
							sprite.PresentMuzzleBirth();
							forwarded |= sprite.MuzzleBirthForwarded;
						}
					}
					if (forwarded)
						for (int ci = 0; ci < effectComps.Count; ci++)
							if (effectComps[ci] is ParticleEmitterBehaviour emitter)
								emitter.ForwardParticles = true;
				}
				if (i == 0 && pb?.F("camera_shake_when_shot") is > 0 and var shake)
					Cosmetics.Shake(NoitaScale.ToWorld(x, y), shake);
				pb?.Launch(new Vector2(x, y), aim, physicalParent, i, ballistic: false, ownerMotion: n == 1 ? ownerMotion : null);
				if (rigidAim is { } throwAim)
					gunBody?.LaunchFromGun(w, throwAim);
				EnemyPerkEffects.ProjectileShot(shooter, e);
				if (e.Alive && pb != null && e.First("VelocityComponent", includeDisabled: true) is VelocityBehaviour velocity) {
					float scale = (c?.SpeedMultiplier ?? 1f) * speedMultiplier;
					if (scale != 1f) {
						velocity.Velocity *= scale;
						pb.VerletChain?.ScaleLaunchStep(scale);
					}
				}
				NoitaEffectsNPC.RevealSprite(shooter);
				if (parentProjectile == null && pb != null && shooter is PlayerProxy player)
					player.Player.GetModPlayer<WitchPlayer>().RevealSprite();
				// The native pass ends the gun batch after delivering the native use message to a non-projectile.
				if (pb == null) return;
			}
			// The native gun sorts this shot's projectiles by velocity angle and links each ArcComponent to the preceding entity.
			// Separate casts and separate trigger payloads have separate lists.
			if (spawned.Count > 1) {
				bool hasArc = false;
				for (int i = 0; i < spawned.Count; i++) {
					if (spawned[i].First<ArcBehaviour>() != null) {
						hasArc = true;
						break;
					}
				}
				if (hasArc) {
					spawned.Sort(static (a, b) => ArcAngle(a).CompareTo(ArcAngle(b)));
					for (int i = 1; i < spawned.Count; i++) spawned[i].First<ArcBehaviour>()?.Set("mArcTarget", spawned[i - 1].Id);
				}
			}
		}
		finally {
			ReleaseSpawnList(spawned);
		}
	}

	private static void AlignMuzzleLifetime(NoitaEntity effect)
	{
		// The muzzle and its emitters begin together on the held cast's first entity update.
		if (effect.World is not SpellWorld { HeldShotFrame: { } frame }) return;
		foreach (var component in effect.Components)
			if (component is LifetimeBehaviour lifetime) lifetime.HeldCastFrame = frame;
	}

	private static float ArcAngle(NoitaEntity e)
	{
		if (e.FastVelocityComponent is not VelocityBehaviour v) return -1;
		float angle = MathF.Atan2(v.Velocity.Y, v.Velocity.X);
		return angle < 0 ? angle + MathF.Tau : angle;
	}

	/// <summary>What Noita's C++ does with ConfigGunActionInfo when a projectile is shot.</summary>
	public static void ApplyConfig(SpellWorld w, NoitaEntity e, GunActionConfig c) => ApplyConfig(w, e, c, skipExtraEntities: false);

	private static void ApplyConfig(SpellWorld w, NoitaEntity e, GunActionConfig c, bool skipExtraEntities)
	{
		if (c == null)
			return;
		NoitaComponent proj = e.First("ProjectileComponent", includeDisabled: true);
		if (proj != null) {
			if (c.F("damage_projectile_add") is not 0f and var projDmgAdd) {
				if (proj is ProjectileBehaviour pbAdd) pbAdd.SetDamage(pbAdd.DamageCached + projDmgAdd);
				else proj.Set("damage", proj.F("damage", 1) + projDmgAdd);
			}
			AddObj(proj, "damage_by_type", "melee", c.F("damage_melee_add"));
			AddObj(proj, "damage_by_type", "electricity", c.F("damage_electricity_add"));
			AddObj(proj, "damage_by_type", "fire", c.F("damage_fire_add"));
			AddObj(proj, "damage_by_type", "explosion", 0); // explosion damage goes to the explosion itself
			AddObj(proj, "damage_by_type", "ice", c.F("damage_ice_add"));
			AddObj(proj, "damage_by_type", "slice", c.F("damage_slice_add"));
			AddObj(proj, "damage_by_type", "healing", c.F("damage_healing_add"));
			AddObj(proj, "damage_by_type", "curse", c.F("damage_curse_add"));
			AddObj(proj, "damage_by_type", "drill", c.F("damage_drill_add"));
			AddObj(proj, "config_explosion", "explosion_radius", c.F("explosion_radius"));
			AddObj(proj, "config_explosion", "damage", c.F("damage_explosion_add"));
			if (c.F("explosion_radius") is > 0 and var addedRadius) {
				// The installed gun applies the preset to the assembled damage.
				float presetRadius = MathF.Max(proj.OF("config_explosion", "explosion_radius"), addedRadius);
				float minimumDamage = presetRadius switch {
					>= 128 => 20,
					>= 64 => 15,
					>= 32 => 13,
					_ => 0
				};
				if (minimumDamage > 0 && proj.OF("config_explosion", "damage", 5) < minimumDamage)
					proj.SetObjectField("config_explosion", "damage", minimumDamage);
			}
			AddObj(proj, "config_explosion", "max_durability_to_destroy", c.F("explosion_damage_to_materials") > 0 ? 1 : 0);
			AddObj(proj, "config_explosion", "electricity_count", c.F("lightning_count"));
			// The native pass adds the gun's integer gore count to the existing explosion count (default 1).
			if ((int)c.F("gore_particles") is not 0 and var gore)
				proj.SetObjectField("config_explosion", "gore_particle_count",
					(int)proj.OF("config_explosion", "gore_particle_count", 1) + gore);
			if (c.F("explosion_radius") is > 0 and var gunSpriteRadius) {
				// The native pass clears the time override even below the first sprite tier.
				proj.SetObjectField("config_explosion", "explosion_sprite_lifetime", 0f);
				string blastSprite = MathF.Max(proj.OF("config_explosion", "explosion_radius"), gunSpriteRadius) switch {
					>= 64 => "data/particles/explosion_128.xml",
					>= 32 => "data/particles/explosion_064.xml",
					>= 16 => "data/particles/explosion_032.xml",
					>= 12 => "data/particles/explosion_012.xml",
					>= 8 => "data/particles/explosion_008.xml",
					_ => null
				};
				if (blastSprite != null)
					proj.SetObjectField("config_explosion", "explosion_sprite", blastSprite);
			}
			// ConfigGunActionInfo maps these to the explosion's material and creation probability.
			if (c.S("material") is { Length: > 0 } material) {
				proj.SetObjectField("config_explosion", "create_cell_material", material);
				proj.SetObjectField("config_explosion", "create_cell_probability",
					proj.OF("config_explosion", "create_cell_probability", 5) + (int)c.F("material_amount"));
			}
			if (c.F("explosion_radius") is > 0 and var gunRadius) {
				// The native pass arms the collision-death explosion on projectiles that lack it.
				proj.Set("on_death_explode", true);
				float presetRadius = MathF.Max(proj.OF("config_explosion", "explosion_radius"), gunRadius);
				int minimumRayEnergy = presetRadius switch {
					>= 128 => 1200000,
					>= 64 => 800000,
					>= 32 => 500000,
					>= 16 => 200000,
					_ => 0
				};
				if (minimumRayEnergy > 0 && proj.OF("config_explosion", "ray_energy", Blast.DefaultRayEnergy) < minimumRayEnergy)
					proj.SetObjectField("config_explosion", "ray_energy", minimumRayEnergy);
				// The native pass applies the creation floor after the gun's material contribution.
				if (presetRadius >= 10 && proj.OF("config_explosion", "create_cell_probability", 5) < 5)
					proj.SetObjectField("config_explosion", "create_cell_probability", 5);
			}
			AddObj(proj, "damage_critical", "chance", c.F("damage_critical_chance"));
			AddObj(proj, "damage_critical", "damage_multiplier", c.F("damage_critical_multiplier"));
			if (c.F("explosion_radius") is > 0 and var gunSparkRadius) {
				// The native pass selects the spark range; only tier 64 replaces the authored counts.
				const string explosion = "config_explosion";
				float presetRadius = MathF.Max(proj.OF(explosion, "explosion_radius"), gunSparkRadius);
				var (min, max) = presetRadius switch {
					>= 128 => (100, 200),
					>= 64 => (20, 40),
					>= 32 => (7, 20),
					>= 16 => (5, 10),
					_ => (0, 0)
				};
				if (min > 0) {
					proj.SetObjectField(explosion, "sparks_enabled", true);
					bool replace = presetRadius is >= 64 and < 128;
					proj.SetObjectField(explosion, "sparks_count_min", replace ? min : Math.Max(min, (int)proj.OF(explosion, "sparks_count_min", 7)));
					proj.SetObjectField(explosion, "sparks_count_max", replace ? max : Math.Max(max, (int)proj.OF(explosion, "sparks_count_max", 20)));
				}
			}
			if ((int)c.F("bounces") is > 0 and var bounces) {
				proj.Set("bounces_left", proj.I("bounces_left") + bounces);
				proj.Set("bounce_at_any_angle", true);
			}
			ProjectileRules.ApplyGunLifetimeAdd(proj, (int)c.F("lifetime_add"));
			if (c.F("knockback_force") is not 0f and var kbAdd)
				proj.Set("knockback_force", proj.F("knockback_force") + kbAdd);
			// screenshake adds to the projectile's firing shake.
			if (c.F("screenshake") is not 0f and var shakeAdd)
				proj.Set("camera_shake_when_shot", proj.F("camera_shake_when_shot") + shakeAdd);
			if (c.F("explosion_radius") is > 0 and var gunShakeRadius) {
				// The native pass keeps the authored impact shake above the selected preset floor.
				float minimumShake = MathF.Max(proj.OF("config_explosion", "explosion_radius"), gunShakeRadius) switch {
					>= 128 => 60,
					>= 64 => 40,
					>= 32 => 30,
					>= 16 => 20,
					_ => 0
				};
				if (minimumShake > 0 && proj.OF("config_explosion", "camera_shake", 7.5f) < minimumShake)
					proj.SetObjectField("config_explosion", "camera_shake", minimumShake);
			}
			// The native pass keeps the higher of the gun and projectile ragdoll effects.
			if ((int)c.F("ragdoll_fx") is > 0 and <= 9 and var ragdollFx)
				EdibleRagdolls.RaiseProjectileFx(proj, ragdollFx);
			// a card's friendly fire lets its shot hit the shooter after 6 frames
			if (c.B("friendly_fire")) {
				if (proj is ProjectileBehaviour pbFf) {
					pbFf.SetFriendlyFire(true);
					pbFf.SetShooterFrames(6);
				}
				else {
					proj.Set("friendly_fire", true);
					proj.Set("collide_with_shooter_frames", 6);
				}
			}
			float nullProbability = c.F("damage_null_all");
			if (NullDamageRules.AppliesToShot(nullProbability, w.EngineDraw)) {
				// Native appends a component; existing components retain their fields and enabled state.
				var nullDamage = w.AddComponent(e, w.Factory.CreateComponent("NullDamageComponent", null));
				nullDamage.Set("probability", nullProbability);
			}
			string effects = c.S("game_effect_entities");
			if (effects.Length > 0) {
				string existing = proj.S("damage_game_effect_entities");
				proj.Set("damage_game_effect_entities", existing.Length > 0 ? (existing + "," + effects).Trim(',') : effects.Trim(','));
			}
		}
		if (c.F("gravity") is not 0f and var gravityAdd && e.First("VelocityComponent", includeDisabled: true) is { } vel)
			vel.Set("gravity_y", vel.F("gravity_y", 400) + gravityAdd);
		if (c.F("light") > 0) {
			NoitaComponent light = e.First("LightComponent", includeDisabled: true);
			if (light == null) {
				light = w.AddComponent(e, w.Factory.CreateComponent("LightComponent", null));
			}
			light.Set("radius", light.F("radius") + c.F("light") * 0.5f);
		}
		string trail = c.S("trail_material");
		if (trail.Length > 0) {
			// The native pass creates a real-particle emitter for each material, using the same total amount for each.
			int amount = (int)c.F("trail_material_amount");
			float halfSpread = MathF.Sqrt(amount) * .5f;
			Vector2 trailVel = (e.First("VelocityComponent", includeDisabled: true) as VelocityBehaviour)?.Velocity ?? default;
			Vec2 movement = new(trailVel.X, trailVel.Y);
			if (trail.IndexOf(',') < 0) {
				string mat = trail.Trim();
				if (mat.Length > 0) AddTrailEmitter(w, e, mat, amount, halfSpread, movement);
			}
			else {
				foreach (string mat in trail.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
					AddTrailEmitter(w, e, mat, amount, halfSpread, movement);
			}
		}
		if (!skipExtraEntities && c.List("extra_entities") is IReadOnlyList<string> extra && extra.Count != 0) {
			bool hasHomingWand = false;
			for (int i = 0; i < extra.Count; i++) {
				if (extra[i] == "data/entities/misc/homing_wand.xml") {
					hasHomingWand = true;
					break;
				}
			}
			if (!hasHomingWand) {
				w.Factory.LoadIntoBatch(w, extra, e, null);
			}
			else {
				for (int i = 0; i < extra.Count; i++) {
					string file = extra[i];
					if (file != "data/entities/misc/homing_wand.xml") {
						w.Factory.LoadInto(w, file, e);
						continue;
					}
					var added = AcquireComponentList();
					try {
						w.Factory.LoadInto(w, file, e, added);
						for (int j = 0; j < added.Count; j++)
							if (added[j] is HomingBehaviour homing) homing.SearchesGroundWands = true;
					}
					finally {
						ReleaseComponentList(added);
					}
				}
			}
		}
		string sprite = c.S("sprite");
		if (sprite.Length > 0 && e.First("SpriteComponent", includeDisabled: true) is { } sc)
			sc.Set("image_file", sprite);
	}

	private static void AddTrailEmitter(SpellWorld w, NoitaEntity e, string mat, int amount, float halfSpread, Vec2 movement)
	{
		var emitter = w.Factory.CreateComponent("ParticleEmitterComponent", null);
		emitter.Set("emitted_material_name", mat);
		emitter.Set("emit_real_particles", true);
		emitter.Set("color_is_based_on_pos", true);
		emitter.Set("is_trail", true);
		emitter.Set("count_min", amount + 1);
		emitter.Set("count_max", amount + 3);
		emitter.Set("gravity", new Vec2(0f, 200f));
		emitter.Set("emission_interval_min_frames", 0);
		emitter.Set("emission_interval_max_frames", 0);
		emitter.Set("x_pos_offset_min", -halfSpread);
		emitter.Set("x_pos_offset_max", halfSpread);
		emitter.Set("y_pos_offset_min", -halfSpread);
		emitter.Set("y_pos_offset_max", halfSpread);
		emitter.Set("x_vel_min", movement.X * .95f);
		emitter.Set("x_vel_max", movement.X * 1.05f);
		emitter.Set("y_vel_min", movement.Y * .95f);
		emitter.Set("y_vel_max", movement.Y * 1.05f);
		w.AddComponent(e, emitter);
	}

	private static void AddObj(NoitaComponent c, string obj, string field, float add)
	{
		if (add == 0)
			return;
		c.SetObjectField(obj, field, c.OF(obj, field) + add);
	}
}
