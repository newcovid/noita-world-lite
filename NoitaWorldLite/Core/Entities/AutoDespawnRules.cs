using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Pure classification of a live corpse candidate for authoritative auto-despawn evaluation.
/// </summary>
public readonly record struct CorpseDespawnDescriptor(
	bool IsAlive,
	bool IsDying,
	bool IsCorpse,
	bool HasParent,
	bool IsActorOrMinion,
	bool IsItem,
	bool HeldByTelekinesis);

/// <summary>
/// Authoritative per-frame decision for a tracked corpse entity.
/// </summary>
public enum CorpseDespawnDecision : byte
{
	Ignore,
	RefreshTimer,
	Keep,
	Despawn,
}

/// <summary>
/// Server rules for authoritative corpse ragdoll and embedded projectile ground-sprite auto-despawn.
/// </summary>
public static class AutoDespawnRules
{
	public const int DefaultCorpseSeconds = 120;
	public const int DefaultGroundSpriteSeconds = 60;
	public const int MinSeconds = 0;
	public const int MaxSeconds = 600;
	public const int StepSeconds = 15;

	public static int ClampSeconds(int seconds) => Math.Clamp(seconds, MinSeconds, MaxSeconds);

	public static long TimeoutFrames(int seconds)
	{
		int clamped = ClampSeconds(seconds);
		return clamped <= 0 ? 0L : clamped * (long)WorldScale.TicksPerSecond;
	}

	public static int TimeoutFramesInt(int seconds) => (int)TimeoutFrames(seconds);

	/// <summary>
	/// Evaluates a corpse entity on the authoritative world frame.
	/// Returns <see cref="CorpseDespawnDecision.RefreshTimer"/> while a corpse is attached to a raised
	/// Necromancy minion or held by Telekinesis so its countdown restarts cleanly upon release or second death.
	/// </summary>
	public static CorpseDespawnDecision EvaluateCorpse(in CorpseDespawnDescriptor corpse, long currentFrame, long anchorFrame, int despawnSeconds)
	{
		if (!corpse.IsAlive || corpse.IsDying || !corpse.IsCorpse || corpse.IsItem)
			return CorpseDespawnDecision.Ignore;
		if (corpse.HasParent || corpse.IsActorOrMinion || corpse.HeldByTelekinesis)
			return CorpseDespawnDecision.RefreshTimer;
		long timeout = TimeoutFrames(despawnSeconds);
		if (timeout <= 0)
			return CorpseDespawnDecision.Keep;
		return currentFrame - anchorFrame >= timeout ? CorpseDespawnDecision.Despawn : CorpseDespawnDecision.Keep;
	}

	/// <summary>
	/// Whether an embedded ground sprite at age <paramref name="ageFrames"/> should be cleared given a frame limit.
	/// Natural growing vegetation is never expired by the projectile ground-sprite timer.
	/// </summary>
	public static bool ShouldExpireGroundSpriteFrames(bool isNaturalVegetation, int ageFrames, int maxAgeFrames) =>
		!isNaturalVegetation && maxAgeFrames > 0 && ageFrames >= maxAgeFrames;

	/// <summary>
	/// Whether an embedded ground sprite at age <paramref name="ageFrames"/> should be cleared.
	/// Natural growing vegetation is never expired by the projectile ground-sprite timer.
	/// </summary>
	public static bool ShouldExpireGroundSprite(bool isNaturalVegetation, int ageFrames, int despawnSeconds) =>
		ShouldExpireGroundSpriteFrames(isNaturalVegetation, ageFrames, TimeoutFramesInt(despawnSeconds));
}
