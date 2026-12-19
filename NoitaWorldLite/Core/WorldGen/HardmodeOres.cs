using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Terraria's altar ore batches, starting from the main world's already chosen tiers.</summary>
public static class HardmodeOres
{
	public readonly record struct Batch(int Ore, int Veins, int ExtraSize);
	private static int Flip(int ore) => ore switch { 107 => 221, 221 => 107, 108 => 222, 222 => 108, 111 => 223, 223 => 111, _ => ore };

	public static IEnumerable<Batch> For(FusedWorldState state)
	{
		if (!state.Hardmode)
			yield break;
		bool drunk = state.Flags.GetValueOrDefault("Main.drunkWorld");
		int[] tiers = { state.Ores[4], state.Ores[5], state.Ores[6] };
		if (drunk) {
			int[] flips = { state.Altars / 3, (state.Altars + 1) / 3, state.Altars };
			for (int i = 0; i < 3; i++)
				if ((flips[i] & 1) != 0) tiers[i] = Flip(tiers[i]);
		}
		for (int altar = 0; altar < state.Altars; altar++) {
			int tier = altar % 3;
			if (drunk) {
				tiers[2] = Flip(tiers[2]);
				if (tier == 1) tiers[1] = Flip(tiers[1]);
				if (tier == 2) tiers[0] = Flip(tiers[0]);
			}
			int ore = tiers[tier];
			if (ore < 0)
				throw new InvalidOperationException("An altar's chosen ore tier is missing");
			double veins = (state.Width / 4200.0 * 310.0 - 85 * tier) * 0.85 / (altar / 3 + 1);
			if (ore is 221 or 222 or 223) veins *= 0.8999999761581421;
			if (tier == 0) veins *= 1.0499999523162842;
			yield return new Batch(ore, (int)Math.Ceiling(veins), 1 - tier);
		}
	}
}
