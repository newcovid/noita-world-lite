using System;
using System.Collections.Generic;
using System.IO;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.Data;

public readonly record struct NativeEnemyDifficulty(float Hp, float AttackInterval)
{
	public static readonly NativeEnemyDifficulty Normal = new(1, 1);
}

/// <summary>Capture Nightmare init.lua's biome combat writes from the player's installed data.</summary>
public sealed class NightmareDifficultyCatalog
{
	public const string Script = "mods/nightmare/init.lua";
	public IReadOnlyDictionary<string, NativeEnemyDifficulty> Biomes { get; }
	private NightmareDifficultyCatalog(Dictionary<string, NativeEnemyDifficulty> biomes) => Biomes = biomes;
	public NativeEnemyDifficulty For(string biome) => biome != null && Biomes.TryGetValue(biome, out var value) ? value : NativeEnemyDifficulty.Normal;

	public static NightmareDifficultyCatalog Load(NoitaVfs vfs)
	{
		var biomes = new Dictionary<string, NativeEnemyDifficulty>(StringComparer.Ordinal);
		var lua = new LuaHost(vfs);
		foreach (string name in new[] { "ModMagicNumbersFileAdd", "ModLuaFileAppend", "GlobalsSetValue", "LoadPixelScene", "GameAddFlagRun" })
			lua.Register(name, (_, _) => DynValue.Nil);
		lua.Register("GlobalsGetValue", (_, _) => DynValue.NewString(""));
		lua.Register("BiomeSetValue", (_, args) => {
			string file = args[0].String, field = args[1].String;
			if (!file.StartsWith("data/biome/", StringComparison.Ordinal) || !file.EndsWith(".xml", StringComparison.Ordinal) ||
				field is not ("game_enemy_hp_scale" or "game_enemy_attack_speed")) return DynValue.Nil;
			float number = (float)args[2].Number;
			if (!float.IsFinite(number) || number <= 0) throw new InvalidDataException("Invalid installed Nightmare biome strength.");
			string biome = file["data/biome/".Length..^4];
			var current = biomes.GetValueOrDefault(biome, NativeEnemyDifficulty.Normal);
			biomes[biome] = field == "game_enemy_hp_scale" ? current with { Hp = number } : current with { AttackInterval = number };
			return DynValue.Nil;
		});
		lua.DoFile(Script);
		lua.Call("OnWorldInitialized");
		if (biomes.Count == 0) throw new InvalidDataException("Installed Nightmare initializer contains no biome combat settings.");
		return new(biomes);
	}
}
