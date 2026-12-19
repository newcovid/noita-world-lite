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

	public const int MaxCraftedAlwaysCasts = 2;
	public const int MaxExtraSlotsUpgradesPerWand = 2;
	public const int ExtraSlotsPerUpgrade = 2;
	public const int MaxWandCapacity = 25;

	private const byte ExtraSlotsShift = 2;
	private const byte ExtraSlotsMask = 0x0C;
	private const byte ExtraSlotsStep = 1 << ExtraSlotsShift;

	/// <summary>Maximum ordinary slot capacity reachable via EXTRA_SLOTS at a world progression tier (T0..T8).</summary>
	public static int StageSlotCap(int tier) => tier switch {
		<= 0 => 5,
		1 => 6,
		2 => 8,
		3 => 10,
		4 => 14,
		5 => 17,
		6 => 20,
		7 => 23,
		_ => MaxWandCapacity,
	};

	public static int ExtraSlotsUpgradeCount(byte perkUpgrades) => (perkUpgrades & ExtraSlotsMask) >> ExtraSlotsShift;

	public static byte WithAddedExtraSlotsUpgrade(byte perkUpgrades)
	{
		int current = ExtraSlotsUpgradeCount(perkUpgrades);
		if (current >= MaxExtraSlotsUpgradesPerWand)
			return perkUpgrades;
		return (byte)((perkUpgrades & ~ExtraSlotsMask) | ((current + 1) << ExtraSlotsShift));
	}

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
