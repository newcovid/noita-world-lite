using System;
using System.Collections.Generic;
using System.IO;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Data;

internal readonly record struct BiomeGameplay(CellModifiers Cells, byte StainChance, byte StainAmount,
	bool Conductive, float Gravity, float ProjectileDrag)
{
	internal static readonly BiomeGameplay Neutral = new(default, 0, 0, false, 1f, 1f);
}

/// <summary>Appearance and supported runtime writes from the installed biome modifier script.</summary>
internal readonly record struct BiomeAppearance(float Red, float Green, float Blue, float Grayscale, float Dust,
	ImportantNotice? Banner = null, BiomeGameplay? Gameplay = null, sbyte FogDelta = 0)
{
	internal static readonly BiomeAppearance Neutral = new(1f, 1f, 1f, 0f, 0f);
	internal const string Script = "data/scripts/biome_modifiers.lua";
	internal bool HasVisuals => Red != 1f || Green != 1f || Blue != 1f || Grayscale != 0f || Dust != 0f;
	internal bool HasModifier => HasVisuals || Gameplay.HasValue || FogDelta != 0;

	internal static IReadOnlyDictionary<string, BiomeAppearance> Load(NoitaVfs vfs, uint seed, bool gameplay = true)
		=> Load(vfs, seed, gameplay, out _);

	internal static IReadOnlyDictionary<string, BiomeAppearance> Load(NoitaVfs vfs, uint seed, bool gameplay,
		out IReadOnlyDictionary<string, string> selected)
	{
		var values = new Dictionary<string, BiomeAppearance>(StringComparer.Ordinal);
		var choices = new Dictionary<string, string>(StringComparer.Ordinal);
		selected = choices;
		var banners = new Dictionary<string, (string Title, string Decoration)>(StringComparer.Ordinal);
		if (vfs == null || !vfs.Exists(Script))
			return values;

		var lua = new LuaHost(vfs);
		lua.Register("ProceduralRandomf", (_, args) => DynValue.NewNumber(NoitaRandom.ProceduralRange(
			args[0].Number, args[1].Number, seed, (float)args[2].Number, (float)args[3].Number)));
		lua.Register("StatsGlobalGetValue", (_, _) => DynValue.NewString("0"));
		lua.Register("GameIsModeFullyDeterministic", (_, _) => DynValue.False);
		lua.Register("HasFlagPersistent", (_, _) => DynValue.False);
		foreach (string name in new[] { "BiomeMaterialGetValue", "BiomeMaterialSetValue", "BiomeVegetationSetValue" })
			lua.Register(name, (_, _) => DynValue.Nil);
		lua.Register("BiomeSetValue", (_, args) => {
			string file = BiomeName(args[0].String);
			string field = args[1].String;
			DynValue raw = args[2];
			if (file == null) return DynValue.Nil;
			if (raw.Type == DataType.String && field is "mModifierUIDescription" or "mModifierUIDecorationFile") {
				var (title, decoration) = banners.GetValueOrDefault(file);
				banners[file] = field == "mModifierUIDescription" ? (raw.String, decoration) : (title, raw.String);
				return DynValue.Nil;
			}
			if (!ReadNumber(raw, out float value))
				return DynValue.Nil;
			BiomeAppearance current = values.GetValueOrDefault(file, Neutral);
			BiomeAppearance next = field switch {
				"color_grading_r" => current with { Red = Math.Clamp(value, 0f, 4f) },
				"color_grading_g" => current with { Green = Math.Clamp(value, 0f, 4f) },
				"color_grading_b" => current with { Blue = Math.Clamp(value, 0f, 4f) },
				"color_grading_grayscale" => current with { Grayscale = Math.Clamp(value, 0f, 1f) },
				_ => current,
			};
			if (next != current)
				values[file] = next;
			return DynValue.Nil;
		});
		lua.Register("BiomeObjectSetValue", (_, args) => {
			if (args[1].String != "modifiers" || BiomeName(args[0].String) is not { } file)
				return DynValue.Nil;
			BiomeAppearance current = values.GetValueOrDefault(file, Neutral);
			string field = args[2].String;
			DynValue raw = args[3];
			if (field == "dust_amount" && ReadNumber(raw, out float dust))
				values[file] = current with { Dust = Math.Clamp(dust, 0f, 1f) };
			else if (field == "fog_of_war_delta" && ReadNumber(raw, out float fog))
				values[file] = current with { FogDelta = (sbyte)Math.Clamp(fog, sbyte.MinValue, sbyte.MaxValue) };
			else if (gameplay) {
				BiomeGameplay previous = current.Gameplay ?? BiomeGameplay.Neutral;
				BiomeGameplay effects = ApplyGameplay(previous, field, raw);
				if (effects != previous)
					values[file] = current with { Gameplay = effects == BiomeGameplay.Neutral ? null : effects };
			}
			return DynValue.Nil;
		});
		if (lua.DoFile(Script) is not { Type: DataType.Function } apply)
			throw new InvalidDataException("The Noita biome modifier script did not return its initializer.");
		lua.Script.Call(apply);
		// This native function recreates the same seeded mapping without applying any writes.
		if (lua.Script.Globals.Get("get_modifier_mappings") is not { Type: DataType.Function } mapping ||
			lua.Script.Call(mapping) is not { Type: DataType.Table } resolved)
			throw new InvalidDataException("The Noita biome modifier script did not expose its selected modifiers.");
		foreach (var pair in resolved.Table.Pairs)
			if (pair.Key.Type == DataType.String && pair.Value.Type == DataType.Table &&
				pair.Value.Table.Get("id") is { Type: DataType.String } id)
				choices.Add(pair.Key.String, id.String);
		foreach (var (file, (title, decoration)) in banners)
			if (values.TryGetValue(file, out var value) && value.HasModifier &&
				ImportantNotice.TryCreate(title, "", decoration, out var banner))
				values[file] = value with { Banner = banner };
		return values;
	}

	private static BiomeGameplay ApplyGameplay(BiomeGameplay current, string field, DynValue raw)
	{
		if (field == "everything_is_conductive" && raw.Type == DataType.Boolean)
			return current with { Conductive = raw.Boolean };
		if (!ReadNumber(raw, out float value))
			return current;
		byte chance = (byte)Math.Clamp(value, 0f, 100f);
		return field switch {
			"fire_extinguish_chance" => current with { Cells = current.Cells with { Extinguish = chance } },
			"reaction_freeze_chance" => current with { Cells = current.Cells with { Freeze = chance } },
			"reaction_unfreeze_chance" => current with { Cells = current.Cells with { Unfreeze = chance } },
			"random_water_stains_chance" => current with { StainChance = chance },
			"random_water_stains_amount" => current with { StainAmount = (byte)Math.Clamp(value, 0f, 255f) },
			"entity_gravity_y_multiplier" => current with { Gravity = Math.Clamp(value, 0f, 4f) },
			"projectile_drag_coeff" => current with { ProjectileDrag = Math.Clamp(value, 0f, 4f) },
			_ => current,
		};
	}

	private static string BiomeName(string file)
	{
		const string prefix = "data/biome/";
		const string extension = ".xml";
		return file != null && file.Length > prefix.Length + extension.Length && file.StartsWith(prefix, StringComparison.Ordinal) &&
			file.EndsWith(extension, StringComparison.Ordinal) ? file[prefix.Length..^extension.Length] : null;
	}

	private static bool ReadNumber(DynValue raw, out float value)
	{
		value = (float)raw.Number;
		return raw.Type == DataType.Number && float.IsFinite(value);
	}
}
