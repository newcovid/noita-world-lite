using System;

namespace NoitaWorld.Core.Physics;

internal static class InstalledShieldRules
{
	internal static bool IsKolmiWeak(string shield, string parent) =>
		shield == "data/entities/animals/boss_centipede/boss_centipede_shield_weak.xml" &&
		parent == "data/entities/animals/boss_centipede/boss_centipede.xml";

	internal static bool CrossesIntoRing(float radiusSquared, float currentSquared, float previousSquared, bool atCentre) =>
		!(currentSquared >= radiusSquared || previousSquared < radiusSquared || atCentre);

	internal static float ConsumeAuthoredDamage(float energy, float multiplier, float authoredDamage) =>
		Math.Max(0f, energy - multiplier * authoredDamage);
}
