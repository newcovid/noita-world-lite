using System;

namespace NoitaWorld.Core.Entities;

/// <summary>The keyframe clock of Noita's particle emitter pass image branch.</summary>
internal static class EmitterImageClock
{
	/// <summary>Each scheduled pulse includes both truncated endpoints. Wrap affects the following pulse.</summary>
	public static (int First, int Last) Advance(ref float time, float speed, int lastFrame, bool loop)
	{
		int first = (int)time;
		float next = time + speed;
		int last = (int)next;
		time = last > lastFrame ? (loop ? 0 : -1) : next;
		return (first, Math.Min(last, lastFrame));
	}

	/// <summary>Estimate a replica's initial clock from elapsed pulses without replaying their particles.</summary>
	public static float Seek(float time, float speed, int lastFrame, bool loop, long pulses)
	{
		if (pulses == 0 || speed <= 0 || time < 0)
			return time;
		double firstWrap = Math.Max(1, Math.Ceiling((lastFrame + 1d - time) / speed));
		if (pulses < firstWrap)
			return (float)(time + pulses * (double)speed);
		if (!loop)
			return -1;
		double cycle = Math.Ceiling((lastFrame + 1d) / speed);
		return (float)(((pulses - firstWrap) % cycle) * speed);
	}
}
