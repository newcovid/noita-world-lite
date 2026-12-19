using System;

namespace NoitaWorld.Core.Cells;

internal enum SurfaceCell { Open, Solid, Rigid }

/// <summary>GetSurfaceNormal, sampling the native grid rays from a common origin.</summary>
internal static class CellSurfaceNormal
{
	internal static (bool found, float nx, float ny, float distance) Sample<T>(float x, float y, float length, int count,
		T context, Func<T, int, int, SurfaceCell> cell)
	{
		if (count <= 0 || !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(length))
			return (false, 0, 0, 0);

		bool inside = cell(context, (int)x, (int)y) == SurfaceCell.Solid;
		var ray = (context, cell, inside);
		float angleStep = MathF.Tau / count;
		float sumX = 0, sumY = 0;
		int hitCount = 0;
		for (int i = 0; i < count; i++) {
			float angle = angleStep * i;
			float dx = -length * (float)Math.Sin(angle);
			float dy = length * (float)Math.Cos(angle);
			if (!CellRay.Walk(x, y, x + dx, y + dy, ray, static (r, cx, cy, endpointOnly) => {
				SurfaceCell sample = r.cell(r.context, cx, cy);
				if (r.inside) return sample == SurfaceCell.Solid;
				return sample == SurfaceCell.Open || endpointOnly && sample == SurfaceCell.Rigid;
			}, out _, out _, out _, out _)) continue;

			// The original adds the ray's full vector for each crossing, irrespective of the hit distance.
			sumX += inside ? -dx : dx;
			sumY += inside ? -dy : dy;
			hitCount++;
		}

		if (hitCount == 0) return (false, 0, 0, 0);
		float magnitude = MathF.Sqrt(sumX * sumX + sumY * sumY);
		float distance = magnitude / hitCount;
		if (inside) distance = -distance;
		return magnitude == 0 ? (true, 0, 0, distance) : (true, sumX / magnitude, sumY / magnitude, distance);
	}
}
