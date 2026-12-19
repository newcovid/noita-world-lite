using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// How many particles a ParticleEmitterComponent emits at once and where (particle emitter pass): count_min..max,
/// at most PARTICLE_EMITTER_MAX_PARTICLES; a trail emits ceil(distance / trail_gap) instead (the rolled count when
/// trail_gap is 0), the first at the last emission's position, each a step of distance / count further.
/// </summary>
public static class EmitterCount
{
	/// <summary>Noita's PARTICLE_EMITTER_MAX_PARTICLES (its default; magic_numbers.xml leaves it).</summary>
	public const int MaxParticles = 100000;

	/// <summary>Positions in Noita px.</summary>
	public static (int count, float x0, float y0, float stepX, float stepY) Plan(int rolled, bool trail, float lastX, float lastY,
		float x, float y, float trailGap)
	{
		int count = Math.Min(rolled, MaxParticles);
		if (!trail)
			return (count, x, y, 0, 0);
		float dx = x - lastX, dy = y - lastY;
		if (trailGap > 0)
			count = (int)Math.Min(MaxParticles, MathF.Ceiling(MathF.Sqrt(dx * dx + dy * dy) / trailGap));
		return count > 0 ? (count, lastX, lastY, dx / count, dy / count) : (0, lastX, lastY, 0, 0);
	}
}
