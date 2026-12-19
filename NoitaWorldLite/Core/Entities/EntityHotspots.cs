using System;
using System.Linq;

namespace NoitaWorld.Core.Entities;

public partial class EntityWorld
{
	/// <summary>Explicit component offsets, in local or entity-transformed coordinates. A host supplies sprite anchors.</summary>
	public virtual Vec2 GetHotspot(NoitaEntity entity, string tag, bool transformed, bool includeDisabled = false)
	{
		if (entity == null) return default;
		var component = entity?.ComponentsOf("HotspotComponent", includeDisabled, tag).FirstOrDefault();
		Vec2 offset = component?.V("offset") ?? default;
		if (!transformed) return offset;
		float x = offset.X, y = offset.Y;
		if (component?.B("transform_with_scale", true) == true) {
			x *= entity.ScaleX; y *= entity.ScaleY;
			// The native pass selects normally and the native pass for include_disabled: only the former rotates.
			if (!includeDisabled) {
				float c = MathF.Cos(entity.Rotation), s = MathF.Sin(entity.Rotation);
				(x, y) = (c * x - s * y, s * x + c * y);
			}
		}
		return new Vec2(entity.X + x, entity.Y + y);
	}
}
