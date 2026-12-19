using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>AnimalAI prey/threat selection, including charm, berserk, healer and mage friendship.</summary>
public sealed class CreatureHerdSelection(NoitaComponent owner, float aggression, Func<string, string, float> relation,
	NoitaComponent animal = null, Func<NoitaEntity, string, bool> effects = null,
	Func<NoitaEntity, NoitaEntity, float> relationDelta = null)
{
	private NoitaEntity _prey, _threat;
	private float _preyRank = float.NegativeInfinity, _threatRank = float.PositiveInfinity;
	private float _preyDistance = float.PositiveInfinity, _threatDistance = float.PositiveInfinity;
	public NoitaEntity Threat => _threat;
	// Native selection falls back to the threat entity when no prey was selected.
	public NoitaEntity Prey => _prey ?? _threat;
	private bool Has(NoitaEntity entity, string effect) => effects?.Invoke(entity, effect) ?? CreatureAllegiance.HasEffect(entity, effect);
	public void Consider(NoitaEntity candidate, float distanceSquared)
	{
		var genome = candidate.First("GenomeDataComponent");
		if (owner == null || genome == null || !candidate.HasTag("mortal") ||
			candidate.First("DamageModelComponent")?.F("hp", 1) <= 0) return;
		bool charmed = Has(owner.Entity, "CHARM"), berserk = Has(owner.Entity, "BERSERK");
		bool healer = animal?.B("tries_to_ranged_attack_friends") == true;
		string ownHerd = CreatureAllegiance.Herd(owner.Entity, charmed), herd = CreatureAllegiance.Herd(candidate, Has(candidate, "CHARM"));
		bool protectFriends = owner.B("berserk_dont_attack_friends");
		if (berserk && !charmed) {
			if (!healer && !(protectFriends && ownHerd == herd) && distanceSquared < _threatDistance) {
				_threat = candidate; _threatDistance = distanceSquared;
			}
			return;
		}
		bool mageFriend = ownHerd == "thundermage" && genome.B("friend_thundermage") || ownHerd == "firemage" && genome.B("friend_firemage");
		bool charmedFriend = protectFriends && ownHerd == herd && Has(candidate, "CHARM") && !Has(candidate, "BERSERK");
		if (aggression <= relation(ownHerd, herd) + (relationDelta?.Invoke(owner.Entity, candidate) ?? 0) || mageFriend || charmedFriend) {
			if (healer && (!charmed || ownHerd == herd) && distanceSquared < _threatDistance) {
				_threat = candidate; _threatDistance = distanceSquared;
			}
			return;
		}
		if (healer) return;
		float rank = genome.F("food_chain_rank"), ownRank = owner.F("food_chain_rank");
		if (genome.B("is_predator") && rank < ownRank && (rank < _threatRank || distanceSquared < _threatDistance)) {
			_threat = candidate; _threatRank = rank; _threatDistance = distanceSquared;
		}
		if (owner.B("is_predator") && rank >= ownRank && (rank > _preyRank || distanceSquared < _preyDistance)) {
			_prey = candidate; _preyRank = rank; _preyDistance = distanceSquared;
		}
	}
}
