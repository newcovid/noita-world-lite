using System.Collections.Generic;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Where Noita matter meets Terraria (fuse, don't replace): which Noita material a vanilla tile stands for (so acid
/// can eat stone and fire can catch wood), which Terraria tile resting Noita matter turns back into (sand, dirt,
/// stone, ores...), which Noita liquids go back to Terraria's water, lava, honey and shimmer, and the reactions
/// where Terraria's result wins (its liquid merges: obsidian, honey and crispy honey blocks, aetherium). Other
/// mods' tiles get theirs from <see cref="TileClassifier"/>.
/// </summary>
public static class FusionMap
{
	public const string Obsidian = "fusion_obsidian", CrispyHoney = "fusion_crispy_honey", HoneyBlock = "fusion_honey_block", Aether = "fusion_aether";
	/// <summary>Static solid terrain stand-ins for Terraria mud and soil blocks (preserve hp=2000, acid corrosion, and loose powder debris without passive lava/water erosion).</summary>
	public const string Mud = "fusion_mud", Soil = "fusion_soil";
	/// <summary>Terraria's honey and shimmer as matter: Noita's honey under its own name, and a liquid Noita doesn't have.</summary>
	public const string Honey = "fusion_honey", Shimmer = "fusion_shimmer";

	/// <summary>Vanilla tile → Noita material it stands for. Missing = inert (dungeon bricks, lihzahrd, rare ores...).</summary>
	public static readonly Dictionary<ushort, string> TileMaterial = new() {
		[TileID.Stone] = "rock_static", [TileID.Ebonstone] = "rock_static", [TileID.Crimstone] = "rock_static",
		[TileID.Pearlstone] = "rock_static", [TileID.Granite] = "rock_static_grey", [TileID.Marble] = "rock_static_grey",
		[TileID.Dirt] = Soil, [TileID.ClayBlock] = Soil, [TileID.Ash] = Soil, [TileID.Mud] = Mud,
		[TileID.Grass] = "grass", [TileID.CorruptGrass] = "grass", [TileID.CrimsonGrass] = "grass", [TileID.HallowedGrass] = "grass",
		[TileID.JungleGrass] = "grass", [TileID.MushroomGrass] = "grass",
		[TileID.Sand] = "sand_static", [TileID.Ebonsand] = "sand_static", [TileID.Crimsand] = "sand_static", [TileID.Pearlsand] = "sand_static",
		[TileID.HardenedSand] = "sand_static", [TileID.Sandstone] = "sand_static",
		[TileID.SnowBlock] = "snow_static", [TileID.IceBlock] = "ice_static", [TileID.CorruptIce] = "ice_static",
		[TileID.FleshIce] = "ice_static", [TileID.HallowedIce] = "ice_static",
		[TileID.WoodBlock] = "wood_static", [TileID.BorealWood] = "wood_static", [TileID.RichMahogany] = "wood_static",
		[TileID.Ebonwood] = "wood_static", [TileID.Shadewood] = "wood_static", [TileID.Pearlwood] = "wood_static",
		[TileID.PalmWood] = "wood_static", [TileID.LivingWood] = "wood_static", [TileID.LivingMahogany] = "wood_static",
		[TileID.LeafBlock] = "plant_material", [TileID.LivingMahoganyLeaves] = "plant_material", [TileID.HayBlock] = "plant_material",
		[TileID.Copper] = "copper", [TileID.Tin] = "copper", [TileID.Iron] = "metal", [TileID.Lead] = "metal",
		[TileID.Silver] = "silver", [TileID.Tungsten] = "silver", [TileID.Gold] = "gold_static", [TileID.Platinum] = "gold_static",
		[TileID.Obsidian] = Obsidian, [TileID.ObsidianBrick] = "lavarock_static", [TileID.HellstoneBrick] = "lavarock_static",
		[TileID.Glass] = "glass_static", [TileID.Meteorite] = "meteorite_static",
		[TileID.BoneBlock] = "bone_static", [TileID.Hellstone] = "lavarock_static", [TileID.CrispyHoneyBlock] = CrispyHoney,
		[TileID.HoneyBlock] = HoneyBlock, [TileID.ShimmerBlock] = Aether,
		// the rest of vanilla's natural ground (dungeon and lihzahrd bricks are pickaxe-gated to rock_hard)
		[TileID.CorruptHardenedSand] = "sand_static", [TileID.CrimsonHardenedSand] = "sand_static", [TileID.HallowHardenedSand] = "sand_static",
		[TileID.CorruptSandstone] = "sand_static", [TileID.CrimsonSandstone] = "sand_static", [TileID.HallowSandstone] = "sand_static",
		[TileID.Silt] = Soil, [TileID.Slush] = "snow_static", [TileID.AshGrass] = Soil,
		[TileID.CorruptJungleGrass] = "grass", [TileID.CrimsonJungleGrass] = "grass",
		[TileID.GreenMoss] = "rock_static", [TileID.BrownMoss] = "rock_static", [TileID.RedMoss] = "rock_static",
		[TileID.BlueMoss] = "rock_static", [TileID.PurpleMoss] = "rock_static", [TileID.LavaMoss] = "rock_static",
		[TileID.KryptonMoss] = "rock_static", [TileID.XenonMoss] = "rock_static", [TileID.ArgonMoss] = "rock_static",
		[TileID.VioletMoss] = "rock_static", [TileID.RainbowMoss] = "rock_static", [TileID.Coralstone] = "rock_static",
		[TileID.Amethyst] = "rock_static", [TileID.Topaz] = "rock_static", [TileID.Sapphire] = "rock_static",
		[TileID.Emerald] = "rock_static", [TileID.Ruby] = "rock_static", [TileID.Diamond] = "rock_static", // gems: drop the gem
		[TileID.BreakableIce] = "ice_static", [TileID.Hive] = "wax", [TileID.DesertFossil] = "sandstone", [TileID.FossilOre] = "sandstone",
	};

	/// <summary>
	/// The Noita material of every tile type: the table above for vanilla, <see cref="TileClassifier"/> for other mods'.
	/// Ground behind a pickaxe gate of 65+ (ebonstone, hellstone...) is hard rock: Noita's acid-proof rock, so acid,
	/// melting and transmutation can't get round the gate.
	/// </summary>
	public static ushort[] BuildTileTable(System.Func<string, ushort> materialId)
	{
		var table = new ushort[Terraria.ModLoader.TileLoader.TileCount];
		ushort hard = materialId(TileClassifier.MaterialOf(TileClassifier.Kind.HardRock));
		foreach (var (type, name) in TileMaterial) {
			bool gated = Runtime.Balance.RequiredPick(type, 0) >= TileClassifier.HardPick && name != "wood_static";
			table[type] = gated ? hard : materialId(name);
		}
		TileClassifier.ClassifyRest(table, materialId, type => type < TileID.Count && TileMaterial.ContainsKey((ushort)type));
		foreach (string problem in TileClassifier.ApplyOverrides(table, materialId, NoitaWorldConfig.TileMaterials))
			NoitaWorldMod.Instance?.Logger.Warn("Tile materials: " + problem);
		return table;
	}

	/// <summary>
	/// Noita material → the Terraria tile a resting, nearly full block of it becomes. Only cheap materials Terraria
	/// already gives without limit: Noita can conjure matter (material spells, Midas), so gold, silver, copper, gems
	/// or meteorite crystallizing into ore would mint resources from nothing. Those stay matter.
	/// </summary>
	public static readonly Dictionary<string, ushort> CrystalTile = new() {
		["sand"] = TileID.Sand, ["sand_static"] = TileID.Sand, ["soil"] = TileID.Dirt, ["mud"] = TileID.Mud,
		["grass"] = TileID.Grass, ["snow"] = TileID.SnowBlock, ["snow_static"] = TileID.SnowBlock, ["ice_static"] = TileID.IceBlock,
		["rock_static"] = TileID.Stone, ["rock_static_grey"] = TileID.Stone, ["wood_static"] = TileID.WoodBlock,
		[Obsidian] = TileID.Obsidian, [CrispyHoney] = TileID.CrispyHoneyBlock, [HoneyBlock] = TileID.HoneyBlock, [Aether] = TileID.ShimmerBlock,
	};

	/// <summary>The item mining each <see cref="CrystalTile"/> gives: what a tile's worth of its cells dug loose gives too.</summary>
	public static int ItemOfCrystal(ushort tile) => tile switch {
		TileID.Sand => ItemID.SandBlock, TileID.Dirt or TileID.Grass => ItemID.DirtBlock, TileID.Mud => ItemID.MudBlock,
		TileID.SnowBlock => ItemID.SnowBlock, TileID.IceBlock => ItemID.IceBlock, TileID.Stone => ItemID.StoneBlock, TileID.WoodBlock => ItemID.Wood,
		TileID.Obsidian => ItemID.Obsidian, TileID.CrispyHoneyBlock => ItemID.CrispyHoneyBlock, TileID.HoneyBlock => ItemID.HoneyBlock,
		TileID.ShimmerBlock => ItemID.ShimmerBlock, _ => 0,
	};

	/// <summary>
	/// Tiles chemistry must not turn into matter: ores and gems drop their item instead (and leave no cells), so
	/// acid or lava never destroys resources and never duplicates them.
	/// </summary>
	public static bool DropsInsteadOfMatter(ushort tileType) =>
		TileID.Sets.Ore[tileType] || Main.tileSpelunker[tileType] || tileType is TileID.Meteorite or TileID.Hellstone or TileID.DesertFossil or TileID.FossilOre ||
		TileClassifier.NamedOres.Contains(tileType);

	/// <summary>
	/// Static ground → the loose powder its blasted pixels become (Noita's own pairs); ground that is a powder already
	/// stays itself; rock, wood, brick have none (blasted away, as in Noita).
	/// </summary>
	public static readonly Dictionary<string, string> LooseForm = new() {
		["sand_static"] = "sand", ["snow_static"] = "snow", ["bone_static"] = "bone", ["coal_static"] = "coal",
		[Mud] = "mud", [Soil] = "soil",
	};

	/// <summary>
	/// Liquids that rest as a Terraria liquid (1 water, 2 lava, 3 honey, 4 shimmer) and the material that liquid moves
	/// as: Noita's water and lava, and Terraria's own honey and shimmer under their fusion names (Noita's spells and
	/// reactions make neither, so no honey or shimmer is minted).
	/// </summary>
	public static readonly Dictionary<string, byte> TerrariaLiquid = new() { ["water"] = 1, ["lava"] = 2, [Honey] = 3, [Shimmer] = 4 };

	/// <summary>The material each Terraria liquid (1 water, 2 lava, 3 honey, 4 shimmer) looks like where it rests in a tile.</summary>
	public static readonly string[] LiquidLook = { null, "water", "lava", Honey, Shimmer };

	public static FusionSpec Spec()
	{
		var spec = new FusionSpec();
		// Fusion solids mirror static corrodible rock/earth without [alchemy]/[chaotic_transmutation], preventing
		// transmutation/fungal minting while letting acid, tag converters and explosions treat them like real ground.
		string[] fusionSolidTags = { "[static]", "[solid]", "[earth]", "[corrodible]" };
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Obsidian, CellKind.Solid, 10, 0xFF3C2846,
			Durability: 10, Hp: 100000, Tags: fusionSolidTags, PickPower: LooseDig.HardPick));
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(CrispyHoney, CellKind.Solid, 8, 0xFF2D7BD9,
			Durability: 10, Hp: 2000, Tags: fusionSolidTags));
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(HoneyBlock, CellKind.Solid, 8, 0xFF30A0E8,
			Durability: 10, Hp: 2000, Tags: fusionSolidTags));
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Aether, CellKind.Solid, 8, 0xFFF0C8E6,
			Durability: 10, Hp: 2000, Tags: fusionSolidTags));
		// Static earth stand-ins for Terraria mud/dirt/clay/ash/silt: keep hp=2000 and acid/dig/explosion feel,
		// without [meltable_to_lava] or passive water->mud / lava-blob erosion; blasted debris loosens back to mud/soil.
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Mud, CellKind.Solid, 6, 0xFF213E36,
			Durability: 8, Hp: 2000, Tags: fusionSolidTags));
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Soil, CellKind.Solid, 6, 0xFF1E3136,
			Durability: 8, Hp: 2000, Tags: fusionSolidTags));
		// Terraria's honey flows as Noita's; exclude alchemy/transmutation and fire/lava->lava melting tags
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Honey, CellKind.Powder, 10, 0xFF5ABDE8, Parent: "honey",
			DropTags: new[] { "[chaotic_transmutation]", "[alchemy]", "[meltable_by_fire]", "[meltable_to_lava_fast]" }));
		// Terraria's shimmer: pale violet, lighter than water, non-conductive, gently luminous in pixel state, and protected
		// against spell conversion or blast destruction (only explicit Terraria liquid merges turn it into aetherium).
		spec.SyntheticMaterials.Add(new FusionSpec.Synthetic(Shimmer, CellKind.Liquid, 3, 0xC8F0B4DC,
			Conductive: false, Glow: 80, ProtectedLiquid: true));
		// Terraria's result wins where the two worlds meet: its liquid merges (Liquid.GetLiquidMergeTypes). Lava and water
		// make obsidian (plus Noita's steam); honey with water a honey block, with lava a crispy honey block; shimmer with
		// any of them aetherium. Both liquids' cells become the block, as both tiles' liquid goes into Terraria's
		spec.Overrides.Add(new FusionSpec.Override("[lava]", "water", Obsidian, "steam"));
		spec.Overrides.Add(new FusionSpec.Override("[lava]", "water_ice", Obsidian, "steam"));
		spec.Overrides.Add(new FusionSpec.Override("[lava]", "water_fading", Obsidian, "steam"));
		spec.Overrides.Add(new FusionSpec.Override("water", Honey, HoneyBlock, HoneyBlock));
		spec.Overrides.Add(new FusionSpec.Override("water_fading", Honey, HoneyBlock, HoneyBlock));
		spec.Overrides.Add(new FusionSpec.Override("[lava]", Honey, CrispyHoney, CrispyHoney));
		foreach (string other in new[] { "water", "water_ice", "water_fading", "water_salt", "water_swamp", "[lava]", Honey, "honey" })
			spec.Overrides.Add(new FusionSpec.Override(Shimmer, other, Aether, Aether));
		spec.TileBound.UnionWith(CrystalTile.Keys);
		foreach (var (name, kind) in TerrariaLiquid)
			spec.LiquidBound[name] = kind;
		// Noita's chilly water (water by snow or ice; it melts back to water) rests as Terraria's water: kept as cells, it
		// lifted the pond round it into cells, which met the snow and chilled in turn, until the whole pond was Noita's
		// (2026-10-17). Moving, it chills and freezes as in Noita
		spec.LiquidBound["water_ice"] = 1;
		return spec;
	}
}
