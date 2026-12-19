using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Finite blood carried by BLOOD_EXPLOSION / BLOOD_SPRAY body parts (death handling). Mass is in native Box2D
/// units. The birth budget is fixed before either inventory emitter starts consuming it.
/// </summary>
public static class RagdollBloodRules
{
	public const int BloodExplosion = 2, BloodSpray = 3;
	public const double MinimumMass = 0.009999999776482582;
	public const float OrdinaryMultiplier = 2;

	public static bool Bleeds(int ragdollFx) => ragdollFx is BloodExplosion or BloodSpray;

	/// <summary>
	/// truncate the per-part absolute share (or mass × 1000), truncate governor × magic multiplier, multiply those
	/// integers, then vary by U[0.8,1.2] and truncate again. blood_multiplier belongs to hit blood only.
	/// </summary>
	public static int Budget(int ragdollFx, double mass, double totalMass, int absolute, float magicMultiplier,
		int governor, float unit)
	{
		if (!Bleeds(ragdollFx) || !double.IsFinite(mass) || mass < MinimumMass ||
			!float.IsFinite(magicMultiplier) || magicMultiplier <= 0 || governor <= 0) return 0;
		double basis = absolute >= 0 && totalMass > 0 && double.IsFinite(totalMass)
			? mass / totalMass * absolute : mass * 1000;
		int whole = Whole(basis), scale = Whole((float)governor * magicMultiplier);
		return Whole((0.8f + 0.40000003576278687f * Math.Clamp(unit, 0, 1)) * (float)((double)scale * whole));
	}

	private static int Whole(double value) => !double.IsFinite(value) || value <= 0 ? 0 :
		value >= int.MaxValue ? int.MaxValue : (int)value;

	public readonly record struct VelocityRange(float XMin, float XMax, float YMin, float YMax);

	/// <summary>The birth velocity ranges, in Noita px/s: mass × U[360,1200] × U[.7,1.1], outward from the cut.</summary>
	public static VelocityRange Velocities(double mass, float directionX, float directionY, Func<float> unit)
	{
		float length = MathF.Sqrt(directionX * directionX + directionY * directionY);
		float x = length > 0 ? directionX / length : 0, y = length > 0 ? directionY / length : 0;
		x *= 0.85f + 0.2999999523162842f * unit();
		y *= 0.85f + 0.2999999523162842f * unit();
		float pressure = (360f + unit() * 840f) * (float)mass;
		pressure *= 0.7f + unit() * (1.1f - 0.7f);
		x *= pressure; y *= pressure;
		return new((0.8f + unit() * 0.19999998807907104f) * x, (1f + unit() * 0.20000004768371582f) * x,
			(0.8f + unit() * 0.19999998807907104f) * y, (1f + unit() * 0.20000004768371582f) * y);
	}

	/// <summary>Saved inventory and emitter clocks. A private native LCG stream makes save/restore continue the same pulse.</summary>
	public sealed class Store
	{
		public int Initial, Remaining, RealWait, CosmeticWait;
		public uint RandomState;
		public bool Cosmetic;
		public bool RealSelected, CosmeticSelected;
	}

	public readonly record struct Pulse(int Real, float RealFullness, int Cosmetic, float CosmeticFullness, bool Remove);

	/// <summary>
	/// The two emitters share one finite inventory. Counts are 1..3; real interval is 1..2 frames, or 3..5 with a cosmetic
	/// companion whose interval remains 1..2. An undersized final balance waits for a fitting count. Empty inventories
	/// are cleaned on a 15-in-101 per-frame roll, after their final emission.
	/// </summary>
	public static Pulse Tick(Store store)
	{
		store.Remaining = Math.Max(0, store.Remaining);
		int real = Take(ref store.RealWait, ref store.RealSelected, store.Cosmetic ? 3 : 1, store.Cosmetic ? 5 : 2, out float realFullness);
		float cosmeticFullness = 0;
		int cosmetic = store.Cosmetic ? Take(ref store.CosmeticWait, ref store.CosmeticSelected, 1, 2, out cosmeticFullness) : 0;
		bool remove = store.Remaining == 0 && Next(ref store.RandomState, 101) < 15;
		return new(real, realFullness, cosmetic, cosmeticFullness, remove);

		int Take(ref int wait, ref bool selected, int min, int max, out float fullness)
		{
			fullness = 0;
			if (wait-- > 0) return 0;
			wait = min + Next(ref store.RandomState, max - min + 1) - 1;
			int count = 1 + Next(ref store.RandomState, 3);
			if (store.Remaining < count) { selected = false; return 0; }
			// An already selected material reports total-count; choosing a material reports the eligible total.
			// This emitter has exactly one material, so its eligible total is its balance before this pulse.
			fullness = store.Initial > 0 ? (float)(store.Remaining - (selected ? count : 0)) / store.Initial : 1;
			selected = true;
			store.Remaining -= count;
			return count;
		}
	}

	/// <summary>Noita's native (non-Lua) engine random stream: 15 useful bits after each 32-bit LCG step.</summary>
	public static int Next(ref uint state, int exclusive) => NoitaRandom.EngineRoll15(ref state) % exclusive;

	public static float Unit(ref uint state) => NoitaRandom.EngineUnit(ref state);
}
