using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Runtime;

namespace NoitaWorld.Content.Cells;

internal static class HeadGlyphAnchor
{
	/// <summary>The native entity origin and first enabled hitbox top, relative to the synchronized NPC position.</summary>
	internal static Vector2? Capture(NpcProxy proxy)
	{
		if (proxy is not { Alive: true, Retired: false, Npc: { active: true, life: > 0 } npc })
			return null;

		Vector2 origin = proxy switch {
			CreatureProxy creature => creature.OriginFromCenter,
			PhysicsCreatureProxy physics => physics.OriginFromCenter,
			_ => new Vector2(proxy.X, proxy.Y) - npc.Center / NoitaScale.Px,
		};
		// The first enabled hitbox contributes its authored Y without rotation or a damageability filter.
		origin.Y += proxy.First("HitboxComponent")?.F("aabb_min_y") ?? 0f;
		// Terraria synchronizes the top left; the observer's default NPC dimensions may differ.
		Vector2 offset = origin * NoitaScale.Px + (npc.Center - npc.position);
		return float.IsFinite(offset.X) && float.IsFinite(offset.Y) ? offset : null;
	}
}
