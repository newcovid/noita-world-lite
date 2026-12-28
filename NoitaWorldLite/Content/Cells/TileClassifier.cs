using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Which Noita material a tile stands for when the vanilla table (<see cref="FusionMap.TileMaterial"/>) doesn't
/// say: every other block, vanilla or another mod's. Nothing here names a particular mod: Terraria and each mod
/// already describe their blocks — the block's name (CalamityMod's "SulphurousSand", "Voidstone"), the sets it is
/// in (sand, stone, ice, grass, ore), whether it is made from other blocks (a building block), its dust and the
/// pickaxe power it needs. Every block gets the nearest Noita material, buildings too (bricks are concrete, planks
/// wood, plating steel: minding your house is the player's business, as with Terraria's own dynamite); whatever
/// needs a pickaxe of 65+ (dungeon and temple bricks, ebonstone, Calamity's abyss...) becomes Noita's acid-proof
/// hard rock, so chemistry never gets round Terraria's progression. Only what isn't ground at all stays inert
/// (clouds). Mods can declare their blocks (<see cref="Declare"/>, Mod.Call) and players can correct any block in
/// the config; both win over the guess.
/// </summary>
public static class TileClassifier
{
	public enum Kind : byte
	{
		Inert, Sand, Sandstone, Soil, Mud, Snow, Ice, Grass, Leaves, Wood, Rock, HardRock, LavaRock, Bone, Wax, Fungus, Ore, Brick, Metal, Glass,
	}

	public static string MaterialOf(Kind k) => k switch {
		Kind.Sand => "sand_static",
		Kind.Sandstone => "sandstone",
		Kind.Soil => FusionMap.Soil,
		Kind.Mud => FusionMap.Mud,
		Kind.Snow => "snow_static",
		Kind.Ice => "ice_static",
		Kind.Grass => "grass",
		Kind.Leaves => "plant_material",
		Kind.Wood => "wood_static",
		Kind.Rock or Kind.Ore => "rock_static",
		Kind.HardRock => "rock_hard",
		Kind.LavaRock => "lavarock_static",
		Kind.Bone => "bone_static",
		Kind.Wax => "wax",
		Kind.Fungus => "fungisoil",
		Kind.Brick => "concrete_static",
		Kind.Metal => "steel_static",
		Kind.Glass => "glass_static",
		_ => null,
	};

	/// <summary>Pickaxe power from which ground is out of chemistry's reach (Terraria's gate after the first evil boss).</summary>
	public const int HardPick = 65;

	/// <summary>Modded ores found by name (no Ore set, no spelunker glow): chemistry drops their item like any ore.</summary>
	public static readonly HashSet<int> NamedOres = new();

	/// <summary>Every classified tile type of other mods, with the reason (tests and the coverage report print them).</summary>
	public static readonly Dictionary<int, (Kind kind, string why)> Modded = new();

	// Names are matched word by word (CamelCase split, lower case): a word matches a rule word when it is that word, or,
	// for rule words of four letters or more, starts or ends with it ("navystone", "magmastone", "cinderplate").
	// Building words win over ground words ("SandstoneBrick" is brickwork); "block" only when no ground word says
	// otherwise; among ground words the first match wins (sandstone before sand, magma before stone).
	private static readonly (string word, Kind kind)[] Building = {
		("plating", Kind.Metal), ("plate", Kind.Metal), ("panel", Kind.Metal), ("pipe", Kind.Metal), ("chain", Kind.Metal),
		("grate", Kind.Metal), ("girder", Kind.Metal), ("metal", Kind.Metal), ("steel", Kind.Metal),
		("glass", Kind.Glass),
		("plank", Kind.Wood), ("planks", Kind.Wood), ("shingle", Kind.Wood), ("shingles", Kind.Wood), ("roof", Kind.Wood),
		("fence", Kind.Wood), ("parquet", Kind.Wood), ("beam", Kind.Wood),
		("brick", Kind.Brick), ("bricks", Kind.Brick), ("slab", Kind.Brick), ("pillar", Kind.Brick), ("smooth", Kind.Brick),
		("carved", Kind.Brick), ("polished", Kind.Brick), ("engraved", Kind.Brick), ("chiseled", Kind.Brick), ("lab", Kind.Brick),
		("laboratory", Kind.Brick), ("wallpaper", Kind.Brick), ("ornate", Kind.Brick), ("gilded", Kind.Brick), ("tiles", Kind.Brick),
		("masonry", Kind.Brick), ("pavement", Kind.Brick),
	};

	/// <summary>Not ground at all: no material.</summary>
	private static readonly string[] NotGround = { "cloud", "clouds" };

	private static readonly (string word, Kind kind)[] Ground = {
		("sandstone", Kind.Sandstone), ("fossil", Kind.Sandstone), ("sand", Kind.Sand), ("gravel", Kind.Sand),
		("slush", Kind.Snow), ("snow", Kind.Snow), ("permafrost", Kind.Ice), ("glacier", Kind.Ice), ("frost", Kind.Ice), ("ice", Kind.Ice),
		("grass", Kind.Grass), ("turf", Kind.Grass), ("sod", Kind.Grass), ("moss", Kind.Rock), ("mossy", Kind.Rock),
		("leaves", Kind.Leaves), ("leaf", Kind.Leaves), ("foliage", Kind.Leaves),
		("wood", Kind.Wood), ("log", Kind.Wood), ("timber", Kind.Wood), ("bark", Kind.Wood), ("root", Kind.Wood), ("roots", Kind.Wood),
		("living", Kind.Wood),
		("mush", Kind.Mud), ("mud", Kind.Mud), ("sludge", Kind.Mud), ("muck", Kind.Mud), ("silt", Kind.Soil), ("clay", Kind.Soil),
		("dirt", Kind.Soil), ("soil", Kind.Soil), ("loam", Kind.Soil), ("peat", Kind.Soil), ("ash", Kind.Soil), ("remains", Kind.Soil),
		("bone", Kind.Bone), ("bones", Kind.Bone), ("hive", Kind.Wax), ("wax", Kind.Wax), ("honey", Kind.Wax),
		("fungus", Kind.Fungus), ("fungal", Kind.Fungus), ("mycelium", Kind.Fungus), ("shroom", Kind.Fungus), ("mushroom", Kind.Fungus),
		("slag", Kind.LavaRock), ("magma", Kind.LavaRock), ("basalt", Kind.LavaRock), ("scoria", Kind.LavaRock), ("pumice", Kind.LavaRock),
		("cinder", Kind.LavaRock), ("brimstone", Kind.LavaRock), ("mantle", Kind.LavaRock), ("obsidian", Kind.LavaRock),
		("hellstone", Kind.LavaRock), ("molten", Kind.LavaRock), ("lava", Kind.LavaRock),
		("stone", Kind.Rock), ("rock", Kind.Rock), ("slate", Kind.Rock), ("shale", Kind.Rock), ("marble", Kind.Rock),
		("granite", Kind.Rock), ("cobble", Kind.Rock), ("crag", Kind.Rock), ("coral", Kind.Rock), ("chalk", Kind.Rock),
		("bedrock", Kind.Rock), ("boulder", Kind.Rock), ("cliff", Kind.Rock), ("crust", Kind.Rock), ("geode", Kind.Rock),
	};

	/// <summary>"HardenedSulphurousSandstone" → hardened, sulphurous, sandstone.</summary>
	public static List<string> Words(string name)
	{
		var words = new List<string>();
		int start = 0;
		for (int k = 1; k <= name.Length; k++) {
			bool cut = k == name.Length || name[k] == '_' || char.IsUpper(name[k]) && !char.IsUpper(name[k - 1]) ||
				char.IsDigit(name[k]) != char.IsDigit(name[k - 1]);
			if (!cut)
				continue;
			string w = name[start..k].Trim('_').ToLowerInvariant();
			if (w.Length > 0)
				words.Add(w);
			start = k;
		}
		return words;
	}

	private static bool Matches(List<string> words, string rule)
	{
		foreach (string w in words)
			if (w == rule || rule.Length >= 4 && (w.StartsWith(rule, StringComparison.Ordinal) || w.EndsWith(rule, StringComparison.Ordinal)))
				return true;
		return false;
	}

	/// <summary>Fills <paramref name="table"/> for every tile type not <paramref name="listed"/> (vanilla's table goes first).</summary>
	public static void ClassifyRest(ushort[] table, Func<string, ushort> materialId, Func<int, bool> listed)
	{
		Modded.Clear();
		Vanilla.Clear();
		NamedOres.Clear();
		for (int type = 0; type < TileLoader.TileCount; type++) {
			if (listed(type))
				continue;
			var (kind, why) = Classify(type);
			if (type >= TileID.Count)
				Modded[type] = (kind, why);
			else
				Vanilla[type] = (kind, why);
			table[type] = MaterialOf(kind) is { } name ? materialId(name) : (ushort)0;
		}
	}

	/// <summary>Vanilla tile types outside the table, as classified.</summary>
	public static readonly Dictionary<int, (Kind kind, string why)> Vanilla = new();

	public static (Kind kind, string why) Classify(int type)
	{
		if (!Main.tileSolid[type] || Main.tileSolidTop[type] || Main.tileFrameImportant[type])
			return (Kind.Inert, "not a block");
		ModTile mt = TileLoader.GetTile(type);
		List<string> words = Words(mt?.Name ?? TileID.Search.GetName(type));
		foreach (string word in NotGround)
			if (words.Contains(word))
				return (Kind.Inert, "not ground (" + word + ")");
		bool hard = Balance.RequiredPick((ushort)type, 0) >= HardPick;
		if (TileID.Sets.Ore[type] || Main.tileSpelunker[type] || words.Count > 0 && words[^1] == "ore") {
			if (!TileID.Sets.Ore[type] && !Main.tileSpelunker[type])
				NamedOres.Add(type);
			return hard ? (Kind.HardRock, "ore, needs pickaxe " + HardPick + "+") : (Kind.Ore, "ore");
		}
		bool falls = TileID.Sets.Falling[type] || Main.tileSand[type];
		Kind kind = Kind.Inert;
		string why = null;
		foreach (var (word, k) in Building) {
			if (Matches(words, word)) {
				kind = k;
				why = "building word (" + word + ")";
				break;
			}
		}
		if (why != null) {
			// Volcanic/obsidian brickwork (e.g. ObsidianBrick, HellstoneBrick, BrimstoneBrick) stays lava-resistant.
			if (kind == Kind.Brick && GroundWord(words, out Kind volcanic) && volcanic == Kind.LavaRock) {
				kind = Kind.LavaRock;
				why = "volcanic brickwork";
			}
		}
		else if (GroundWord(words, out Kind byName)) {
			kind = byName;
			why = "name";
		}
		else if (words.Contains("block") && !falls) {
			kind = Kind.Brick;
			why = "building word (block)";
		}
		else if (falls || TileID.Sets.Conversion.Sand[type]) {
			kind = Kind.Sand;
			why = "falls / sand set";
		}
		else if (TileID.Sets.Conversion.HardenedSand[type] || TileID.Sets.Conversion.Sandstone[type]) {
			kind = Kind.Sandstone;
			why = "sandstone set";
		}
		else if (TileID.Sets.Conversion.Ice[type] || TileID.Sets.Ices[type]) {
			kind = Kind.Ice;
			why = "ice set";
		}
		else if (TileID.Sets.Grass[type] || TileID.Sets.Conversion.Grass[type] || TileID.Sets.Conversion.JungleGrass[type]) {
			kind = Kind.Grass;
			why = "grass set";
		}
		else if (TileID.Sets.Conversion.Stone[type] || Main.tileStone[type]) {
			kind = Kind.Rock;
			why = "stone set";
		}
		else if (Main.tileBrick[type]) {
			kind = Kind.Brick;
			why = "brick set";
		}
		else if (mt != null && (mt.DustType is DustID.Dirt or DustID.Mud || mt.HitSound is { } s && s.IsTheSameAs(SoundID.Dig) && Main.tileMergeDirt[type])) {
			kind = Kind.Soil;
			why = "dirt dust";
		}
		else {
			kind = Kind.Rock;
			why = "ground by default";
		}
		// a pickaxe gate stays a gate: acid, melting and transmutation don't touch it
		if (hard && kind is not (Kind.Wood or Kind.Leaves or Kind.Grass or Kind.Glass))
			return (Kind.HardRock, why + ", needs pickaxe " + HardPick + "+");
		return (kind, why);
	}

	private static bool GroundWord(List<string> words, out Kind kind)
	{
		foreach (var (word, k) in Ground) {
			if (Matches(words, word)) {
				kind = k;
				return true;
			}
		}
		kind = Kind.Inert;
		return false;
	}

	/// <summary>Materials other mods declared for their blocks (Mod.Call "TileMaterial"; "inert" for none).</summary>
	public static readonly Dictionary<int, string> Declared = new();

	/// <summary>Tiles whose material a mod declared or the player's config set, with where it came from.</summary>
	public static readonly Dictionary<int, (string material, string source)> Overridden = new();

	/// <summary>A mod declares its block's material; applied now if the table exists, else when it is built.</summary>
	public static void Declare(int type, string material)
	{
		Declared[type] = material.Trim();
		MatterSystem.RebuildTileTable();
	}

	/// <summary>
	/// Declarations, then the player's "Mod/Tile = material" lines (the player has the last word). Returns what could
	/// not be applied (unknown tile or material) for the log.
	/// </summary>
	public static List<string> ApplyOverrides(ushort[] table, Func<string, ushort> materialId, IEnumerable<string> lines)
	{
		Overridden.Clear();
		var problems = new List<string>();
		foreach (var (type, material) in Declared)
			Apply(type, material, "declared by " + (TileLoader.GetTile(type)?.Mod.Name ?? "a mod"), $"tile {type}");
		foreach (string line in lines ?? Array.Empty<string>()) {
			if (string.IsNullOrWhiteSpace(line))
				continue;
			int eq = line.IndexOf('=');
			string tile = eq > 0 ? line[..eq].Trim() : "", material = eq > 0 ? line[(eq + 1)..].Trim() : "";
			if (FindTile(tile) is not int type) {
				problems.Add($"\"{line}\": no tile \"{tile}\"");
				continue;
			}
			Apply(type, material, "the config", line);
		}
		return problems;

		void Apply(int type, string material, string source, string what)
		{
			if (type < 0 || type >= table.Length)
				return;
			ushort id = material is "inert" or "" ? (ushort)0 : materialId(material);
			if (id == 0 && material is not ("inert" or "")) {
				problems.Add($"{what}: no Noita material \"{material}\"");
				return;
			}
			table[type] = id;
			Overridden[type] = (id == 0 ? "inert" : material, source);
		}
	}

	/// <summary>"Mod/Tile" (or "Terraria/Silt") to a tile type.</summary>
	public static int? FindTile(string fullName)
	{
		int slash = fullName.IndexOf('/');
		if (slash <= 0)
			return null;
		string mod = fullName[..slash], name = fullName[(slash + 1)..];
		if (mod == "Terraria")
			return TileID.Search.TryGetId(name, out int id) ? id : null;
		return ModContent.TryFind(mod, name, out ModTile mt) ? mt.Type : null;
	}

	/// <summary>"Kind n" counts of the modded table, most common first.</summary>
	public static string Summary() => string.Join(", ", Modded.Values.Concat(Vanilla.Values).GroupBy(v => v.kind).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")) +
		(Overridden.Count > 0 ? $"; {Overridden.Count} set by mods or the config" : "");

	/// <summary>How many classified block types each rule decided ("name 40, crafted 12...").</summary>
	public static string Reasons() => string.Join(", ", Modded.Values.Concat(Vanilla.Values).Select(v => v.why.Split(',')[0].Split(" (")[0])
		.GroupBy(w => w).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
}
