using System;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>path hazards come from ignition probability and named damage materials.</summary>
public readonly record struct PathDanger(byte Avoid, byte Escape)
{
	public static byte FromDamageModel(NoitaComponent damage)
	{
		if (damage == null) return 0;
		int mask = damage.F("fire_probability_of_ignition", .5f) != 0 ? 1 : 0;
		foreach (string name in damage.S("materials_that_damage", "acid").Split(',', StringSplitOptions.TrimEntries))
			mask |= name switch { "poison" => 2, "radioactive_liquid" => 4, "water" => 8, _ => 0 };
		return (byte)mask;
	}
	public static PathDanger AtStart(byte mask, byte flags) => new((byte)(mask & ~(flags & 15)), (byte)(mask & flags & 15));
	public bool Allows(byte flags) => (flags & Avoid) == 0;
	// Flying escape requires both this node and the node below to be clear of the initial hazard.
	public bool Escaped(byte flags, byte below) => Escape != 0 && ((flags | below) & Escape) == 0;
}
