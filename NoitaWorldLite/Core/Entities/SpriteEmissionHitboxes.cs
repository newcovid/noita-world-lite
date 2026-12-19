using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

internal readonly record struct SpriteEmissionHitbox(float MinX, float MaxX, float MinY, float MaxY, bool Enabled = true);

internal static class SpriteEmissionHitboxes
{
	internal static void Read(NoitaEntity root, List<SpriteEmissionHitbox> into)
	{
		into.Clear();
		foreach (NoitaComponent component in root.Components)
			if (component.TypeName == "HitboxComponent")
				into.Add(component.Enabled ? new(component.F("aabb_min_x"), component.F("aabb_max_x"),
					component.F("aabb_min_y"), component.F("aabb_max_y")) : default);
	}

	internal static void ReadAuthored(EntityDef definition, List<SpriteEmissionHitbox> into)
	{
		into.Clear();
		foreach (ComponentDef component in definition.Components)
			if (component.Type == "HitboxComponent")
				into.Add(component.Attr("_enabled") == "0" ? default : new(
					NoitaComponent.ToFloat(component.Attr("aabb_min_x")), NoitaComponent.ToFloat(component.Attr("aabb_max_x")),
					NoitaComponent.ToFloat(component.Attr("aabb_min_y")), NoitaComponent.ToFloat(component.Attr("aabb_max_y"))));
	}

	// The native pass counts the root's slots, including disabled ones. Each sprite draws its own slot, then Y and X
	// in that order only when the selected component is enabled.
	internal static (Vec2 Position, SpriteEmissionHitbox Box) Sample(ReadOnlySpan<SpriteEmissionHitbox> boxes, Func<int> next15)
	{
		if (boxes.IsEmpty)
			return default;
		SpriteEmissionHitbox box = boxes[next15() % boxes.Length];
		if (!box.Enabled)
			return default;
		float y = box.MinY + (box.MaxY - box.MinY) * (next15() / NoitaRandom.LcgScale);
		float x = box.MinX + (box.MaxX - box.MinX) * (next15() / NoitaRandom.LcgScale);
		return (new(x, y), box);
	}
}
