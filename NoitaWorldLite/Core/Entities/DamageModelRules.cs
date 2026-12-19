using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Noita's ConfigDamagesByType and the basic game effect pass damage hook.</summary>
public static class DamageModelRules
{
	public static readonly string[] Types = {
		"melee", "projectile", "explosion", "electricity", "fire", "drill", "slice", "ice", "healing", "physics_hit",
		"radioactive", "poison", "overeating", "curse", "holy",
	};

	// DamageModel's projectile receiver consumes authored channels in this order.
	internal static readonly (string Type, string Message)[] ProjectileChannels = {
		("projectile", "$damage_projectile"), ("electricity", "$damage_electricity"), ("explosion", "$damage_explosion"),
		("fire", "$damage_fire"), ("melee", "$damage_melee"), ("drill", "$damage_drill"), ("slice", "$damage_slice"),
		("ice", "$damage_ice"), ("healing", "$damage_healing"), ("physics_hit", "$damage_physicshit"),
		("radioactive", "$damage_radioactive"), ("poison", "$damage_poison"), ("overeating", "$damage_overeating"),
		("curse", "$damage_curse"), ("holy", "$damage_holy"),
	};

	// The native pass copies the launcher's finalized ConfigDamageCritical into its own ConfigExplosion.
	internal static void CopyExplosionCritical(NoitaComponent projectile)
	{
		foreach (var (field, destination, fallback) in CriticalFields) {
			object value = projectile.GetObjectField("damage_critical", field);
			if (value != null || projectile.GetObjectField("config_explosion", destination) != null)
				projectile.SetObjectField("config_explosion", destination, value ?? fallback);
		}
	}

	private static readonly (string Field, string Destination, object Fallback)[] CriticalFields = {
		("chance", "damage_critical.chance", 0), ("damage_multiplier", "damage_critical.damage_multiplier", 1f),
		("mSucceeded", "damage_critical.mSucceeded", false),
	};

	internal static (int Amount, float X, float Y) DamageText(float damage, float x, float y, float offset, ref uint random)
	{
		const float Units = 25f;
		int amount = (int)Math.Min(Math.Floor(damage * Units + .5), int.MaxValue);
		if (amount == 0) {
			// The native pass samples the chance to display one point only when rounding produced zero.
			if (NoitaRandom.EngineUnit(ref random) * (1f / Units) >= damage) return default;
			amount = 1;
		}
		// The native pass samples y and then x even with the stock UI_DAMAGE_INDICATOR_RANDOM_OFFSET of zero.
		float dy = NoitaRandom.EngineUnit(ref random) * (offset + offset) - offset;
		float dx = NoitaRandom.EngineUnit(ref random) * (offset + offset) - offset;
		return (amount, x + dx, y + dy);
	}

	internal const uint DamageLabelFrames = 75;
	internal const float DamageLabelDuration = 1.25f;
	internal const float DamageLabelScaleTime = .625f;
	internal const float DamageLabelFadeAt = .3125f;
	private static readonly float[] DamageLabelAges = BuildDamageLabelAges();

	private static float[] BuildDamageLabelAges()
	{
		var ages = new float[DamageLabelFrames + 2];
		for (int i = 1; i < ages.Length; i++)
			ages[i] = ages[i - 1] + WorldScale.NoitaEntityDelta;
		return ages;
	}

	internal static float DamageLabelAge(uint elapsed) => DamageLabelAges[Math.Min(elapsed, DamageLabelFrames + 1)];

	// The native pass advances scale, position and alpha on their own curves.
	internal static float DamageLabelScale(float age, float since)
	{
		float until = since + DamageLabelScaleTime;
		float t = Math.Clamp((age - since) / (until - since), 0, 1);
		if (t == 0) return 1.5f;
		if (t == 1) return 1;
		float elastic = (float)(Math.Sin((t - .075f) * 6.2831853 / .3f) * Math.Pow(2, -10f * t) + 1);
		return 1.5f - .5f * elastic;
	}

	internal static float DamageLabelProgress(float age, float since)
	{
		float t = Math.Clamp((age - since) / (DamageLabelDuration - since), 0, 1);
		return -(t - 2) * t;
	}

	internal static float DamageLabelOpacity(float age, float since)
	{
		float t = Math.Clamp((age - since) / (DamageLabelDuration - since), 0, 1);
		return t >= 1 ? 0 : 1 - (1 - (float)Math.Pow(2, -10f * t));
	}

	public static readonly string[] Effects = {
		"PROTECTION_FIRE", "PROTECTION_EXPLOSION", "PROTECTION_MELEE", "PROTECTION_ELECTRICITY", "PROTECTION_FREEZE",
		"PROTECTION_PROJECTILE", "PROTECTION_ALL", "PROTECTION_DURING_TELEPORT", "WEAKNESS",
	};

	public static string ProtectionFor(string type) => type switch {
		"fire" => "PROTECTION_FIRE",
		"explosion" => "PROTECTION_EXPLOSION",
		"melee" => "PROTECTION_MELEE",
		"electricity" => "PROTECTION_ELECTRICITY",
		"ice" => "PROTECTION_FREEZE",
		"projectile" => "PROTECTION_PROJECTILE",
		_ => null,
	};

	public static float EffectMultiplier(string type, Func<string, bool> has) =>
		EffectMultiplier(type, has, static (query, effect) => query(effect));

	internal static float EffectMultiplier<T>(string type, T owner, Func<T, string, bool> has)
	{
		if (type == "healing") return 1;
		if (has(owner, "PROTECTION_ALL") || has(owner, "PROTECTION_DURING_TELEPORT") || ProtectionFor(type) is { } p && has(owner, p)) return 0;
		return has(owner, "WEAKNESS") ? 10f : 1f;
	}
}
