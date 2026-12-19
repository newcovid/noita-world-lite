using System;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Display cooldowns age in transit. The server still checks its own simulation frame on every cast.</summary>
public static class CastFeedback
{
	public static int Remaining(int frames, double milliseconds) =>
		Math.Max(0, frames - (int)(Math.Clamp(double.IsFinite(milliseconds) ? milliseconds : 0, 0, 5000) * 60 / 1000));
}
