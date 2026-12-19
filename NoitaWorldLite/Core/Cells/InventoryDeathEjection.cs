using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>Initial position and velocity of a death inventory particle, in Noita units.</summary>
internal readonly struct InventoryDeathEjection(Vec2 origin, Vec2 min, Vec2 max, float coefficient)
{
	internal (Vec2 Position, Vec2 Velocity) Sample(ref uint random)
	{
		float width = max.X - min.X, height = max.Y - min.Y;
		float y = (NoitaRandom.EngineUnit(ref random) * height + min.Y) + origin.Y;
		float x = (NoitaRandom.EngineUnit(ref random) * width + min.X) + origin.X;
		float dx = x - (origin.X + (width * .5f + min.X));
		float dy = y - (origin.Y + (height * .5f + min.Y));
		float length = MathF.Sqrt(dx * dx + dy * dy);
		float jx = NoitaRandom.EngineUnit(ref random) * .3f - .15f;
		float jy = NoitaRandom.EngineUnit(ref random) * .3f - .15f;
		float speed = coefficient * 100f;
		return (new(x, y), new(((length > 0 ? dx / length : 0) + jx) * speed,
			((length > 0 ? dy / length : 0) + jy) * speed));
	}
}
