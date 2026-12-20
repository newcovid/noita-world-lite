using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Content.Runtime;

/// <summary>Ghost movement using the original speed, hunt radius and target refresh interval; terrain does not block it.</summary>
public sealed class GhostBehaviour() : NoitaComponent("GhostComponent"), IOrdered
{
	internal const string Ghost = "data/entities/animals/ghost.xml";
	internal const string DarkGhost = "data/entities/animals/darkghost.xml";
	internal const string GhostCrystal = "data/entities/buildings/ghost_crystal.xml";
	internal const string DarkGhostCrystal = "data/entities/buildings/darkghost_crystal.xml";
	internal const string NaturalHomeTag = "lite_ghost_home";
	public int Order => 37;
	private NoitaEntity _target;
	private long _next;
	private bool _hadCrystalHome;

	internal void BindHome(int crystalId)
	{
		Set("mEntityHome", crystalId);
		if (crystalId != 0) _hadCrystalHome = true;
	}

	internal static NoitaEntity AttachNaturalCrystal(TWorld world, NoitaEntity ghost, Vector2 originWorld)
	{
		if (world == null || ghost is not { Alive: true } || ghost.FilePath is not (Ghost or DarkGhost))
			return null;
		if (ghost.First<GhostBehaviour>(includeDisabled: true) is not { } behaviour || behaviour.I("mEntityHome") != 0)
			return null;
		bool dark = ghost.FilePath == DarkGhost;
		string crystalFile = dark ? DarkGhostCrystal : GhostCrystal;
		string spawnerScript = dark ? "data/scripts/buildings/darkghost_crystal.lua" : "data/scripts/buildings/ghost_crystal.lua";
		Vector2 at = NoitaScale.FromWorld(originWorld);
		NoitaEntity crystal = world.Spawn(crystalFile, at.X, at.Y, beforeActivation: entity => {
			entity.Tags.Add(NaturalHomeTag);
			foreach (LuaScriptComponent lua in entity.Components.OfType<LuaScriptComponent>()) {
				if (lua.S("script_source_file") != spawnerScript) continue;
				lua.Set("execute_on_added", false);
				lua.Enabled = false;
			}
			foreach (NoitaComponent storage in entity.Components) {
				if (storage.TypeName == "VariableStorageComponent" && storage.S("name") == "ghost_id")
					storage.Set("value_int", ghost.Id);
			}
			if (dark && entity.First("SpriteComponent", includeDisabled: true) == null) {
				// darkghost_crystal.xml relies on a painted Noita pixel scene; reuse the installed ghost_crystal sprite and hitbox bounds on ordinary floors.
				var sprite = new SpriteBehaviour { Enabled = true };
				sprite.Set("image_file", "data/buildings_gfx/ghost_crystal.xml");
				sprite.Set("rect_animation", "stand");
				sprite.Set("alpha", 0.85f);
				sprite.Set("visible", true);
				world.AddComponent(entity, sprite);
				if (entity.First("HitboxComponent", includeDisabled: true) is { } hitbox) {
					hitbox.Set("aabb_min_x", -6f);
					hitbox.Set("aabb_max_x", 6f);
					hitbox.Set("aabb_min_y", -20f);
					hitbox.Set("aabb_max_y", 0f);
				}
			}
		});
		if (crystal is not { Alive: true }) return null;
		behaviour.BindHome(crystal.Id);
		return crystal;
	}

	public override void OnUnloaded()
	{
		if (World is TWorld world && I("mEntityHome") is > 0 and var homeId &&
			world.Get(homeId) is { Alive: true, Dying: false } home && home.HasTag(NaturalHomeTag))
			world.Unload(home);
	}
	public override void Update()
	{
		if (World.Frame >= _next || _target?.Alive != true) {
			_next = World.Frame + Math.Max(1, I("new_hunt_target_check_every", 150));
			float range = F("hunt_box_radius", 412);
			_target = World.WithTag("player_unit").Where(e => e.Alive && Math.Abs(e.X - Entity.X) <= range && Math.Abs(e.Y - Entity.Y) <= range)
				.OrderBy(e => MathF.Pow(e.X - Entity.X, 2) + MathF.Pow(e.Y - Entity.Y, 2)).FirstOrDefault();
		}
		bool nativeSteering = Entity.FilePath is Ghost or DarkGhost;
		if (nativeSteering && RetireWithoutCrystal()) return;
		if (_target == null) return;
		Vector2 direction = new(_target.X - Entity.X, _target.Y - Entity.Y);
		float distanceSquared = direction.LengthSquared();
		if (!nativeSteering && distanceSquared < .0001f) return;
		Vector2 velocity = nativeSteering && distanceSquared == 0
			? Vector2.Zero : Vector2.Normalize(direction) * F("speed", 20);
		if (nativeSteering) {
			var stored = V("velocity");
			Vector2 previous = new(stored.X, stored.Y);
			velocity = previous + (velocity - previous) * .2f;
		}
		Set("velocity", new Vec2(velocity.X, velocity.Y));
		Entity.X += velocity.X * NoitaScale.Dt; Entity.Y += velocity.Y * NoitaScale.Dt;
	}

	private bool RetireWithoutCrystal()
	{
		int homeId = I("mEntityHome");
		string crystal = Entity.FilePath == Ghost ? "data/entities/buildings/ghost_crystal.xml"
			: "data/entities/buildings/darkghost_crystal.xml";
		if (homeId != 0 && World.Get(homeId) is { Alive: true, Dying: false } home && home.FilePath == crystal) {
			_hadCrystalHome = true;
			if (I("mFramesWithoutHome") != 0) Set("mFramesWithoutHome", 0);
			return false;
		}
		if (!_hadCrystalHome) return false;
		if (homeId != 0) Set("mEntityHome", 0);
		int frames = I("mFramesWithoutHome") + 1;
		Set("mFramesWithoutHome", frames);
		if (frames <= 10 || !B("die_if_no_home", true)) return false;
		World.RequestLuaRemoval(Entity);
		return true;
	}
}

/// <summary>Original radius, target tag, damage interval/range and type, through the existing authoritative damage host.</summary>
public sealed class DamageNearbyBehaviour() : NoitaComponent("DamageNearbyEntitiesComponent"), IOrdered
{
	public int Order => 72;
	private long _next;
	public override void Update()
	{
		if (World.Frame < _next || World is not TWorld world) return;
		_next = World.Frame + Math.Max(1, I("time_between_damaging", 3));
		float min = F("damage_min", .1f), max = Math.Max(min, F("damage_max", .2f));
		string tag = S("target_tag", "player_unit");
		foreach (var target in Area.Mortals(world, NoitaScale.ToWorld(Entity), F("radius", 16) * NoitaScale.Px)) {
			if (!target.Alive || target.Root == Entity.Root || !target.HasTag(tag) || Area.SpareOwner(target, Entity)) continue;
			float damage = min + (max - min) * (World.Random.Next(0, 32767) / 32767f);
			Damage.Apply(target, damage * Balance.NoitaDamageUnit, Entity, Vector2.Zero, false, scaled: true, damageType: S("damage_type", "DAMAGE_PROJECTILE"));
		}
	}
}
