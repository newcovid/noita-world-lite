using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>AnimalAI's DamageReceived receiver; the host supplies effective herd/player identity and attack dispatch.</summary>
public static class AnimalDamageReaction
{
	public const uint Fire = 0x10, CounterAttackKinds = 0x108f;
	private const int BurnAiState = 11, FleeAiState = 12, AttackAiState = 21;
	private const int BurnDurationFrames = WorldScale.TicksPerSecond, FleeDurationFrames = 3 * WorldScale.TicksPerSecond,
		HerdCounterCooldownFrames = 10 * WorldScale.TicksPerSecond;
	// DAMAGE_TYPES, enum accessor. Unknown kinds do not participate in these receivers.
	public static uint Kind(string type) => NewGamePlusRules.TypeName(type) switch {
		"melee" => 1, "projectile" => 2, "explosion" => 4, "bite" => 8, "fire" => Fire,
		"material" => 0x20, "fall" => 0x40, "electricity" => 0x80, "drowning" => 0x100,
		"physics_body_damaged" => 0x200, "drill" => 0x400, "slice" => 0x800, "ice" => 0x1000,
		"healing" => 0x2000, "physics_hit" => 0x4000, "radioactive" => 0x8000, "poison" => 0x10000,
		"material_with_flash" => 0x20000, "overeating" => 0x40000, "curse" => 0x80000, "holy" => 0x100000,
		_ => 0,
	};
	public static uint Kinds(string type, NoitaComponent projectile = null)
	{
		if (NewGamePlusRules.TypeName(type) != "projectile" || projectile == null) return Kind(type);
		uint kinds = projectile.F("damage", 1) > 0 ? 2u : 0u;
		if (projectile.TryPeekObject("damage_by_type", out var amounts))
			foreach (var (kind, amount) in amounts)
				if (NoitaComponent.ToFloat(amount) > 0) kinds |= Kind(kind);
		return kinds;
	}

	/// <returns>Whether the receiver calls ordinary attack selection immediately for the assigned prey.</returns>
	public static bool Receive(NoitaComponent animal, AnimalTaskStack tasks, uint kinds, int responsibleId,
		bool responsibleAlive, bool responsibleIsPlayer, bool sameHerd, Func<int> random15)
	{
		int frame = unchecked((int)animal.World.Frame);
		if ((kinds & Fire) != 0) {
			if (animal.I("ai_state") == BurnAiState) animal.Set("ai_state_timer", unchecked(frame + BurnDurationFrames));
			else tasks.Push(animal, BurnAiState, BurnDurationFrames);
		}
		if (responsibleId == animal.Entity.Id || (kinds & CounterAttackKinds) == 0) return false;
		if (responsibleAlive && responsibleIsPlayer) animal.Set("mHasBeenAttackedByPlayer", true);
		animal.Set("mCreatureDetectionNextCheck", unchecked(frame + WorldScale.TicksPerSecond));
		if (responsibleAlive && sameHerd) {
			if (animal.B("dont_counter_attack_own_herd")) return false;
			animal.Set("mLastFrameCanDamageOwnHerd", unchecked(frame + HerdCounterCooldownFrames));
		}
		if (animal.I("ai_state") == AttackAiState) tasks.Pop(animal);
		// The inclusive1..100 roll is still consumed for a flying creature before its can_fly branch.
		bool escape = random15() % 100 + 1 <= animal.I("escape_if_damaged_probability", 30);
		if (escape && !animal.B("can_fly", true)) {
			if (responsibleAlive && animal.World.Get(responsibleId) is { } threat) threat.HasAnimalReference = true;
			animal.Set("mGreatestThreat", responsibleId);
			if (responsibleId != 0) tasks.Push(animal, FleeAiState, FleeDurationFrames);
			return false;
		}
		if (random15() % 100 + 1 > animal.I("attack_if_damaged_probability", 100)) return false;
		if (responsibleAlive && animal.World.Get(responsibleId) is { } prey) prey.HasAnimalReference = true;
		animal.Set("mGreatestPrey", responsibleId);
		return responsibleId != 0;
	}
}
