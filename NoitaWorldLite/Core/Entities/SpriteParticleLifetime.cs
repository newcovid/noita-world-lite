using System;

namespace NoitaWorld.Core.Entities;

internal static class SpriteParticleLifetime
{
	private static readonly float[] Ages = BuildAges();

	// The native pass accumulates single-precision seconds from the update after the birth presentation. The stored
	// lifetime includes the rendered birth frame, where the Lite instance starts at age 1.
	internal static int AuthoredTicks(float seconds)
	{
		if (!(seconds > 0))
			return 0;
		int age = Array.BinarySearch(Ages, seconds);
		return Math.Min(ushort.MaxValue, (age < 0 ? ~age : age) + 1);
	}

	// zero takes one cycle of the selected animation, including looping animations.: the signed random lifetime is
	// added in seconds, with both endpoints reachable.
	internal static int AutomaticTicks(RectAnimation animation, float randomMin, float randomMax, int roll15)
	{
		float seconds = animation == null ? 0f : animation.FrameCount * animation.FrameWait;
		float low = Math.Min(randomMin, randomMax), high = Math.Max(randomMin, randomMax);
		seconds += low + (high - low) * (roll15 / NoitaRandom.LcgScale);
		return AuthoredTicks(seconds);
	}

	// The delay is a separate countdown. On the update where it crosses zero, the particle advances and draws.
	internal static int DelayTicks(float delay)
	{
		int ticks = 0;
		while (delay > 0f && ticks < ushort.MaxValue) {
			delay -= WorldScale.NoitaEntityDelta;
			ticks++;
		}
		return ticks;
	}

	private static float[] BuildAges()
	{
		var ages = new float[ushort.MaxValue];
		for (int i = 1; i < ages.Length; i++)
			ages[i] = ages[i - 1] + WorldScale.NoitaEntityDelta;
		return ages;
	}
}
