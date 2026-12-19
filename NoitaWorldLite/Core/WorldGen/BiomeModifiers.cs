using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Noita's biome modifiers (data/scripts/biome_modifiers.lua) for a world: which modifier each biome has
/// (<c>get_modifier_mappings</c>: ProceduralRandomf at the fixed point 347893, 90734 of the world's seed) and what
/// <c>init_biome_modifiers</c> writes into the biome configs, recorded per biome file as the script's
/// BiomeSetValue / BiomeObjectSetValue / BiomeVegetationSetValue / BiomeMaterialSetValue calls. The spawn lists change
/// in each biome script's own state (<c>biome_modifiers_inject_spawns</c>, <see cref="BiomeLua"/>).
/// </summary>
public sealed class BiomeModifiers
{
	public const string Script = "data/scripts/biome_modifiers.lua";

	/// <summary>A modifier as a biome has it: its id and the text and picture shown on entering the biome.</summary>
	public sealed record Modifier(string Id, string Description, string Decoration);

	/// <summary>What the modifier's action wrote into one biome's config, in call order.</summary>
	public sealed class Edits
	{
		/// <summary>BiomeSetValue: the biome's own fields (color_grading_*, fog_of_war_type, mModifierUI*).</summary>
		public readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);
		/// <summary>BiomeObjectSetValue(file, "modifiers", field, value).</summary>
		public readonly Dictionary<string, string> Modifiers = new(StringComparer.Ordinal);
		/// <summary>BiomeVegetationSetValue(file, material, field, value).</summary>
		public readonly List<(string Material, string Field, string Value)> Vegetation = new();
		/// <summary>BiomeMaterialSetValue(file, material, field, value).</summary>
		public readonly List<(string Material, string Field, string Value)> Materials = new();
	}

	/// <summary>Biome name (the xml file's base name, as the script's lists name them) → its modifier.</summary>
	public IReadOnlyDictionary<string, Modifier> ByBiome => _byBiome;
	/// <summary>Biome file (data/biome/&lt;name&gt;.xml) → what the modifier applied to it.</summary>
	public IReadOnlyDictionary<string, Edits> ByFile => _byFile;

	private readonly Dictionary<string, Modifier> _byBiome = new(StringComparer.Ordinal);
	private readonly Dictionary<string, Edits> _byFile = new(StringComparer.Ordinal);

	public static readonly BiomeModifiers None = new();

	/// <summary>The modifiers of the world <paramref name="seed"/> (round <paramref name="newGamePlus"/>).</summary>
	/// <param name="deaths">StatsGlobalGetValue("death_count"): under 8, the first biome group has none.</param>
	/// <param name="flag">HasFlagPersistent, for the modifiers that need an unlock (moon_is_sun, darkmoon_is_darksun); none when null.</param>
	public static BiomeModifiers Run(NoitaVfs vfs, long seed, int newGamePlus, int deaths = 0, Func<string, bool> flag = null)
	{
		var result = new BiomeModifiers();
		if (vfs == null || !vfs.Exists(Script))
			return result;
		var world = new GenWorld { NewGamePlusCount = newGamePlus };
		world.Random.WorldSeed = seed;
		var host = new LuaHost(vfs);
		NoitaApi.Register(host, () => world);
		host.Register("StatsGlobalGetValue", (ctx, a) => DynValue.NewString(a.Count > 0 && a[0].CastToString() == "death_count" ? deaths.ToString(CultureInfo.InvariantCulture) : "0"));
		host.Register("GameIsModeFullyDeterministic", (ctx, a) => DynValue.False);
		host.Register("HasFlagPersistent", (ctx, a) => DynValue.NewBoolean(a.Count > 0 && flag?.Invoke(a[0].CastToString()) == true));
		Edits Of(CallbackArguments a) {
			string file = a.Count > 0 ? a[0].CastToString() ?? "" : "";
			if (!result._byFile.TryGetValue(file, out Edits e))
				result._byFile[file] = e = new Edits();
			return e;
		}
		host.Register("BiomeSetValue", (ctx, a) => {
			if (a.Count >= 3)
				Of(a).Values[a[1].CastToString() ?? ""] = Text(a[2]);
			return DynValue.Nil;
		});
		host.Register("BiomeObjectSetValue", (ctx, a) => {
			if (a.Count >= 4 && a[1].CastToString() == "modifiers")
				Of(a).Modifiers[a[2].CastToString() ?? ""] = Text(a[3]);
			return DynValue.Nil;
		});
		host.Register("BiomeVegetationSetValue", (ctx, a) => {
			if (a.Count >= 4)
				Of(a).Vegetation.Add((a[1].CastToString() ?? "", a[2].CastToString() ?? "", Text(a[3])));
			return DynValue.Nil;
		});
		host.Register("BiomeMaterialSetValue", (ctx, a) => {
			if (a.Count >= 4)
				Of(a).Materials.Add((a[1].CastToString() ?? "", a[2].CastToString() ?? "", Text(a[3])));
			return DynValue.Nil;
		});
		host.Register("BiomeMaterialGetValue", (ctx, a) => DynValue.Nil);
		host.DoFile(Script);
		if (host.Script.Globals.Get("get_modifier_mappings") is { Type: DataType.Function } mappings
			&& host.Script.Call(mappings) is { Type: DataType.Table } map)
			foreach (TablePair p in map.Table.Pairs) {
				if (p.Key.Type != DataType.String || p.Value.Type != DataType.Table)
					continue;
				Table m = p.Value.Table;
				result._byBiome[p.Key.String] = new Modifier(m.Get("id").CastToString() ?? "", m.Get("ui_description").CastToString() ?? "",
					m.Get("ui_decoration_file").CastToString() ?? "");
			}
		if (host.Script.Globals.Get("init_biome_modifiers") is { Type: DataType.Function } init)
			host.Script.Call(init);
		return result;
	}

	/// <summary>
	/// The map's biomes that run <paramref name="script"/>, in the order Noita loads them (_biomes_all.xml): its state
	/// is one per script file, and each of them injects its modifier's spawns into it.
	/// </summary>
	public static List<string> SharingScript(BiomeTable table, Func<string, string> scriptOf, string script)
	{
		var list = new List<string>();
		foreach (var (file, _) in table.ByColor.Values)
			if (!list.Contains(file) && scriptOf(file) == script)
				list.Add(file);
		return list;
	}

	/// <summary>
	/// Runs a biome script's <c>biome_modifiers_inject_spawns</c> in the script's own state for each biome that runs it
	/// (by the file's base name; Noita calls it once per loaded biome, after the script's top level and before any spawn),
	/// so its spawn lists take the modifiers' additions. The mappings it works out read the death count, the mode and the
	/// unlocks as the world's generation did (<see cref="WorldGenerator.Modifiers"/>), whatever the live world's stats say
	/// by then.
	/// </summary>
	public static void InjectSpawns(LuaHost host, IEnumerable<string> biomeFiles, Func<string, bool> flag = null)
	{
		Table g = host.Script.Globals;
		if (biomeFiles == null || g.Get("biome_modifiers_inject_spawns") is not { Type: DataType.Function } inject)
			return;
		DynValue stats = g.Get("StatsGlobalGetValue"), mode = g.Get("GameIsModeFullyDeterministic"), flags = g.Get("HasFlagPersistent");
		host.Register("StatsGlobalGetValue", (ctx, a) => DynValue.NewString("0"));
		host.Register("GameIsModeFullyDeterministic", (ctx, a) => DynValue.False);
		host.Register("HasFlagPersistent", (ctx, a) => DynValue.NewBoolean(a.Count > 0 && flag?.Invoke(a[0].CastToString()) == true));
		try {
			foreach (string biomeFile in biomeFiles)
				host.Script.Call(inject, System.IO.Path.GetFileNameWithoutExtension(biomeFile));
		}
		finally {
			g["StatsGlobalGetValue"] = stats;
			g["GameIsModeFullyDeterministic"] = mode;
			g["HasFlagPersistent"] = flags;
		}
	}

	private static string Text(DynValue v) => v.Type switch {
		DataType.Boolean => v.Boolean ? "1" : "0",
		DataType.Number => v.Number.ToString(CultureInfo.InvariantCulture),
		_ => v.CastToString() ?? "",
	};

	/// <summary>The modifier the biome has, by its file; null when none.</summary>
	public Modifier Of(string biomeFile) =>
		_byBiome.TryGetValue(System.IO.Path.GetFileNameWithoutExtension(biomeFile ?? ""), out Modifier m) ? m : null;

	/// <summary>The biome's modifier description and picture as the script set them; null when no modifier applied there.</summary>
	public (string Description, string Decoration)? Shown(string biomeFile) =>
		_byFile.TryGetValue(biomeFile ?? "", out Edits e) && e.Values.TryGetValue("mModifierUIDescription", out string d)
			? (d, e.Values.GetValueOrDefault("mModifierUIDecorationFile", "")) : null;

	/// <summary>A "modifiers" field of the biome as a number; <paramref name="fallback"/> when the modifier does not set it.</summary>
	public float Number(string biomeFile, string field, float fallback) =>
		_byFile.TryGetValue(biomeFile ?? "", out Edits e) && e.Modifiers.TryGetValue(field, out string v)
		&& float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;

	/// <summary>A "modifiers" switch of the biome (everything_is_conductive).</summary>
	public bool Switch(string biomeFile, string field) =>
		_byFile.TryGetValue(biomeFile ?? "", out Edits e) && e.Modifiers.TryGetValue(field, out string v) && v is "1" or "true";

	/// <summary>
	/// The edits made to a biome's vegetation and ground materials, applied to its parsed config: each vegetation call
	/// changes every entry with that current tree_material (so the freeze's later "grass_ice" call reaches the grass it
	/// turned), each material call the first MaterialComponent of that material; the chooser keeps the value range the
	/// file gave (<see cref="BiomeMaterials.Component.LoadedMin"/>).
	/// </summary>
	public void Apply(BiomeDef d)
	{
		if (d == null || !_byFile.TryGetValue(d.File, out Edits e))
			return;
		foreach (var (material, field, value) in e.Vegetation)
			foreach (BiomeVegetation v in d.Vegetation) {
				if (v.Material != material)
					continue;
				switch (field) {
					case "tree_material": v.Material = value; break;
					case "tree_probability": v.Probability = Float(value, v.Probability); break;
				}
			}
		foreach (var (material, field, value) in e.Materials) {
			// the first component of the material in the chooser's order (material_index, then file order)
			BiomeMaterials.Component c = d.MaterialComponents.Select((x, i) => (x, i)).OrderBy(t => t.x.Index).ThenBy(t => t.i)
				.Select(t => t.x).FirstOrDefault(x => x.Material == material);
			if (c == null)
				continue;
			if (field is "material_min" or "material_max" && float.IsNaN(c.LoadedMin))
				(c.LoadedMin, c.LoadedMax) = (c.Min, c.Max);
			switch (field) {
				case "material_min": c.Min = Float(value, c.Min); break;
				case "material_max": c.Max = Float(value, c.Max); break;
				case "is_rare": c.IsRare = value is "1" or "true"; break;
			}
		}
	}

	private static float Float(string s, float fallback) =>
		float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;
}
