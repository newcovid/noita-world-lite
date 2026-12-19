using System;

namespace NoitaWorld.Core.Entities;

/// <summary>The gun's null-damage roll and the separate permission checks at contact and explosion submission.</summary>
public static class NullDamageRules
{
	// positive chances consume a 15-bit sample even at one; equality succeeds. The host supplies its simulation random
	// stream.
	public static bool AppliesToShot(float probability, Func<int> random15) =>
		probability > 0 && probability >= random15() / NoitaRandom.LcgScale;

	// The native passes both use this entity's first enabled component. Equality allows damage.
	public static bool AllowsDamage(NoitaEntity source, Func<int> random15)
	{
		if (source?.First("NullDamageComponent") is not { } component) return true;
		float probability = component.F("probability", 1);
		return probability < 1 && probability <= random15() / NoitaRandom.LcgScale;
	}
}
