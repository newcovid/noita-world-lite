using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Colour → spawn function: data/scripts/wang_scripts.csv, the engine's shared table.</summary>
public static class SpawnColors
{
	public static Dictionary<uint, string> Load(NoitaVfs vfs)
	{
		var d = new Dictionary<uint, string>();
		foreach (string line in vfs.ReadText("data/scripts/wang_scripts.csv").Split('\n')) {
			string l = line.Trim();
			if (l.Length == 0 || l.StartsWith('#'))
				continue;
			string[] parts = l.Split(',');
			if (parts.Length >= 2)
				d[BiomeDef.ParseArgb(parts[0])] = parts[1].Trim();
		}
		return d;
	}

	/// <summary>The colours with in-path or outside-path limits (columns 3–6; −1 none), by packed pixel.</summary>
	public static Dictionary<uint, WangWorld.SpawnLimit> Limits(NoitaVfs vfs)
	{
		var d = new Dictionary<uint, WangWorld.SpawnLimit>();
		foreach (string line in vfs.ReadText("data/scripts/wang_scripts.csv").Split('\n')) {
			string[] parts = line.Trim().Split(',');
			if (parts.Length < 6 || parts[0].StartsWith('#'))
				continue;
			int Col(int k) => int.TryParse(parts[k].Trim(), out int v) ? v : -1;
			var l = new WangWorld.SpawnLimit(BiomeDef.ParseArgb(parts[0]), Col(2), Col(3), Col(4), Col(5));
			if (l.InMin != -1 || l.OutMin != -1)
				d[BiomeDef.ArgbToPixel(l.Argb) | 0xFF000000] = l;
		}
		return d;
	}
}

/// <summary>A pixel scene placed by data/biome/_pixel_scenes.xml (or a spliced scene file it lists), in world px.</summary>
public sealed record FixedScene(string Material, string Visual, string Background, int X, int Y, bool CleanBefore,
	string Entity = "", string Reveal = "", bool BackgroundOnly = false, string Group = "");

/// <summary>
/// Noita's world generator, re-implemented from its data. Per biome: the topology (wang biomes sample Noita's world
/// wang image as Noita does, <see cref="WangWorld"/> and <see cref="WangTerrain"/>, 1 image px = 10 Noita px; a
/// noisy surface for SIN_CAPPED_SIMPLEX biomes; air for rooms), the fixed pixel scenes of _pixel_scenes.xml, the
/// biome script (init per 512 × 512 map cell, then a spawn function call per spawn pixel of the wang image;
/// LoadPixelScene stamps scenes whose own spawn colours call further functions), then the ground filled with the
/// biome's depth layers and rare ores. The wang image is Noita's own for the same seed; the other steps follow its
/// data, each as far as records.
/// </summary>
public sealed partial class WorldGenerator
{
	private static long _nextCacheIdentity;
	private readonly long _cacheIdentity = System.Threading.Interlocked.Increment(ref _nextCacheIdentity);
	public const int Scale = 10;
	public const int CellSize = BiomeTable.CellSize;
	private const uint White = 0xFFFFFF, Black = 0x000000, OpenPath = 0xC0FFEE, AirColor = 0x000042; // RGB (AirColor: air's wang_color)

	public NoitaVfs Vfs { get; }
	public NoitaMaterials Mats { get; }
	public BiomeTable Table { get; }
	public long Seed { get; }
	public int NewGamePlusCount { get; private set; }
	public int ParallelWidth { get; private set; } = 70;
	/// <summary>What GameGetDateAndTimeLocal says while generating (holiday content); fixed so a world is reproducible.</summary>
	public DateTime Date { get; set; } = new(2026, 6, 15, 12, 0, 0);

	private readonly Dictionary<uint, string> _csv;
	private readonly Dictionary<uint, WangWorld.SpawnLimit> _limits;
	private readonly Dictionary<uint, ushort> _wangMaterial = new(); // RGB → material
	private readonly Dictionary<string, BiomeDef> _defs = new(StringComparer.Ordinal);
	private readonly Dictionary<string, WangTemplate> _templates = new(StringComparer.Ordinal);
	private readonly Dictionary<string, PngImage> _images = new(StringComparer.Ordinal);
	private long _imageBytes, _templateBytes;
	private List<FixedScene> _fixedScenes;
	// the caches above fill lazily; the biomes of an area generate on threads of their own
	private readonly object _cacheLock = new();

	/// <summary>Threads generating an area's biomes at once (1: sequential).</summary>
	public static int Threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
	/// <summary>Null selects OS/container-aware scheduling; explicit values support same-input parity checks.</summary>
	public bool? ConserveMemory;
	/// <summary>The standard loader remains available for same-input compilation-cache parity checks.</summary>
	internal bool CacheScriptFiles = true;
	internal long? RebuildableCacheBytes = null;
	private int _cacheEvictions;

	public WorldGenerator(NoitaVfs vfs, NoitaMaterials mats, long seed, BiomeTable table = null)
	{
		Vfs = vfs;
		Mats = mats;
		Seed = seed;
		Table = table ?? BiomeTable.Load(vfs);
		_csv = SpawnColors.Load(vfs);
		_limits = SpawnColors.Limits(vfs);
		for (int i = 1; i < mats.Defs.Count; i++) {
			string wc = mats.Defs[i]?.S("wang_color");
			// liquids carry an alpha in wang_color (water 902F554C); images are opaque: match on RGB
			if (!string.IsNullOrEmpty(wc))
				_wangMaterial.TryAdd(BiomeDef.ParseArgb(wc) & 0xFFFFFF, (ushort)i);
			foreach (string other in mats.Defs[i]?.OtherWangColors ?? (IEnumerable<string>)Array.Empty<string>())
				_wangMaterial.TryAdd(BiomeDef.ParseArgb(other) & 0xFFFFFF, (ushort)i);
		}
	}

	public ushort WangMaterial(uint rgb) => _wangMaterial.TryGetValue(rgb & 0xFFFFFF, out ushort m) ? m : (ushort)0;

	/// <summary>The fixed pixel scenes' list (new game+ has its own).</summary>
	public string PixelScenesFile = "data/biome/_pixel_scenes.xml";

	/// <summary>Which of Noita's worlds a generator makes (Terraria's Expert is new game+, Master the nightmare mod).</summary>
	public enum Kind { Normal, NewGamePlus, Nightmare }

	/// <summary>
	/// The generator of one of Noita's worlds: the base map; new game+'s map script (its first run) with its
	/// own fixed scenes; or the nightmare mod's map script with the mod's data/ files over the game's. The scripts paint
	/// from the seed; their maps are laid into the base map's columns (<see cref="BiomeTable.Recentre"/>).
	/// </summary>
	public static WorldGenerator For(Kind kind, NoitaVfs vfs, NoitaMaterials mats, long seed, int newGamePlus = 0)
	{
		if (kind == Kind.Normal)
			return new WorldGenerator(vfs, mats, seed);
		if (kind == Kind.Nightmare)
			vfs = vfs.WithOverlay("mods/nightmare/");
		var table = BiomeTable.Load(vfs);
		int width = table.Map.Width;
		var source = BiomeMapScript.Run(vfs, kind == Kind.Nightmare ? BiomeMapScript.Nightmare : BiomeMapScript.NewGamePlus, seed, Math.Max(1, newGamePlus));
		table.Map = BiomeTable.Recentre(source, width);
		table.SourceMap = source;
		var gen = new WorldGenerator(vfs, mats, seed, table) { ParallelWidth = SubworldArea.MapWidth(kind), NewGamePlusCount = newGamePlus };
		if (kind == Kind.NewGamePlus)
			gen.PixelScenesFile = "data/biome/_pixel_scenes_newgame_plus.xml";
		return gen;
	}

	// ---- the biome map ------------------------------------------------------------------------------------------

	public int MapCenterX => Table.Map.Width / 2;
	public int MapOffsetX => Table.OffsetX;

	public WorldGenerator AtParallel(int index)
	{
		if (index != 0 && !SubworldArea.IsParallel(index))
			throw new ArgumentOutOfRangeException(nameof(index));
		Table.OffsetX = index * ParallelWidth * CellSize;
		_fixedScenes = null;
		return this;
	}

	public string BiomeAt(int wx, int wy)
	{
		if (ExtendedArea is not { } area)
			return Table.AtWorld(wx, wy);
		int column = FloorDiv(wx - area.XOffset, CellSize) + MapCenterX;
		string biome = Table.AtExtended(column, FloorDiv(wy, CellSize) + Table.OffsetY);
		// The new eastern rim includes the lava channel. Rooms on the original map keep their fused-world owner.
		if (SubworldArea.IsHell(area.Index) && area.Cols == SubworldArea.CompactHellColumns &&
			column >= area.Col0 + SubworldArea.PreviousCompactHellColumns && column < area.Col0 + area.Cols &&
			biome is not (null or "data/biome/solid_wall.xml" or "data/biome/lava.xml") && !SubworldArea.IsHellBiome(biome))
			return "data/biome/solid_wall.xml";
		return biome;
	}

	/// <summary>Noita's noisy biome edges on (tests compare the world without them).</summary>
	public bool NoisyEdges { get; set; } = true;
	public bool PreserveFixedSites { get; set; }
	public bool SeatWinterScenes { get; set; }
	public const string BridgeSpawner = "data/entities/props/physics/bridge_spawner.xml";
	public const string HiddenCavern = "data/biome_impl/solid_wall_hidden_cavern.png";

	/// <summary>How far (px) Noita's noisy biome edges reach into a neighbouring cell (<see cref="BiomeOfPixel"/>).</summary>
	public const int EdgeReach = 42;

	private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool noise, bool big, bool fat)> _edges = new(StringComparer.Ordinal);

	private (bool noise, bool big, bool fat) Edges(string file) =>
		_edges.GetOrAdd(file, static (f, g) => g.Biome(f) is { } d ? (d.NoiseBiomeEdges, d.BigNoiseBiomeEdges, d.FatBiomeEdges) : (false, false, false), this);

	/// <summary>
	/// The biome of a world pixel as Noita has it with noisy edges: within 42 px of its cell's left or top edge (41 of
	/// the right or bottom) a biome with noise_biome_edges takes the first side, then corner, neighbour that differs;
	/// if that one is noisy too, the pixel is the noisy biome at a point moved by unseeded simplex noise (11 px and a
	/// slow 30 px wave when both have big_noise_biome_edges, 2.5 px otherwise). A fat_biome_edges biome keeps its
	/// whole cell.
	/// </summary>
	public string BiomeOfPixel(int wx, int wy)
	{
		if (!NoisyEdges)
			return BiomeAt(wx, wy);
		int xo = ExtendedArea?.XOffset ?? 0;
		int cx = FloorDiv(wx - xo, CellSize), cy = FloorDiv(wy, CellSize);
		int lx = wx - xo - cx * CellSize, ly = wy - cy * CellSize;
		int zone = (ly <= 41 ? 0 : ly >= 471 ? 6 : 3) + (lx <= 41 ? 0 : lx >= 471 ? 2 : 1);
		EdgeCell cell = _cell;
		bool sameMap = cell != null && cell.GeneratorIdentity == _cacheIdentity && cell.XOffset == xo && cell.MapX == Table.OffsetX &&
			cell.MapY == Table.OffsetY && cell.Map == Table.Map && cell.SourceMap == Table.SourceMap && cell.Extended == ExtendedArea.HasValue;
		if (!sameMap || cell.Cx != cx || cell.Cy != cy) {
			_cells ??= new Dictionary<(int x, int y), EdgeCell>();
			// Revisit cells on the next scanline, but never reuse another map placement's edges.
			if (!sameMap)
				_cells.Clear();
			if (!_cells.TryGetValue((cx, cy), out cell))
				_cells[(cx, cy)] = cell = new EdgeCell(this, cx, cy, xo);
			_cell = cell;
		}
		string n = cell.Neighbour[zone];
		if (n == null)
			return cell.Biome;
		double offx = (Table.SourceMap ?? Table.Map).Width * 0.5 * CellSize, offy = Table.OffsetY * (double)CellSize;
		double X = wx + offx, Y = wy + offy;
		double v = WangNoise.SimplexD(0.05 * X, 0.05 * Y);
		int ix, iy;
		if (cell.Big[zone]) {
			ix = (int)(X + v * 11 + 30 * Math.Sin(0.005 * Y));
			iy = (int)(Y + v * 11 + 30 * Math.Cos(0.005 * X));
		}
		else {
			ix = (int)(X + v * 2.5);
			iy = (int)(Y + v * 2.5);
		}
		string c = BiomeAt((int)(ix - offx), (int)(iy - offy));
		return c == cell.Biome || c == n || c != null && Edges(c).noise ? c : cell.Biome;
	}

	/// <summary>The map cell <see cref="BiomeOfPixel"/> last looked at on this thread.</summary>
	[ThreadStatic] private static EdgeCell _cell;
	[ThreadStatic] private static Dictionary<(int x, int y), EdgeCell> _cells;

	/// <summary>
	/// A map cell's biome and, for each of its nine zones (the bands along its sides, their corners and its middle), the
	/// noisy neighbour a pixel there may take (null: the pixel keeps the cell's biome).
	/// </summary>
	private sealed class EdgeCell
	{
		// Cached samples on a worker must not root a completed generator and its Lua/Wang data.
		public readonly long GeneratorIdentity;
		public readonly int Cx, Cy, XOffset, MapX, MapY;
		public readonly PngImage Map, SourceMap;
		public readonly bool Extended;
		public readonly string Biome;
		public readonly string[] Neighbour = new string[9];
		public readonly bool[] Big = new bool[9];

		public EdgeCell(WorldGenerator g, int cx, int cy, int xo)
		{
			GeneratorIdentity = g._cacheIdentity;
			Cx = cx;
			Cy = cy;
			XOffset = xo;
			MapX = g.Table.OffsetX;
			MapY = g.Table.OffsetY;
			Map = g.Table.Map;
			SourceMap = g.Table.SourceMap;
			Extended = g.ExtendedArea.HasValue;
			// past the map's top or bottom row Noita reads the row itself (the same biome)
			string At(int dx, int dy) => g.BiomeAt((cx + dx) * CellSize + xo, (cy + dy) * CellSize);
			string b = Biome = At(0, 0);
			if (b == null)
				return;
			var (noise, big, fat) = g.Edges(b);
			if (!noise || fat)
				return;
			for (int zone = 0; zone < 9; zone++) {
				bool left = zone % 3 == 0, right = zone % 3 == 2, top = zone / 3 == 0, bottom = zone / 3 == 2;
				string n = null;
				bool Differs(int dx, int dy)
				{
					string c = At(dx, dy);
					if (c == null || c == b)
						return false;
					n = c;
					return true;
				}
				if (!(left && Differs(-1, 0) || top && Differs(0, -1) || right && Differs(1, 0) || bottom && Differs(0, 1) ||
					left && top && Differs(-1, -1) || left && bottom && Differs(-1, 1) || right && top && Differs(1, -1) || right && bottom && Differs(1, 1)))
					continue;
				var (nNoise, nBig, _) = g.Edges(n);
				if (!nNoise)
					continue;
				Neighbour[zone] = n;
				Big[zone] = big && nBig;
			}
		}
	}

	/// <summary>A biome's rectangle with the reach of its noisy edges round it.</summary>
	public static (int x, int y, int w, int h) WithEdges((int x, int y, int w, int h) r) =>
		(r.x - EdgeReach, r.y - EdgeReach, r.w + 2 * EdgeReach, r.h + 2 * EdgeReach);

	/// <summary>The world rectangle (px) of a biome's bounding box on the map, when it is on it.</summary>
	public bool TryWorldRect(string biomeFile, out (int x, int y, int w, int h) rect)
	{
		rect = default;
		if (ExtendedArea != null ? !_extendedRects.ContainsKey(biomeFile) : Table.Extent(biomeFile) == null)
			return false;
		rect = WorldRect(biomeFile);
		return true;
	}

	/// <summary>The world rectangle (px) of a biome's bounding box on the map.</summary>
	public (int x, int y, int w, int h) WorldRect(string biomeFile)
	{
		if (ExtendedArea != null)
			return _extendedRects[biomeFile];
		var e = Table.Extent(biomeFile) ?? throw new ArgumentException("biome not on the map: " + biomeFile);
		return ((e.x0 - MapCenterX) * CellSize + MapOffsetX, (e.y0 - Table.OffsetY) * CellSize, (e.x1 - e.x0 + 1) * CellSize, (e.y1 - e.y0 + 1) * CellSize);
	}

	/// <summary>The cell-aligned w × h window (world px) holding the most of a biome's map cells.</summary>
	public (int x, int y, int w, int h) BestWindow(string biomeFile, int w, int h, int? worldTop = null)
	{
		var e = Table.Extent(biomeFile) ?? throw new ArgumentException("biome not on the map: " + biomeFile);
		int cw = Math.Max(1, w / CellSize), ch = Math.Max(1, h / CellSize), best = -1, bx = e.x0, by = e.y0;
		int yFrom = e.y0, yTo = Math.Max(e.y0, e.y1 - ch + 1);
		if (worldTop is int top)
			yFrom = yTo = FloorDiv(top, CellSize) + Table.OffsetY;
		for (int y = yFrom; y <= yTo; y++)
			for (int x = e.x0; x <= Math.Max(e.x0, e.x1 - cw + 1); x++) {
				int n = 0;
				for (int j = 0; j < ch; j++)
					for (int i = 0; i < cw; i++)
						n += Table.At(x + i, y + j) == biomeFile ? 1 : 0;
				if (n > best) {
					best = n;
					bx = x;
					by = y;
				}
			}
		return ((bx - MapCenterX) * CellSize + MapOffsetX, (by - Table.OffsetY) * CellSize, cw * CellSize, ch * CellSize);
	}

	public BiomeDef Biome(string file)
	{
		lock (_cacheLock) {
			if (!_defs.TryGetValue(file, out BiomeDef d)) {
				_defs[file] = d = BiomeDef.Parse(file, Vfs.ReadText(file));
				Modifiers.Apply(d);
			}
			return d;
		}
	}

	private BiomeModifiers _modifiers;

	/// <summary>
	/// The world's biome modifiers (<see cref="BiomeModifiers"/>), as for a profile with no deaths and no unlocks yet:
	/// Noita gives the first group (coalmine, mountain_hall) none until 8 deaths, and the two modifiers that need the
	/// sun unlocks (moon_is_sun, darkmoon_is_darksun) leave their biome group without one.
	/// </summary>
	public BiomeModifiers Modifiers
	{
		get {
			lock (_cacheLock)
				return _modifiers ??= BiomeModifiers.Run(Vfs, Seed, NewGamePlusCount);
		}
	}

	private readonly Dictionary<string, List<string>> _scriptBiomes = new(StringComparer.Ordinal);

	/// <summary>The map's biomes that run a script, in Noita's load order (<see cref="BiomeModifiers.SharingScript"/>).</summary>
	public List<string> ScriptBiomes(string script)
	{
		lock (_cacheLock) {
			if (!_scriptBiomes.TryGetValue(script, out List<string> list))
				_scriptBiomes[script] = list = BiomeModifiers.SharingScript(Table, f => Vfs.Exists(f) ? Biome(f).LuaScript : "", script);
			return list;
		}
	}

	private EntityXml _entityXml;
	private readonly Dictionary<string, List<ComponentDef>> _entityScenes = new(StringComparer.Ordinal);

	/// <summary>An entity file's PixelSceneComponents (with its Base files'), cached.</summary>
	private List<ComponentDef> EntityScenes(string file)
	{
		if (string.IsNullOrEmpty(file))
			return new List<ComponentDef>();
		lock (_cacheLock) {
			if (!_entityScenes.TryGetValue(file, out List<ComponentDef> list)) {
				long budget = AssetCacheBudget();
				if (budget != long.MaxValue && _entityScenes.Count >= Math.Clamp(budget / (256L << 10), 32, 512)) {
					_entityScenes.Clear(); _entityXml = null;
				}
				_entityXml ??= new EntityXml(Vfs);
				EntityDef d = Vfs.Exists(file) ? _entityXml.Load(file) : null;
				_entityScenes[file] = list = d?.Components.Where(c => c.Type == "PixelSceneComponent").ToList() ?? new List<ComponentDef>();
			}
			return list;
		}
	}

	private static float Num(ComponentDef c, string name) =>
		float.TryParse(c.Attr(name, "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0;

	private WangTemplate Template(string file)
	{
		lock (_cacheLock) {
			if (!_templates.TryGetValue(file, out WangTemplate t)) {
				TrimAssets();
				t = WangTemplate.Parse(PngImage.Decode(Vfs.ReadBytes(file)));
				long bytes = t.HTiles.Sum(tile => tile.Pixels.LongLength * 4) + t.VTiles.Sum(tile => tile.Pixels.LongLength * 4);
				long budget = TrimAssets(bytes);
				if (bytes <= budget) { _templates[file] = t; _templateBytes += bytes; }
			}
			return t;
		}
	}
	private long AssetCacheBudget()
	{
		if (!(ConserveMemory ?? GenerationHeap.Constrained)) return long.MaxValue;
		var memory = GenerationHeap.Memory();
		return Math.Min(RebuildableCacheBytes ?? long.MaxValue, GenerationHeap.RebuildableCacheBudget(memory.Limit, memory.Available));
	}
	// Caller owns _cacheLock. Images and templates share one budget, including when headroom shrinks on a cache hit.
	private long TrimAssets(long incoming = 0)
	{
		long budget = AssetCacheBudget();
		if (_imageBytes + _templateBytes + incoming > budget) {
			if (_images.Count + _templates.Count > 0) _cacheEvictions++;
			_images.Clear(); _templates.Clear(); _imageBytes = _templateBytes = 0;
		}
		return budget;
	}
	internal (long AssetBytes, int EntityFiles, int KeptLuas, int LuaSources, int Evictions) CacheStatistics()
	{
		lock (_cacheLock) {
			// LINQ's collection fast path reads Count and then CopyTo separately. A concurrent rent can shrink a
			// bag between those calls and leave null padding. Snapshot each bag atomically before flattening it.
			var states = _luaKept.Values.SelectMany(b => b.ToArray()).ToArray();
			return (_imageBytes + _templateBytes, _entityScenes.Count, states.Length, states.Sum(s => s.Host.Script.SourceCodeCount), _cacheEvictions);
		}
	}

	/// <summary>Only reusable generation caches are owned by this scope. Thread-pool edge samples can retain the
	/// generator after placement; release its decoded assets, Lua states and derived Wang arrays when generation ends.</summary>
	internal IDisposable GenerationCacheScope() => new CacheScope(this);
	private sealed class CacheScope(WorldGenerator generator) : IDisposable
	{
		public void Dispose()
		{
			lock (generator._cacheLock) {
				generator._images.Clear(); generator._templates.Clear(); generator._imageBytes = generator._templateBytes = 0;
				generator._luaKept.Clear(); generator._entityScenes.Clear(); generator._entityXml = null; generator._fixedScenes = null;
			}
			lock (generator._wangLock) { generator._terrain = null; generator._wang = null; }
		}
	}

	private PngImage Image(string file)
	{
		if (string.IsNullOrEmpty(file))
			return null;
		lock (_cacheLock) {
			if (_images.TryGetValue(file, out PngImage img))
				return img;
			TrimAssets();
			try {
				img = Vfs.Exists(file) ? PlzImage.Load(Vfs, file) : null;
			}
			catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) {
				img = null;
			}
			long bytes = img?.Rgba.LongLength ?? 0, budget = TrimAssets(bytes);
			if (bytes <= budget) { _images[file] = img; _imageBytes += bytes; }
			return img;
		}
	}

	// ---- one biome --------------------------------------------------------------------------------------------

	/// <summary>The script call being run while a biome generates: where its scenes come from (<see cref="SceneStamp"/>).</summary>
	private sealed class ScriptCursor
	{
		public SpawnCall Call;
		public int Order;
		public (int x, int y, int w, int h)? Area;
		public Func<int, int, bool> Own;
	}

	/// <summary>
	/// Generates a biome over its map area, or over <paramref name="window"/> (world px) of it. <paramref name="area"/>:
	/// the area being made around it (<see cref="GenerateArea"/>), where spawn colours of its scripts' scenes that land
	/// on other biomes' cells still count.
	/// </summary>
	public NoitaRegion GenerateBiome(string file, (int x, int y, int w, int h)? window = null, (int x, int y, int w, int h)? area = null, bool fixedScenes = true)
	{
		BiomeDef def = Biome(file);
		var rect = WorldRect(file);
		var (rx, ry, rw, rh) = window ?? rect;
		var region = new NoitaRegion(rx, ry, rw, rh);
		var world = new GenWorld { Region = region, Table = Table, ParallelWidth = ParallelWidth, NewGamePlusCount = NewGamePlusCount, SolidAt = (x, y) => SolidAt(region, x, y) };
		world.Random.WorldSeed = Seed;

		// which map cells of the region belong to the biome
		int cx0 = FloorDiv(rx, CellSize), cy0 = FloorDiv(ry, CellSize), cx1 = FloorDiv(rx + rw - 1, CellSize), cy1 = FloorDiv(ry + rh - 1, CellSize);
		bool CellIn(int cx, int cy) => BiomeAt(cx * CellSize, cy * CellSize) == file;
		// a pixel is the biome's by Noita's noisy edges; the script's init runs per cell of the plain map
		bool In(int wx, int wy) => BiomeOfPixel(wx, wy) == file;

		BiomeLua lua = null;
		if (!string.IsNullOrEmpty(def.LuaScript) && Vfs.Exists(def.LuaScript)) {
			try {
				lua = RentLua(def.LuaScript, world, file);
			}
			catch (InterpreterException e) {
				region.Error("load " + def.LuaScript + ": " + e.DecoratedMessage);
			}
		}
		var pending = new Queue<SpawnCall>();
		// a script's scenes are the biome's over its own cells (the noisy edges decide only the terrain)
		var cursor = new ScriptCursor { Area = area ?? (rx, ry, rw, rh), Own = (wx, wy) => CellIn(FloorDiv(wx, CellSize), FloorDiv(wy, CellSize)) };
		if (lua != null) {
			lua.LoadPixelScene = (mat, vis, x, y, bg, colors) => StampScene(region, lua, file, mat, vis, x, y, bg, colors, false, pending, cursor);
			lua.LoadBackground = (f, x, y) => region.Backgrounds.Add(Sized(f, x, y));
			lua.VerticalPositionInBiome = (x, y) => Table.VerticalPosition(file, x, y);
			lua.BiomeName = (x, y) => BiomeAt(x, y) is { } b ? Biome(b).Name : "";
		}
		// an entity's PixelSceneComponent stamps its scene where it loads (a trap's frame, a snowy rock, a biome
		// modifier's hole or swamp ball); the entity itself comes when the spawn call runs again in the world
		world.Loaded = (f, x, y) => {
			foreach (ComponentDef c in EntityScenes(f))
				StampScene(region, lua, file, c.Attr("pixel_scene", ""), c.Attr("pixel_scene_visual", ""),
					(int)MathF.Floor(x) + (int)Num(c, "offset_x"), (int)MathF.Floor(y) + (int)Num(c, "offset_y"),
					c.Attr("pixel_scene_background", ""), null, false, pending, cursor);
		};

		// each step's time in the biome's own Timings (diagnostics)
		var steps = System.Diagnostics.Stopwatch.StartNew();
		void Step(string name)
		{
			region.Timings.Add((name, steps.Elapsed.TotalMilliseconds));
			steps.Restart();
		}

		// 1. topology
		var wangCalls = new List<SpawnCall>();
		float[] surface = null;
		if (!string.IsNullOrEmpty(def.WangTemplate) && Vfs.Exists(def.WangTemplate))
			WangTopology(region, def, In, lua, wangCalls);
		else if (def.File is "data/biome/solid_wall.xml" or "data/biome/tower/solid_wall_tower.xml")
			Fill(region, In, GenCell.Ground);
		else if ((def.TopologyAttrs.ContainsKey("noise_type") || def.TopologyAttrs.ContainsKey("mGradientStartY")) && HasGround(def))
			surface = SurfaceTopology(region, def, In);
		else if (Procedural(def) && HasGround(def))
			// A material volume without a surface profile fills its cells, including gold above the surface.
			Fill(region, In, GenCell.Ground);
		else
			Fill(region, In, GenCell.Air);
		// a wang biome without a template of its own (the mountain's hall) is air in its own cells, where the world's
		// wang image has nothing; where its noisy edge takes a neighbour's pixels, the image there is the neighbour's
		if (def.Type == "BIOME_WANG_TILE" && !(!string.IsNullOrEmpty(def.WangTemplate) && Vfs.Exists(def.WangTemplate)))
			WangTopology(region, def, (x, y) => In(x, y) && BiomeAt(x, y) != file, lua, wangCalls);

		Step("topology");
		// 2. fixed pixel scenes
		// over the biome's own rectangle (a window reaching past it for the noisy edges stamps none of its neighbours'); a
		// biome only in the area by its noisy edge stamps none
		var own = (x: Math.Max(rx, rect.x), y: Math.Max(ry, rect.y), w: Math.Min(rx + rw, rect.x + rect.w) - Math.Max(rx, rect.x),
			h: Math.Min(ry + rh, rect.y + rect.h) - Math.Max(ry, rect.y));
		foreach (FixedScene s in fixedScenes ? FixedScenes() : Enumerable.Empty<FixedScene>()) {
			if (ExtendedArea is { } extended && !extended.Contains(s.X, s.Y))
				continue;
			if (s.Entity.Length > 0 && region.Contains(s.X, s.Y) && s.X >= own.x && s.Y >= own.y &&
				s.X < own.x + own.w && s.Y < own.y + own.h && BiomeAt(s.X, s.Y) == file) {
				region.Calls.Add(new SpawnCall(file, s.Entity, s.X, s.Y, false, 1, FixedEntity: true));
			}
			else if (own.w > 0 && own.h > 0 && Overlaps(own, s)) {
				// the scene's spawn colours run the script of the biome of its cell (its origin may lie in a noisy edge)
				bool originBiome = CellIn(FloorDiv(s.X, CellSize), FloorDiv(s.Y, CellSize));
				StampScene(region, originBiome ? lua : null, file, s.Material, s.Visual, s.X, s.Y, s.Background, null, s.CleanBefore, pending,
					within: (wx, wy) => wx >= own.x && wy >= own.y && wx < own.x + own.w && wy < own.y + own.h,
					emitCalls: !PreserveFixedSites || originBiome);
			}
		}
		Drain(region, lua, pending, cursor);

		Step("fixed scenes");
		// 3. the biome script: init per map cell, then the wang map's spawn calls
		if (lua != null) {
			if (lua.HasFunction("init"))
				for (int cy = cy0; cy <= cy1; cy++)
					for (int cx = cx0; cx <= cx1; cx++)
						if (CellIn(cx, cy))
							Run(region, lua, new SpawnCall(file, "init", cx * CellSize, cy * CellSize, false, CellSize), pending, CellSize, cursor);
			foreach (SpawnCall c in wangCalls)
				Run(region, lua, c, pending, Scale, cursor);
		}
		else if (wangCalls.Count > 0) {
			region.Error("spawn calls without a biome script");
		}

		Step("script");
		// 4. materials
		if (region.Kind.Contains(GenCell.Ground))
			FillGround(region, def, surface);
		Step("materials");
		if (def.Vegetation.Count > 0 && (region.Kind.Contains(GenCell.Ground) || region.Kind.Contains(GenCell.Fixed)))
			Vegetate(region, def);
		Step("plants");
		if (ConserveMemory ?? GenerationHeap.Constrained) region.Mat.Compact();
		lock (_cacheLock) TrimAssets();
		if (lua != null) {
			// A pooled script keeps its Lua globals, but must not retain the completed region and scene callbacks.
			lua.Bind(null);
			_luaKept.GetOrAdd(def.LuaScript, _ => new ConcurrentBag<BiomeLua>()).Add(lua);
		}
		return region;
	}

	// biome scripts already run, by file: Noita keeps one state per script file for the whole generation; here each
	// worker thread takes one that no other is running (vanilla's scripts keep no state between calls, so which one a
	// worker gets does not change what it makes)
	private readonly ConcurrentDictionary<string, ConcurrentBag<BiomeLua>> _luaKept = new(StringComparer.Ordinal);

	/// <summary>A run of the biome script for <paramref name="world"/>: a kept one rebound to it, or a new one.</summary>
	private BiomeLua RentLua(string script, GenWorld world, string biomeFile)
	{
		if (_luaKept.TryGetValue(script, out var kept) && kept.TryTake(out BiomeLua lua)) {
			lua.Bind(world);
			return lua;
		}
		var clock = System.Diagnostics.Stopwatch.StartNew();
		var made = new BiomeLua(this, script, world, biomeFile: biomeFile);
		System.Threading.Interlocked.Add(ref LuaMadeTicks, clock.ElapsedTicks);
		System.Threading.Interlocked.Increment(ref LuaMade);
		return made;
	}

	/// <summary>Biome script runs made and the time it took (Stopwatch ticks), for the generation timings.</summary>
	public static long LuaMade, LuaMadeTicks;

	/// <summary>
	/// Every biome over a world rectangle (px), each generated over its part and composited (cells outside the map's
	/// biomes stay <see cref="GenCell.None"/>). <paramref name="skip"/> leaves biomes out (e.g. the hills around the mountain).
	/// </summary>
	public NoitaRegion GenerateArea(int x, int y, int w, int h, Func<string, bool> skip = null)
	{
		GenerationHeap.BetweenBands();
		bool bounded = ConserveMemory ?? GenerationHeap.Constrained;
		var area = new NoitaRegion(x, y, w, h);
		// the biomes of the area's cells and of those its pixels' noisy edges can reach
		var biomes = new List<string>();
		var inArea = new HashSet<string>(StringComparer.Ordinal);
		int ex0 = FloorDiv(x - EdgeReach, CellSize), ey0 = FloorDiv(y - EdgeReach, CellSize), ex1 = FloorDiv(x + w - 1 + EdgeReach, CellSize), ey1 = FloorDiv(y + h - 1 + EdgeReach, CellSize);
		int ax0 = FloorDiv(x, CellSize), ay0 = FloorDiv(y, CellSize), ax1 = FloorDiv(x + w - 1, CellSize), ay1 = FloorDiv(y + h - 1, CellSize);
		for (int cy = ey0; cy <= ey1; cy++)
			for (int cx = ex0; cx <= ex1; cx++)
				if (BiomeAt(cx * CellSize, cy * CellSize) is { } b && skip?.Invoke(b) != true) {
					if (!biomes.Contains(b))
						biomes.Add(b);
					if (cx >= ax0 && cx <= ax1 && cy >= ay0 && cy <= ay1)
						inArea.Add(b);
				}
		// each biome over its part, on threads of their own (each is made from the seed and its place alone, so the
		// result does not depend on the order), then composited in the biomes' order. A strippable biome's part
		// in strips of whole map-cell rows, each a job of its own (solid_wall took 20 of a deep segment's 21 s alone)
		var jobs = new List<(int biome, (int x, int y, int w, int h) part, int y0, int y1)>();
		for (int i = 0; i < biomes.Count; i++) {
			if (!TryWorldRect(biomes[i], out var core))
				continue;
			var rect = WithEdges(core);
			int ix0 = Math.Max(x, rect.x), iy0 = Math.Max(y, rect.y), ix1 = Math.Min(x + w, rect.x + rect.w), iy1 = Math.Min(y + h, rect.y + rect.h);
			if (ix1 <= ix0 || iy1 <= iy0)
				continue;
			var part = (ix0, iy0, ix1 - ix0, iy1 - iy0);
			if (Strippable(biomes[i]))
				foreach (var (sy0, sy1) in StripRows(iy0, iy1))
					jobs.Add((i, part, sy0, sy1));
			else
				jobs.Add((i, part, iy0, iy1));
		}
		var made = new NoitaRegion[jobs.Count];
		var layers = bounded ? new RegionSceneLayer[jobs.Count] : null;
		var failed = new string[biomes.Count];
		var times = new double[biomes.Count];
		void Make(int j)
		{
			var (i, part, sy0, sy1) = jobs[j];
			string b = biomes[i];
			var clock = System.Diagnostics.Stopwatch.StartNew();
			try {
				bool scenes = inArea.Contains(b);
				made[j] = sy0 == part.y && sy1 == part.y + part.h ? GenerateBiome(b, part, (x, y, w, h), scenes) : GenerateStrip(b, part, sy0, sy1, (x, y, w, h), scenes);
			}
			catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException)) {
				// one biome that cannot be made leaves its cells to Terraria; it never stops the world (a
				// static-tile temple did, before those were read)
				failed[i] = "biome " + b + ": " + e.GetType().Name + ": " + e.Message;
			}
			lock (times)
				times[i] += clock.Elapsed.TotalMilliseconds;
		}
		// the biggest first, so a big one does not start last and keep the rest waiting
		var order = Enumerable.Range(0, jobs.Count).OrderByDescending(j => (long)jobs[j].part.w * (jobs[j].y1 - jobs[j].y0)).ToArray();
		int workers = Math.Min(Threads, jobs.Count);
		if (bounded) {
			// Composite terrain in the original job order, retaining only compressed scene pixels for the second
			// pass. Scenes still overlay every biome's terrain before cross-biome spills are applied below.
			for (int j = 0; j < jobs.Count; j++) {
				Make(j);
				if (made[j] is { } r) {
					Copy(r, false);
					area.Mat.Compact();
					layers[j] = RegionSceneLayer.Capture(r);
					r.Kind = null; r.Mat = null; r.Visual = null; r.Stamped = null;
				}
				_grown = null; _depth = null;
				GenerationHeap.BetweenBands();
			}
		}
		else if (workers <= 1) {
			foreach (int j in order)
				Make(j);
		}
		else {
			int next = -1;
			Exception crash = null;
			// big stacks, as the generation's own thread: flood fills and the biome scripts go deep
			var threads = Enumerable.Range(0, workers).Select(_ => new System.Threading.Thread(() => {
				try {
					for (int k; (k = System.Threading.Interlocked.Increment(ref next)) < order.Length;)
						Make(order[k]);
				}
				catch (Exception e) {
					crash = e;
				}
			}, 256 * 1024 * 1024) { IsBackground = true, Name = "NoitaWorld biome" }).ToList();
			threads.ForEach(t => t.Start());
			threads.ForEach(t => t.Join());
			if (crash != null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(crash).Throw();
		}
		for (int bi = 0; bi < biomes.Count; bi++) {
			if (times[bi] > 0)
				area.Timings.Add((System.IO.Path.GetFileNameWithoutExtension(biomes[bi]), times[bi]));
			if (failed[bi] != null)
				area.Error(failed[bi]);
		}
		var spills = new List<SceneStamp>();
		void Copy(NoitaRegion r, bool scenes)
		{
			for (int ry = 0; ry < r.Height; ry++) {
				int ay = r.Y0 + ry - y;
				for (int rx = 0; rx < r.Width; rx++) {
					int ri = ry * r.Width + rx;
					if (r.Kind[ri] == GenCell.None || (r.Stamped?[ri] == true) != scenes)
						continue;
					int ai = ay * w + (r.X0 + rx - x);
					area.Kind[ai] = r.Kind[ri];
					area.Mat[ai] = r.Mat[ri];
					area.Visual[ai] = r.Visual[ri];
				}
			}
		}
		// the biomes' terrain first, then their scenes over it (a scene by a cell's edge covers the neighbour's noisy edge there)
		if (!bounded)
			foreach (NoitaRegion r in made)
				if (r != null)
					Copy(r, false);
		for (int j = 0; j < jobs.Count; j++) {
			if (made[j] is not { } r)
				continue;
			// each part let go once it is in (1.0-R: the parts together are as big as the area)
			made[j] = null;
			spills.AddRange(r.Spills);
			if (bounded) layers[j]?.Apply(area);
			else if (r.Stamped != null)
				Copy(r, true);
			area.Calls.AddRange(r.Calls);
			area.Entities.AddRange(r.Entities);
			area.Scenes.AddRange(r.Scenes);
			foreach (var (image, site) in r.ScriptedScenes)
				area.ScriptedScenes.TryAdd(image, site);
			area.Backgrounds.AddRange(r.Backgrounds);
			foreach (var (k, v) in r.UnknownColors)
				area.UnknownColors[k] = area.UnknownColors.GetValueOrDefault(k) + v;
			foreach (var (k, v) in r.Errors)
				area.Errors[k] = area.Errors.GetValueOrDefault(k) + v;
		}
		area.Spills.AddRange(ApplySpills(area, spills));
		area.FixedSiteFootprints.AddRange(area.ScriptedScenes.Keys);
		foreach (FixedScene scene in FixedScenes()) {
			if (!scene.BackgroundOnly && (!PreserveFixedSites || scene.Reveal.Length > 0 ||
				ExtendedArea is { } window && !window.Contains(scene.X, scene.Y)))
				continue;
			PlacedImage image = FixedFootprint(scene);
			if (image.Width > 0 && image.Height > 0 && image.X < x + w && image.X + image.Width > x &&
				image.Y < y + h && image.Y + image.Height > y)
				(scene.BackgroundOnly ? area.Backgrounds : area.FixedSiteFootprints).Add(image);
		}
		if (bounded) area.Mat.Compact();
		return area;
	}

	/// <summary>
	/// Biomes made in strips (<see cref="GenerateStrip"/>), each strip the same cells as the whole biome's
	/// (WorldGenTests.BigBiomeStepsAndStrips): Noita's solid rock, a topology from noise and materials from noise and
	/// polka dots, with no wang map or biome script whose results hang on the window.
	/// </summary>
	public bool Strippable(string biomeFile) => !NoStrips && StripBiomes.Contains(System.IO.Path.GetFileNameWithoutExtension(biomeFile));

	/// <summary>
	/// The biomes made in strips: each checked against the whole (WorldGenTests.StripCandidates, cells and entities the
	/// same). The crypt is not: its script places by what its window holds.
	/// </summary>
	public static readonly HashSet<string> StripBiomes = new() { "solid_wall", "desert", "winter", "hills", "lake_deep", "winter_caves" };

	/// <summary>Every biome made whole (tests: the strips against the whole).</summary>
	public bool NoStrips;

	/// <summary>Px of the neighbours a strip is made with, past its own rows (edge materials look a few px around).</summary>
	public const int StripMargin = 32;

	/// <summary>[y0, y1) cut at the map's cell rows.</summary>
	public static IEnumerable<(int y0, int y1)> StripRows(int y0, int y1)
	{
		for (int y = y0; y < y1;) {
			int next = Math.Min(y1, (FloorDiv(y, CellSize) + 1) * CellSize);
			yield return (y, next);
			y = next;
		}
	}

	/// <summary>
	/// Rows [y0, y1) of a biome's part, made with <see cref="StripMargin"/> px of the part above and below and cut back
	/// to them: the things placed by position (entities, scenes, calls) only those whose position is in the strip's rows.
	/// </summary>
	public NoitaRegion GenerateStrip(string file, (int x, int y, int w, int h) part, int y0, int y1, (int x, int y, int w, int h)? area = null,
		bool fixedScenes = true)
	{
		int gy0 = Math.Max(part.y, y0 - StripMargin), gy1 = Math.Min(part.y + part.h, y1 + StripMargin);
		NoitaRegion g = GenerateBiome(file, (part.x, gy0, part.w, gy1 - gy0), area, fixedScenes);
		var r = new NoitaRegion(part.x, y0, part.w, y1 - y0);
		int from = (y0 - gy0) * part.w;
		g.Kind.CopyTo(r.Kind, from, 0, r.Kind.Length);
		g.Mat.CopyTo(r.Mat, from, 0, r.Mat.Length);
		g.Visual.CopyTo(r.Visual, from, 0, r.Visual.Length);
		if (g.Stamped != null) {
			r.Stamped = new bool[r.Kind.Length];
			Array.Copy(g.Stamped, from, r.Stamped, 0, r.Stamped.Length);
		}
		bool Mine(float py) => py >= y0 && py < y1;
		r.Calls.AddRange(g.Calls.Where(c => Mine(c.Y)));
		for (int i = 0; i < g.Entities.Count; i++)
			if (Mine(i < g.EntityCallY.Count ? g.EntityCallY[i] : g.Entities[i].Y))
				r.Entities.Add(g.Entities[i]);
		r.Scenes.AddRange(g.Scenes.Where(sc => Mine(sc.Y)));
		foreach (var (image, site) in g.ScriptedScenes)
			if (Mine(site.CallY))
				r.ScriptedScenes.Add(image, site);
		r.Backgrounds.AddRange(g.Backgrounds.Where(bg => Mine(bg.Y)));
		r.Spills.AddRange(g.Spills.Where(sp => Mine(sp.CallY)));
		foreach (var (k, v) in g.UnknownColors)
			r.UnknownColors[k] = v;
		foreach (var (k, v) in g.Errors)
			r.Errors[k] = v;
		r.Timings.AddRange(g.Timings);
		return r;
	}

	private void Run(NoitaRegion region, BiomeLua lua, SpawnCall call, Queue<SpawnCall> pending, int size, ScriptCursor cursor)
	{
		region.Calls.Add(call);
		if (!lua.HasFunction(call.Function)) {
			region.Error("no function " + call.Function);
			return;
		}
		cursor.Call = call;
		lua.World.CallY = call.Y;
		try {
			lua.Call(call.Function, call.X, call.Y, size, size, call.OpenPath);
		}
		catch (InterpreterException e) {
			region.Error(call.Function + ": " + e.DecoratedMessage);
		}
		finally {
			lua.World.CallY = float.NaN;
		}
		Drain(region, lua, pending, cursor);
	}

	/// <summary>Spawn calls from colours inside stamped pixel scenes (which may stamp further scenes).</summary>
	private void Drain(NoitaRegion region, BiomeLua lua, Queue<SpawnCall> pending, ScriptCursor cursor)
	{
		int guard = 0;
		while (pending.Count > 0) {
			SpawnCall c = pending.Dequeue();
			if (lua == null || ++guard > 20000) {
				region.Calls.Add(c);
				continue;
			}
			region.Calls.Add(c);
			if (!lua.HasFunction(c.Function)) {
				region.Error("no function " + c.Function);
				continue;
			}
			cursor.Call = c;
			int firstEntity = region.Entities.Count;
			lua.World.CallY = c.Y;
			try {
				lua.Call(c.Function, c.X, c.Y, 1, 1, false);
			}
			catch (InterpreterException e) {
				region.Error(c.Function + ": " + e.DecoratedMessage);
			}
			finally {
				lua.World.CallY = float.NaN;
			}
			if (c.Site is { } source && region.ScriptedScenes.TryGetValue(source, out ScriptedMapScene scene))
				for (int i = firstEntity; i < region.Entities.Count; i++) {
					EntitySpawn entity = region.Entities[i];
					string material = entity.File == "data/entities/buildings/oiltank_puzzle.xml"
						? SelectedTankMaterial(region, lua.World, entity) : "";
					scene.Markers.Add(new ScriptedSceneMarker(c.Function, c.X, c.Y, entity, material));
				}
		}
	}

	// The building's native initialization feeds the same material into its particle emitter and checker.
	private string SelectedTankMaterial(NoitaRegion region, GenWorld world, EntitySpawn marker)
	{
		const string script = "data/scripts/buildings/oiltank_puzzle_init.lua";
		string material = "";
		try {
			var probe = new LuaHost(Vfs);
			NoitaApi.Register(probe, () => world);
			probe.Register("EntityGetTransform", (ctx, args) => DynValue.NewTuple(DynValue.NewNumber(marker.X), DynValue.NewNumber(marker.Y)));
			probe.Register("ComponentGetValue2", (ctx, args) => DynValue.NewNumber(1));
			probe.Register("GameCreateParticle", (ctx, args) => {
				material = args[0].CastToString() ?? "";
				return DynValue.Nil;
			});
			probe.DoFile(script);
		}
		catch (InterpreterException e) {
			region.Error(script + ": " + e.DecoratedMessage);
		}
		return material;
	}

	/// <summary>
	/// The biome's topology type is Noita's procedural one: a biome XML without a type gets it (Noita's default), as do
	/// those that name it. A wang-tile biome without a template (the orb rooms, the secret and essence rooms) is empty
	/// outside its scenes, as Noita's saved worlds show.
	/// </summary>
	public static bool Procedural(BiomeDef def) => def.Type is "" or "BIOME_PROCEDURAL";

	/// <summary>
	/// Whether a procedural biome without a gradient of its own fills its cells. Noita's default gradient (y -512 to 512,
	/// noise ±100) puts the cells under the map's surface row below its ground line, so with a material of its own they
	/// are that ground throughout (the robot egg's cell is lava round the egg in Noita's saved world; the scenes of Kolmi's
	/// arena clean their area before they land); with none (the wizards' den entrance) they stay empty.
	/// </summary>
	private bool HasGround(BiomeDef def) => def.Layers.Any(l => !l.IsRare && Mats.Id(l.Material) != 0);

	/// <summary>The region's pixels of the biome made <paramref name="kind"/>, pixel by pixel (a noisy edge splits a cell).</summary>
	private void Fill(NoitaRegion r, Func<int, int, bool> inBiome, GenCell kind) =>
		System.Threading.Tasks.Parallel.For(0, r.Height, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Threads }, y => {
			int row = y * r.Width;
			for (int x = 0; x < r.Width; x++)
				if (inBiome(r.X0 + x, r.Y0 + y))
					r.Kind[row + x] = kind;
		});

	// ---- topology: wang tiles -------------------------------------------------------------------------------------

	/// <summary>
	/// A wang biome's terrain, as Noita samples its world wang image (<see cref="WangTerrain"/>): each pixel of the biome
	/// in the region air, the biome's ground or a material; a spawn call per spawn pixel of the image whose point
	/// (10X − 5 − offx, 10Y − 5 − offy) lies in the region and the biome, open when the pixel is within 2 of the path a try
	/// found or of an unresolved C0FFEE pixel.
	/// </summary>
	private void WangTopology(NoitaRegion region, BiomeDef biome, Func<int, int, bool> inBiome, BiomeLua lua, List<SpawnCall> calls)
	{
		WangWorld wang = Wang;
		WangTerrain terrain = Terrain;
		BiomeMaterials ground = GroundMaterials(biome);
		uint seed = unchecked((uint)Seed);
		// a sub-world's extended map repeats the map's columns from its own offset
		int dx = ExtendedArea?.XOffset ?? 0;
		// rows on threads of their own: a big wang biome is the slowest job of its band otherwise (the terrain only reads)
		System.Threading.Tasks.Parallel.For(0, region.Height, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Threads }, y => {
			for (int x = 0; x < region.Width; x++) {
				int wx = region.X0 + x, wy = region.Y0 + y;
				if (!inBiome(wx, wy))
					continue;
				int ci = y * region.Width + x;
				switch (terrain.At(wx - dx, wy, out ushort m, out float s)) {
					case WangTerrain.Kind.Air:
						region.Kind[ci] = GenCell.Air;
						break;
					case WangTerrain.Kind.Ground:
						// Noita's chooser at the world pixel; none of the biome's materials there leaves it empty
						ushort g = ground.Choose(wx - dx, wy, BiomeMaterials.Depth(wx - dx, wy, s), seed);
						region.Kind[ci] = g != 0 ? GenCell.Ground : GenCell.Air;
						region.Mat[ci] = g;
						break;
					default:
						region.Kind[ci] = GenCell.Fixed;
						region.Mat[ci] = m;
						break;
				}
			}
		});

		HashSet<uint> spawns = SpawnColours(biome.File);
		int px0 = (int)Math.Floor((region.X0 - dx + wang.OffX) / 10) - 1, px1 = (int)Math.Ceiling((region.X0 + region.Width - dx + wang.OffX) / 10) + 1;
		int py0 = (int)Math.Floor((region.Y0 + wang.OffY) / 10) - 1, py1 = (int)Math.Ceiling((region.Y0 + region.Height + wang.OffY) / 10) + 1;
		for (int py = py0; py <= py1; py++)
			for (int px = px0; px <= px1; px++) {
				uint p = wang.Pixel(px, py);
				if (!spawns.Contains(p))
					continue;
				var (sx, sy) = terrain.SpawnPoint(px, py);
				int wx = sx + dx, wy = sy;
				// Noita spawns a wang pixel only where its cell's biome is the pixel's (not where a noisy edge took it)
				if (!region.Contains(wx, wy) || !inBiome(wx, wy) || BiomeAt(wx, wy) != biome.File)
					continue;
				uint argb = BiomeDef.ArgbToPixel(p);
				string fn = lua != null && lua.SpawnFunctions.TryGetValue(argb, out string f) ? f : _csv.GetValueOrDefault(argb);
				if (fn == null)
					continue;
				// is_open_path: the spawn pixel lies on the path's flood (vanilla: most of the mines' calls get true)
				calls.Add(new SpawnCall(biome.File, fn, wx, wy, wang.OpenPath(px, py)));
			}
	}

	/// <summary>A template / pixel-scene colour: white = biome ground, black = air, a material's wang_color, or a spawn colour (air).</summary>
	private GenCell Classify(uint rgb, BiomeLua lua, out ushort mat, out string spawn, NoitaRegion region)
	{
		mat = 0;
		spawn = null;
		uint argb = 0xFF000000 | rgb;
		if (rgb == OpenPath || rgb == Black || rgb == AirColor)
			return GenCell.Air;
		if (rgb == White)
			return GenCell.Ground;
		if (lua != null && lua.SpawnFunctions.TryGetValue(argb, out spawn) || _csv.TryGetValue(argb, out spawn))
			return GenCell.Air;
		if (_wangMaterial.TryGetValue(rgb, out mat))
			return GenCell.Fixed;
		int r = (int)(rgb >> 16), g = (int)(rgb >> 8 & 0xFF), b = (int)(rgb & 0xFF);
		if (Math.Abs(r - g) < 8 && Math.Abs(g - b) < 8)
			return r > 128 ? GenCell.Ground : GenCell.Air; // antialiased brush edges of white / black
		region.UnknownColors[argb] = region.UnknownColors.GetValueOrDefault(argb) + 1;
		return GenCell.Air;
	}

	// ---- topology: the surface (SIN_CAPPED_SIMPLEX) ---------------------------------------------------------------

	private static float Attr(BiomeDef d, string name, float fallback) =>
		d.TopologyAttrs.TryGetValue(name, out string v) && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;

	/// <summary>
	/// The lakes' slope at a map-local x: past mGradientSlopeStartX (away from the map's middle) the ground falls by
	/// mGradientSlopeDelta per px (lake: from x -12000 westward, 0.37 px a px).
	/// </summary>
	private static (float startX, float delta) Slope(BiomeDef def) => (Attr(def, "mGradientSlopeStartX", float.NaN), Attr(def, "mGradientSlopeDelta", 0));

	private static float SlopeAt((float startX, float delta) s, int localX) =>
		!float.IsNaN(s.startX) && s.delta != 0 && (s.startX < 0 ? localX < s.startX : localX > s.startX) ? (localX - s.startX) * s.delta : 0;

	/// <summary>mGradientType 1's rolling hills: a sine of the given frequency range on top of the noise (frequency, amplitude).</summary>
	private static (float freq, float amp) Hills(BiomeDef def)
	{
		float freq = 0.5f * (Attr(def, "mGradientSinMultipleMin", 0) + Attr(def, "mGradientSinMultipleMax", 0));
		return (freq, freq > 0 ? 0.35f * (Attr(def, "mGradientHighNoise", DefaultGradientNoise) - Attr(def, "mGradientLowNoise", -DefaultGradientNoise)) * 0.5f : 0);
	}

	/// <summary>
	/// The lowest map row a biome's noisy ground surface (<see cref="SurfaceTopology"/>) reaches over map columns
	/// [col0, col0 + cols): its gradient's middle, the noise at its deepest, the hills and the slope at that end. Below it
	/// the biome is its ground and the caves in it. int.MaxValue for a biome without such a surface.
	/// </summary>
	public int SurfaceLastRow(string biomeFile, int col0, int cols)
	{
		BiomeDef def = Biome(biomeFile);
		if (!def.TopologyAttrs.ContainsKey("mGradientStartY"))
			return int.MaxValue;
		float mid = (Attr(def, "mGradientStartY", DefaultGradientStart) + Attr(def, "mGradientEndY", DefaultGradientEnd)) * 0.5f;
		float deepest = Math.Max(0, Math.Max(Attr(def, "mGradientHighNoise", DefaultGradientNoise), Attr(def, "mGradientLowNoise", -DefaultGradientNoise)));
		int x0 = (col0 - MapCenterX) * CellSize, x1 = (col0 + cols - MapCenterX) * CellSize - 1;
		float y = mid + deepest + Hills(def).amp + Math.Max(SlopeAt(Slope(def), x0), SlopeAt(Slope(def), x1));
		return FloorDiv((int)Math.Ceiling(y), CellSize) + Table.OffsetY;
	}

	/// <summary>The last row of a surface lake window over map columns [col0, col0 + cols): its lake's own surface (<see cref="SurfaceLastRow"/>).</summary>
	public int LakeSurfaceLastRow(int col0, int cols) =>
		Table.At(col0, SurfaceLayout.Row) is { } lake ? SurfaceLastRow(lake, col0, cols) : int.MaxValue;

	/// <summary>Noita's defaults for a gradient attribute a biome leaves out: y −512 to 512, noise ±100.</summary>
	private const float DefaultGradientStart = -512, DefaultGradientEnd = 512, DefaultGradientNoise = 100;

	/// <summary>
	/// Ground below a noisy line: the density gradient runs from mGradientStartY (air) to mGradientEndY (ground), offset by
	/// noise between mGradientLowNoise and mGradientHighNoise (scale mGradientNoiseScale); "inside perlin" carves
	/// caves under it. Without a gradient the biome is solid (the world's walls).
	/// </summary>
	private float[] SurfaceTopology(NoitaRegion region, BiomeDef def, Func<int, int, bool> inBiome)
	{
		if (!def.TopologyAttrs.ContainsKey("mGradientStartY")) {
			Fill(region, inBiome, GenCell.Ground);
			return null;
		}
		var heights = new float[region.Width];
		float start = Attr(def, "mGradientStartY", DefaultGradientStart), end = Attr(def, "mGradientEndY", DefaultGradientEnd);
		float lo = Attr(def, "mGradientLowNoise", -DefaultGradientNoise), hi = Attr(def, "mGradientHighNoise", DefaultGradientNoise);
		float scale = Attr(def, "mGradientNoiseScale", 0.0013f);
		float caveMax = Attr(def, "mInsidePerlinScaleMax", 0);
		var (sinFreq, sinAmp) = Hills(def);
		var slope = Slope(def);
		FixedScene snowBridge = PreserveFixedSites && def.File == "data/biome/winter.xml"
			? FixedScenes().FirstOrDefault(s => s.Entity == BridgeSpawner && s.Y < 0 &&
				BiomeAt(s.X, s.Y) == "data/biome/bridge.xml")
			: null;
		int bridgeLeft = snowBridge == null ? 0 : FloorDiv(snowBridge.X, CellSize) * CellSize;
		var snowFootings = SeatWinterScenes && def.File == "data/biome/winter.xml"
			? WinterFootings(region.X0, region.Width) : Array.Empty<(int left, int right, int top)>();
		int seed = (int)(Seed * 31 + 5);
		float mid = (start + end) * 0.5f;
		for (int x = 0; x < region.Width; x++) {
			int wx = region.X0 + x;
			int localX = wx - MapOffsetX;
			float n = Noise.Fbm(wx * scale, 0.37f, seed) * 2 - 1; // ~[-1, 1]
			float surface = mid + (n >= 0 ? n * hi : -n * lo) + sinAmp * MathF.Sin(wx * sinFreq);
			surface += SlopeAt(slope, localX);
			if (snowBridge != null) {
				int distance = Math.Max(bridgeLeft - wx, wx - (bridgeLeft + CellSize - 1));
				if (distance > 0 && distance < 2 * EdgeReach) {
					// Keep the native snow banks at the bridge poles, then blend into the surrounding winter surface.
					float top = snowBridge.Y - 10;
					float blend = Math.Clamp((distance - EdgeReach) / (float)EdgeReach, 0, 1);
					surface = Math.Min(surface, top + blend * (surface - top));
				}
			}
			float natural = surface;
			foreach (var (left, right, top) in snowFootings) {
				const int reach = CellSize / 2;
				int distance = Math.Max(0, Math.Max(left - wx, wx - right + 1));
				if (distance >= reach)
					continue;
				float t = distance / (float)reach;
				surface = MathF.Min(surface, top + (natural - top) * t * t * (3 - 2 * t));
			}
			heights[x] = surface;
			for (int y = 0; y < region.Height; y++) {
				int wy = region.Y0 + y;
				if (!inBiome(wx, wy))
					continue;
				GenCell k = wy >= surface ? GenCell.Ground : GenCell.Air;
				if (k == GenCell.Ground && caveMax > 0 && wy > natural + 40) {
					float c = Noise.Fbm(wx * 0.006f, wy * 0.009f, seed + 9);
					float size = Noise.Value(wx * 0.001f, wy * 0.001f, seed + 10);
					if (c > 0.74f - 0.05f * MathF.Min(1, size * caveMax / 2))
						k = GenCell.Air;
				}
				region.Kind[y * region.Width + x] = k;
			}
		}
		// a layer whose density band reaches below open space (min < 0) fills the open space in its depth band: the lakes'
		// water (lake_blood's blood) under y 225, over the falling shore
		foreach (BiomeMaterialLayer l in def.Layers) {
			ushort id = Mats.Id(l.Material);
			if (l.IsRare || l.Min >= 0 || !l.LimitY || id == 0)
				continue;
			for (int y = 0; y < region.Height; y++) {
				int wy = region.Y0 + y;
				if (wy < l.LimitMinY || wy > l.LimitMaxY)
					continue;
				for (int x = 0; x < region.Width; x++) {
					int i = y * region.Width + x;
					if (region.Kind[i] == GenCell.Air && inBiome(region.X0 + x, wy)) {
						region.Kind[i] = GenCell.Fixed;
						region.Mat[i] = id;
					}
				}
			}
		}
		return heights;
	}

	/// <summary>Lay snow to the feet of the surface fixtures and over the buried laboratory's backdrop edge.
	/// This shapes the biome before the authored material, air, visuals and spawn colours are stamped.</summary>
	private (int left, int right, int top)[] WinterFootings(int x, int width)
	{
		var footings = new List<(int left, int right, int top)>();
		foreach (FixedScene scene in FixedScenes()) {
			if (scene.Y is < -CellSize or >= 0 || scene.X < x - CellSize * 2 || scene.X >= x + width + CellSize / 2)
				continue;
			if (scene.BackgroundOnly && scene.Background.StartsWith("data/biome_impl/liquidcave/liquidcave_", StringComparison.Ordinal)) {
				PlacedImage backdrop = FixedFootprint(scene);
				if (backdrop.Width > 0)
					footings.Add((backdrop.X, backdrop.X + backdrop.Width, backdrop.Y - 12 * WorldScale.NoitaPixelsPerTile));
				continue;
			}
			if (scene.Material is not ("data/biome_impl/overworld/essence_altar.png" or
				"data/biome_impl/overworld/snowy_ruins_eye_pillar.png") || Image(scene.Material) is not { } image)
				continue;
			for (int y = image.Height - 1; y >= 0; y--) {
				int left = image.Width, right = 0;
				for (int px = 0; px < image.Width; px++) {
					uint color = image.GetPixel(px, y);
					if (color >> 24 == 0 || (color & 0xFFFFFF) == 0)
						continue;
					left = Math.Min(left, px);
					right = px + 1;
				}
				if (right <= left)
					continue;
				footings.Add((scene.X + left, scene.X + right, scene.Y + y - WorldScale.NoitaPixelsPerTile));
				break;
			}
		}
		return footings.ToArray();
	}

	// ---- pixel scenes -------------------------------------------------------------------------------------------

	public IReadOnlyList<FixedScene> FixedScenes()
	{
		lock (_cacheLock)
			return LoadFixedScenes();
	}

	private IReadOnlyList<FixedScene> LoadFixedScenes()
	{
		if (_fixedScenes != null)
			return _fixedScenes;
		_fixedScenes = new List<FixedScene>();
		string all = PixelScenesFile;
		if (!Vfs.Exists(all))
			return _fixedScenes;
		XElement root = EntityXml.ParseXml(Vfs.ReadText(all));
		AddScenes(root, "");
		foreach (XElement f in root?.Element("PixelSceneFiles")?.Elements("File") ?? Enumerable.Empty<XElement>()) {
			string path = f.Value.Trim();
			if (path.Length > 0 && Vfs.Exists(path)) {
				try {
					AddScenes(EntityXml.ParseXml(Vfs.ReadText(path)), path);
				}
				catch (FormatException) {
				}
			}
		}
		if (MapOffsetX != 0) {
			int half = ParallelWidth * CellSize / 2;
			bool InBand(int x, int offset) => x >= offset - half && x < offset + half;
			// A family with authored parallel entries (e.g. music machines and essence-eater altars) uses those absolute points.
			// The ordinary per-map templates, such as the laboratory pieces, still follow the repeated biome map.
			static (string Material, string Visual, string Background, string Entity, string Reveal) Family(FixedScene s) =>
				(s.Material, s.Visual, s.Background, s.Entity, s.Reveal);
			var authored = _fixedScenes.Where(s => s.Group.Length == 0).GroupBy(Family)
				.Where(group => group.Any(s => !InBand(s.X, 0)) && (group.Key.Entity.Length > 0 || group.Count() > 1))
				.Select(group => group.Key).ToHashSet();
			bool Absolute(FixedScene s) => s.Group.Length == 0 && authored.Contains(Family(s));
			_fixedScenes = _fixedScenes
				// The spliced XML describes one template. The positions of its edge slices do not divide it between maps.
				.Where(s => Absolute(s) ? InBand(s.X, MapOffsetX) : s.Group.Length > 0 || InBand(s.X, 0))
				.Select(s => Absolute(s) ? s : s with { X = s.X + MapOffsetX }).ToList();
		}
		if (PreserveFixedSites && ExtendedArea is { } area && SubworldArea.IsHell(area.Index)) {
			int originalBottom = (Table.RealHeight - Table.OffsetY) * CellSize;
			// Hell includes some transition terrain from the main map. Sites there keep their original world owner.
			_fixedScenes.RemoveAll(s => s.Y < originalBottom && !SubworldArea.IsHellBiome(BiomeAt(s.X, s.Y)));
		}
		return _fixedScenes;

		void AddScenes(XElement r, string group)
		{
			foreach (XElement ps in r?.Descendants("PixelScene") ?? Enumerable.Empty<XElement>())
				_fixedScenes.Add(new FixedScene(
					ps.Attribute("material_filename")?.Value ?? "", ps.Attribute("colors_filename")?.Value ?? "",
					ps.Attribute("background_filename")?.Value ?? "",
					(int)float.Parse(ps.Attribute("pos_x")?.Value ?? "0", CultureInfo.InvariantCulture),
					(int)float.Parse(ps.Attribute("pos_y")?.Value ?? "0", CultureInfo.InvariantCulture),
					ps.Attribute("clean_area_before")?.Value == "1", ps.Attribute("just_load_an_entity")?.Value ?? "", Group: group));
			foreach (XElement image in r?.Element("BackgroundImages")?.Elements("Image") ?? Enumerable.Empty<XElement>()) {
				string path = image.Attribute("filename")?.Value ?? "";
				if (path.Length == 0)
					continue;
				int x = (int)float.Parse(image.Attribute("x")?.Value ?? "0", CultureInfo.InvariantCulture);
				int y = (int)float.Parse(image.Attribute("y")?.Value ?? "0", CultureInfo.InvariantCulture);
				_fixedScenes.Add(path.StartsWith("data/biome_impl/hidden/", StringComparison.Ordinal)
					? new FixedScene("", "", "", x, y, false, Reveal: path, Group: group)
					: new FixedScene("", "", path, x, y, false, BackgroundOnly: true, Group: group));
			}
		}
	}

	private readonly ConcurrentDictionary<FixedScene, PlacedImage> _fixedFootprints = new();

	public PlacedImage FixedFootprint(FixedScene scene) => _fixedFootprints.GetOrAdd(scene, MeasureFixedFootprint);

	private PlacedImage MeasureFixedFootprint(FixedScene scene)
	{
		if (scene.Reveal.Length > 0)
			return Sized(scene.Reveal, scene.X, scene.Y);
		if (scene.Entity.Length > 0)
			return new PlacedImage(scene.Entity, scene.X, scene.Y, 1, 1);
		PlacedImage material = Sized(scene.Material, scene.X, scene.Y);
		PlacedImage visual = Sized(scene.Visual, scene.X, scene.Y);
		PlacedImage background = Sized(scene.Background, scene.X, scene.Y);
		return new PlacedImage(
			material.File.Length > 0 ? material.File : visual.File.Length > 0 ? visual.File : background.File,
			scene.X, scene.Y, Math.Max(material.Width, Math.Max(visual.Width, background.Width)),
			Math.Max(material.Height, Math.Max(visual.Height, background.Height)));
	}

	/// <summary>An image placed at (x, y) with its size (0 × 0 when it cannot be read).</summary>
	private PlacedImage Sized(string file, int x, int y) =>
		Image(file) is { } img ? new PlacedImage(file, x, y, img.Width, img.Height) : new PlacedImage(file, x, y);

	private bool Overlaps((int x, int y, int w, int h) r, FixedScene s)
	{
		PngImage img = Image(s.Material);
		if (img == null)
			return false;
		return s.X < r.x + r.w && s.X + img.Width > r.x && s.Y < r.y + r.h && s.Y + img.Height > r.y;
	}

	/// <summary>
	/// LoadPixelScene: the material image's colours set cells (white ground, black air, wang colours materials,
	/// <paramref name="colorTable"/> overrides); spawn colours queue calls; the visual image paints the cells it covers.
	/// A biome script's scene (<paramref name="cursor"/> set) paints the biome's own cells here; what it has past them
	/// is kept as a <see cref="SceneStamp"/> for the neighbouring cells (<see cref="ApplySpills"/>). A fixed scene paints
	/// the whole region.
	/// </summary>
	private void StampScene(NoitaRegion region, BiomeLua lua, string biome, string matFile, string visFile, int x0, int y0,
		string background, Table colorTable, bool clean, Queue<SpawnCall> pending, ScriptCursor cursor = null, Func<int, int, bool> within = null,
		bool emitCalls = true)
	{
		if (!string.IsNullOrEmpty(background))
			region.Backgrounds.Add(Sized(background, x0, y0));
		PngImage img = Image(matFile);
		if (img == null) {
			if (!string.IsNullOrEmpty(matFile))
				region.Error("pixel scene not found: " + matFile);
			return;
		}
		var placed = new PlacedImage(matFile, x0, y0, img.Width, img.Height);
		region.Scenes.Add(placed);
		ScriptedMapScene site = null;
		bool trackSelection = PreserveFixedSites && cursor != null;
		PngImage vis = Image(visFile);
		Dictionary<uint, ushort> overrides = null;
		if (colorTable != null) {
			overrides = new Dictionary<uint, ushort>();
			foreach (TablePair p in colorTable.Pairs) {
				string k = p.Key.CastToString(), v = p.Value.CastToString();
				if (k != null && v != null && Mats.Id(v) is var id and > 0)
					overrides[BiomeDef.ParseArgb(k) & 0xFFFFFF] = id;
			}
		}
		if (trackSelection && ScriptedMapScene.Includes(matFile, biome))
			RecordSelection();
		bool spilled = false;
		for (int py = 0; py < img.Height; py++) {
			for (int px = 0; px < img.Width; px++) {
				int wx = x0 + px, wy = y0 + py;
				// a fixed scene over the biome's own rectangle only: the neighbours' parts stamp the rest of it
				bool inside = region.Contains(wx, wy) && within?.Invoke(wx, wy) != false;
				// a script's scene past its biome's cells: Noita lands it there too, over that cell's own ground
				bool own = cursor == null || cursor.Own(wx, wy);
				int idx = inside ? region.Index(wx, wy) : -1;
				uint p = img.GetPixel(px, py);
				uint rgb = (p & 0xFF) << 16 | (p & 0xFF00) | (p >> 16 & 0xFF);
				// transparent, and black (in a pixel scene, unlike a wang template): the ground under it stays. A scene carves
				// with air's own colour (000042): the hole modifiers are black round a hole of it, the pyramid's corners and the
				// mountain's pond black round the structure, which stands in the biome's own sand and hills
				if (p >> 24 == 0 || rgb == Black && overrides?.ContainsKey(Black) != true) {
					if (clean && inside && own) {
						region.Kind[idx] = GenCell.Air;
						(region.Stamped ??= new bool[region.Kind.Length])[idx] = true;
					}
					continue;
				}
				GenCell k;
				ushort m = 0;
				string fn = null;
				if (overrides != null && overrides.TryGetValue(rgb, out m))
					k = GenCell.Fixed;
				else
					k = Classify(rgb, lua, out m, out fn, region);
				// A native shop may be part of a larger scene chosen by the biome script.
				if (fn == "spawn_shopitem" && site == null && trackSelection)
					RecordSelection();
				if (!own) {
					spilled = true;
					// its spawn colours still call the loading biome's functions, where the area being made has them
					if (fn != null && cursor.Area is { } a && wx >= a.x && wy >= a.y && wx < a.x + a.w && wy < a.y + a.h)
						pending.Enqueue(new SpawnCall(biome, fn, wx, wy, false, 1, placed));
					continue;
				}
				if (!inside)
					continue;
				if (fn != null && emitCalls)
					pending.Enqueue(new SpawnCall(biome, fn, wx, wy, false, 1, placed));
				region.Kind[idx] = k;
				region.Mat[idx] = m;
				(region.Stamped ??= new bool[region.Kind.Length])[idx] = true;
				uint v = vis != null && px < vis.Width && py < vis.Height ? vis.GetPixel(px, py) : 0;
				region.Visual[idx] = k != GenCell.Air && v >> 24 != 0 ? v : 0;
			}
		}
		if (spilled)
			region.Spills.Add(new SceneStamp(matFile, visFile, x0, y0, biome, cursor.Call.X, cursor.Call.Y, cursor.Order++, overrides,
				lua?.SpawnFunctions.Keys.ToHashSet()));

		void RecordSelection()
		{
			if (!region.ScriptedScenes.TryGetValue(placed, out site)) {
				SpawnCall call = cursor.Call;
				site = new ScriptedMapScene(placed, biome, call.Function, call.X, call.Y, visFile, background);
				region.ScriptedScenes.Add(placed, site);
			}
			if (overrides != null)
				foreach (var (rgb, id) in overrides)
					site.Palette[rgb] = Mats.Defs[id].Name;
		}
	}

	/// <summary>
	/// The scenes biome scripts loaded past their own cells (<see cref="SceneStamp"/>), stamped over the area's other cells
	/// once every biome of it is made, as Noita loads a scene over cells generated before or after: a scene from an
	/// earlier map cell (rows from the bottom up, columns from the right) over a later one's, as in Noita's own world the
	/// bottom of the mountain's entrance lies over the hall's, a cell's scenes in the order its script loaded them.
	/// Transparent and black pixels keep what is there; white keeps solid ground as it is and fills open space with the
	/// loading biome's ground; cells outside the area's biomes (<see cref="GenCell.None"/>) stay as they are. Returns the
	/// stamps applied.
	/// </summary>
	private List<SceneStamp> ApplySpills(NoitaRegion area, IEnumerable<SceneStamp> stamps)
	{
		var unique = new Dictionary<(string, int, int, string), SceneStamp>();
		foreach (SceneStamp s in stamps)
			unique.TryAdd((s.Material, s.X, s.Y, s.Biome), s);
		var order = unique.Values.OrderByDescending(s => FloorDiv(s.CallY, CellSize)).ThenByDescending(s => FloorDiv(s.CallX, CellSize)).ThenBy(s => s.Order).ToList();
		var biomeOfCell = new Dictionary<(int, int), string>();
		string CellBiome(int wx, int wy)
		{
			var key = (FloorDiv(wx, CellSize), FloorDiv(wy, CellSize));
			if (!biomeOfCell.TryGetValue(key, out string b))
				biomeOfCell[key] = b = BiomeAt(key.Item1 * CellSize, key.Item2 * CellSize);
			return b;
		}
		var applied = new List<SceneStamp>();
		foreach (SceneStamp s in order) {
			PngImage img = Image(s.Material);
			if (img == null || s.X >= area.X0 + area.Width || s.Y >= area.Y0 + area.Height || s.X + img.Width <= area.X0 || s.Y + img.Height <= area.Y0)
				continue;
			PngImage vis = Image(s.Visual);
			bool any = false;
			for (int py = 0; py < img.Height; py++) {
				int wy = s.Y + py;
				if (wy < area.Y0 || wy >= area.Y0 + area.Height)
					continue;
				for (int px = 0; px < img.Width; px++) {
					int wx = s.X + px;
					if (wx < area.X0 || wx >= area.X0 + area.Width)
						continue;
					uint p = img.GetPixel(px, py);
					uint rgb = (p & 0xFF) << 16 | (p & 0xFF00) | (p >> 16 & 0xFF);
					if (p >> 24 == 0 || rgb == Black && s.Overrides?.ContainsKey(Black) != true)
						continue;
					int idx = area.Index(wx, wy);
					if (area.Kind[idx] == GenCell.None || CellBiome(wx, wy) == s.Biome)
						continue;
					GenCell k;
					ushort m = 0;
					if (s.Overrides != null && s.Overrides.TryGetValue(rgb, out m))
						k = GenCell.Fixed;
					else if (s.SpawnColors?.Contains(0xFF000000 | rgb) == true)
						k = GenCell.Air;
					else
						k = Classify(rgb, null, out m, out _, area);
					if (k == GenCell.Ground) {
						// white: solid ground stays as it is; open space gets the loading biome's ground
						if (area.Kind[idx] is GenCell.Ground or GenCell.Fixed && area.Mat[idx] != 0 && Mats.Table.Kind[area.Mat[idx]] is CellKind.Solid or CellKind.Powder) {
							k = area.Kind[idx];
							m = area.Mat[idx];
						}
						else {
							m = WhiteGround(s.Biome, wx, wy);
							k = m != 0 ? GenCell.Ground : GenCell.Air;
						}
					}
					area.Kind[idx] = k;
					area.Mat[idx] = m;
					uint v = vis != null && px < vis.Width && py < vis.Height ? vis.GetPixel(px, py) : 0;
					area.Visual[idx] = k != GenCell.Air && v >> 24 != 0 ? v : 0;
					any = true;
				}
			}
			if (any)
				applied.Add(s);
		}
		return applied;
	}

	/// <summary>
	/// A scene's white pixel over open space: Noita's ground chooser of the loading biome at the pixel with the solidness
	/// of a white wang pixel (1); none of its materials there leaves it empty. Against vanilla's chunk saves of world
	/// seeds 1234567 and 456236225 this is the material of 99.0% and 99.4% of the white scene pixels.
	/// </summary>
	private ushort WhiteGround(string biome, int wx, int wy)
	{
		int dx = ExtendedArea?.XOffset ?? 0;
		return GroundMaterials(Biome(biome)).Choose(wx - dx, wy, BiomeMaterials.Depth(wx - dx, wy, 1f), unchecked((uint)Seed));
	}

	// ---- materials --------------------------------------------------------------------------------------------

	/// <summary>Ground density at an open edge; layers' material_min/max are on this scale (0.45 surface coat … 3.5 deep rock).</summary>
	public const float EdgeDensity = 0.45f;
	/// <summary>Px of depth per density unit: next to caves, and below a surface biome's ground line.</summary>
	public const float CavePxPerUnit = 16f, SurfacePxPerUnit = 600f;

	/// <summary>
	/// The biome's ground. Density grows from <see cref="EdgeDensity"/> at open space (cave walls: distance to air; surface
	/// biomes: also depth below the ground line), plus noise; the first layer whose density band holds it (and whose
	/// world-y band, when limit_y, holds the pixel) gives the material; rare ores are polka-dot blobs in their band. The
	/// first pixel or so wears away into air, which rounds the blocky template.
	/// </summary>
	private void FillGround(NoitaRegion region, BiomeDef biome, float[] surface)
	{
		int w = region.Width, h = region.Height, seed = (int)BiomeHash(biome.File, 3);
		byte[] depth = null;
		// Capture depth before filling: even stamped white ground can turn into air.
		for (int i = 0; i < w * h; i++)
			if (region.Kind[i] == GenCell.Ground && region.Mat[i] == 0 && region.Stamped?[i] != true) {
				depth = Depth(region.Kind, w, h);
				break;
			}
		var layers = biome.Layers.Where(l => !l.IsRare && Mats.Id(l.Material) != 0).ToList();
		ushort[] layerIds = layers.Select(l => Mats.Id(l.Material)).ToArray();
		ushort deepest = layers.Count > 0 ? layerIds[layers.IndexOf(layers.OrderByDescending(l => l.Max).First())] : Mats.Id("rock_static");
		var rares = biome.Layers.Where(l => l.IsRare && Mats.Id(l.Material) != 0).Select(l => (l, id: Mats.Id(l.Material))).ToList();
		for (int y = 0; y < h; y++) {
			for (int x = 0; x < w; x++) {
				int ci = y * w + x;
				// the wang terrain's ground has Noita's material already (WangTopology)
				if (region.Kind[ci] != GenCell.Ground || region.Mat[ci] != 0)
					continue;
				int wx = region.X0 + x, wy = region.Y0 + y;
				// a scene's white pixel: Noita's chooser, as for a white wang pixel
				if (region.Stamped?[ci] == true) {
					ushort white = WhiteGround(biome.File, wx, wy);
					region.Kind[ci] = white != 0 ? GenCell.Ground : GenCell.Air;
					region.Mat[ci] = white;
					continue;
				}
				float dt = depth[ci] / 3f + (Noise.Value(wx * 0.15f, wy * 0.15f, seed) - 0.5f) * 3f;
				if (dt < 1f) {
					region.Kind[ci] = GenCell.Air; // a rough, worn edge
					continue;
				}
				float d = EdgeDensity + dt / CavePxPerUnit;
				if (surface != null)
					d = MathF.Min(d, EdgeDensity + MathF.Max(0, wy - surface[x]) / SurfacePxPerUnit);
				d += (Noise.Fbm(wx * 0.03f, wy * 0.03f, seed + 1) - 0.5f) * 0.12f;
				ushort mat = 0;
				float shallowestMin = float.MaxValue;
				ushort shallowest = 0;
				for (int k = 0; k < layers.Count; k++) {
					BiomeMaterialLayer l = layers[k];
					if (l.LimitY && (wy < l.LimitMinY || wy > l.LimitMaxY))
						continue;
					if (l.Min < shallowestMin) {
						shallowestMin = l.Min;
						shallowest = layerIds[k];
					}
					if (d >= l.Min && d <= l.Max) {
						mat = layerIds[k];
						break;
					}
				}
				if (mat == 0)
					mat = d < shallowestMin && shallowest != 0 ? shallowest : deepest;
				foreach (var (l, id) in rares)
					if (InRare(l, wx, wy, d, seed))
						mat = id;
				region.Mat[ci] = mat;
			}
		}
	}

	private static bool InRare(BiomeMaterialLayer l, int wx, int wy, float d, int seed)
	{
		if (l.LimitY && (wy < l.LimitMinY || wy > l.LimitMaxY))
			return false;
		if (l.Max <= l.Min || d < l.Min || d > l.Max) // an empty band (min = max = 0) switches the ore off
			return false;
		float sx = Math.Max(1e-4f, l.ScaleX), sy = Math.Max(1e-4f, l.ScaleY);
		float gx = wx * sx, gy = wy * sy;
		int cx = (int)MathF.Floor(gx), cy = (int)MathF.Floor(gy);
		int salt = StableHash(l.Material);
		if (!l.UsePolka)
			return l.UsePerlin && Noise.Fbm(gx, gy, seed + salt) > 0.7f;
		if (Hash(cx, cy, seed, salt) % 10000 >= l.PolkaProbability * 10000)
			return false;
		float r = l.RadiusLow + (l.RadiusHigh - l.RadiusLow) * (Hash(cx, cy, seed, salt + 1) % 1000 / 1000f);
		r = Math.Min(r, 0.5f);
		float dx = gx - (cx + 0.5f), dy = gy - (cy + 0.5f);
		if (l.UsePerlin)
			r *= 0.6f + 0.8f * Noise.Value(gx * 3, gy * 3, seed + salt + 2);
		return l.PolkaBoxed ? Math.Max(Math.Abs(dx), Math.Abs(dy)) < r : dx * dx + dy * dy < r * r;
	}

	// ---- vegetation ---------------------------------------------------------------------------------------------

	private static readonly System.Text.RegularExpressions.Regex Variant = new(@"\$\[(\d+)-(\d+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);
	[ThreadStatic] private static bool[] _grown;

	/// <summary>The biome's VegetationComponents on the finished ground: trees and mushrooms on floors, roots under ceilings, grass coats.</summary>
	private void Vegetate(NoitaRegion region, BiomeDef biome)
	{
		int w = region.Width, h = region.Height;
		// Vegetation stands on terrain, not on other vegetation; this mask never leaves the call.
		if (_grown == null || _grown.Length < w * h)
			_grown = new bool[w * h];
		else
			Array.Clear(_grown, 0, w * h);
		bool[] grown = _grown;
		bool Open(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && region.Kind[y * w + x] == GenCell.Air;
		bool Solid(int x, int y) => (uint)x < (uint)w && (uint)y < (uint)h && !grown[y * w + x] && region.Kind[y * w + x] is GenCell.Ground or GenCell.Fixed
			&& Mats.Table.Kind[region.Mat[y * w + x]] is CellKind.Solid or CellKind.Powder; // soil and sand hold trees too
		int salt = 0;
		foreach (BiomeVegetation v in biome.Vegetation) {
			salt++;
			ushort mat = Mats.Id(v.Material);
			if (string.IsNullOrEmpty(v.Image)) {
				// a coat on top of a material: grass on soil, moss on sand
				ushort under = Mats.Id(v.OnTopOf);
				if (mat == 0 || under == 0)
					continue;
				for (int x = 0; x < w; x++)
					for (int y = 1; y < h; y++) {
						if (region.Mat[y * w + x] != under || region.Kind[y * w + x] == GenCell.Air || !Open(x, y - 1))
							continue;
						int wx = region.X0 + x;
						if (Noise.Value(wx / v.Width * 4, 0.5f, v.Seed + salt) > v.Probability)
							continue;
						int tall = 1 + (int)(Hash(wx, region.Y0 + y, v.Seed, salt) % 3);
						for (int k = 1; k <= tall && Open(x, y - k); k++) {
							int i = (y - k) * w + x;
							region.Kind[i] = GenCell.Fixed;
							region.Mat[i] = mat;
							grown[i] = true;
						}
					}
				continue;
			}
			int step = (int)MathF.Ceiling(v.Width);
			for (int sx = FloorDiv(region.X0, step) * step; sx < region.X0 + w; sx += step) {
				int x = sx + step / 2 - region.X0;
				if ((uint)x >= (uint)w)
					continue;
				for (int y = 1; y < h - 1; y++) {
					bool floor = !v.Ceiling && Solid(x, y) && Open(x, y - 1);
					bool ceiling = v.Ceiling && Solid(x, y) && Open(x, y + 1);
					if (!floor && !ceiling)
						continue;
					int wx = region.X0 + x, wy = region.Y0 + y;
					uint roll = Hash(wx, wy, v.Seed, salt);
					if (roll % 10000 >= v.Probability * 10000)
						continue;
					string file = Variant.Replace(v.Image, m => {
						int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[2].Value);
						return (a + (int)(roll / 10000 % (uint)Math.Max(1, b - a + 1))).ToString(CultureInfo.InvariantCulture);
					});
					if (file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) {
						region.Entities.Add(new EntitySpawn(file, wx, floor ? wy : wy + 1));
						region.EntityCallY.Add(floor ? wy : wy + 1);
						continue;
					}
					PngImage img = Image(file);
					if (img == null || mat == 0)
						continue;
					int ix0 = x - img.Width / 2;
					int iy0 = floor ? y - img.Height + (int)v.ExtraY : y + 1 - Math.Max(0, (int)-v.ExtraY);
					if (floor && !Clear(region, ix0, iy0, img.Width, img.Height - (int)v.ExtraY))
						continue;
					for (int py = 0; py < img.Height; py++)
						for (int px = 0; px < img.Width; px++) {
							uint p = img.GetPixel(px, py);
							int tx = ix0 + px, ty = iy0 + py;
							if (p >> 24 == 0 || (uint)tx >= (uint)w || (uint)ty >= (uint)h || !Open(tx, ty))
								continue;
							int i = ty * w + tx;
							region.Kind[i] = GenCell.Fixed;
							region.Mat[i] = mat;
							region.Visual[i] = p;
							grown[i] = true;
						}
					y += img.Height; // one per column stretch
				}
			}
		}
	}

	/// <summary>Mostly air in the rectangle (a tree needs room; a few overlapping pixels are fine).</summary>
	private static bool Clear(NoitaRegion r, int x0, int y0, int w, int h)
	{
		int blocked = 0, n = 0;
		for (int y = y0; y < y0 + h; y += 3)
			for (int x = x0; x < x0 + w; x += 3) {
				n++;
				if ((uint)x >= (uint)r.Width || (uint)y >= (uint)r.Height || r.Kind[y * r.Width + x] != GenCell.Air)
					blocked++;
			}
		return n > 0 && blocked <= n / 12;
	}

	[ThreadStatic] private static byte[] _depth;

	/// <summary>Distance in thirds of a pixel from ground to the nearest air or fixed material, chamfer 3-4, capped at 60 px; outside the biome counts as ground.</summary>
	private static byte[] Depth(RegionKinds k, int w, int h)
	{
		const int Inf = 60 * 3;
		int count = w * h;
		if (_depth == null || _depth.Length < count)
			_depth = new byte[count];
		byte[] d = _depth;
		for (int i = 0; i < count; i++)
			d[i] = k[i] is GenCell.Ground or GenCell.None ? (byte)Inf : (byte)0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				int i = y * w + x;
				if (d[i] == 0)
					continue;
				int v = d[i];
				if (x > 0) v = Math.Min(v, d[i - 1] + 3);
				if (y > 0) {
					v = Math.Min(v, d[i - w] + 3);
					if (x > 0) v = Math.Min(v, d[i - w - 1] + 4);
					if (x < w - 1) v = Math.Min(v, d[i - w + 1] + 4);
				}
				d[i] = (byte)v;
			}
		for (int y = h - 1; y >= 0; y--)
			for (int x = w - 1; x >= 0; x--) {
				int i = y * w + x;
				if (d[i] == 0)
					continue;
				int v = d[i];
				if (x < w - 1) v = Math.Min(v, d[i + 1] + 3);
				if (y < h - 1) {
					v = Math.Min(v, d[i + w] + 3);
					if (x < w - 1) v = Math.Min(v, d[i + w + 1] + 4);
					if (x > 0) v = Math.Min(v, d[i + w - 1] + 4);
				}
				d[i] = (byte)v;
			}
		return d;
	}

	private bool SolidAt(NoitaRegion r, int x, int y)
	{
		GenCell k = r.KindAt(x, y);
		return k == GenCell.Ground || k == GenCell.Fixed && Mats.Table.Kind[r.Get(x, y)] == CellKind.Solid;
	}

	// ---- helpers ------------------------------------------------------------------------------------------------

	private uint BiomeHash(string file, int salt) => Hash(StableHash(file), (int)Seed, (int)(Seed >> 32), salt);

	public static int StableHash(string s) => NoitaHashing.Fnv1a32Int(s);

	public static int FloorDiv(int a, int b) => a >= 0 ? a / b : (a - b + 1) / b;

	public static uint Hash(int x, int y, int seed, int salt)
	{
		unchecked {
			uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)seed * 2246822519u + (uint)salt * 3266489917u;
			h = (h ^ (h >> 13)) * 1274126177u;
			return h ^ (h >> 16);
		}
	}
}

/// <summary>Small deterministic noise for the generator (value noise and its fractal sum, in [0, 1]).</summary>
public static class Noise
{
	public static float Value(float x, float y, int seed)
	{
		int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
		float fx = x - x0, fy = y - y0;
		fx = fx * fx * (3 - 2 * fx);
		fy = fy * fy * (3 - 2 * fy);
		float a = R(x0, y0, seed), b = R(x0 + 1, y0, seed), c = R(x0, y0 + 1, seed), d = R(x0 + 1, y0 + 1, seed);
		return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
	}

	public static float Fbm(float x, float y, int seed)
	{
		float sum = 0, amp = 0.5f, norm = 0;
		for (int o = 0; o < 4; o++) {
			sum += Value(x, y, seed + o * 101) * amp;
			norm += amp;
			x *= 2;
			y *= 2;
			amp *= 0.5f;
		}
		return sum / norm;
	}

	private static float R(int x, int y, int seed) => WorldGenerator.Hash(x, y, seed, 0) % 65536 / 65535f;
}
