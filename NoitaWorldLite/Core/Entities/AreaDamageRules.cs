using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Entities;

/// <summary>Area damage pass and its tagged point query, in Noita units.</summary>
public static class AreaDamageRules
{
	// The native divisor uses the global frame, not the component's age. A zero divisor is invalid native input.
	public static bool Due(long frame, int interval) => interval > 0 && frame % interval == 0;

	// The native passes reject dying IDs in both the explicit and Projectile.mWhoShot paths.
	public static NoitaEntity Responsible(NoitaEntity source, NoitaEntity explicitEntity, NoitaEntity shooter) =>
		Living(explicitEntity) ? explicitEntity : Living(shooter) ? shooter : source;

	private static bool Living(NoitaEntity entity) => entity?.Alive == true && !entity.Dying && !entity.DeathSent && !entity.Wreck;

	public static bool Contains(NoitaComponent area, float x, float y)
	{
		Vec2 min = area.V("aabb_min"), max = area.V("aabb_max");
		float x0 = area.Entity.X + min.X, y0 = area.Entity.Y + min.Y;
		float x1 = area.Entity.X + max.X, y1 = area.Entity.Y + max.Y;
		// Native tests the target transform, with an inclusive minimum and exclusive maximum.
		if (!(x >= x0 && x < x1 && y >= y0 && y < y1)) return false;
		float radius = area.F("circle_radius"), radiusSquared = radius * radius;
		if (radiusSquared == 0) return true;
		float dx = x - (x0 + x1) * .5f, dy = y - (y0 + y1) * .5f;
		return dx * dx + dy * dy < radiusSquared;
	}

	public static bool Eligible(NoitaComponent area, NoitaEntity target)
	{
		if (target?.Alive != true || target.Dying || target.DeathSent || target.Wreck || target == area.Entity ||
			!target.HasTag(area.S("entities_with_tag", "mortal")) || target.First("DamageModelComponent") == null ||
			!Contains(area, target.X, target.Y)) return false;
		// The native comparison reads GenomeData on these two entities, not the responsible shooter or parent.
		return area.Entity.First("GenomeDataComponent") == null || target.First("GenomeDataComponent") == null ||
			CreatureAllegiance.Herd(area.Entity) != CreatureAllegiance.Herd(target);
	}

	public static string DamageType(NoitaComponent area)
	{
		string type = area.S("damage_type");
		return string.IsNullOrEmpty(type) ? "physics_hit" : NewGamePlusRules.TypeName(type);
	}
}
