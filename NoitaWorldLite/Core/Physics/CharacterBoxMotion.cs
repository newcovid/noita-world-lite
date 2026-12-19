using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>character data pass's platforming_type 0 movement, before the collision-trigger and Body1 systems.</summary>
internal static class CharacterBoxMotion
{
	internal readonly record struct Cell(bool Solid, bool Slippery);
	private readonly record struct Hit(int X, int Y, bool Slippery);
	private readonly record struct Motion(Vector2 Position, Vec2 Velocity, bool Grounded, bool Slippery);

	internal static Vector2 Advance<T>(NoitaComponent character, Vector2 start, T context, Func<T, int, int, Cell> sample, float dt)
	{
		Motion motion = Solve(character, start, context, sample, dt);
		character.Set("is_on_ground", motion.Grounded);
		character.Set("is_on_slippery_ground", motion.Slippery);
		if (character.B("dont_update_velocity_and_xform")) return start;
		character.Set("mVelocity", motion.Velocity);
		return motion.Position;
	}

	internal static Vector2 ProjectPosition<T>(NoitaComponent character, Vector2 start, T context, Func<T, int, int, Cell> sample, float dt) =>
		character.B("dont_update_velocity_and_xform") ? start : Solve(character, start, context, sample, dt).Position;

	private static Motion Solve<T>(NoitaComponent character, Vector2 start, T context, Func<T, int, int, Cell> sample, float dt)
	{
		Vec2 velocity = character.V("mVelocity");
		float left = character.F("collision_aabb_min_x", -2f), right = character.F("collision_aabb_max_x", 2f);
		float top = character.F("collision_aabb_min_y", -3f), bottom = character.F("collision_aabb_max_y", 3f);
		float climb = character.I("climb_over_y", 4);
		float maxX = character.I("check_collision_max_size_x", 4), maxY = character.I("check_collision_max_size_y", 4);
		float x = Proposed(start.X, velocity.X, maxX, dt);
		float y = Proposed(start.Y, velocity.Y, maxY, dt);
		float vx = velocity.X, vy = velocity.Y;
		if (vx != 0f) {
			int side = vx > 0f ? 1 : -1;
			float edge = side > 0 ? right : left;
			if (Scan(context, sample, start.X + edge, start.Y + top + 1f, x + edge, start.Y + bottom - climb,
				side, columns: true) is { } wall) {
				x = wall.X - edge - side * .1f;
				vx = 0f;
			}
		}

		float fromX = x + left, toX = x + right;
		float sideTop = y + top, sideBottom = (y + bottom - climb) - 2f;
		bool widen = Scan(context, sample, fromX - 1f, sideTop, fromX, sideBottom, 1, columns: false).HasValue ||
			Scan(context, sample, toX, sideTop, toX + 1f, sideBottom, 1, columns: false).HasValue;
		if (widen) { fromX -= 1f; toX += 1f; }

		bool grounded = false, slippery = false;
		if (vy >= 0f) {
			var support = Scan(context, sample, fromX, (bottom + start.Y - climb) - 1f, toX,
				y + bottom + 1f, 1, columns: false);
			if (support is { } floor) {
				float floorY = floor.Y - bottom;
				float headY = floorY + top;
				if (Scan(context, sample, fromX, headY, toX, headY + 1f, -1, columns: false) == null)
					y = floorY;
				else if (floorY < start.Y) {
					(x, y) = (start.X, start.Y);
					vx = 0f;
				}
				if (vy > 0f) {
					grounded = true;
					slippery = floor.Slippery;
					vy = dt * character.F("gravity");
				}
			}
		}
		else if (Scan(context, sample, fromX, y + top, toX, start.Y + top, -1, columns: false) is { } ceiling) {
			y = ceiling.Y - top;
			vy = 0f;
		}

		return new(new Vector2(x, y), new Vec2(vx, vy), grounded, slippery);
	}

	private static float Proposed(float start, float speed, float limit, float dt)
	{
		float next = start + dt * speed;
		return MathF.Abs(next - start) > limit ? start + MathF.CopySign(limit, speed) : next;
	}

	// The native passes scan both inclusive bounds after truncating toward zero.
	private static Hit? Scan<T>(T context, Func<T, int, int, Cell> sample, float x0, float y0, float x1, float y1,
		int direction, bool columns)
	{
		int left = (int)Math.Min(x0, x1), right = (int)Math.Max(x0, x1);
		int top = (int)Math.Min(y0, y1), bottom = (int)Math.Max(y0, y1);
		int majorLow = columns ? left : top, majorHigh = columns ? right : bottom;
		int minorLow = columns ? top : left, minorHigh = columns ? bottom : right;
		int first = direction > 0 ? majorLow : majorHigh;
		int afterLast = direction > 0 ? majorHigh + 1 : majorLow - 1;
		for (int major = first; major != afterLast; major += direction)
			for (int minor = minorLow; minor <= minorHigh; minor++) {
				int x = columns ? major : minor, y = columns ? minor : major;
				Cell cell = sample(context, x, y);
				if (!cell.Solid) continue;
				// The native pass ignores an isolated cell.
				if (sample(context, x, y + 1).Solid || sample(context, x - 1, y).Solid ||
					sample(context, x + 1, y).Solid || sample(context, x, y - 1).Solid)
					return new Hit(x, y, cell.Slippery);
			}
		return null;
	}
}
