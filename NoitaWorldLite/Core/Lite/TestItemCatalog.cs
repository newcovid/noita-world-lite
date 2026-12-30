using System;
using System.Collections.Generic;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Lite;

public sealed class TestWandPreset
{
	public string Key { get; init; } = "";
	public string ItemName => "TestWand_" + Key;
	public bool IsProcedural { get; init; }
	public int Tier { get; init; }
	public int Level { get; init; }
	public bool Better { get; init; }
	public int Capacity { get; init; }
	public int ActionsPerRound { get; init; } = 1;
	public bool Shuffle { get; init; }
	public int FireRateWait { get; init; }
	public int ReloadTime { get; init; }
	public float ManaMax { get; init; }
	public float ManaChargeSpeed { get; init; }
	public float SpreadDegrees { get; init; }
	public float SpeedMultiplier { get; init; } = 1f;

	public WandStats ToStats() => new() {
		ActionsPerRound = Math.Max(1, ActionsPerRound),
		Shuffle = Shuffle,
		Capacity = Math.Max(1, Capacity),
		FireRateWait = FireRateWait,
		ReloadTime = ReloadTime,
		ManaMax = ManaMax,
		ManaChargeSpeed = ManaChargeSpeed,
		SpreadDegrees = SpreadDegrees,
		SpeedMultiplier = SpeedMultiplier,
	};
}

/// <summary>
/// Pure-C# catalog of cheat-mod test wand presets and deduplicated potion flask materials
/// (covering the union of <see cref="WorldGen.NaturalPotionCatalog.Entries"/> and <c>Data/LiteFlaskRecipes.json</c>).
/// </summary>
public static class TestItemCatalog
{
	public const string SourceId = "test_item";

	public static readonly IReadOnlyList<TestWandPreset> WandPresets = [
		new TestWandPreset {
			Key = "Peak26",
			IsProcedural = false,
			Tier = 8,
			Level = 10,
			Capacity = 26,
			ActionsPerRound = 1,
			Shuffle = false,
			FireRateWait = -5,
			ReloadTime = 5,
			ManaMax = 2000f,
			ManaChargeSpeed = 650f,
			SpreadDegrees = -3f,
			SpeedMultiplier = 1.25f,
		},
		new TestWandPreset {
			Key = "Rapid26",
			IsProcedural = false,
			Tier = 8,
			Level = 10,
			Capacity = 26,
			ActionsPerRound = 1,
			Shuffle = false,
			FireRateWait = -10,
			ReloadTime = 2,
			ManaMax = 3500f,
			ManaChargeSpeed = 1200f,
			SpreadDegrees = 0f,
			SpeedMultiplier = 1.5f,
		},
		new TestWandPreset {
			Key = "ProceduralLv10",
			IsProcedural = true,
			Tier = 8,
			Level = 10,
			Better = true,
		},
		new TestWandPreset {
			Key = "ProceduralLv6",
			IsProcedural = true,
			Tier = 6,
			Level = 6,
			Better = true,
		},
		new TestWandPreset {
			Key = "Multi16",
			IsProcedural = false,
			Tier = 6,
			Level = 6,
			Capacity = 16,
			ActionsPerRound = 6,
			Shuffle = false,
			FireRateWait = 2,
			ReloadTime = 10,
			ManaMax = 1200f,
			ManaChargeSpeed = 400f,
			SpreadDegrees = 0f,
			SpeedMultiplier = 1.0f,
		},
	];

	public static readonly IReadOnlyList<string> FlaskMaterials = [
		// Standard, environmental, and hazard materials (14)
		"water",
		"blood",
		"alcohol",
		"oil",
		"slime",
		"acid",
		"radioactive_liquid",
		"gunpowder_unstable",
		"liquid_fire",
		"blood_cold",
		"lava",
		"urine",
		"cement",
		"swamp",

		// Magic, special, and rare alchemy materials (19)
		"magic_liquid_movement_faster",
		"magic_liquid_faster_levitation",
		"magic_liquid_faster_levitation_and_movement",
		"magic_liquid_unstable_teleportation",
		"magic_liquid_teleportation",
		"magic_liquid_polymorph",
		"magic_liquid_random_polymorph",
		"magic_liquid_berserk",
		"magic_liquid_charm",
		"magic_liquid_invisibility",
		"material_confusion",
		"magic_liquid_worm_attractor",
		"magic_liquid_protection_all",
		"magic_liquid_mana_regeneration",
		"magic_liquid_weakness",
		"magic_liquid_hp_regeneration",
		"purifying_powder",
		"blood_worm",
		"blood_fungi",
	];
}
