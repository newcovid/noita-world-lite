using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Two-tier Terraria defense resolution and natural armor penetration rates for Noita damage channels.
/// </summary>
public static class SpellDefenseRules
{
	public const float ConvexExponent = 2.5f;
	public const float TransitionFactor = 5f / 3f;

	public static float TransitionThreshold(float effectiveDefense) =>
		float.IsFinite(effectiveDefense) && effectiveDefense > 0f ? TransitionFactor * effectiveDefense : 0f;

	public static float ChannelPenetration(string damageType) => NewGamePlusRules.TypeName(damageType) switch {
		"explosion" or "ice" or "fire" or "physics_hit" => 0.25f,
		"drill" or "electricity" => 0.50f,
		"poison" or "radioactive" or "curse" or "holy" or "material" => 1.00f,
		_ => 0.00f,
	};

	public static float WeightedChannelPenetration(
		float primaryDamage,
		string primaryType,
		ReadOnlySpan<(string Type, float Amount)> additionalChannels)
	{
		float total = 0f;
		float weighted = 0f;
		if (primaryDamage > 0f && float.IsFinite(primaryDamage)) {
			total += primaryDamage;
			weighted += primaryDamage * ChannelPenetration(primaryType);
		}
		for (int i = 0; i < additionalChannels.Length; i++) {
			var (type, amount) = additionalChannels[i];
			if (amount > 0f && float.IsFinite(amount)) {
				total += amount;
				weighted += amount * ChannelPenetration(type);
			}
		}
		if (total > 0f && float.IsFinite(total))
			return Math.Clamp(weighted / total, 0f, 1f);
		return ChannelPenetration(primaryType);
	}

	public static float WeightedChannelPenetration(
		float primaryDamage,
		string primaryType,
		IEnumerable<(string Type, float Amount)> additionalChannels)
	{
		float total = 0f;
		float weighted = 0f;
		if (primaryDamage > 0f && float.IsFinite(primaryDamage)) {
			total += primaryDamage;
			weighted += primaryDamage * ChannelPenetration(primaryType);
		}
		if (additionalChannels != null) {
			foreach (var (type, amount) in additionalChannels) {
				if (amount > 0f && float.IsFinite(amount)) {
					total += amount;
					weighted += amount * ChannelPenetration(type);
				}
			}
		}
		if (total > 0f && float.IsFinite(total))
			return Math.Clamp(weighted / total, 0f, 1f);
		return ChannelPenetration(primaryType);
	}

	public static float EffectiveDefense(
		float defense,
		float scalingPenetration,
		float flatPenetration,
		float defenseEffectiveness)
	{
		if (!float.IsFinite(defense) || !float.IsFinite(scalingPenetration) ||
			!float.IsFinite(flatPenetration) || !float.IsFinite(defenseEffectiveness))
			return 0f;
		float clampedDefense = MathF.Max(defense, 0f);
		float pen = clampedDefense * Math.Clamp(scalingPenetration, 0f, 1f) + flatPenetration;
		return MathF.Max(clampedDefense - pen, 0f) * MathF.Max(defenseEffectiveness, 0f);
	}

	public static float ResolvePreDefenseTarget(float preDefenseDamage, float effectiveDefense, bool smooth)
	{
		if (!float.IsFinite(preDefenseDamage) || preDefenseDamage <= 0f)
			return 0f;
		float mitigation = float.IsFinite(effectiveDefense) && effectiveDefense > 0f ? effectiveDefense : 0f;
		float threshold = TransitionThreshold(mitigation);
		if (!smooth || mitigation <= 0f || preDefenseDamage >= threshold)
			return MathF.Max(0f, preDefenseDamage - mitigation);
		float ratio = preDefenseDamage / threshold;
		return 0.4f * preDefenseDamage * ratio * MathF.Sqrt(ratio);
	}

	public static float ComputeSlope(float preDefenseDamage, float effectiveDefense)
	{
		if (!float.IsFinite(preDefenseDamage) || !float.IsFinite(effectiveDefense) || effectiveDefense <= 0f)
			return 1f;
		if (preDefenseDamage <= 0f)
			return 0f;
		float threshold = TransitionThreshold(effectiveDefense);
		if (preDefenseDamage >= threshold)
			return 1f;
		float ratio = preDefenseDamage / threshold;
		return Math.Clamp(ratio * MathF.Sqrt(ratio), 0f, 1f);
	}

	public static float ComputeEffectivenessScale(float preDefenseDamage, float effectiveDefense)
	{
		float threshold = TransitionThreshold(effectiveDefense);
		if (!float.IsFinite(preDefenseDamage) || !float.IsFinite(effectiveDefense) ||
			preDefenseDamage <= 0f || effectiveDefense <= 0f || preDefenseDamage >= threshold)
			return 1f;
		float target = ResolvePreDefenseTarget(preDefenseDamage, effectiveDefense, smooth: true);
		float delta = preDefenseDamage - target;
		return Math.Clamp(delta / effectiveDefense, 0f, 1f);
	}
}
