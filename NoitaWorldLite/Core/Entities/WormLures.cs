using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>An entry of Noita's worm attractor or detractor list this frame: who put it there, where, and how far it reaches (Noita px).</summary>
public readonly record struct WormLure(int Id, float X, float Y, float Radius, float MaxDistance = float.PositiveInfinity);

/// <summary>
/// What draws a worm and what keeps it away (worm AI pass): every frame each entity with WORM_ATTRACTOR, and each
/// WormAttractorComponent with a positive direction, puts its position on the attractor list; WORM_DETRACTOR puts
/// its position with radius 50, a WormAttractorComponent with a negative direction its position and radius, on the
/// detractor list. A worm's target point, once it has picked its prey or a random spot, is pushed out of every
/// detractor whose circle holds the worm or the point, onto the circle's edge on the worm's side; pushed by more
/// than one, the worm forgets its prey and looks again at once. Then the nearest attractor further than 1 px
/// becomes its target point, at min(distance / (50 + 5·sin(id / 2 + frame / 60)), max_speed).
/// </summary>
public static class WormLures
{
	/// <summary>The radius WORM_DETRACTOR keeps worms from (Noita px).</summary>
	public const float DetractorEffectRadius = 50;

	/// <summary>The nearest entry to (x, y) further than √<paramref name="minD2"/>, or null.</summary>
	public static WormLure? Nearest(IEnumerable<WormLure> lures, float x, float y, float minD2 = -1)
	{
		WormLure? best = null;
		float bestD2 = float.MaxValue;
		foreach (WormLure l in lures) {
			float d2 = (l.X - x) * (l.X - x) + (l.Y - y) * (l.Y - y);
			if (d2 > minD2 && d2 < bestD2 && d2 <= l.MaxDistance * l.MaxDistance) {
				best = l;
				bestD2 = d2;
			}
		}
		return best;
	}

	/// <summary>
	/// A worm at (<paramref name="wx"/>, <paramref name="wy"/>) going for (<paramref name="tx"/>, <paramref name="ty"/>):
	/// where it goes for after the detractors, and how many pushed it.
	/// </summary>
	public static (float x, float y, int hits) Detract(float wx, float wy, float tx, float ty, IEnumerable<WormLure> detractors)
	{
		int hits = 0;
		foreach (WormLure d in detractors) {
			float r2 = d.Radius * d.Radius;
			if ((wx - d.X) * (wx - d.X) + (wy - d.Y) * (wy - d.Y) >= r2 && (tx - d.X) * (tx - d.X) + (ty - d.Y) * (ty - d.Y) >= r2)
				continue;
			float dx = wx - d.X, dy = wy - d.Y, len = MathF.Sqrt(dx * dx + dy * dy);
			float ux = len > 0 ? dx / len : 0, uy = len > 0 ? dy / len : 0;
			tx = d.X + ux * d.Radius;
			ty = d.Y + uy * d.Radius;
			hits++;
		}
		return (tx, ty, hits);
	}

	/// <summary>
	/// The attractor a worm (entity <paramref name="id"/>) goes for this <paramref name="frame"/> and its speed (Noita px a
	/// frame, at most <paramref name="maxSpeed"/>), or null when there is none further than 1 px.
	/// </summary>
	public static (float x, float y, float speed)? Attract(float wx, float wy, int id, long frame, float maxSpeed, IEnumerable<WormLure> attractors)
	{
		if (Nearest(attractors, wx, wy, 1) is not { } a)
			return null;
		float k = MathF.Sin(id * 0.5f + frame / WorldScale.TicksPerSecondF) * 5 + 50;
		float d = MathF.Sqrt((a.X - wx) * (a.X - wx) + (a.Y - wy) * (a.Y - wy));
		return (a.X, a.Y, Math.Min(d / k, maxSpeed));
	}
}
