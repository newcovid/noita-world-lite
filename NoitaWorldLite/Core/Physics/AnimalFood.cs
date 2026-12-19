using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>AnimalAI food messages, Default's eating gate and the mouth callback.</summary>
public static class AnimalFood
{
	public static void Contact(NoitaComponent animal, int foodMaterial, int material, int count)
	{
		if (material == foodMaterial && count > 3) animal.Set("mNearbyFoodCount", count);
	}
	public static bool TryEnter(NoitaComponent animal, AnimalTaskStack tasks, NoitaEntity prey, bool liquidNode, Func<int> random15)
	{
		if (!animal.B("needs_food", true) || animal.I("mNearbyFoodCount") < 1) return false;
		if (prey?.Alive == true && !prey.Dying && Vector2.Distance(new(animal.Entity.X, animal.Entity.Y), new(prey.X, prey.Y)) <= 40) return false;
		if (random15() % 3 != 0 || animal.I("ai_state") == 4 || liquidNode) return false;
		tasks.Push(animal, 3, WorldScale.TicksPerSecond);
		animal.Set("mNearbyFoodCount", 0); animal.Set("mFrameNextGiveUp", unchecked((int)animal.World.Frame + 2 * WorldScale.TicksPerSecond));
		return true;
	}

	public readonly record struct Particle(Vector2 Position, Vector2 Velocity);
	/// <returns>Whether a scan encountered food, including pixels the five-percent replacement roll left intact.</returns>
	public static bool Eat(NoitaComponent animal, int foodMaterial, int particleMaterial, bool animationFrameTwo,
		Func<int, int, int?> materialAt, Action<int, int, int> replace, Func<int> random15, Action<Particle> emit = null)
	{
		if (random15() % 3 != 0) return false;
		float mouthX = animal.Entity.X + animal.I("mouth_offset_x") * animal.Entity.ScaleX;
		float mouthY = animal.Entity.Y + animal.I("mouth_offset_y");
		int rx = animal.I("eating_area_radius_x", 3), ry = animal.I("eating_area_radius_y", 8);
		bool found = false;
		for (int dx = -rx; dx <= rx; dx++) for (int dy = -ry; dy <= ry; dy++) {
			int x = (int)mouthX + dx, y = (int)mouthY + dy;
			if (materialAt(x, y) != foodMaterial) continue;
			found = true;
			if (random15() % 101 < 5) replace(x, y, animal.B("food_eating_create_particles", true) ? particleMaterial : 0);
			if (!animationFrameTwo) continue;
			int count = random15() % 6 + 3;
			Vector2 velocity = new(40, 140);
			float Unit() => random15() / NoitaRandom.LcgScale;
			for (int i = 0; i < count; i++) {
				float scale = Unit() * .4000000357627869f + .8f, angle = Unit() * 1.2f - .6f;
				float sin = MathF.Sin(angle), cos = MathF.Cos(angle);
				velocity = new(cos * velocity.X - sin * velocity.Y, cos * velocity.Y + sin * velocity.X);
				float yJitter = Unit() * 3 - 1.5f, xJitter = Unit() * 3 - 1.5f;
				emit?.Invoke(new(new(mouthX + dx + xJitter, mouthY + dy + yJitter), velocity * scale));
			}
		}
		return found;
	}
}
