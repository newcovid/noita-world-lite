using System;

namespace NoitaWorld.Core.Cells;

/// <summary>The first occupied cell along black hole pass's integer-ended ray.</summary>
public static class BlackHoleRay
{
	/// <summary>Up to 100 initial directions, then eight rays on each side of the first cell hit.</summary>
	public static int Erode(float cx, float cy, float radius, Func<float> angle, Func<int, int, bool> occupied, Action<int, int> consume)
	{
		int sx = (int)cx, sy = (int)cy, hx = 0, hy = 0;
		bool hit = false;
		for (int i = 0; i < 100; i++) {
			float a = angle();
			if (First(sx, sy, (int)(cx + MathF.Cos(a) * radius), (int)(cy + MathF.Sin(a) * radius), occupied, out hx, out hy)) { hit = true; break; }
		}
		if (!hit) return 0;
		consume(hx, hy);
		int count = 1;
		// Native chooses the fan axis from the absolute world hit coordinates, not the offset from the centre.
		bool vertical = Math.Abs(hx) > Math.Abs(hy);
		for (int i = 1; i <= 8; i++)
			foreach (int side in new[] { 1, -1 }) {
				float dx = hx + (vertical ? 0 : i * side) - cx, dy = hy + (vertical ? i * side : 0) - cy;
				float length = MathF.Sqrt(dx * dx + dy * dy);
				if (length > 0) { dx /= length; dy /= length; }
				if (First(sx, sy, (int)(cx + dx * radius), (int)(cy + dy * radius), occupied, out int x, out int y)) {
					consume(x, y); count++;
				}
			}
		return count;
	}

	public static bool First(int x0, int y0, int x1, int y1, Func<int, int, bool> occupied, out int hitX, out int hitY)
	{
		float dx = x1 - x0, dy = y1 - y0;
		float lengthSquared = dx * dx + dy * dy;
		int limit = (int)(lengthSquared + 0.5f);
		hitX = x1; hitY = y1;
		if (limit < 1) return occupied(x1, y1);
		float length = MathF.Sqrt(lengthSquared);
		dx /= length; dy /= length;
		float x = x0, y = y0;
		hitX = x0; hitY = y0;
		for (int step = 0; ; ) {
			int ix = hitX - x0, iy = hitY - y0;
			if (ix * ix + iy * iy >= limit) {
				hitX = x1; hitY = y1; return false;
			}
			x += dx; y += dy;
			hitX = (int)x; hitY = (int)y;
			if (++step > 1024) return false;
			// Native checks every step, including repeated cells; progress uses the truncated cell coordinates.
			if (occupied(hitX, hitY)) return true;
		}
	}
}
