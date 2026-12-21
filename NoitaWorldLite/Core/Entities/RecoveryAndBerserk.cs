using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Game effect pass.</summary>
public static class RecoveryAndBerserk
{
	/// <summary>The native pass grants REGENERATION only when healing resistance exceeds its inclusive 15-bit random sample.</summary>
	public static bool AcceptRegeneration(float healing, int sample) => healing > sample / NoitaRandom.LcgScale;

	/// <summary>equal herds are skipped; neutral (1) and a charmed non-player's inherited player herd are exceptions.</summary>
	public static bool SameHerdBlocks(string shooter, string target, string targetOriginal, bool friendlyFire) =>
		!friendlyFire && shooter == target && shooter != "-1" && (target != "player" || targetOriginal == "player");

	/// <summary>Each enabled REGENERATION component adds one tenth of max HP per second, capped immediately (non-native host NPCs cap the rate basis while still healing up to full <paramref name="maxHp"/>).</summary>
	public static double Regeneration(double hp, double maxHp, double dt = 1d / WorldScale.TicksPerSecond, bool clampHostNpcMaxHp = false)
	{
		double rateBasis = clampHostNpcMaxHp ? Math.Min(StatusDamageRules.HostNpcStatusMaxHpCap, maxHp) : maxHp;
		return Math.Max(0, Math.Min(maxHp - hp, rateBasis / 10 * dt));
	}

	/// <summary>The shot message accepts two multipliers: 2, then 1.5. Further copies do not alter it.</summary>
	public static float BerserkMultiplier(int copies) => copies <= 0 ? 1 : copies == 1 ? 2 : 3;

	/// <summary>Apply one native shot-message effect, including signed healing and explosion's explicit exemption.</summary>
	public static void Berserk(NoitaComponent projectile, int copies)
	{
		int applied = 0;
		for (int i = 0; i < Math.Min(2, copies); i++)
			ApplyShotEffect(projectile, "BERSERK", ref applied);
	}

	internal static bool LowHealthShot(double health, double maxHealth, double minimum) => health <= Math.Max(minimum, maxHealth * .25);

	/// <summary>The native pass uses the same message counter for the three projectile effects.</summary>
	internal static bool ApplyShotEffect(NoitaComponent projectile, string effect, ref int count, bool lowHealth = false, float glassMultiplier = 5)
	{
		float factor = effect switch {
			"DAMAGE_MULTIPLIER" when count < 2 => glassMultiplier,
			"BERSERK" when count < 2 => count == 0 ? 2 : 1.5f,
			"LOW_HP_DAMAGE_BOOST" when count < 3 && lowHealth => 3,
			_ => 0,
		};
		if (factor <= 0) return false;
		count++;
		projectile.Set("damage", projectile.F("damage", 1) * factor);
		foreach (string type in DamageModelRules.Types)
			projectile.SetObjectField("damage_by_type", type, projectile.OF("damage_by_type", type) * factor);
		if (effect == "BERSERK") projectile.Set("mShooterHerdId", -1);
		const string obj = "config_explosion";
		if (effect != "BERSERK") projectile.SetObjectField(obj, "lite_native_game_effect_sparks", true);
		bool scaleRadius = effect != "LOW_HP_DAMAGE_BOOST";
		if (scaleRadius && projectile.OB(obj, "not_scaled_by_gamefx")) return true;
		projectile.SetObjectField(obj, "damage", projectile.OF(obj, "damage", 5) * factor);
		if (!scaleRadius) return true;
		float radius = projectile.OF(obj, "explosion_radius", 20);
		if (radius > 0 && projectile.OB(obj, "hole_enabled", true)) {
			radius *= factor;
			projectile.SetObjectField(obj, "explosion_radius", radius);
			projectile.SetObjectField(obj, "sparks_enabled", true);
			projectile.SetObjectField(obj, "sparks_inner_radius_coeff", 0f);
			projectile.SetObjectField(obj, "ray_energy", projectile.OF(obj, "ray_energy", 20000) * (int)factor);
			// The native pass rounds to the nearest integer, with half values rounded away from zero.
			int min = Math.Max((int)projectile.OF(obj, "sparks_count_min", 7), (int)MathF.Round(radius * MathF.PI * radius * .8f * .025f, MidpointRounding.AwayFromZero));
			projectile.SetObjectField(obj, "sparks_count_min", min);
			projectile.SetObjectField(obj, "sparks_count_max", Math.Max((int)projectile.OF(obj, "sparks_count_max", 20), (int)MathF.Round(min * 1.25f, MidpointRounding.AwayFromZero)));
		}
		if (radius > 4 && projectile.OS(obj, "audio_event_name").Length == 0 && projectile.OS(obj, "load_this_entity").Length == 0) {
			projectile.SetObjectField(obj, "audio_event_name", "explosions/magic_glass_cannon");
			projectile.SetObjectField(obj, "spark_material", "spark_red");
		}
		return true;
	}
}
