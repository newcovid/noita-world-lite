using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Noita → Terraria number conversions. Tuned in M7 with automated TTK tests.</summary>
public static class Balance
{
	/// <summary>Noita shows damage ×25; Terraria damage = Noita damage × 25 × wand tier multiplier.</summary>
	public const float NoitaDamageUnit = 25f;

	/// <summary>Copper coins per Noita gold nugget value (Money Magic etc.).</summary>
	public const long CopperPerNoitaGold = Core.Lite.GoldEconomy.CopperPerGold;

	/// <summary>Noita's player multiplier for explosions (player_base.xml), when the player has no entity to read it from.</summary>
	public const float PlayerExplosionMultiplier = 0.35f;

	/// <summary>Max items dropped by tiles destroyed in one explosion (the rest vanish, like Noita).</summary>
	public const int MaxTileDropsPerExplosion = 40;

	/// <summary>
	/// Recorded Noita crystallization keeps its original material durability. Other Terraria tiles use the durability
	/// derived from their pickaxe gate. Explosions destroy tiles with durability ≤ max_durability_to_destroy (+ wand tier).
	/// </summary>
	public static int TileDurability(int i, int j, Tile tile) => TileDurability(i, j, tile.TileType);
	internal static int TileDurability(int i, int j, ushort type)
	{
		ushort native = Cells.CrystallizedAppearance.MaterialOf(i, j, type);
		if (native != 0)
			return Cells.MatterSystem.Rules.Durability[native];
		if (TileID.Sets.Falling[type] || type is TileID.Silt or TileID.Slush or TileID.SnowBlock or TileID.Cobweb or TileID.LeafBlock or TileID.LivingMahoganyLeaves)
			return 4;
		if (Main.tileCut[type] || !Main.tileSolid[type])
			return 2;
		// Obsidian keeps its vanilla 55% pickaxe gate while matching Terraria's bombability and Noita's lava+water rock (durability 10).
		if (type == TileID.Obsidian)
			return 10;
		int pick = RequiredPick(type, j);
		if (pick >= 200) return 22;
		if (pick >= 150) return 18;
		if (pick >= 100) return 16;
		if (pick >= 65) return 14;
		if (pick >= 50) return 12;
		if (type is TileID.Dirt or TileID.Mud or TileID.ClayBlock || TileID.Sets.Grass[type] || TileID.Sets.Conversion.Grass[type])
			return 8;
		return 10;
	}

	/// <summary>Minimum pickaxe power, mirroring Player.GetPickaxeDamage's vanilla gates (plus ModTile.MinPick).</summary>
	public static int RequiredPick(ushort type, int y)
	{
		if (TileLoader.GetTile(type) is { } modTile)
			return modTile.MinPick;
		if (Main.tileDungeon[type])
			return y > Main.worldSurface ? 100 : 65;
		return type switch {
			TileID.Chlorophyte => 200,
			TileID.LihzahrdBrick or TileID.LihzahrdAltar => 210,
			TileID.Adamantite or TileID.Titanium => 150,
			TileID.Mythril or TileID.Orichalcum => 110,
			TileID.Cobalt or TileID.Palladium => 100,
			TileID.Ebonstone or TileID.Crimstone or TileID.Pearlstone or TileID.Hellstone => 65,
			TileID.Demonite or TileID.Crimtane or TileID.Obsidian => 55,
			TileID.Meteorite => 50,
			_ => 0,
		};
	}
}
