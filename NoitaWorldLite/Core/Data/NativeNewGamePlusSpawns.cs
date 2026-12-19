using System;
using System.Collections.Generic;
using System.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Data;

public sealed record NativeDifficultySpawn(string Biome, string Table, string File, int NewGamePlus, double RelativeWeight);

/// <summary>Read native biome table additions; scene functions and world generation are never invoked.</summary>
public static class NativeNewGamePlusSpawns
{
	public static readonly string[] MappedBiomes = { "clouds", "forest", "desert", "sandcave", "crypt", "pyramid", "fungicave",
		"rainforest", "snowcave", "coalmine", "excavationsite", "winter", "lavalake" };

	public static IReadOnlyList<NativeDifficultySpawn> Load(NoitaVfs vfs, string biome, int newGamePlus = 1)
	{
		if (!MappedBiomes.Contains(biome)) return Array.Empty<NativeDifficultySpawn>();
		string file = "data/scripts/biomes/" + biome + ".lua";
		if (!vfs.Exists(file)) return Array.Empty<NativeDifficultySpawn>();
		var world = new EntityWorld { NewGamePlusCount = newGamePlus };
		var lua = new LuaHost(vfs); NoitaApi.Register(lua, () => world);
		foreach (string name in new[] { "RegisterSpawnFunction", "RegisterSpawnFunction2", "RegisterPixelScene", "BiomeMapSetPixel" })
			lua.Register(name, (_, _) => DynValue.Nil);
		lua.DoFile(file);
		var rows = new List<NativeDifficultySpawn>();
		foreach (var pair in lua.Script.Globals.Pairs) {
			if (pair.Key.Type != DataType.String || !pair.Key.String.StartsWith("g_", StringComparison.Ordinal) || pair.Value.Type != DataType.Table) continue;
			var seen = new HashSet<Table>();
			Visit(pair.Value.Table, pair.Key.String, seen);
		}
		return rows;

		void Visit(Table table, string tableName, HashSet<Table> seen)
		{
			if (!seen.Add(table)) return;
			DynValue level = table.Get("ngpluslevel");
			if (level.Type == DataType.Number && level.Number > 0 && level.Number <= newGamePlus) {
				double probability = Number(table, "prob", 0);
				double average = (Number(table, "min_count", 1) + Number(table, "max_count", 1)) / 2;
				if (probability > 0 && average > 0)
					foreach (var (entity, count) in Files(table))
						rows.Add(new(biome, tableName, entity, (int)level.Number, probability * average * count));
				return;
			}
			foreach (DynValue value in table.Values) if (value.Type == DataType.Table) Visit(value.Table, tableName, seen);
		}
	}

	private static double Number(Table table, string key, double fallback) => table.Get(key) is { Type: DataType.Number } value ? value.Number : fallback;

	private static IEnumerable<(string File, double Count)> Files(Table table)
	{
		if (table.Get("entity") is { Type: DataType.String, String.Length: > 0 } entity) yield return (entity.String, 1);
		if (table.Get("entities") is not { Type: DataType.Table } entities) yield break;
		foreach (DynValue value in entities.Table.Values) {
			if (value.Type == DataType.String) yield return (value.String, 1);
			else if (value.Type == DataType.Table) {
				double count = (Number(value.Table, "min_count", 1) + Number(value.Table, "max_count", 1)) / 2;
				foreach (var entry in Files(value.Table)) yield return (entry.File, entry.Count * count);
			}
		}
	}
}
