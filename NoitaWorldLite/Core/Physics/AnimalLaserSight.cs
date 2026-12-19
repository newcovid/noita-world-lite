using System;
using System.Numerics;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The non-damaging sight callback: one chance per visited cell, near-half fade-in and half-pixel jitter.</summary>
public static class AnimalLaserSight
{
	public static void Trace(AnimalRangedAim.SightRay ray, ILaserTarget terrain, Func<int> rand15, Func<float> lifetimeUnit, Action<Vector2, float> emit)
	{
		if (ray.Length <= 0 || ray.Direction == Vector2.Zero) return;
		Vector2 normal = new(-ray.Direction.Y * .5f, ray.Direction.X * .5f);
		CellRay.Walk(ray.Start.X, ray.Start.Y, ray.End.X, ray.End.Y, (x, y) => {
			// The native callback attempts particles before checking the stopping cell.
			if (rand15() % 101 < 20) {
				float distance = Vector2.Distance(ray.Start, new(x, y));
				bool visible = distance >= ray.Length * .5f || rand15() / NoitaRandom.LcgScale < MathF.Sqrt(distance / ray.Length) * .5f;
				if (visible) {
					Vector2 position = new Vector2(x + .5f, y + .5f) + normal * (rand15() / NoitaRandom.LcgScale * 2 - 1);
					// The native pass adds the half pixel and chooses a uniform .01..05-second lifetime.
					emit(position, (.01f + lifetimeUnit() * .04f) * WorldScale.TicksPerSecond);
				}
			}
			return !terrain.Stops(x, y);
		}, out _, out _);
	}
}
