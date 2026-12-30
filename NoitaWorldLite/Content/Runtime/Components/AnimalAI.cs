using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// AnimalAIComponent, much simplified: the player's summoned creatures (exploding deer, pebble)
/// head for the nearest hostile creature within creature_detection_range_x and hit it in melee when attack_melee_enabled.
/// What they do on arrival (explode) comes from their CollisionTrigger / Explosion components. Noita's path finding,
/// fleeing, ranged attacks and herd logic are not ported.
/// </summary>
public sealed class AnimalAIBehaviour(string type) : NoitaComponent(type), IOrdered
{
	public int Order => 30;
	private long _nextMelee;

	public override void Update()
	{
		if (Entity == null || !Entity.Alive)
			return;
		if (EffectControls.Prepare(Entity) || !Core.Physics.CreaturePerception.HuntingAllowed(this))
			return;
		Vector2 pos = NoitaScale.ToWorld(Entity);
		float range = F("creature_detection_range_x", 200) * NoitaScale.Px;
		NPC target = null;
		Player owner = Damage.OwnerOf(Entity);
		if (LitePerkCompanions.TryGetMinionAttackTarget(owner, pos, range, out NPC designated)) {
			target = designated;
		}
		else {
			float best = range * range;
			foreach (NPC npc in Main.ActiveNPCs) {
				if (npc.life <= 0 || npc.friendly || npc.dontTakeDamage || !npc.CanBeChasedBy())
					continue;
				float d = Vector2.DistanceSquared(npc.Center, pos);
				if (d < best) {
					best = d;
					target = npc;
				}
			}
		}
		if (target == null)
			return;
		float dx = target.Center.X - pos.X;
		int dir = Math.Sign(dx);
		NoitaComponent platforming = Entity.First("CharacterPlatformingComponent");
		float speed = platforming?.F("run_velocity", 0) is > 0 and var rv ? rv : 60f; // Noita px / s
		var physics = Entity.First<PhysicsBodyBehaviour>();
		// Native ai_roles controls retain zero horizontal velocity with AnimalAI alone, including VelocityComponent.
		// PhysicsAI supplies the body's pursuit force; generic character walking must not add another acceleration.
		if (physics == null && Math.Abs(dx) > 6) {
			// walker: step along the ground, climbing one tile; falling and landing stay with the projectile motion
			float step = dir * speed * NoitaScale.Dt;
			Vector2 ahead = pos + new Vector2(step * NoitaScale.Px + dir * 6, -2);
			if (!TileRay.SolidAt(ahead)) {
				Entity.X += step;
			}
			else if (!TileRay.SolidAt(ahead - new Vector2(0, 16)) && !TileRay.SolidAt(pos - new Vector2(0, 18))) {
				Entity.X += step;
				Entity.Y -= WorldScale.NoitaPixelsPerTile;
			}
		}
		if (B("attack_melee_enabled") && World.Frame >= _nextMelee) {
			float reach = Math.Max(8, F("attack_melee_max_distance", 20)) * NoitaScale.Px;
			Rectangle box = target.Hitbox;
			box.Inflate((int)reach, (int)reach);
			if (box.Contains(pos.ToPoint())) {
				float dmg = R.Float(F("attack_melee_damage_min", 0.4f), F("attack_melee_damage_max", 0.6f));
				var proj = Entity.First<ProjectileBehaviour>(includeDisabled: true);
				Damage.HitNpc(target, dmg * Balance.NoitaDamageUnit * (proj?.DamageScale ?? 1f), Damage.OwnerOf(Entity),
					new Vector2(dir, 0), crit: false, healing: false, knockback: 2, damageType: "melee", source: Entity);
				_nextMelee = World.Frame + Math.Max(10, I("attack_melee_frames_between", 40));
			}
		}
	}
}
