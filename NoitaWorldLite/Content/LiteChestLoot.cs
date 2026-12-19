using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Utilities;

namespace NoitaWorld.Content;

/// <summary>Generated treasure chests receive their Lite items before the new world is saved.</summary>
public sealed class LiteChestLoot : ModSystem
{
	public override void PostWorldGen()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !NoitaRuntime.Available) return;
		foreach (Chest chest in Main.chest) {
			if (!IsGeneratedChest(chest)) continue;
			foreach (Item item in SelectRewards(chest, WorldGen.genRand))
				if (!Ledger.PutInChest("generated chest loot", chest, item)) break;
		}
	}

	internal static bool IsGeneratedChest(Chest chest)
	{
		if (chest == null || !WorldGen.InWorld(chest.x, chest.y)) return false;
		Tile tile = Main.tile[chest.x, chest.y];
		return tile.HasTile && TileID.Sets.BasicChest[tile.TileType];
	}

	/// <summary>The reward selection boundary; filling preserves every occupied chest slot.</summary>
	internal static IEnumerable<Item> SelectRewards(Chest chest, UnifiedRandom random)
	{
		var position = new Vector2(chest.x * 16, chest.y * 16);
		var source = LiteAcquisition.Match("chest", position, tier: 0);
		foreach (Item item in LiteAcquisition.Rewards(source, position, random, tier: 0)) yield return item;
	}
}
