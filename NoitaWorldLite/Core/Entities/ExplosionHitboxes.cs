using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Entities;

internal static class ExplosionHitboxes
{
	// The native spatial query uses a half-open square, then the native pass tests the origin against the circle.
	internal static bool InRange(float dx, float dy, float radius) =>
		dx >= -radius && dx < radius && dy >= -radius && dy < radius && dx * dx + dy * dy <= radius * radius;

	internal static float Multiplier(NoitaEntity target, float x, float y, float radius, Blast rays)
	{
		float dx = target.X - x, dy = target.Y - y, distance2 = dx * dx + dy * dy;
		float Reach(float sx, float sy) => rays == null ? radius * radius : rays.Reach2[Blast.Sector(sx, sy)];
		bool visibleOrigin = distance2 < Reach(dx, dy);
		bool hasHitbox = false;
		float highest = 0;
		foreach (NoitaComponent box in target.Components) {
			if (box.TypeName != "HitboxComponent") continue;
			hasHitbox = true;
			if (!box.Enabled) continue;
			float multiplier = box.F("damage_multiplier", 1);
			if (highest >= multiplier) continue;
			if (visibleOrigin) { highest = multiplier; continue; }
			// The native pass samples directions to the four authored corners, then interior points every ten pixels. Each
			// sample compares the squared *origin* distance to the reach in that direction.
			float left = target.X + box.F("aabb_min_x", -5), right = target.X + box.F("aabb_max_x", 5);
			float top = target.Y + box.F("aabb_min_y", -5), bottom = target.Y + box.F("aabb_max_y", 5);
			if (distance2 < Reach(left - x, top - y) || distance2 < Reach(right - x, top - y) ||
				distance2 < Reach(left - x, bottom - y) || distance2 < Reach(right - x, bottom - y)) {
				highest = multiplier;
				continue;
			}
			for (float sx = left + 10; sx < right - 10 && highest < multiplier; sx += 10)
				for (float sy = top + 10; sy < bottom - 10; sy += 10)
					if (distance2 < Reach(sx - x, sy - y)) { highest = multiplier; break; }
		}
		// The no-Hitbox branch selects the opposite comparison for the origin.
		return hasHitbox ? highest : visibleOrigin ? 0 : 1;
	}
}
