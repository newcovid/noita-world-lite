using System;

namespace NoitaWorld.Core.Data;

internal readonly record struct IngestionCause(ushort Material, bool Mixed);

/// <summary>Native drinking stores raw seconds. Status thresholds use the raw value divided by 60.</summary>
internal readonly record struct IngestionDose(double RawSeconds, uint SampledAt, IngestionCause Cause = default)
{
	internal const string Drunk = "INGESTION_DRUNK", Poison = "POISONED", FoodPoison = "FOOD_POISONING";
	internal const string Heat = "INGESTION_ON_FIRE", Cold = "INGESTION_FREEZING";
	internal const string NightVision = "NIGHTVISION", Trip = "TRIP";
	internal const string CurseCloud = "CURSE_CLOUD", PolymorphProtection = "PROTECTION_POLYMORPH", Mammi = "MAMMI_EATER";
	private const double TicksPerSecond = 60, NormalizedSeconds = 60;

	internal double At(uint tick) => Math.Max(0, RawSeconds - unchecked(tick - SampledAt) / TicksPerSecond);

	internal IngestionCause CauseAt(uint tick) => At(tick) > 0 ? Cause : default;

	internal IngestionDose Drink(uint tick, double cells, float amount, ushort material = 0)
	{
		double remaining = At(tick);
		double added = Math.Max(0, cells * amount);
		IngestionCause cause = remaining > 0 ? Cause : default;
		if (added > 0 && material != 0)
			cause = new(material, cause.Mixed || cause.Material != 0 && cause.Material != material);
		return new(remaining + added, tick, cause);
	}

	internal float Normalized(uint tick) => (float)(At(tick) / NormalizedSeconds);

	internal StatusInfo ActiveStatus(StatusList statuses, string id, uint tick) =>
		At(tick) > 0 ? statuses?.AtAmount(id, Normalized(tick)) : null;

	internal int FramesAtOrAbove(uint tick, float threshold)
	{
		double remaining = (At(tick) - threshold * NormalizedSeconds) * TicksPerSecond;
		return remaining < 0 ? 0 : (int)Math.Min(int.MaxValue, Math.Floor(remaining) + 1);
	}
}
