using System;

namespace NoitaWorld.Core.Entities;

/// <summary>game effect pass and DamageModel.</summary>
public static class StatusDamageRules
{
	internal const string FireFile = "data/entities/misc/effect_on_fire.xml";
	private const float DefaultAabbMinX = -2.5f, DefaultAabbMinY = -7f, DefaultAabbMaxX = 2.5f, DefaultAabbMaxY = 7f;

	// The native pass searches each live child's effects, then its descendants, in attachment order.
	internal static NoitaComponent FireHolder(NoitaEntity target)
	{
		foreach (var child in target.Children) {
			if (!child.Alive || child.Dying) continue;
			foreach (var component in child.Components)
				if (component.Enabled && component.TypeName == "GameEffectComponent" && component.S("effect") == "ON_FIRE")
					return component;
			if (child.Children.Count > 0 && FireHolder(child) is { } nested) return nested;
		}
		return null;
	}

	internal static NoitaComponent LoadFire(NoitaEntity target, string file = FireFile)
	{
		var child = target.World?.Load(file, target.X, target.Y);
		if (child == null) return null;
		target.AddChild(child);
		return child.First("GameEffectComponent");
	}

	/// <summary>Cap on non-native Terraria host NPC max HP (in Noita units, 1,500 Terraria HP) for percentage-based status ticks (ON_FIRE, POISON, RADIOACTIVE, REGENERATION) so high-HP host bosses are not melted or massively healed by percentage scaling.</summary>
	public const float HostNpcStatusMaxHpCap = 60f;
	public const float HostNpcFireMaxHpCap = HostNpcStatusMaxHpCap;

	/// <summary>Poison/radiation: every 90 frames, 2% max HP, stopping at 5%; radioactive allergy: 45, 15%, floor -1 HP.</summary>
	public static double Poison(long frame, int entity, double hp, double maxHp, bool radioactiveAllergy = false, bool clampHostNpcMaxHp = false)
	{
		int interval = radioactiveAllergy ? 45 : 90;
		double floor = radioactiveAllergy ? -1 : maxHp * .05;
		double effectiveMaxHp = clampHostNpcMaxHp ? Math.Min(HostNpcStatusMaxHpCap, maxHp) : maxHp;
		return hp <= floor || (frame + entity) % interval != 0 ? 0
			: Math.Min(Math.Max(0, hp - floor), effectiveMaxHp * (radioactiveAllergy ? .15 : .02));
	}

	/// <summary>ON_FIRE's sampled fire: max(max_hp, 0.8) * .02 * dt, twice that for non-player entities.</summary>
	public static double Fire(double maxHp, bool player, double dt, bool clampHostNpcMaxHp = false)
	{
		double effectiveMaxHp = clampHostNpcMaxHp ? Math.Min(HostNpcStatusMaxHpCap, maxHp) : maxHp;
		return Math.Max(.8, effectiveMaxHp) * .02 * dt * (player ? 1 : 2);
	}

	// The native pass selects the first enabled CharacterData. The fire worker adds these extents directly to the entity origin.
	internal static (float Left, float Top, float Right, float Bottom) FireSampleBounds(NoitaEntity target)
	{
		var character = target.First("CharacterDataComponent");
		return (character?.F("collision_aabb_min_x", DefaultAabbMinX) ?? DefaultAabbMinX,
			character?.F("collision_aabb_min_y", DefaultAabbMinY) ?? DefaultAabbMinY,
			character?.F("collision_aabb_max_x", DefaultAabbMaxX) ?? DefaultAabbMaxX,
			character?.F("collision_aabb_max_y", DefaultAabbMaxY) ?? DefaultAabbMaxY);
	}

	/// <summary>DamageModel's burning health: one point back when a sample burns, up to 100; liquid samples take three each.</summary>
	public static int FireHealth(int health, int samples, bool fire, int liquidSamples)
	{
		health = Math.Min(100, health + (fire ? 1 : 0));
		return samples / 2 < liquidSamples * 3 ? health - liquidSamples * 3 : health;
	}
}
