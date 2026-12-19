using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

public sealed partial class WorldGenerator
{
	private WangWorld _wang;
	private readonly object _wangLock = new();

	/// <summary>
	/// The world wang image of this world's biome map and seed, made once (<see cref="WangWorld"/>): the map Noita's
	/// own size (a map script's is narrower than the base map it is laid into).
	/// </summary>
	public WangWorld Wang
	{
		get {
			lock (_wangLock) {
				if (_wang != null)
					return _wang;
				var map = Table.SourceMap ?? Table.Map;
				int shift = (Table.Map.Width - map.Width) / 2;
				uint seed = unchecked((uint)Seed);
				_wang = new WangWorld(map.Width, map.Height, Table.OffsetY, (x, y) => Table.At(x + shift, y), IsWang, r => MakeWang(r, seed, map.Width));
				return _wang;
			}
		}
	}

	private WangTerrain _terrain;

	/// <summary>The terrain of this world's wang image (<see cref="WangTerrain"/>), made once.</summary>
	public WangTerrain Terrain
	{
		get {
			WangWorld wang = Wang;
			lock (_wangLock) {
				if (_terrain != null)
					return _terrain;
				ushort air = (ushort)Math.Max(0, Mats.Defs.FindIndex(d => d?.Name == "air"));
				_terrain = new WangTerrain(wang, p => WangMaterial(p & 0xFF00 | (p & 0xFF) << 16 | p >> 16 & 0xFF), air, (biome, p) => SpawnColours(biome).Contains(p),
					m => m == 0 || m >= Mats.Defs.Count || Mats.Defs[m] is not { } d
						? new WangTerrain.Params(1f, 0.5f, 0)
						: new WangTerrain.Params(d.F("wang_noise_percent", 1f), d.F("wang_curvature", 0.5f), (int)d.F("wang_noise_type", 0)),
					Mats.Defs.Count);
				return _terrain;
			}
		}
	}

	private readonly Dictionary<string, BiomeMaterials> _groundMaterials = new(StringComparer.Ordinal);

	/// <summary>A biome's ground material chooser (<see cref="BiomeMaterials"/>), made once.</summary>
	public BiomeMaterials GroundMaterials(BiomeDef biome)
	{
		lock (_groundMaterials) {
			if (!_groundMaterials.TryGetValue(biome.File, out BiomeMaterials m))
				_groundMaterials[biome.File] = m = new BiomeMaterials(biome.MaterialComponents, Mats.Id);
			return m;
		}
	}

	private readonly Dictionary<string, HashSet<uint>> _spawnColours = new(StringComparer.Ordinal);

	/// <summary>
	/// The spawn colours (packed pixels) of a biome: wang_scripts.csv's and those its script registers as it runs
	/// (RegisterSpawnFunction, the script loaded as for generation; what it registered before an error still counts).
	/// </summary>
	public HashSet<uint> SpawnColours(string biome)
	{
		lock (_spawnColours) {
			if (_spawnColours.TryGetValue(biome, out var set))
				return set;
			set = new HashSet<uint>();
			foreach (uint argb in _csv.Keys)
				set.Add(BiomeDef.ArgbToPixel(argb) | 0xFF000000);
			string script = Biome(biome).LuaScript;
			if (!string.IsNullOrEmpty(script) && Vfs.Exists(script)) {
				var world = new GenWorld { Region = new NoitaRegion(0, 0, 1, 1), Table = Table, ParallelWidth = ParallelWidth, NewGamePlusCount = NewGamePlusCount };
				world.Random.WorldSeed = Seed;
				var registered = new Dictionary<uint, string>();
				try {
					_ = new BiomeLua(this, script, world, registered);
				}
				catch (MoonSharp.Interpreter.InterpreterException) {
					// the generation reports the error where it loads the script
				}
				foreach (uint argb in registered.Keys)
					set.Add(BiomeDef.ArgbToPixel(argb) | 0xFF000000);
			}
			return _spawnColours[biome] = set;
		}
	}

	private bool IsWang(string biome) => Biome(biome) is { } d && !string.IsNullOrEmpty(d.WangTemplate) && Vfs.Exists(d.WangTemplate);

	private void MakeWang(WangWorld.Region r, uint seed, int mapWidth)
	{
		BiomeDef def = Biome(r.Biome);
		var colors = new Dictionary<uint, uint[]>();
		foreach (var (input, outputs) in def.RandomColors) {
			var outs = new uint[outputs.Length];
			for (int i = 0; i < outs.Length; i++)
				outs[i] = BiomeDef.ArgbToPixel(outputs[i]) | 0xFF000000;
			colors[BiomeDef.ArgbToPixel(input) | 0xFF000000] = outs;
		}
		WangWorld.Make(r, seed, NewGamePlusCount, mapWidth * 0.5 * CellSize, def.StaticTile ? null : Template(def.WangTemplate), def.WangTemplate,
			def.StaticTile ? Image(def.WangTemplate) : null, def.WangTemplate == WangWorld.Coalmine ? Image(WangWorld.CoalmineExtra) : null, colors, _limits);
	}
}
