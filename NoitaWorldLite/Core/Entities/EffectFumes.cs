using System;
using NoitaWorld.Core.WorldGen;

namespace NoitaWorld.Core.Entities;

internal static class EffectFumes
{
	internal static bool Handles(string id) => id is "FARTS" or "RAINBOW_FARTS";

	internal static bool Emitting(int age, long worldFrame, bool emitting)
	{
		// the native noise gate leaves the emitter's previous state in place between writes.
		if (WangNoise.SimplexD(age * .05f, worldFrame * .000423f + 1f) < .73f) return emitting;
		return (float)Math.Sin(age * .25f) >= 0;
	}
}
