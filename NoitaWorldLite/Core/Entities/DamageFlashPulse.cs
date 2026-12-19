using System;

namespace NoitaWorld.Core.Entities;

public enum DamageFlashKind : byte
{
	Ordinary,
	Material,
	Fire,
	Radioactive,
}

/// <summary>The player damage screen pulse in Noita.</summary>
public struct DamageFlashPulse
{
	public float Amplitude { get; private set; }
	public float Fade { get; private set; } = 1f;

	public DamageFlashPulse() { }

	public static DamageFlashKind KindOf(string type) => NewGamePlusRules.TypeName(type) switch {
		"material" => DamageFlashKind.Material,
		"fire" => DamageFlashKind.Fire,
		"radioactive" => DamageFlashKind.Radioactive,
		_ => DamageFlashKind.Ordinary,
	};

	public void Apply(float damage, DamageFlashKind kind, float random)
	{
		if (damage <= 0f)
			return;
		float strength = 0.8f + 0.2f * random;
		switch (kind) {
			case DamageFlashKind.Material:
				if (Amplitude < 0.5f)
					Amplitude = MathF.Min(1f, Amplitude + strength * MathF.Max(damage, 0.01f) * 10f);
				break;
			case DamageFlashKind.Fire:
				if (Amplitude < 0.25f)
					Amplitude = MathF.Min(1f, Amplitude + strength * damage * 5f);
				break;
			default:
				float hit = strength * damage * (kind == DamageFlashKind.Radioactive ? 5f : 1f);
				Amplitude = MathF.Min(1f, MathF.Max(Amplitude, hit));
				Fade = MathF.Min(Fade, MathF.Max(0.2f, 1f - Amplitude));
				break;
		}
	}

	public void Advance(float elapsed, bool dead)
	{
		if (Amplitude <= 0f)
			return;
		Amplitude = MathF.Max(0f, Amplitude - Fade * elapsed * (dead ? 5f : 1f));
		if (Amplitude < 0.001f)
			Fade = 1f;
	}
}

/// <summary>Unsettled host HP with enough provenance to classify a later whole-HP flash.</summary>
internal readonly record struct DamageFraction(double Amount, DamageFlashKind Kind)
{
	public DamageFraction Add(double damage, DamageFlashKind kind, out int whole, out DamageFlashKind flashKind)
	{
		double total = Amount + damage;
		whole = (int)Math.Clamp(Math.Truncate(total), int.MinValue + 1, int.MaxValue);
		flashKind = DamageFlashKind.Ordinary;
		if (whole > 0) {
			// The current source can account for a whole decrement it could settle on its own.
			if (damage >= whole || Amount <= 0)
				flashKind = kind;
			else if (damage <= 0 || Kind == kind)
				flashKind = Kind;
		}

		double remainder = total - whole;
		if (remainder <= 0)
			return new(remainder, DamageFlashKind.Ordinary);
		if (Amount <= 0)
			return new(remainder, kind);
		if (damage <= whole || Kind == kind)
			return new(remainder, Kind);
		return new(remainder, DamageFlashKind.Ordinary);
	}
}
