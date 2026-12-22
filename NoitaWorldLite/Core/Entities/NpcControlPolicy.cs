using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Pure policy rules for host NPC control exclusions, multi-segment root resolution,
/// Oiled fire susceptibility/amplification, MoonLeech vampiric heal gating, aggro bias,
/// and whip minion-target range.
/// </summary>
internal static class NpcControlPolicy
{
	internal const int DefaultIgnitionFrames = 720;
	internal const int AlcoholicIgnitionFrames = 1200;
	internal const int OiledIgnitionFrames = 1800;
	internal const int ProtectedFireIgnitionFrames = 15;
	internal const float OiledFireDamageMultiplier = 2f;
	internal const float BerserkOutgoingDamageMultiplier = 2f;
	internal const float BerserkVulnerabilityMultiplier = 1.5f;
	internal const float MinionWhipTargetRangeMultiplier = 1.5f;

	internal static bool IsSpecialControlExcluded(
		bool boss,
		bool shouldBeCountedAsBoss,
		bool townNpc,
		bool friendly,
		bool countsAsCritter,
		bool immortal,
		bool dontTakeDamage,
		int realLife) =>
		boss || shouldBeCountedAsBoss || townNpc || friendly || countsAsCritter || immortal || dontTakeDamage || realLife >= 0;

	internal static int ResolveAggregateNpcIndex(int whoAmI, int realLife, bool realLifeActive) =>
		realLife >= 0 && realLifeActive ? realLife : whoAmI;

	internal static float FireDamageMultiplier(bool oiled) =>
		oiled ? OiledFireDamageMultiplier : 1f;

	internal static int FireFramesDecay(bool protectsFromFire, bool oiled) =>
		(protectsFromFire ? 2 : 1) - (oiled ? 1 : 0);

	internal static int IgnitionDurationFrames(bool fireProtected, bool oiled, bool alcoholic, bool stainProtected)
	{
		if (fireProtected) return ProtectedFireIgnitionFrames;
		if (oiled) return OiledIgnitionFrames;
		if (alcoholic) return AlcoholicIgnitionFrames;
		return stainProtected ? 0 : DefaultIgnitionFrames;
	}

	internal static bool CanRestoreVampiricHealth(bool hasMoonLeechBuff, bool moonLeechFlag = false) =>
		!hasMoonLeechBuff && !moonLeechFlag;

	internal static float PlayerAggroTargetScore(float distanceSquared, int aggro)
	{
		if (!float.IsFinite(distanceSquared) || distanceSquared < 0f)
			return float.MaxValue;
		return MathF.Max(0f, MathF.Sqrt(distanceSquared) - aggro);
	}

	internal static bool IsWithinMinionWhipRange(float distanceSquared, float detectionRange)
	{
		if (!(detectionRange > 0f) || !float.IsFinite(detectionRange) || !float.IsFinite(distanceSquared) || distanceSquared < 0f)
			return false;
		float maxRange = detectionRange * MinionWhipTargetRangeMultiplier;
		return distanceSquared <= maxRange * maxRange;
	}
}
