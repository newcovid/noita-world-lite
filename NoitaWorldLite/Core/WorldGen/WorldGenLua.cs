using System;
using System.Collections.Generic;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// The world the biome scripts see while generating: EntityLoad and CreateItemActionEntity only record (the runtime
/// replays the spawn calls with real entities), Raytrace looks at the region being generated.
/// </summary>
public sealed class GenWorld : EntityWorld
{
	public NoitaRegion Region;
	public BiomeTable Table;
	public int ParallelWidth;
	public override (int width, int height) BiomeMapSize => Table == null ? base.BiomeMapSize : (Table.RealWidth, Table.RealHeight);
	public override (int x, int y) ParallelPosition(double x, double y) =>
		SubworldArea.ParallelPosition(x, y, ParallelWidth > 0 ? ParallelWidth : BiomeMapSize.width);
	public Func<int, int, bool> SolidAt = (_, _) => false;
	/// <summary>Set by the generator: what an entity loaded while generating leaves in the ground (its pixel scenes).</summary>
	public Action<string, float, float> Loaded;

	public override NoitaEntity Load(string file, float x, float y)
	{
		Record(new EntitySpawn(file, x, y));
		Loaded?.Invoke(file, x, y);
		return Register(new NoitaEntity { FilePath = file ?? "", X = x, Y = y });
	}

	public override NoitaEntity CreateActionItem(string actionId, float x, float y)
	{
		Record(new EntitySpawn("action:" + actionId, x, y));
		return base.CreateActionItem(actionId, x, y);
	}

	/// <summary>The spawn call being run (<see cref="NoitaRegion.EntityCallY"/>); NaN outside one.</summary>
	public float CallY = float.NaN;

	private void Record(EntitySpawn e)
	{
		if (Region == null)
			return;
		Region.Entities.Add(e);
		Region.EntityCallY.Add(float.IsNaN(CallY) ? e.Y : CallY);
	}

	public override (bool hit, float x, float y) Raytrace(float x1, float y1, float x2, float y2, int mode)
	{
		float dx = x2 - x1, dy = y2 - y1;
		int steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(dx), MathF.Abs(dy)));
		for (int i = 0; i <= steps; i++) {
			float t = steps == 0 ? 0 : i / (float)steps;
			float x = x1 + dx * t, y = y1 + dy * t;
			if (SolidAt((int)MathF.Floor(x), (int)MathF.Floor(y)))
				return (true, x, y);
		}
		return (false, x2, y2);
	}
}

/// <summary>
/// One biome script (Topology lua_script) loaded for generation: its RegisterSpawnFunction colours and functions, run
/// against <see cref="GenWorld"/> with the generation-only API (LoadPixelScene, LoadBackgroundSprite, BiomeMap*).
/// </summary>
public sealed class BiomeLua
{
	public string File { get; }
	public LuaHost Host { get; }
	public readonly Dictionary<uint, string> SpawnFunctions; // ARGB → function

	/// <summary>Set by the generator: what LoadPixelScene / LoadBackgroundSprite do.</summary>
	public Action<string, string, int, int, string, Table> LoadPixelScene;
	public Action<string, int, int> LoadBackground;
	public Func<int, int, double> VerticalPositionInBiome = (_, _) => 0.5;
	public Func<int, int, string> BiomeName = (_, _) => "";

	/// <summary>The world the biome's script sees (<see cref="Bind"/> moves a kept script to another area's).</summary>
	public GenWorld World { get; private set; }

	/// <param name="registered">where the RegisterSpawnFunction calls go (a new map when null): kept when the script fails part way</param>
	/// <param name="biomeFile">the biome the script runs for: the modifiers of the biomes that run the script join its spawn lists (none when null)</param>
	public BiomeLua(WorldGenerator gen, string file, GenWorld world, Dictionary<uint, string> registered = null, string biomeFile = null)
	{
		File = file;
		SpawnFunctions = registered ?? new Dictionary<uint, string>();
		World = world;
		Host = new LuaHost(gen.Vfs, gen.CacheScriptFiles);
		NoitaApi.Register(Host, () => World);
		Host.Register("RegisterSpawnFunction", (ctx, a) => {
			if (a.Count >= 2 && a[0].Type == DataType.Number && a[1].Type == DataType.String)
				SpawnFunctions[unchecked((uint)(long)a[0].Number)] = a[1].String;
			return DynValue.Nil;
		});
		Host.Register("LoadPixelScene", (ctx, a) => {
			string mat = a.Count > 0 && a[0].Type == DataType.String ? a[0].String : "";
			string vis = a.Count > 1 && a[1].Type == DataType.String ? a[1].String : "";
			int x = a.Count > 2 && a[2].Type == DataType.Number ? (int)Math.Floor(a[2].Number) : 0;
			int y = a.Count > 3 && a[3].Type == DataType.Number ? (int)Math.Floor(a[3].Number) : 0;
			string bg = a.Count > 4 && a[4].Type == DataType.String ? a[4].String : "";
			Table colors = a.Count > 7 && a[7].Type == DataType.Table ? a[7].Table : null;
			LoadPixelScene?.Invoke(mat, vis, x, y, bg, colors);
			return DynValue.Nil;
		});
		Host.Register("LoadBackgroundSprite", (ctx, a) => {
			if (a.Count >= 3 && a[0].Type == DataType.String)
				LoadBackground?.Invoke(a[0].String, (int)a[1].CastToNumber().GetValueOrDefault(), (int)a[2].CastToNumber().GetValueOrDefault());
			return DynValue.Nil;
		});
		Host.Register("BiomeMapGetVerticalPositionInsideBiome", (ctx, a) =>
			DynValue.NewNumber(VerticalPositionInBiome((int)(a[0].CastToNumber() ?? 0), (int)(a[1].CastToNumber() ?? 0))));
		Host.Register("BiomeMapGetName", (ctx, a) =>
			DynValue.NewString(BiomeName(a.Count > 0 ? (int)(a[0].CastToNumber() ?? 0) : 0, a.Count > 1 ? (int)(a[1].CastToNumber() ?? 0) : 0)));
		Host.Register("GameGetDateAndTimeLocal", (ctx, a) => NativeCalendar.LocalTime(gen.Date));
		// biome config edits (biome_modifiers.lua at world init: BiomeModifiers records them) and map editing: no effect here
		foreach (string name in new[] { "BiomeSetValue", "BiomeObjectSetValue", "BiomeVegetationSetValue", "BiomeMaterialSetValue",
			"BiomeMapSetPixel", "BiomeMapSetSize", "BiomeMapLoadImage", "PhysicsAddJoint", "GameTriggerMusicEvent",
			"GameTriggerMusicFadeOutAndDequeueAll", "EntitySetComponentsWithTagEnabled", "EntitySetComponentIsEnabled" })
			Host.Register(name, (ctx, a) => DynValue.Nil);
		Host.Register("BiomeMaterialGetValue", (ctx, a) => DynValue.Nil);
		Host.Register("ModIsEnabled", (ctx, a) => DynValue.False);
		Host.Register("GameIsModeFullyDeterministic", (ctx, a) => DynValue.False);
		Host.Register("GameGetOrbCountAllTime", (ctx, a) => DynValue.NewNumber(0));
		Host.Register("SessionNumbersGetValue", (ctx, a) => DynValue.NewString(NewGamePlusRules.SessionNumber(World.NewGamePlusCount, a[0].CastToString())));
		Host.Register("MagicNumbersGetValue", (ctx, a) => DynValue.NewString("0"));
		Host.DoFile(file);
		if (biomeFile != null)
			BiomeModifiers.InjectSpawns(Host, gen.ScriptBiomes(file));
	}

	/// <summary>
	/// The script, already run, set to work on <paramref name="world"/> (another area of the same generation), as Noita
	/// keeps one state per biome script file; the generator sets the callbacks again.
	/// </summary>
	public void Bind(GenWorld world)
	{
		World = world;
		LoadPixelScene = null;
		LoadBackground = null;
		VerticalPositionInBiome = (_, _) => 0.5;
		BiomeName = (_, _) => "";
	}

	public bool HasFunction(string name) => Host.Script.Globals.Get(name).Type == DataType.Function;

	public void Call(string function, params object[] args)
	{
		Multiplayer.Authority.Lua(Multiplayer.LuaPhase.Gameplay);
		DynValue fn = Host.Script.Globals.Get(function);
		if (fn.Type == DataType.Function)
			Host.Script.Call(fn, args);
	}
}
