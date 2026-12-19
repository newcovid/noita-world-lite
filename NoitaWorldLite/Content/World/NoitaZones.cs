using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.World;

/// <summary>
/// Noita's ground counts towards Terraria's biomes: after each scene scan (the player's, a pylon's), the Noita
/// tiles in the scanned area are added to the snow, jungle, desert, glowing mushroom and crimson counts by the
/// Noita biome they belong to. Terraria then decides the zones by its own thresholds, and everything that follows
/// the zones follows: spawns, fishing, town NPCs' moods, music, pylons, crafting. No dungeon (its guardian), no
/// hallow or corruption.
/// </summary>
public static class NoitaZones
{
	public enum Zone : byte { None, Snow, Jungle, Desert, Mushroom, Crimson, Corruption }

	/// <summary>The Terraria biome a Noita biome file counts as.</summary>
	public static Zone Of(string biomeFile)
	{
		string name = Path.GetFileNameWithoutExtension(biomeFile ?? "");
		if (name.StartsWith("snowca", StringComparison.Ordinal) || name.StartsWith("winter", StringComparison.Ordinal) || name is "vault_frozen" or "temple_altar_right_snowcave" or "temple_altar_right_snowcastle")
			return Zone.Snow;
		if (name.StartsWith("rainforest", StringComparison.Ordinal))
			return Zone.Jungle;
		if (name.StartsWith("pyramid", StringComparison.Ordinal) || name is "desert" or "sandcave" or "sandroom")
			return Zone.Desert;
		if (name is "fungicave" or "fungiforest")
			return Zone.Mushroom;
		if (name is "meat" or "meatroom")
			return Zone.Crimson;
		return Zone.None;
	}

	/// <summary>The Terraria biome round a tile, by its ground: Terraria's biome weights (TileID.Sets) over 8×8 samples of 15×15 tiles.</summary>
	public static Zone TerrariaAt(int i, int j)
	{
		Span<int> n = stackalloc int[7];
		for (int dy = -7; dy <= 7; dy += 2)
			for (int dx = -7; dx <= 7; dx += 2) {
				int x = i + dx, y = j + dy;
				if (!WorldGen.InWorld(x, y))
					continue;
				var foreground = new Runtime.SpellTerrain.Foreground(x, y);
				if (!foreground.HasTile) continue;
				ushort type = foreground.Type;
				n[(int)Zone.Snow] += TileID.Sets.SnowBiome[type];
				n[(int)Zone.Jungle] += TileID.Sets.JungleBiome[type];
				n[(int)Zone.Desert] += TileID.Sets.SandBiome[type];
				n[(int)Zone.Mushroom] += TileID.Sets.MushroomBiome[type];
				n[(int)Zone.Crimson] += TileID.Sets.CrimsonBiome[type];
				n[(int)Zone.Corruption] += TileID.Sets.CorruptBiome[type];
			}
		Zone best = Zone.None;
		for (int z = 1; z < n.Length; z++)
			if (n[z] >= 8 && (best == Zone.None || n[z] > n[(int)best]))
				best = (Zone)z;
		return best;
	}

	/// <summary>The Noita biome a Terraria biome stands for, for Noita's scripts (BiomeMapGetName on Terraria ground).</summary>
	public static string FileFor(Zone z, int j) => z switch {
		Zone.Snow => "data/biome/snowcave.xml",
		Zone.Jungle => "data/biome/rainforest.xml",
		Zone.Desert => j < Main.worldSurface ? "data/biome/desert.xml" : "data/biome/sandcave.xml",
		Zone.Mushroom => "data/biome/fungicave.xml",
		Zone.Crimson or Zone.Corruption => "data/biome/meat.xml",
		_ => j < Main.worldSurface ? "data/biome/hills.xml" : "data/biome/coalmine.xml",
	};

 internal static void Invalidate() { }
}
