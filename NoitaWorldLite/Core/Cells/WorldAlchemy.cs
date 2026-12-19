using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>The two recipes installed by world state pass after the ordinary material factory has been initialized.</summary>
internal static class WorldAlchemy
{
	private static readonly string[] Liquids = {
		"acid", "alcohol", "blood", "blood_fungi", "blood_worm", "cement", "lava", "magic_liquid_berserk",
		"magic_liquid_charm", "magic_liquid_faster_levitation", "magic_liquid_faster_levitation_and_movement",
		"magic_liquid_invisibility", "magic_liquid_mana_regeneration", "magic_liquid_movement_faster",
		"magic_liquid_protection_all", "magic_liquid_teleportation", "magic_liquid_unstable_polymorph",
		"magic_liquid_unstable_teleportation", "magic_liquid_worm_attractor", "material_confusion", "mud", "oil",
		"poison", "radioactive_liquid", "swamp", "urine", "water", "water_ice", "water_swamp", "magic_liquid_random_polymorph"
	};
	private static readonly string[] Solids = {
		"bone", "brass", "coal", "copper", "diamond", "fungi", "gold", "grass", "gunpowder", "gunpowder_explosive",
		"rotten_meat", "sand", "silver", "slime", "snow", "soil", "wax", "honey"
	};

	internal static IEnumerable<ReactionDef> Recipes(uint seed)
	{
		double state = seed * 0.17127 + 1323.5903;
		for (int i = 0; i < 6; i++) NoitaRandom.Step(ref state);
		foreach (string product in new[] { "magic_liquid_hp_regeneration_unstable", "midas_precursor" }) {
			var ingredients = new List<string>(4);
			while (ingredients.Count < 3) {
				string liquid = Liquids[NoitaRandom.Range(ref state, 0, Liquids.Length - 1)];
				if (!ingredients.Contains(liquid)) ingredients.Add(liquid);
			}
			ingredients.Add(Solids[NoitaRandom.Range(ref state, 0, Solids.Length - 1)]);
			double shuffle = (seed >> 1) + 0x30f6u;
			if (shuffle >= int.MaxValue) shuffle *= 0.5;
			NoitaRandom.Step(ref shuffle);
			for (int i = ingredients.Count - 1; i > 0; i--) {
				int j = NoitaRandom.Range(ref shuffle, 0, i);
				(ingredients[i], ingredients[j]) = (ingredients[j], ingredients[i]);
			}
			yield return new ReactionDef {
				In1 = ingredients[0], In2 = ingredients[1], In3 = ingredients[2], Out1 = product, Out2 = product, Out3 = product,
				Probability = NoitaRandom.Range(ref state, 10, 100), BlobRadius2 = NoitaRandom.Range(ref state, 15, 25)
			};
		}
	}
}
