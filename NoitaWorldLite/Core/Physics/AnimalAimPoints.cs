using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Random and centre Hitbox points; bounds stay unscaled, offsets take entity scale.</summary>
public static class AnimalAimPoints
{
	public static Vector2 Centre(NoitaEntity entity)
	{
		Vector2 point = new(entity.X, entity.Y);
		if (entity.First("HitboxComponent") is not { } box) return point;
		Vec2 offset = box.V("offset");
		return point + new Vector2((box.F("aabb_min_x", -5) + box.F("aabb_max_x", 5)) * .5f + offset.X * entity.ScaleX,
			(box.F("aabb_min_y", -5) + box.F("aabb_max_y", 5)) * .5f + offset.Y * entity.ScaleY);
	}
	public static Vector2 RandomPoint(NoitaEntity entity, Func<int> random)
	{
		Vector2 point = new(entity.X, entity.Y);
		if (entity.First("HitboxComponent") is not { } box) return point;
		Vec2 offset = box.V("offset");
		float x = random() / NoitaRandom.LcgScale, y = random() / NoitaRandom.LcgScale;
		return point + new Vector2(box.F("aabb_min_x", -5) + x * (box.F("aabb_max_x", 5) - box.F("aabb_min_x", -5)) + offset.X * entity.ScaleX,
			box.F("aabb_min_y", -5) + y * (box.F("aabb_max_y", 5) - box.F("aabb_min_y", -5)) + offset.Y * entity.ScaleY);
	}
	public static Vector2 Target(NoitaEntity entity, Func<int> random) => random() % 5 == 0 ? RandomPoint(entity, random) : Centre(entity);
}
