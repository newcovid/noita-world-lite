using System;

namespace NoitaWorld.Core.Cells;

internal static class ParticleRaster
{
	internal const float MaxLength = 12f;

	// The native pass rounds the current position before anchoring a render_on_grid streak.
	internal static int GridAnchor(float coordinate) => (int)(coordinate + 0.5f);

	// The native pass snaps the point anchor with a signed floor rule.
	internal static float PointAnchor(float coordinate) => MathF.Floor(coordinate + (coordinate >= -.5f ? 1f : 0f));

	/// <summary>Native long particle geometry: displacement from the previous frame, in Noita pixels.</summary>
	internal static (float Length, float Angle) Long(float dx, float dy)
	{
		float distance = MathF.Sqrt(dx * dx + dy * dy);
		return (MathF.Min(MaxLength, distance + 1f), distance > 0f ? MathF.Atan2(dy, dx) : 0f);
	}
}
