using System;

namespace NoitaWorld.Core.Entities;

/// <summary>12 fine-grained Terraria combat milestones mapped onto Lite's 0..8 acquisition tiers.</summary>
public enum CombatStage : byte
{
	PreBoss = 0,
	PostEye = 1,
	PostEvil = 2,
	PostSkeletron = 3,
	LatePreHardmode = 4,
	EarlyHardmode = 5,
	PostMechOne = 6,
	PostMechAll = 7,
	PostPlantera = 8,
	PostGolem = 9,
	PostCultist = 10,
	PostMoonLord = 11,
}

/// <summary>Ordinary Noita enemy weight tier derived from native base HP (1 Noita HP = 25 displayed HP).</summary>
public enum EnemyWeightClass : byte
{
	Light = 0,
	Standard = 1,
	Heavy = 2,
}

/// <summary>
/// Native DamageModelComponent damage multipliers extracted from an entity definition for EHP calibration.
/// </summary>
public readonly record struct DamageResistanceProfile(
	float Projectile,
	float Melee,
	float Explosion,
	float Slice,
	bool AllImmune = false)
{
	public static DamageResistanceProfile Neutral => new(1f, 1f, 1f, 1f, false);

	public static DamageResistanceProfile From(ComponentDef damageModel)
	{
		if (damageModel == null || !damageModel.Objects.TryGetValue("damage_multipliers", out var mults) || mults.Count == 0)
			return Neutral;
		float Get(string key) => mults.TryGetValue(key, out string raw) ? (float)NoitaComponent.ToDouble(raw, 1.0) : 1f;
		float proj = Get("projectile");
		float melee = Get("melee");
		float exp = Get("explosion");
		float slice = Get("slice");
		float elec = Get("electricity");
		float fire = Get("fire");
		float drill = Get("drill");
		float ice = Get("ice");
		float holy = Get("holy");
		bool allImmune = Math.Max(0f, proj) <= 0f && Math.Max(0f, melee) <= 0f && Math.Max(0f, exp) <= 0f &&
			Math.Max(0f, slice) <= 0f && Math.Max(0f, elec) <= 0f && Math.Max(0f, fire) <= 0f &&
			Math.Max(0f, drill) <= 0f && Math.Max(0f, ice) <= 0f && Math.Max(0f, holy) <= 0f;
		return new(proj, melee, exp, slice, allImmune);
	}
}

/// <summary>Calibrated single-player combat profile for a Noita enemy or boss before multiplayer boss player scaling.</summary>
public readonly record struct CalibratedEnemyProfile(
	double MaxNoitaHp,
	int DisplayLife,
	int HostWeaponDefense,
	float AttackInterval)
{
	public float HpMultiplier(double rawNoitaHp) =>
		rawNoitaHp > 0 ? (float)(MaxNoitaHp / rawNoitaHp) : 1f;
}

/// <summary>
/// What Terraria's game mode does to an enemy's numbers when it spawns (NPC.ScaleStats): the mode's life and damage
/// multipliers (classic 1, expert 2, master 3; one more in a For the Worthy world outside journey, and a third more
/// damage at master strength there), its knockback multiplier, and in journey the difficulty slider's strength (0.5–3)
/// on all of them. Calibrated stage/biome/difficulty health curves replace flat mode life inflation while keeping
/// Journey sub-classic scaling, For the Worthy legendary scaling, knockback resistance, and multiplayer boss factors.
/// </summary>
public readonly record struct EnemyStrength(float Life, float Damage, float Knockback)
{
	public static readonly EnemyStrength Classic = new(1, 1, 1);

	/// <param name="lifeMultiplier">The mode's EnemyMaxLifeMultiplier.</param>
	/// <param name="damageMultiplier">The mode's EnemyDamageMultiplier.</param>
	/// <param name="knockbackMultiplier">The mode's KnockbackToEnemiesMultiplier.</param>
	/// <param name="journeyStrength">Journey's difficulty slider (DifficultySliderPower.StrengthMultiplierToGiveNPCs), read only in journey.</param>
	public static EnemyStrength For(float lifeMultiplier, float damageMultiplier, float knockbackMultiplier, bool expert, bool master,
		bool journey, float journeyStrength, bool goodWorld)
	{
		float strength = journey ? journeyStrength : 1;
		if (journey && goodWorld)
			strength += 1;
		int modeDifficulty = 1 + (expert ? 1 : 0) + (master ? 1 : 0) + (goodWorld ? 1 : 0);
		float worthy = !journey && goodWorld ? 1 : 0;
		float life = lifeMultiplier + worthy, damage = damageMultiplier + worthy, knockback = knockbackMultiplier;
		if (goodWorld && (strength >= 4 || modeDifficulty >= 4))
			damage *= 4f / 3f;
		if (strength != 1) {
			life *= strength;
			damage *= strength;
			// Terraria remaps knockback resistance from normal (×1) at strength 1 to master's (×0.8) at strength 3
			float from = goodWorld ? 2 : 1;
			knockback *= 1 - 0.2f * Math.Clamp((strength - from) / 2, 0, 1);
		}
		return new(life, damage, knockback);
	}

	/// <summary>
	/// Preserves Journey sub-classic easing (&lt;1x) and For the Worthy / Master+ legendary scaling (&gt;3x)
	/// on top of the calibrated Classic (1x) / Expert (2x) / Master (3x) curves.
	/// </summary>
	public static float ExtraModeLifeScale(NoitaDifficultyMode mode, float effectiveStrength)
	{
		if (!float.IsFinite(effectiveStrength) || effectiveStrength <= 0f)
			return 1f;
		if (mode == NoitaDifficultyMode.Normal && effectiveStrength < 1f)
			return Math.Max(0.1f, effectiveStrength);
		if (mode == NoitaDifficultyMode.Nightmare && effectiveStrength > 3f)
			return effectiveStrength / 3f;
		return 1f;
	}
}
