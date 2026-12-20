using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native attack limbs on NPCs. Lite's player mutation accessory retains its own attack controller.</summary>
public sealed class EnemyLimbAttackerBehaviour() : NoitaComponent("IKLimbAttackerComponent"), IOrdered
{
	public int Order => 60;
	private static bool _noted;
	public override void OnAdded()
	{
		if (B("lite_enemy_limb_initialized")) return;
		Set("mTarget", new Vec2(Entity.X, Entity.Y));
		Set("lite_enemy_limb_initialized", true);
	}
	public override void Update()
	{
		if (!Authority.Write() || Entity.Root is not NpcProxy owner || !owner.Npc.active || owner.Npc.life <= 0 ||
			Entity.First("IKLimbComponent") is not { } limb) return;
		NVector origin = new(Entity.X, Entity.Y);
		string herd = CreatureAllegiance.Herd(owner);
		if (I("mState") == 0) {
			float search = F("targeting_radius", 120), strike = F("radius", 54);
			string tag = S("target_entities_with_tag", "mortal");
			bool ray = B("targeting_raytrace", true);
			var candidates = World.InRadiusWithTag(origin.X, origin.Y, search, tag);
			if (owner is PhysicsCreatureProxy { FilePath: "data/entities/animals/boss_limbs/boss_limbs.xml" } &&
				tag == "mortal" && !Polymorph.IsMorphed(owner.Npc)) {
				if (EnemyLimbAttackRules.BossCandidate(candidates, origin, search, strike, candidate => Eligible(candidate, herd, owner),
					ray ? candidate => Obstructed(origin, candidate) : null) is { } acquired)
					EnemyLimbAttackRules.Acquire(this, acquired);
			}
			else foreach (var candidate in candidates) {
				if (!Eligible(candidate, herd, owner) || ray && Obstructed(origin, candidate)) continue;
				if (NVector.Distance(origin, new(candidate.X, candidate.Y)) <= strike) EnemyLimbAttackRules.Acquire(this, candidate);
				break;
			}
		}
		// The parent animator supplies idle foot targets; an attack takes ownership after acquisition.
		if (I("mState") == 0 && Entity.Parent?.First<IKLimbsAnimatorBehaviour>() != null) return;
		var target = World.Get(I("mTargetEntity"));
		Vec2 previousEnd = limb.V("end_position");
		bool striking = EnemyLimbAttackRules.Step(this, limb, origin,
			Candidate(target, herd, owner) ? new(target.X, target.Y) : null, () => World.Random.Next(0, 32767) / 32767f);
		if (striking) {
			Vec2 end = limb.V("end_position");
			NVector direction = new(end.X - origin.X, end.Y - origin.Y);
			if (direction != NVector.Zero) direction = NVector.Normalize(direction);
			Vector2 impulse = new(direction.X * 100, direction.Y * 100);
			float knockback = NVector.Distance(new(previousEnd.X, previousEnd.Y), new(end.X, end.Y)) * 80;
			bool anyHit = false;
			foreach (var victim in World.InRadiusWithTag(end.X, end.Y, 3.5f, "mortal").ToArray()) {
				if (!Candidate(victim, herd, owner)) continue;
				Damage.Apply(victim, .5f * Balance.NoitaDamageUnit, owner, impulse, false, knockback: knockback, scaled: true, damageType: "melee",
					blow: new(impulse, 1, 1, new(end.X, end.Y)));
				anyHit = true;
			}
			if (anyHit) EnemyLimbAttackRules.Reset(this);
		}
		if (!_noted) {
			_noted = true;
			NoitaWorldMod.Instance?.Logger.Warn("Enemy attack limbs [ik_attack_scope]: native tag/herd selection, windup, extension and endpoint contacts are active; query order and random-stream consumption use the Lite host.");
		}
	}

	private bool Eligible(NoitaEntity candidate, string herd, NpcProxy owner) => Candidate(candidate, herd, owner) &&
		!(World.HerdRelations?.Between(herd, CreatureAllegiance.Herd(candidate)) >= 85);

	private bool Obstructed(NVector origin, NoitaEntity candidate) => World.Raytrace(origin.X, origin.Y, candidate.X, candidate.Y, 0).hit;

	private static bool Candidate(NoitaEntity candidate, string herd, NpcProxy owner) => candidate?.Alive == true && !candidate.Dying &&
		candidate.Root != owner && candidate.First("DamageModelComponent") != null && CreatureAllegiance.Herd(candidate) != herd;
}
