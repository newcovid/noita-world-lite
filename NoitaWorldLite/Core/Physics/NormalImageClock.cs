using System;

namespace NoitaWorld.Core.Physics;

/// <summary>The retained single-precision world time used by native visual updates and the normal-image sweep.</summary>
public sealed class NormalImageClock
{
	public float Seconds { get; private set; }

	// The native pass adds the float once per world update; the native pass saves its bits.
	public void Tick() => Seconds += WorldScale.FixedDeltaSeconds;

	public bool TryRestore(float seconds)
	{
		if (!float.IsFinite(seconds) || seconds < 0) return false;
		Seconds = seconds;
		return true;
	}
}
