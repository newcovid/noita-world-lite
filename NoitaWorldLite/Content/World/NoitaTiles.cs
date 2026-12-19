using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.World;

/// <summary>How a Noita material sits in Terraria's tile layer.</summary>
public enum NoitaTileKind : byte
{
	/// <summary>Not a tile: air, Terraria liquid, or matter cells.</summary>
	None,
	/// <summary>Ordinary ground (durability up to 10): any pickaxe.</summary>
	Ground,
	/// <summary>Steel and the like (durability 11–13): a gold-tier pickaxe.</summary>
	Hard,
	/// <summary>Holy mountain brick, glowstone, skullrock, cursed rock (durability 14): beyond Noita's digging and chemistry;
	/// in Terraria a gate like the jungle temple's bricks (a pickaxe of 210).</summary>
	Sacred,
	/// <summary>Gold, silver, copper, diamond in the rock: drop the Terraria ore / gem.</summary>
	Ore,
	/// <summary>Plants, trees, mushrooms: no collision, cut by swings.</summary>
	Plant,
	/// <summary>Noita's static clouds: stand on them, jump through from below.</summary>
	Cloud,
}

/// <summary>Noita material → tile family, drops, map colour.</summary>
public static class NoitaTileKinds
{
	private static NoitaTileKind[] _kind;
	private static int[] _drop;
	private static short[] _pick;

	private static void Build()
	{
		NoitaMaterials rules = MatterSystem.Rules;
		if (rules == null || _kind?.Length == rules.Table.Count)
			return;
		var kind = new NoitaTileKind[rules.Table.Count];
		var drop = new int[rules.Table.Count];
		var pick = new short[rules.Table.Count];
		for (int m = 1; m < kind.Length; m++) {
			MaterialDef d = rules.Defs[m];
			if (d == null)
				continue;
			CellKind ck = rules.Table.Kind[m];
			bool plant = d.Tags.Contains("[plant]") || d.Tags.Contains("[box2d]") && d.Tags.Contains("[fungus]") || d.Name is "wood_loose";
			int durability = int.TryParse(Inherited(rules, m, "durability"), out int du) ? du : 0;
			if (d.Name.StartsWith("cloud", StringComparison.Ordinal))
				kind[m] = NoitaTileKind.Cloud;
			else if (plant)
				kind[m] = NoitaTileKind.Plant;
			else if (ck is CellKind.Solid or CellKind.Powder) {
				kind[m] = d.Tags.Contains("[sand_metal]") || d.Tags.Contains("[gold]") ? NoitaTileKind.Ore
					: durability >= 14 ? NoitaTileKind.Sacred
					: durability >= 11 ? NoitaTileKind.Hard
					: NoitaTileKind.Ground;
			}
			drop[m] = DropFor(d.Name);
			pick[m] = (short)LooseDig.PickFor(rules, (ushort)m);
		}
		_kind = kind;
		_drop = drop;
		_pick = pick;
	}

	private static string Inherited(NoitaMaterials rules, int m, string key)
	{
		for (int guard = 0; guard < 16 && m > 0; guard++) {
			MaterialDef d = rules.Defs[m];
			if (d == null)
				return null;
			if (d.Attr.TryGetValue(key, out string v))
				return v;
			if (string.IsNullOrEmpty(d.Parent))
				return null;
			m = rules.Id(d.Parent);
		}
		return null;
	}

	/// <summary>
	/// The vanilla item a mined Noita tile gives: only things Terraria's own ground gives (stone, dirt, sand, wood, snow,
	/// ice, mud; ore for ore). Steel, bricks, meat and the rest are scenery and give nothing (1.5: no minting).
	/// </summary>
	private static int DropFor(string name)
	{
		if (name.StartsWith("gold", StringComparison.Ordinal))
			return ItemID.GoldOre;
		if (name.StartsWith("silver", StringComparison.Ordinal))
			return ItemID.SilverOre;
		if (name.StartsWith("copper", StringComparison.Ordinal))
			return ItemID.CopperOre;
		if (name.StartsWith("diamond", StringComparison.Ordinal))
			return ItemID.Diamond;
		if (name.StartsWith("rock_static", StringComparison.Ordinal) || name is "rock_hard" or "rock_vault" or "snowrock_static")
			return ItemID.StoneBlock;
		if (name.StartsWith("soil", StringComparison.Ordinal) || name is "fungisoil")
			return ItemID.DirtBlock;
		if (name.StartsWith("sand", StringComparison.Ordinal) && !name.StartsWith("sandstone", StringComparison.Ordinal))
			return ItemID.SandBlock;
		if (name.StartsWith("sandstone", StringComparison.Ordinal))
			return ItemID.Sandstone;
		if (name.StartsWith("wood", StringComparison.Ordinal))
			return ItemID.Wood;
		if (name.StartsWith("snow", StringComparison.Ordinal))
			return ItemID.SnowBlock;
		if (name.StartsWith("ice", StringComparison.Ordinal))
			return ItemID.IceBlock;
		if (name is "mud")
			return ItemID.MudBlock;
		return 0;
	}

	public static NoitaTileKind Of(ushort material)
	{
		Build();
		return _kind != null && material < _kind.Length ? _kind[material] : NoitaTileKind.None;
	}

	public static int Drop(ushort material)
	{
		Build();
		return _drop != null && material < _drop.Length ? _drop[material] : 0;
	}

	/// <summary>
	/// The pickaxe power a loose cell of the material needs; -1: a pickaxe leaves it (liquids, host-bound liquids,
	/// gases, fire, and <c>[indestructible]</c> materials). Solids and powders map strictly by durability (<see
	/// cref="LooseDig.PickFor"/>: &gt;= 14 requires 210, 11–13 requires 55, &lt; 11 requires 0).
	/// </summary>
	public static int PickFor(ushort material)
	{
		Build();
		return _pick != null && material < _pick.Length ? _pick[material] : -1;
	}

	private static bool[] _isNoita;

	public static bool IsNoitaTile(int type)
	{
		if (_isNoita == null) {
			var set = new bool[TileLoader.TileCount];
			foreach (NoitaTileKind k in Enum.GetValues<NoitaTileKind>())
				if (TileType(k) is var t and >= 0)
					set[t] = true;
			_isNoita = set;
		}
		return type < _isNoita.Length && _isNoita[type];
	}

	public static int TileType(NoitaTileKind kind) => kind switch {
		NoitaTileKind.Ground => ModContent.TileType<NoitaGroundTile>(),
		NoitaTileKind.Hard => ModContent.TileType<NoitaHardTile>(),
		NoitaTileKind.Sacred => ModContent.TileType<NoitaSacredTile>(),
		NoitaTileKind.Ore => ModContent.TileType<NoitaOreTile>(),
		NoitaTileKind.Plant => ModContent.TileType<NoitaPlantTile>(),
		NoitaTileKind.Cloud => ModContent.TileType<NoitaCloudTile>(),
		_ => -1,
	};

	/// <summary>Map colours: one option per palette entry, the nearest to the material's look is picked per tile.</summary>
	public static readonly Color[] Palette = BuildPalette();

	private static Color[] BuildPalette()
	{
		var list = new List<Color>();
		for (int g = 0; g < 6; g++)
			list.Add(new Color(30 + g * 40, 30 + g * 40, 30 + g * 40));
		for (int h = 0; h < 12; h++)
			foreach (float v in new[] { 0.35f, 0.6f, 0.85f })
				list.Add(Main.hslToRgb(h / 12f, 0.45f, v * 0.6f));
		return list.ToArray();
	}

	private static ushort[] _mapOption;

	public static ushort MapOption(ushort material)
	{
		NoitaMaterials rules = MatterSystem.Rules;
		if (rules == null)
			return 0;
		if (_mapOption == null || _mapOption.Length != rules.Table.Count) {
			var opts = new ushort[rules.Table.Count];
			for (int m = 1; m < opts.Length; m++) {
				Color c = new() { PackedValue = MatterRenderer.AverageColor((ushort)m) | 0xFF000000 };
				int best = 0, bestD = int.MaxValue;
				for (int k = 0; k < Palette.Length; k++) {
					int dr = c.R - Palette[k].R, dg = c.G - Palette[k].G, db = c.B - Palette[k].B;
					int dist = dr * dr * 3 + dg * dg * 4 + db * db * 2;
					if (dist < bestD) {
						bestD = dist;
						best = k;
					}
				}
				opts[m] = (ushort)best;
			}
			_mapOption = opts;
		}
		return material < _mapOption.Length ? _mapOption[material] : (ushort)0;
	}
}

/// <summary>
/// A tile of Noita ground. Its material, covered pixels and painted colours live in <see cref="NoitaTileData"/>; it
/// draws itself from them (Noita textures read from the player's install), so the sheet texture is a vanilla stand-in.
/// </summary>
public abstract class NoitaTileBase : ModTile
{
	public override string Texture => "Terraria/Images/Tiles_" + TileID.Stone;

	protected virtual bool IsSolid => true;

	public override void SetStaticDefaults()
	{
		Main.tileSolid[Type] = IsSolid;
		Main.tileBlockLight[Type] = IsSolid;
		Main.tileMergeDirt[Type] = false;
		Main.tileFrameImportant[Type] = !IsSolid;
		foreach (Color c in NoitaTileKinds.Palette)
			AddMapEntry(c);
		DustType = DustID.Stone;
	}

	public override ushort GetMapOption(int i, int j) => NoitaTileKinds.MapOption(NoitaTileData.MaterialAt(i, j));

	public override bool PreDraw(int i, int j, SpriteBatch spriteBatch)
	{
		NoitaTileRenderer.DrawTile(i, j, spriteBatch);
		return false;
	}

	// Pixel-backed ground keeps the collision shape fitted to its pixels.
	public override bool Slope(int i, int j) => false;

	public override bool TileFrame(int i, int j, ref bool resetFrame, ref bool noBreak) => false;

	public override IEnumerable<Item> GetItemDrops(int i, int j)
	{
		int drop = NoitaTileKinds.Drop(NoitaTileData.MaterialAt(i, j));
		if (drop > 0)
			yield return Ledger.Note("noita ground mined", new Item(drop));
	}

	public override void KillTile(int i, int j, ref bool fail, ref bool effectOnly, ref bool noItem)
	{
		if (!fail && !effectOnly)
			NoitaTileData.Touch(i, j);
	}
}

public sealed class NoitaGroundTile : NoitaTileBase
{
	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		MineResist = 1f;
	}
}

public sealed class NoitaHardTile : NoitaTileBase
{
	public const int Pick = LooseDig.HardPick;

	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		MinPick = Pick;
		MineResist = 2f;
		DustType = DustID.Iron;
		HitSound = Terraria.ID.SoundID.Tink;
	}
}

/// <summary>
/// Durability 14 (the holy mountain's bricks, glowstone, skullrock, cursed rock): beyond Noita's digging and chemistry, and
/// in Terraria a gate as the jungle temple's bricks are: a pickaxe of 210 (Plantera beaten), no dynamite.
/// </summary>
public sealed class NoitaSacredTile : NoitaTileBase
{
	public const int Pick = LooseDig.SacredPick;

	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		MinPick = Pick;
		MineResist = 4f;
		DustType = DustID.Stone;
		HitSound = Terraria.ID.SoundID.Tink;
		TileID.Sets.CanBeClearedDuringGeneration[Type] = false;
	}

	public override bool CanExplode(int i, int j) => false;

}

public sealed class NoitaOreTile : NoitaTileBase
{
	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		Main.tileSpelunker[Type] = true;
		Main.tileShine[Type] = 900;
		Main.tileOreFinderPriority[Type] = 300;
		MinPick = 35;
		DustType = DustID.Gold;
	}
}

/// <summary>Grass, moss, roots, trees, mushrooms, and the thin edge of rock that didn't fill a tile: drawn, no collision.</summary>
public sealed class NoitaPlantTile : NoitaTileBase
{
	protected override bool IsSolid => false;

	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		Main.tileCut[Type] = true;
		Main.tileNoAttach[Type] = true;
		Main.tileLavaDeath[Type] = true;
		// where water meets lava in it, it goes (as Terraria's vines and grass): kept, it ate every drop that came by
		// (Liquid.LiquidCheck takes the water, then finds the tile and makes no obsidian)
		Main.tileObsidianKill[Type] = true;
		DustType = DustID.Grass;
		HitSound = Terraria.ID.SoundID.Grass;
	}
}

/// <summary>Noita's sky clouds: a platform.</summary>
public sealed class NoitaCloudTile : NoitaTileBase
{
	public override void SetStaticDefaults()
	{
		base.SetStaticDefaults();
		Main.tileSolidTop[Type] = true;
		Main.tileSolid[Type] = true;
		Main.tileBlockLight[Type] = false;
		Main.tileTable[Type] = true;
		Main.tileObsidianKill[Type] = true;
		DustType = DustID.Cloud;
	}
}

/// <summary>
/// A pixel scene's background image where Noita's sky light reaches (the statues with the controls by the mountain's way
/// in): the image is drawn in its own colours over Terraria's sky, and the sun shines through it as through no wall
/// (<see cref="NoitaPlacer"/>; out of the sky's reach, the image is drawn over <see cref="NoitaBackdropWall"/>).
/// </summary>
public sealed class NoitaSceneWall : ModWall
{
	public override string Texture => "Terraria/Images/Wall_" + WallID.Stone;

	public override void SetStaticDefaults()
	{
		Main.wallHouse[Type] = false;
		Main.wallLight[Type] = true;
		// on the map as the statues' weathered stone (an entry-less wall is drawn black there)
		AddMapEntry(new Color(126, 132, 122));
		DustType = DustID.Stone;
	}

	public override bool PreDraw(int i, int j, SpriteBatch spriteBatch)
	{
		NoitaTileRenderer.DrawWall(i, j, spriteBatch);
		return false;
	}
}

/// <summary>The background behind Noita areas: the biome's own backdrop image.</summary>
public sealed class NoitaBackdropWall : ModWall
{
	public override string Texture => "Terraria/Images/Wall_" + WallID.Stone;

	public override void SetStaticDefaults()
	{
		Main.wallHouse[Type] = false;
		AddMapEntry(new Color(28, 26, 30));
		DustType = DustID.Stone;
	}

	public override bool PreDraw(int i, int j, SpriteBatch spriteBatch)
	{
		NoitaTileRenderer.DrawWall(i, j, spriteBatch);
		return false;
	}

	/// <summary>
	/// Noita's caves are gloomy, not pitch black: open backdrop gives a faint light in the biome's tone (Terraria's
	/// torches still matter; solid ground in front of the wall stays dark).
	/// </summary>
	public override void ModifyLight(int i, int j, ref float r, ref float g, ref float b)
	{
		Tile t = Main.tile[i, j];
		if (t.HasTile && Main.tileSolid[t.TileType])
			return;
		// as much of it as Noita's backdrop round this tile, in the tones round it (9×9, kept per chunk);
		// until its chunk is known, the 5×5 share in its own tone
		if (!NoitaTileRenderer.BackdropLightAt(i, j, out Vector3 tone)) {
			int noita = 0;
			for (int dx = -2; dx <= 2; dx++)
				for (int dy = -2; dy <= 2; dy++)
					if (WorldGen.InWorld(i + dx, j + dy) && Main.tile[i + dx, j + dy].WallType == Type)
						noita++;
			tone = NoitaTileRenderer.AmbientOf(NoitaTileData.BiomeAt(i, j)) * (noita / 25f);
		}
		r = Math.Max(r, tone.X);
		g = Math.Max(g, tone.Y);
		b = Math.Max(b, tone.Z);
	}
}
