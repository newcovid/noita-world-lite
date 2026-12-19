using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>Noita's lightning pass trail: biased random segments, each scanned in unit steps before it is drawn.</summary>
public static class LightningTrace
{
	public static bool Cast(Vec2 from, Vec2 to, Func<float> random, Func<int, int, bool> blocks,
		Action<Vec2, Vec2> draw, out Vec2 hit)
	{
		float dx = to.X - from.X, dy = to.Y - from.Y;
		float left = dx * dx + dy * dy, aim = MathF.Atan2(dy, dx), angle = aim, walked = 0;
		Vec2 p = from;
		for (int i = 0; left >= 225 && walked < 512 && i < 512; i++) {
			float length = Math.Min(5 + random() * 20, MathF.Sqrt(left)), turn = random();
			angle += aim > angle ? turn * .65f - .15f : angle > aim ? -(turn * .65f - .15f) : turn * .4f - .2f;
			Vec2 next = new(p.X + length * MathF.Cos(angle), p.Y + length * MathF.Sin(angle));
			dx = to.X - next.X; dy = to.Y - next.Y;
			float remaining = dx * dx + dy * dy;
			if (remaining > left) continue;
			if (Segment(p, next, blocks, draw, out hit)) return true;
			p = next; left = remaining; walked += length;
		}
		return Segment(p, to, blocks, draw, out hit);
	}

	private static bool Segment(Vec2 a, Vec2 b, Func<int, int, bool> blocks, Action<Vec2, Vec2> draw, out Vec2 hit)
	{
		float dx = b.X - a.X, dy = b.Y - a.Y, length = MathF.Sqrt(dx * dx + dy * dy);
		if (length > 0) {
			dx /= length; dy /= length;
			for (int i = 0; i < length; i++) {
				Vec2 p = new(a.X + i * dx, a.Y + i * dy);
				if (!blocks((int)p.X, (int)p.Y)) continue;
				hit = p; draw?.Invoke(a, p); return true;
			}
		}
		hit = b; draw?.Invoke(a, b); return false;
	}
}
