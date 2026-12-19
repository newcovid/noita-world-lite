using System;

namespace NoitaWorld.Core.Lite;

/// <summary>
/// Single source of truth for ordinary-world wand generation levels (shared by host runtime, headless tests, and Wiki export).
/// </summary>
public static class WandProgressionRules
{
	public readonly record struct PlaceBaseLevel(string Id, int BaseLevel);

	public static readonly PlaceBaseLevel[] PlaceBaseLevels =
	{
		new("surface", 1),
		new("underground", 2),
		new("cavern", 3),
		new("underworld_or_dungeon", 4),
		new("temple", 6),
	};

	public const int HardmodeTier = 4;
	public const int PlanteraTier = 6;
	public const int OrdinaryLevelCap = 6;

	/// <summary>Boss wand generation level for a progression tier (T0..T8 → 1..10).</summary>
	public static int BossLevel(int tier) => tier switch {
		<= 0 => 1,
		1 => 2,
		2 => 2,
		3 => 3,
		4 => 4,
		5 => 5,
		6 => 6,
		7 => 6,
		_ => 10,
	};

	/// <summary>Ordinary reward wand level from base place level and world progression tier.</summary>
	public static int OrdinaryLevel(int baseLevel, int tier)
	{
		int level = baseLevel;
		if (tier >= HardmodeTier)
			level++;
		if (tier >= PlanteraTier)
			level++;
		return Math.Min(level, OrdinaryLevelCap);
	}
}
