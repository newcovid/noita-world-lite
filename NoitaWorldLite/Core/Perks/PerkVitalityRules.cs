using System;

namespace NoitaWorld.Core.Perks;

/// <summary>
/// Pure vitality rules for <c>GLASS_CANNON</c> maximum-life locking, first-activation healing, and proportional script <c>max_hp</c> scaling.
/// </summary>
public static class PerkVitalityRules
{
	public const int GlassCannonLife = 50;
	public const float GlassCannonNoitaMaxHp = GlassCannonLife / 25f;

	public readonly record struct GlassCannonResult(
		int MaxLife,
		int Life,
		bool Activated,
		bool FirstActivationTriggered,
		int SyncBeforeLife);

	public static int EffectiveGlassCannonCap(int unscriptedBaseMaxLife = GlassCannonLife, int maxLifeDelta = 0)
	{
		if (maxLifeDelta >= 0 || unscriptedBaseMaxLife <= 0)
			return GlassCannonLife;
		int currentUnclamped = Math.Max(1, unscriptedBaseMaxLife + maxLifeDelta);
		int scaled = (int)Math.Round(GlassCannonLife * (currentUnclamped / (double)unscriptedBaseMaxLife));
		return Math.Clamp(scaled, 1, GlassCannonLife);
	}

	public static int ClampMaxLife(int currentMaxLife, int unscriptedBaseMaxLife = GlassCannonLife, int maxLifeDelta = 0) =>
		Math.Clamp(currentMaxLife, 1, EffectiveGlassCannonCap(unscriptedBaseMaxLife, maxLifeDelta));

	public static GlassCannonResult ApplyGlassCannon(
		int currentMaxLife,
		int currentLife,
		bool dead,
		bool polymorphed,
		bool alreadyActivated,
		bool canCommitFirstActivation,
		int unscriptedBaseMaxLife = GlassCannonLife,
		int maxLifeDelta = 0)
	{
		if (polymorphed)
			return new(currentMaxLife, currentLife, alreadyActivated, false, currentLife);

		int clampedMax = ClampMaxLife(currentMaxLife, unscriptedBaseMaxLife, maxLifeDelta);
		if (dead)
			return new(clampedMax, currentLife, alreadyActivated, false, currentLife);

		int clampedLife = Math.Min(currentLife, clampedMax);
		if (alreadyActivated || !canCommitFirstActivation)
			return new(clampedMax, clampedLife, alreadyActivated, false, currentLife);

		int refilledLife = clampedMax;
		// Upward heal preserves positive combat text (delta > 0); downward clamp syncs silently (delta == 0).
		int syncBefore = Math.Min(currentLife, refilledLife);
		return new(clampedMax, refilledLife, true, true, syncBefore);
	}

	public static (int AppliedDisplayedMaxLife, int NextMaxLifeDelta) ResolveScriptMaxLifeDeltaWhileGlassCannon(
		float requestedNoitaMaxHp,
		int unscriptedBaseMaxLife,
		int currentMaxLifeDelta,
		int currentDisplayedMaxLife)
	{
		int baseMax = Math.Max(1, unscriptedBaseMaxLife);
		int displayed = Math.Clamp(currentDisplayedMaxLife, 1, GlassCannonLife);
		double rawTarget = double.IsFinite(requestedNoitaMaxHp) ? Math.Clamp(requestedNoitaMaxHp * 25.0, 1.0, GlassCannonLife) : displayed;
		int currentUnclamped = Math.Max(1, baseMax + currentMaxLifeDelta);
		int nextUnclamped = Math.Max(1, (int)Math.Round(currentUnclamped * (rawTarget / displayed)));
		if (currentMaxLifeDelta <= 0 && nextUnclamped > baseMax)
			nextUnclamped = baseMax;
		int nextDelta = nextUnclamped - baseMax;
		int appliedMax = EffectiveGlassCannonCap(baseMax, nextDelta);
		return (appliedMax, nextDelta);
	}
}
