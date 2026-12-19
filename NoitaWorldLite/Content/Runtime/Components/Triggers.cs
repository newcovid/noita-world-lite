using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// ExplosionComponent: an explosion set off by a trigger. ON_TIMER explodes timeout_frames (+ random) after creation
/// (and kills the entity when kill_entity), ON_DEATH when the entity dies, ON_HIT when it takes damage.
/// Mines, fish, exploding deer, TNT boxes and the pebble creature use it.
/// </summary>
public sealed partial class ExplosionBehaviour() : NoitaComponent("ExplosionComponent")
{
	private long _at = -1;
	private bool _done;

	private string Trigger => S("trigger", "ON_HIT");

	public override void OnAdded()
	{
		if (Trigger == "ON_TIMER")
			_at = World.Frame + Math.Max(0, I("timeout_frames")) + R.IntDraw(0,Math.Max(0,I("timeout_frames_random")));
	}

	public override void Update()
	{
		if (_at < 0 || _done || World.Frame < _at)
			return;
		Explode();
		if (B("kill_entity", true))
			World.Kill(Entity);
	}

	public override void OnEntityDeath()
	{
		if (Trigger == "ON_DEATH")
			Explode();
	}

	/// <summary>Damage taken by the entity (from <see cref="MortalBehaviour"/>).</summary>
	public void OnDamaged()
	{
		if (Trigger != "ON_HIT" || _done)
			return;
		Explode();
		if (B("kill_entity", true))
			World.Kill(Entity);
	}

	private void Explode()
	{
		if (_done || Entity == null)
			return;
		_done = true;
		var proj = Entity.First<ProjectileBehaviour>(includeDisabled: true);
		Explosion.Do(World, Entity.X, Entity.Y, this, "config_explosion", Entity, proj?.DamageScale ?? 1f, durabilityBonus: proj?.DurabilityBonus ?? 0);
	}
}

/// <summary>a tagged origin in the rectangle and radius dispatches a hit and can arm a destruction timer.</summary>
public sealed class CollisionTriggerBehaviour() : NoitaComponent("CollisionTriggerComponent")
{
	public override void Update()
	{
		int skip = I("skip_self_frames", 60);
		if (skip > 0) Set("skip_self_frames", --skip);
		int left = I("mTimer");
		if (left > 0) {
			Set("mTimer", --left);
			if (left == 0) {
				Dispatch(null);
				Finish();
			}
			return;
		}
		if (FindContact(skip > 0 || !B("self_trigger")) is not { } other) return;
		Dispatch(other);
		int timer = I("timer_for_destruction");
		if (timer > 0)
			Set("mTimer", timer);
		else
			Finish();
	}

	private NoitaEntity FindContact(bool skipOwnHerd)
	{
		string tag = S("required_tag", "mortal");
		if (tag.Length == 0) return null;
		float x = Entity.X, y = Entity.Y, halfWidth = F("width", 32) * .5f, halfHeight = F("height", 32) * .5f;
		float radius = F("radius", 32), limit = radius * radius;
		var projectile = Entity.First("ProjectileComponent");
		var prey = Core.Physics.CreaturePerception.ReferencedPrey(Entity.First("AnimalAIComponent"));
		if (prey != null && IsGone(prey)) prey = null;
		string herd = skipOwnHerd ? (projectile == null ? Herd(Entity) : Resolve(projectile.S("mShooterHerdId", "-1"))) : "-1";
		foreach (NoitaEntity candidate in World.WithTag(tag)) {
			if (candidate == Entity || (prey != null && candidate != prey) || IsGone(candidate)) continue;
			float atX = candidate.X, atY = candidate.Y;
			if (!(atX >= x - halfWidth && atX < x + halfWidth && atY >= y - halfHeight && atY < y + halfHeight)) continue;
			float dx = atX - x, dy = atY - y;
			if (dx * dx + dy * dy > limit || herd != "-1" && Herd(candidate) == herd) continue;
			return candidate;
		}
		return null;
	}

	private bool IsGone(NoitaEntity candidate) => candidate.Dying || candidate.DeathSent ||
		World is SpellWorld host && host.IsMarkedForRemoval(candidate) ||
		candidate is CastActor actor && (actor.Combat?.Has(CastCombatProfile.Traits.Dead | CastCombatProfile.Traits.Absent) == true ||
			actor.UncertainHealth.Count == 0 && actor.Health.Maximum > 0 && actor.Health.Value <= 0) ||
		candidate is NpcProxy { Npc: { active: false } or { life: <= 0 } };

	private string Herd(NoitaEntity entity) => Resolve(entity.First("GenomeDataComponent")?.S("herd_id", "-1") ?? "-1");
	private string Resolve(string herd) => World.HerdRelations?.Resolve(herd) ?? herd;

	private void Dispatch(NoitaEntity other)
	{
		string field = other == null ? "script_collision_trigger_timer_finished" : "script_collision_trigger_hit";
		foreach (var script in Entity.ComponentsOf("LuaComponent").OfType<LuaScriptComponent>().Where(c => c.S(field).Length != 0).ToArray())
			script.CollisionTrigger(other, field);
	}

	private void Finish()
	{
		if (World.GetComponent(Id) != this) return;
		if (B("destroy_this_entity_when_triggered", true))
			World.RequestLuaRemoval(Entity);
		else if (B("remove_component_when_triggered"))
			World.RemoveComponent(this);
	}
}
