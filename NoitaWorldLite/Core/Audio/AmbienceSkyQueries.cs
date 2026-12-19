using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Audio;

/// <summary>Eight nearby skylight queries used by the ambience event.</summary>
internal static class AmbienceSkyQueries
{
	internal const int Count = 8;

	// Capture a query sequence at the simulation boundary. Playback can sample it without touching the engine stream.
	internal static uint Capture(ref uint engine)
	{
		uint first = engine;
		for (int i = 0; i < Count * 2; i++) NoitaRandom.EngineRoll15(ref engine);
		return first;
	}

	internal static Vec2 Position(ref uint queries, float x, float y)
	{
		float angle = NoitaRandom.EngineUnit(ref queries) * (2f * MathF.PI);
		float radius = NoitaRandom.EngineUnit(ref queries) * 184f + 16f;
		return new(x + (float)Math.Cos(angle) * radius, y + (float)Math.Sin(angle) * radius);
	}
}
