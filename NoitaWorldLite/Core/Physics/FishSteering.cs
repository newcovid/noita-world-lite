using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The ordinary AdvancedFishAI worker, in native pixels.</summary>
internal static class FishSteering
{
	internal static float Turn(float angle, Vector2 motion, float dt)
	{
		if (motion.LengthSquared() <= .01f) return angle;
		float difference = MathF.IEEERemainder(MathF.Atan2(motion.Y, motion.X) - angle, MathF.Tau);
		return MathF.IEEERemainder(angle + Math.Clamp(difference, -1f, 1f) * dt * 10f, MathF.Tau);
	}

	internal static Vector2 SampleOffset(Vector2 previous, bool hasDirection, float minimum, float maximum, ref uint random)
	{
		float angle;
		if (hasDirection) {
			angle = MathF.Atan2(previous.Y, previous.X) + NoitaRandom.EngineUnit(ref random) * (.2f * MathF.PI) - .1f * MathF.PI;
		}
		else {
			bool mostlyHorizontal = NoitaRandom.EngineRange(ref random, 1, 100) < 76;
			if (mostlyHorizontal) {
				angle = NoitaRandom.EngineRange(ref random, 1, 100) < 51 ? 0f : MathF.PI;
				angle += (NoitaRandom.EngineUnit(ref random) * MathF.Tau - MathF.PI) * .05f;
			}
			else angle = NoitaRandom.EngineUnit(ref random) * MathF.Tau;
		}
		float distance = minimum + NoitaRandom.EngineUnit(ref random) * (maximum - minimum);
		return new((int)(MathF.Cos(angle) * distance), (int)(MathF.Sin(angle) * distance));
	}

	internal static bool Admits(int liquidPixels, byte clearance, int? liquidAbove) =>
		liquidPixels > 8 && clearance >= 5 && liquidAbove is null or > 8;

	internal static bool Steers(float targetDistance, int sampledLiquid) => targetDistance > 8 && sampledLiquid > 0;
}
