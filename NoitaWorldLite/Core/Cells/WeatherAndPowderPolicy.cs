using System;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Pure policy rules for Terraria world-conversion tile bounds, client info-accessory hint budgets,
/// weather wind drift / blood-moon rain share, and purification powder / clentaminator cleansing.
/// </summary>
public static class WeatherAndPowderPolicy
{
	public const int MaxInfoOverlayHintsPerFrame = 64;

	public const int PurificationSprayCooldownTicks = 6;
	public const int PurificationNeutralizeCapPerPulse = 24;
	public const int PurificationPowderNeutralizeCap = 48;
	public const int PureSprayNeutralizeCap = 96;
	public const int PurificationPowderRadiusCells = 6;
	public const int PureSprayRadiusCells = 10;

	public const float MaxRainWindSpeed = 1.0f;
	public const float NormalRainHorizontalScale = 6f;
	public const float SandstormRainHorizontalScale = 24f;
	public const float SandstormWindGravityXScale = 0.015f;

	public const int RareRainRollDenominator = 10_000;
	public const int NormalBloodRainPerTenThousand = 10;
	public const int BloodMoonStormPerTenThousand = 250;
	public const int BloodMoonDropletPerHundred = 10;

	public readonly record struct TileBox(int X0, int Y0, int X1, int Y1, bool Valid)
	{
		public int Width => Valid ? X1 - X0 + 1 : 0;
		public int Height => Valid ? Y1 - Y0 + 1 : 0;
	}

	/// <summary>
	/// Clamps an inclusive tile rectangle to <c>[0, maxTilesX - 1] × [0, maxTilesY - 1]</c>.
	/// Returns an invalid empty box if world dimensions are non-positive, the input box is inverted,
	/// or the entire rectangle lies outside the world.
	/// </summary>
	public static TileBox ClampTileBox(int x0, int y0, int x1, int y1, int maxTilesX, int maxTilesY)
	{
		if (maxTilesX <= 0 || maxTilesY <= 0 || x0 > x1 || y0 > y1 ||
			x1 < 0 || y1 < 0 || x0 >= maxTilesX || y0 >= maxTilesY) {
			return new TileBox(0, 0, -1, -1, false);
		}
		int cx0 = Math.Max(0, x0);
		int cy0 = Math.Max(0, y0);
		int cx1 = Math.Min(maxTilesX - 1, x1);
		int cy1 = Math.Min(maxTilesY - 1, y1);
		return cx0 <= cx1 && cy0 <= cy1
			? new TileBox(cx0, cy0, cx1, cy1, true)
			: new TileBox(0, 0, -1, -1, false);
	}

	/// <summary>Consumes one hint slot from the per-frame info overlay budget (capped at <see cref="MaxInfoOverlayHintsPerFrame"/>).</summary>
	public static bool TryConsumeOverlayHint(ref int remainingBudget)
	{
		if (remainingBudget <= 0)
			return false;
		if (remainingBudget > MaxInfoOverlayHintsPerFrame)
			remainingBudget = MaxInfoOverlayHintsPerFrame;
		remainingBudget--;
		return true;
	}

	/// <summary>Clamps Terraria wind speed to <c>[-MaxRainWindSpeed, MaxRainWindSpeed]</c>, guarding non-finite inputs.</summary>
	public static float ClampRainWind(float windSpeed) =>
		float.IsFinite(windSpeed) ? Math.Clamp(windSpeed, -MaxRainWindSpeed, MaxRainWindSpeed) : 0f;

	/// <summary>Initial horizontal velocity (cells/tick) for precipitation droplets.</summary>
	public static float RainHorizontalVelocity(float windSpeed, bool winter, bool sandstormHappening, float ticksPerSecond)
	{
		if (!float.IsFinite(ticksPerSecond) || ticksPerSecond <= 0f)
			return 0f;
		float clamped = ClampRainWind(windSpeed);
		if (!sandstormHappening)
			return winter ? 0f : clamped * (NormalRainHorizontalScale / ticksPerSecond);
		float scale = winter ? SandstormRainHorizontalScale * 0.5f : SandstormRainHorizontalScale;
		return clamped * (scale / ticksPerSecond);
	}

	/// <summary>Mild clamped per-tick horizontal wind acceleration (cells/tick²) applied during a sandstorm.</summary>
	public static float RainWindGravityX(float windSpeed, bool winter, bool sandstormHappening)
	{
		if (!sandstormHappening)
			return 0f;
		float clamped = ClampRainWind(windSpeed);
		return clamped * (winter ? SandstormWindGravityXScale * 0.5f : SandstormWindGravityXScale);
	}

	/// <summary>Storm-level blood rain roll threshold out of <see cref="RareRainRollDenominator"/> (10,000).</summary>
	public static int BloodRainPerTenThousand(bool bloodMoon) =>
		bloodMoon ? BloodMoonStormPerTenThousand : NormalBloodRainPerTenThousand;

	/// <summary>Per-droplet blood rain share upgrade during a Blood Moon (still counts toward the 512 storm cap).</summary>
	public static bool ShouldUpgradeToBloodMoonDrop(uint sample, bool bloodMoon) =>
		bloodMoon && (sample % 100u) < BloodMoonDropletPerHundred;

	public static bool CanPurifyCooldown(long currentTick, long lastPulseTick) =>
		lastPulseTick < 0 || currentTick < lastPulseTick || currentTick - lastPulseTick >= PurificationSprayCooldownTicks;

	public static bool CanPurifyPulse(long currentTick, long lastPulseTick, int convertedSoFar, int capPerProjectile) =>
		capPerProjectile > 0 && convertedSoFar < capPerProjectile && CanPurifyCooldown(currentTick, lastPulseTick);

	public static bool IsPurifiableNegativeStatus(string statusOrEffect) => statusOrEffect is
		"POISONED" or "POISON" or "BERSERK" or "ALCOHOLIC" or "DRUNK" or "CONFUSION";

	public static bool IsEligiblePurificationTarget(bool boss, bool shouldBeCountedAsBoss, bool townNpc, bool friendly,
		bool countsAsCritter, bool immortal, bool dontTakeDamage, int realLife) =>
		!(boss || shouldBeCountedAsBoss || townNpc || friendly || countsAsCritter || immortal || dontTakeDamage || realLife >= 0);

	/// <summary>Only localized radioactive sludge pockets may be neutralized to water; ores/gold/rock are never transmuted.</summary>
	public static bool CanNeutralizeMaterial(string materialName) =>
		string.Equals(materialName, "radioactive_liquid", StringComparison.Ordinal);
}
