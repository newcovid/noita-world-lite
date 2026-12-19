using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Entities;

/// <summary>Native CUSTOM/PHYSICS_RAGDOLL_AI identity, hit window and largest surviving corpse part.</summary>
public static class NecromancyRules
{
	public const string EffectFile = "data/entities/misc/effect_necromancy.xml";
	public const string CorpseTag = "lite_necromancy_corpse";
	public static bool IsEffect(ComponentDef c) => c.Type == "GameEffectComponent" &&
		c.Attr("effect") == "CUSTOM" && c.Attr("custom_effect_id") == "PHYSICS_RAGDOLL_AI" &&
		c.Attr("ragdoll_effect") == "CUSTOM_RAGDOLL_ENTITY" && !string.IsNullOrEmpty(c.Attr("ragdoll_effect_custom_entity_file"));

	/// <summary>Lite does not copy bosses, linked boss segments, town residents or existing allies.</summary>
	public static bool Eligible(bool boss, bool town, bool friendly, bool segmented, bool immortal, bool invulnerable, bool critter, bool revived) =>
		!(boss || town || friendly || segmented || immortal || invulnerable || critter || revived);

	public sealed class Mark
	{
		public long ExpiresAt { get; private set; } = -1;
		public bool Consumed { get; private set; }
		public void Apply(long frame, int frames) { if (!Consumed) ExpiresAt = frame + Math.Max(0, frames); }
		public bool Active(long frame) => !Consumed && frame < ExpiresAt;
		public bool Consume(long frame) { if (!Active(frame)) return false; Consumed = true; return true; }
	}

	/// <summary>Connected pixel area, not image bounds: severed and transparent pixels cannot win.</summary>
	public static (int index, bool[,] mask, int count) Largest(IReadOnlyList<bool[,]> masks)
	{
		(int index, bool[,] mask, int count) best = (-1, null, 0);
		for (int i = 0; i < masks.Count; i++) {
			if (masks[i] == null) continue;
			foreach (var part in PhysicsWorld.Pieces(masks[i]))
				if (part.count > best.count) best = (i, part.mask, part.count);
		}
		return best;
	}
}
