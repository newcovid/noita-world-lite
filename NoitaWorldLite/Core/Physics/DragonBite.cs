using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>BossDragon's call to: ordinary melee damage inside a strict origin-radius, excluding its own herd.</summary>
public static class DragonBite
{
	public static IEnumerable<NoitaEntity> Targets(NoitaEntity dragon, float radius, IEnumerable<NoitaEntity> candidates,
		Func<NoitaEntity, string> herd = null) =>
		Targets(dragon, radius, candidates, herd, origin: null);

	internal static IEnumerable<NoitaEntity> Targets(NoitaEntity dragon, float radius, IEnumerable<NoitaEntity> candidates,
		Func<NoitaEntity, string> herd, Vec2? origin)
	{
		if (dragon == null || radius <= 0 || !float.IsFinite(radius)) yield break;
		herd ??= entity => CreatureAllegiance.Herd(entity);
		bool hasGenome = dragon.First("GenomeDataComponent") != null;
		string ownHerd = hasGenome ? herd(dragon) : null;
		foreach (NoitaEntity candidate in candidates) {
			if (candidate == dragon || !candidate.Alive || candidate.Dying || !candidate.HasTag("mortal") ||
				candidate.First("DamageModelComponent") == null) continue;
			float dx = candidate.X - (origin?.X ?? dragon.X), dy = candidate.Y - (origin?.Y ?? dragon.Y);
			if (dx * dx + dy * dy >= radius * radius) continue;
			if (hasGenome && candidate.First("GenomeDataComponent") != null && herd(candidate) == ownHerd) continue;
			yield return candidate;
		}
	}
}
