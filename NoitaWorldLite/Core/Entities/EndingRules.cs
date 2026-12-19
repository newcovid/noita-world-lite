using System;
using System.Globalization;

namespace NoitaWorld.Core.Entities;

public enum SampoOutcome : byte { None, Gold, Peaceful, ToxicGold, NewGamePlus }

/// <summary>The Sampo's altar decision from sampo_start_ending_sequence.lua.</summary>
public static class EndingRules
{
	public static bool Near(float x, float y, float ex, float ey) => Math.Abs(x - ex) + Math.Abs(y - ey) < 32;

	public static SampoOutcome Choose(bool mountain, int orbs, int newGamePlus)
	{
		if (orbs >= 33)
			return SampoOutcome.Peaceful;
		if (!mountain)
			return SampoOutcome.Gold;
		int required = 5 + newGamePlus;
		if (orbs < 33 && (orbs > 11 && required >= 11 && orbs >= required || orbs >= required && orbs < 11))
			return SampoOutcome.NewGamePlus;
		return orbs == 11 ? SampoOutcome.Gold : SampoOutcome.ToxicGold;
	}
}

/// <summary>newgame_plus.lua's session settings and repeated player damage multipliers.</summary>
public static class NewGamePlusRules
{
	public static (float min, float max) HpEndpoints(int n) => n <= 0 ? (1, 1) : (7 + (n - 1) * 2.5f, 25 + (n - 1) * 10f);

	/// <summary>Noita's entity spawn scaling: interpolate by native y from 500 to 10500, clamped to the endpoints.</summary>
	public static float EnemyHp(int n, float nativeY)
	{
		var (min, max) = HpEndpoints(n);
		return Math.Clamp(min + (nativeY - 500) / 10000 * (max - min), min, max);
	}

	public static float AttackInterval(int n) => MathF.Pow(0.5f, Math.Max(0, n));

	public static float ProjectileSusceptibility(int n, NoitaComponent projectile) => ByType(projectile, type => Susceptibility(n, type));

	/// <summary>
	/// A factor per damage type over a projectile's damage: its <c>damage</c> counts as projectile, each
	/// <c>damage_by_type</c> entry (healing aside) as its own type, the factors weighted by the amounts (1 with no damage).
	/// Noita's DamageModel takes each type's damage times the target's multiplier for it.
	/// </summary>
	public static float ByType(NoitaComponent projectile, Func<string, float> factor)
	{
		float total = projectile.F("damage", 1), scaled = total * factor("projectile");
		if (projectile.TryPeekObject("damage_by_type", out var types))
			foreach (var (type, value) in types) {
				if (type == "healing")
					continue;
				float amount = NoitaComponent.ToFloat(value);
				total += amount;
				scaled += amount * factor(type);
			}
		return total > 0 ? scaled / total : 1;
	}

	/// <summary>A Noita damage type as damage_multipliers names it: DAMAGE_PROJECTILE → projectile.</summary>
	public static string TypeName(string type) => (type ?? "projectile").Replace("DAMAGE_", "", StringComparison.Ordinal).ToLowerInvariant();

	public static float Susceptibility(int n, string type)
	{
		float scale = type?.Replace("DAMAGE_", "", StringComparison.Ordinal).ToLowerInvariant() switch {
			"melee" or "poison" => 3,
			"projectile" or "explosion" or "electricity" or "fire" or "drill" or "slice" or "ice" or "radioactive" => 2,
			_ => 1,
		};
		return MathF.Pow(scale, Math.Max(0, n));
	}

	public static string SessionNumber(int n, string name) => name switch {
		"NEW_GAME_PLUS_COUNT" => n.ToString(CultureInfo.InvariantCulture),
		"DESIGN_SCALE_ENEMIES" => n > 0 ? "1" : "0",
		"DESIGN_NEW_GAME_PLUS_HP_SCALE_MIN" => HpEndpoints(n).min.ToString(CultureInfo.InvariantCulture),
		"DESIGN_NEW_GAME_PLUS_HP_SCALE_MAX" => HpEndpoints(n).max.ToString(CultureInfo.InvariantCulture),
		"DESIGN_NEW_GAME_PLUS_ATTACK_SPEED" => AttackInterval(n).ToString(CultureInfo.InvariantCulture),
		_ => "",
	};
}

public static class PersistentFlagRules
{
	/// <summary>Spell availability and perk discovery stay unlocked; secrets and essences retain their saved values.</summary>
	public static bool AlwaysUnlocked(string flag) => flag != null &&
		(flag.StartsWith("card_unlocked", StringComparison.Ordinal) || flag.StartsWith("perk_picked_", StringComparison.Ordinal));
}
