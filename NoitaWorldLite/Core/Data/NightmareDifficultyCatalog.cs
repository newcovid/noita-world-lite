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
	public static NightmareDifficultyCatalog Empty { get; } = new(new Dictionary<string, NativeEnemyDifficulty>(StringComparer.Ordinal));
	public IReadOnlyDictionary<string, NativeEnemyDifficulty> Biomes { get; }
	private NightmareDifficultyCatalog(Dictionary<string, NativeEnemyDifficulty> biomes) => Biomes = biomes;
	public NativeEnemyDifficulty For(string biome) => biome != null && Biomes.TryGetValue(biome, out var value) ? value : NativeEnemyDifficulty.Normal;

	public static NightmareDifficultyCatalog Load(NoitaVfs vfs)
	{
		ArgumentNullException.ThrowIfNull(vfs);
		var biomes = new Dictionary<string, NativeEnemyDifficulty>(StringComparer.Ordinal);
		var lua = new LuaHost(vfs);
		foreach (string name in new[] { "ModMagicNumbersFileAdd", "ModLuaFileAppend", "GlobalsSetValue", "LoadPixelScene", "GameAddFlagRun" })
			lua.Register(name, (_, _) => DynValue.Nil);
		lua.Register("GlobalsGetValue", (_, _) => DynValue.NewString(""));
		lua.Register("BiomeSetValue", (_, args) => {
			if (args.Count < 3 || args[0].Type != DataType.String || args[1].Type != DataType.String || args[2].Type != DataType.Number)
				return DynValue.Nil;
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

	/// <summary>
	/// Loads optional loose Nightmare biome settings when present, falling back to <see cref="Empty"/> when absent or invalid.
	/// <paramref name="error"/> is null when the optional script is simply absent from the installation.
	/// </summary>
	public static bool TryLoad(NoitaVfs vfs, out NightmareDifficultyCatalog catalog, out Exception error)
	{
		error = null;
		if (vfs == null || !vfs.Exists(Script)) {
			catalog = Empty;
			return false;
		}
		try {
			catalog = Load(vfs);
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or InterpreterException) {
			catalog = Empty;
			error = ex;
			return false;
		}
	}
}
