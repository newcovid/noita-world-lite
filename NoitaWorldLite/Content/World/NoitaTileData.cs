using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>
/// What the Noita parts of the world are made of, per tile: the Noita material of a Noita tile, which of its native
/// Noita pixels it covers (drawn pixel-exact; collision stays the whole tile), the Noita biome the tile lies in
/// (walls, ModBiome, spawns) and, where a pixel scene or plant painted it, its colours. Chunked 64×64 tiles, only
/// where Noita content is; saved with the world.
/// </summary>
public sealed class NoitaTileData : ModSystem
{
	public const int Bits = 6, Size = 1 << Bits, ChunkMask = Size - 1, Area = Size * Size;

	public sealed class Chunk : TerrainChunkStorage
	{
		public readonly int CX, CY;
		/// <summary>
		/// The pixels tiles covered as they were made, for those bitten since: Noita paints its edge decals once, from the
		/// ground as it was made (NoitaTileRenderer).
		/// </summary>
		public Dictionary<int, ulong> Made;
		/// <summary>
		/// The colours stains gave a tile's pixels (<see cref="CellStains"/>), 0 = as made; a server's and single player's
		/// (a client gets them in <see cref="Visual"/>).
		/// </summary>
		public Dictionary<int, uint[]> Stain;
		internal Dictionary<int, TileFragmentLook[]> Fragments;
		/// <summary>Bumped on every change (the renderer rebuilds its texture).</summary>
		public int Version;
		/// <summary>Bumped when a stain changes (the renderer rebuilds its texture now and then).</summary>
		public int StainVersion;

		public Chunk(int cx, int cy) : base(Area)
		{
			CX = cx;
			CY = cy;
		}
	}

	private static readonly Dictionary<Core.CoordKey, Chunk> Chunks = new();
	private static volatile int _chunkRevision;
	[ThreadStatic] private static Chunk _lastChunk;
	[ThreadStatic] private static int _lastChunkRevision;
	private static readonly object Gate = new();
	private static readonly Dictionary<ChunkKey, TerrainProjection> Applied = new();

	/// <summary>Noita biome files by index (0 = none), per world.</summary>
	public static readonly List<string> Biomes = new() { "" };

	public static IEnumerable<Chunk> All => Chunks.Values;

	/// <summary>
	/// The pixel scenes' background images placed in this world (the hall's inside the mountain, a holy mountain's
	/// walls…), drawn over the backdrop walls (NoitaTileRenderer); saved with the world and sent to clients.
	/// </summary>
	public static readonly List<SceneBackdrop> SceneBackdrops = new();

	/// <summary>Bumped when <see cref="SceneBackdrops"/> changes.</summary>
	public static int SceneBackdropVersion;

	/// <summary>Records one; the same image at the same place again (a region placed anew, a neighbour's) widens its clip.</summary>
	public static void AddSceneBackdrop(SceneBackdrop b)
	{
		if (!Authority.Write()) return;
		lock (Gate) {
			int k = SceneBackdrops.FindIndex(o => o.File == b.File && o.X == b.X && o.Y == b.Y);
			if (k < 0)
				SceneBackdrops.Add(b);
			else if (SceneBackdrops[k] is var o && !(o.ClipX0 <= b.ClipX0 && o.ClipY0 <= b.ClipY0 && o.ClipX1 >= b.ClipX1 && o.ClipY1 >= b.ClipY1))
				SceneBackdrops[k] = o with {
					ClipX0 = Math.Min(o.ClipX0, b.ClipX0), ClipY0 = Math.Min(o.ClipY0, b.ClipY0),
					ClipX1 = Math.Max(o.ClipX1, b.ClipX1), ClipY1 = Math.Max(o.ClipY1, b.ClipY1),
				};
			else
				return;
			SceneBackdropVersion++;
		}
		NoitaTileRenderer.Invalidate(b.ClipX0, b.ClipY0, b.ClipX1 - b.ClipX0, b.ClipY1 - b.ClipY0);
	}

	public static List<SceneBackdrop> SceneBackdropList()
	{
		lock (Gate)
			return new List<SceneBackdrop>(SceneBackdrops);
	}

	/// <summary>Those that may show on tiles [x, x + w) × [y, y + h).</summary>
	public static List<SceneBackdrop> SceneBackdropsIn(int x, int y, int w, int h)
	{
		var found = new List<SceneBackdrop>();
		lock (Gate)
			foreach (SceneBackdrop b in SceneBackdrops)
				if (b.ClipX0 < x + w && b.ClipX1 > x && b.ClipY0 < y + h && b.ClipY1 > y)
					found.Add(b);
		return found;
	}

	/// <summary>A client's copy of the server's list (WorldReplication).</summary>
	internal static void ReplaceSceneBackdrops(IEnumerable<SceneBackdrop> list)
	{
		lock (Gate) {
			SceneBackdrops.Clear();
			SceneBackdrops.AddRange(list);
			SceneBackdropVersion++;
		}
		NoitaTileRenderer.InvalidateBiomes();
	}

	private static Core.CoordKey Key(int cx, int cy) => new(cx, cy);

	public static Chunk GetChunk(int cx, int cy)
	{
		// Terrain scans usually ask several pixels/materials of the same tile or adjacent tiles. Keep only a
		// positive reference per thread; contents remain live, and clearing/removing chunks invalidates it.
		int revision = _chunkRevision;
		if (_lastChunkRevision == revision && _lastChunk is { } last && last.CX == cx && last.CY == cy) return last;
		if (!Chunks.TryGetValue(Key(cx, cy), out Chunk c)) return null;
		_lastChunk = c; _lastChunkRevision = revision;
		return c;
	}

	private static Chunk Ensure(int i, int j)
	{
		int cx = i >> Bits, cy = j >> Bits;
		var k = Key(cx, cy);
		if (!Chunks.TryGetValue(k, out Chunk c)) {
			lock (Gate) {
				if (!Chunks.TryGetValue(k, out c))
					Chunks[k] = c = new Chunk(cx, cy);
			}
		}
		return c;
	}

	private static int Index(int i, int j) => (j & ChunkMask) << Bits | (i & ChunkMask);

	public static ushort MaterialAt(int i, int j) => GetChunk(i >> Bits, j >> Bits) is { } c ? c.Mat[Index(i, j)] : (ushort)0;

	/// <summary>The pixels a tile covered as it was made (its pixels now unless bitten since).</summary>
	public static ulong MadePixels(Chunk c, int k) => c.Made != null && c.Made.TryGetValue(k, out ulong made) ? made : c.Px[k];

	/// <summary>Covered pixels of a Noita tile (row-major bits at WorldScale); all when unknown.</summary>
	public static ulong PixelsAt(int i, int j) => GetChunk(i >> Bits, j >> Bits) is { } c && c.Mat[Index(i, j)] != 0 ? c.Px[Index(i, j)] : WorldScale.FullTileMask;

	public static byte BiomeAt(int i, int j) => GetChunk(i >> Bits, j >> Bits) is { } c ? c.Biome[Index(i, j)] : (byte)0;

	public static string BiomeFileAt(int i, int j) => Biomes[BiomeAt(i, j)];

	public static uint[] VisualAt(int i, int j) =>
		GetChunk(i >> Bits, j >> Bits) is { Visual: { } v } && v.TryGetValue(Index(i, j), out uint[] px) ? px : null;

	public static uint[] StainsAt(int i, int j) =>
		GetChunk(i >> Bits, j >> Bits)?.Stain?.GetValueOrDefault(Index(i, j));

	internal static TileFragmentLook[] FragmentsAt(int i, int j) =>
		GetChunk(i >> Bits, j >> Bits)?.Fragments?.GetValueOrDefault(Index(i, j));

	public static byte BiomeIndex(string biomeFile)
	{
		if (!Authority.Write()) return 0;
		lock (Gate) {
			int k = Biomes.IndexOf(biomeFile);
			if (k < 0) {
				if (Biomes.Count >= 255)
					return 0;
				Biomes.Add(biomeFile);
				k = Biomes.Count - 1;
			}
			return (byte)k;
		}
	}

	/// <summary>Records a Noita tile (or, with material 0, an open Noita tile: only its biome).</summary>
	public static void Set(int i, int j, ushort material, ulong pixels, byte biome, uint[] visual = null, uint[] stain = null,
		TileFragmentLook[] fragments = null)
	{
		if (!Authority.Write()) return;
		// one bit and one colour per Noita pixel of the tile: anything else would only fail later, when the tile is sent
		if ((pixels & ~WorldScale.FullTileMask) != 0 || visual != null && visual.Length != WorldScale.TileArea ||
			stain != null && stain.Length != WorldScale.TileArea || fragments != null && fragments.Length != WorldScale.TileArea)
			throw new ArgumentException($"tile {i},{j}: pixels or colours not {WorldScale.TileArea} per tile");
		Chunk c = Ensure(i, j);
		int k = Index(i, j);
		c.Mat[k] = material;
		c.Px[k] = pixels;
		c.Biome[k] = biome;
		c.Made?.Remove(k);
		c.Stain?.Remove(k);
		if (visual != null)
			(c.Visual ??= new Dictionary<int, uint[]>())[k] = visual;
		else
			c.Visual?.Remove(k);
		if (stain != null)
			(c.Stain ??= new Dictionary<int, uint[]>())[k] = stain;
		if (fragments != null) (c.Fragments ??= new())[k] = fragments;
		else c.Fragments?.Remove(k);
		c.Version++;
	}

	/// <summary>Whether stains changed some pixel of tile (i, j).</summary>
	public static bool Stained(int i, int j) => GetChunk(i >> Bits, j >> Bits) is { Stain: { } s } && s.ContainsKey(Index(i, j));

	/// <summary>
	/// Tile (i, j)'s colours as shown: each stained pixel's stain, else its painted colour (alpha 0 = its material's
	/// texture); null when it has neither. What a client gets as the tile's colours.
	/// </summary>
	public static uint[] ShownAt(int i, int j) => ShownAt(GetChunk(i >> Bits, j >> Bits), Index(i, j));

	/// <summary>Resolve a tile from an already located metadata chunk during a whole-chunk capture.</summary>
	internal static uint[] ShownAt(Chunk chunk, int index)
	{
		uint[] visual = chunk?.Visual?.GetValueOrDefault(index);
		if (chunk?.Stain is not { } s || !s.TryGetValue(index, out uint[] stain))
			return visual;
		var shown = new uint[WorldScale.TileArea];
		for (int b = 0; b < shown.Length; b++)
			shown[b] = stain[b] != 0 ? stain[b] : visual?[b] ?? 0;
		return shown;
	}

	internal static TileFragmentLook[] ShownFragmentsAt(Chunk chunk, int index)
	{
		if (chunk?.Fragments?.GetValueOrDefault(index) is not { } fragments) return null;
		if (chunk.Stain?.GetValueOrDefault(index) is not { } stains) return fragments;
		var visible = new TileFragmentLook[WorldScale.TileArea];
		bool any = false;
		for (int i = 0; i < visible.Length; i++) {
			if (stains[i] == 0) visible[i] = fragments[i];
			any |= visible[i].IsPresent;
		}
		return any ? visible : null;
	}

	/// <summary>
	/// The colour Noita pixel (x, y) of a Noita tile was made with: its painted colour, or its material's texture there (at
	/// that point's place on Noita's map), or the material's plain colour.
	/// </summary>
	private static uint MadeColour(Chunk c, int k, int b, int x, int y)
	{
		if (c.Visual != null && c.Visual.TryGetValue(k, out uint[] v) && v[b] >> 24 != 0)
			return v[b];
		ushort m = c.Mat[k];
		return MatterRenderer.CellColor(m, x, y);
	}

	/// <summary>
	/// Recolours the covered pixel at Noita pixel (x, y) of a Noita tile whose material is stainable: <paramref name="next"/>
	/// gets its colour as made and as shown and gives the new one. False when there is no such pixel.
	/// </summary>
	public static bool Recolour(int x, int y, Func<uint, uint, uint> next)
	{
		if (Multiplayer.TerrainPrediction.Simulating) {
			using var local = Multiplayer.TerrainPrediction.ContinueAuthoritative(Runtime.CastEvents.Current);
			return Runtime.CastEvents.Current is { } key && Multiplayer.TerrainPrediction.TryRecolour(key, x, y, next);
		}
		if (!Authority.Write() || MatterSystem.Rules is not { } rules) return false;
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (GetChunk(i >> Bits, j >> Bits) is not { } c)
			return false;
		int k = Index(i, j), b = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
		ushort m = c.Mat[k];
		if (m == 0 || (c.Px[k] >> b & 1) == 0 || !rules.Stainable[m])
			return false;
		uint made = MadeColour(c, k, b, x, y);
		uint[] stain = c.Stain != null && c.Stain.TryGetValue(k, out uint[] st) ? st : null;
		uint shown = stain?[b] is > 0 and var sh ? sh : made, now = next(made, shown);
		if (now == shown)
			return true;
		using var capture = Multiplayer.TerrainPrediction.ContinueAuthoritative(Runtime.CastEvents.Current);
		if (now == made) {
			if (stain == null)
				return true;
			stain[b] = 0;
			if (Array.TrueForAll(stain, p => p == 0))
				c.Stain.Remove(k);
		}
		else
			(stain ??= (c.Stain ??= new Dictionary<int, uint[]>())[k] = new uint[WorldScale.TileArea])[b] = now;
		c.StainVersion++;
		Multiplayer.TerrainPrediction.NoteAuthoritative(i, j, b);
		return true;
	}

	/// <summary>A liquid's stain on Noita pixel (x, y) of a tile (<see cref="CellEventKind.Stain"/>).</summary>
	public static bool StainPixel(int x, int y, int kind, uint stain) =>
		Recolour(x, y, (made, shown) => CellStains.Next(kind, stain, made, shown));

	/// <summary>A Noita tile's pixels after a bite (Cells.GroundBites).</summary>
	public static void SetPixels(int i, int j, ulong pixels)
	{
		if (!Authority.Write()) return;
		if (GetChunk(i >> Bits, j >> Bits) is { } c) {
			int k = Index(i, j);
			if (c.Mat[k] != 0 && c.Px[k] != pixels)
				(c.Made ??= new Dictionary<int, ulong>()).TryAdd(k, c.Px[k]);
			c.Px[k] = pixels;
			c.Version++;
			// a body's cells next to the bite take their edge colour by it, in the chunk across too
			if (Cells.MatterSystem.Rules is { } rules && c.Mat[k] < rules.IsBox2D.Length && rules.IsBox2D[c.Mat[k]]) {
				if ((i & ChunkMask) == 0) Touch(i - 1, j);
				if ((i & ChunkMask) == ChunkMask) Touch(i + 1, j);
				if ((j & ChunkMask) == 0) Touch(i, j - 1);
				if ((j & ChunkMask) == ChunkMask) Touch(i, j + 1);
			}
		}
	}

	/// <summary>A Noita tile's look, apart from its material (the Sampo's gold); saved with the world.</summary>
	public static void SetVisual(int i, int j, uint[] visual)
	{
		if (!Authority.Write()) return;
		if (GetChunk(i >> Bits, j >> Bits) is { } c) {
			(c.Visual ??= new Dictionary<int, uint[]>())[Index(i, j)] = visual;
			c.Version++;
		}
	}

	public static void Touch(int i, int j)
	{
		if (GetChunk(i >> Bits, j >> Bits) is { } c)
			c.Version++;
	}

	public override void ClearWorld() => Clear();

	public override void OnWorldUnload() => Clear();

	private static void Clear()
	{
		lock (Gate) {
			Chunks.Clear();
			_chunkRevision++;
			Applied.Clear();
			Biomes.Clear();
			Biomes.Add("");
			SceneBackdrops.Clear();
			SceneBackdropVersion++;
		}
	}

	// ---- saving: material names + biome files, then per chunk deflated arrays -----------------------------------

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<NoitaTileData>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => WriteWorldData(tag));
	}

	private static void WriteWorldData(TagCompound tag)
	{
		tag["noitaPixelsPerTile"] = WorldScale.NoitaPixelsPerTile;
		Chunk[] chunks;
		List<string> biomes;
		List<SceneBackdrop> backdrops;
		lock (Gate) {
			chunks = Chunks.Values.ToArray();
			biomes = new List<string>(Biomes);
			backdrops = new List<SceneBackdrop>(SceneBackdrops);
		}
		if (chunks.Length == 0 || MatterSystem.Rules is not { } rules)
			return;
		var names = new List<string> { "" };
		var index = new Dictionary<ushort, ushort> { [0] = 0 };
		var list = new List<TagCompound>(chunks.Length);
		foreach (Chunk c in chunks) {
			var arrays = c.ReadForSave();
			var mats = new ushort[Area];
			for (int k = 0; k < Area; k++) {
				ushort m = arrays.Mat[k];
				if (!index.TryGetValue(m, out ushort n)) {
					index[m] = n = (ushort)names.Count;
					names.Add(rules.Table.Name(m));
				}
				mats[k] = n;
			}
			var t = new TagCompound {
				["x"] = c.CX, ["y"] = c.CY,
				["m"] = Pack(mats), ["p"] = Pack(arrays.Px), ["b"] = Pack(arrays.Biome),
			};
			if (arrays.Visual is { Count: > 0 } v) {
				var entries = v.ToArray();
				var keys = new int[entries.Length];
				var px = new uint[entries.Length * WorldScale.TileArea];
				for (int n = 0; n < entries.Length; n++) {
					keys[n] = entries[n].Key;
					Array.Copy(entries[n].Value, 0, px, n * WorldScale.TileArea, WorldScale.TileArea);
				}
				t["vk"] = Pack(keys);
				t["vp"] = Pack(px);
			}
			if (c.Made is { Count: > 0 } made) {
				var entries = made.ToArray();
				var keys = new int[entries.Length];
				var vals = new ulong[entries.Length];
				for (int n = 0; n < entries.Length; n++) {
					keys[n] = entries[n].Key;
					vals[n] = entries[n].Value;
				}
				t["ok"] = Pack(keys);
				t["op"] = Pack(vals);
			}
			if (c.Stain is { Count: > 0 } stains) {
				var entries = stains.ToArray();
				var keys = new int[entries.Length];
				var px = new uint[entries.Length * WorldScale.TileArea];
				for (int n = 0; n < entries.Length; n++) {
					keys[n] = entries[n].Key;
					Array.Copy(entries[n].Value, 0, px, n * WorldScale.TileArea, WorldScale.TileArea);
				}
				t["sk"] = Pack(keys);
				t["sp"] = Pack(px);
			}
			if (c.Fragments is { Count: > 0 } fragments) {
				var entries = fragments.ToArray();
				var keys = new int[entries.Length];
				var frags = new TileFragmentLook[entries.Length * WorldScale.TileArea];
				for (int n = 0; n < entries.Length; n++) {
					keys[n] = entries[n].Key;
					Array.Copy(entries[n].Value, 0, frags, n * WorldScale.TileArea, WorldScale.TileArea);
				}
				t["fk"] = Pack(keys);
				t["fp"] = Pack(frags);
			}
			list.Add(t);
		}
		tag["names"] = names;
		tag["biomes"] = biomes;
		tag["chunks"] = list;
		if (backdrops.Count > 0)
			tag["sceneBackdrops"] = backdrops.Select(b => new TagCompound {
				["f"] = b.File, ["x"] = b.X, ["y"] = b.Y, ["clip"] = new[] { b.ClipX0, b.ClipY0, b.ClipX1, b.ClipY1 },
			}).ToList();
	}

	public override void LoadWorldData(TagCompound tag)
	{
		Clear();
		if (!Authority.IsOwner) return;
		if (!tag.ContainsKey("chunks") || MatterSystem.Rules is not { } rules)
			return;
		WorldScale.RequireSavedScale(tag.GetInt("noitaPixelsPerTile"));
		IList<string> names = tag.GetList<string>("names");
		var ids = new ushort[names.Count];
		for (int n = 0; n < names.Count; n++)
			ids[n] = names[n].Length == 0 ? (ushort)0 : rules.Id(names[n]);
		Biomes.Clear();
		Biomes.AddRange(tag.GetList<string>("biomes"));
		if (Biomes.Count == 0)
			Biomes.Add("");
		bool coldTerrain = Main.dedServ && GenerationHeap.Constrained;
		int damagedChunks = 0, damagedLayers = 0;
		foreach (TagCompound t in tag.GetList<TagCompound>("chunks")) {
			Chunk c;
			try {
				c = new Chunk(t.GetInt("x"), t.GetInt("y"));
				ushort[] mats = Unpack<ushort>(t.GetByteArray("m"), Area);
				for (int k = 0; k < Area; k++)
					c.Mat[k] = mats[k] < ids.Length ? ids[mats[k]] : (ushort)0;
				Array.Copy(Unpack<ulong>(t.GetByteArray("p"), Area), c.Px, Area);
				Array.Copy(Unpack<byte>(t.GetByteArray("b"), Area), c.Biome, Area);
				for (int k = 0; k < Area; k++) {
					if (c.Biome[k] >= Biomes.Count) {
						c.Biome[k] = 0;
						damagedLayers++;
					}
				}
			}
			catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or IndexOutOfRangeException) {
				damagedChunks++;
				continue;
			}
			if (t.ContainsKey("vk")) {
				try {
					int[] keys = Unpack<int>(t.GetByteArray("vk"), -1);
					uint[] px = Unpack<uint>(t.GetByteArray("vp"), -1);
					int count = Math.Min(keys.Length, px.Length / WorldScale.TileArea);
					if (count != keys.Length || px.Length != keys.Length * WorldScale.TileArea) damagedLayers++;
					if (count > 0) {
						c.Visual = new Dictionary<int, uint[]>(count);
						for (int n = 0; n < count; n++) {
							if ((uint)keys[n] >= (uint)Area) { damagedLayers++; continue; }
							c.Visual[keys[n]] = px.AsSpan(n * WorldScale.TileArea, WorldScale.TileArea).ToArray();
						}
						if (c.Visual.Count == 0) c.Visual = null;
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or IndexOutOfRangeException) {
					c.Visual = null;
					damagedLayers++;
				}
			}
			if (t.ContainsKey("fk")) {
				try {
					int[] keys = Unpack<int>(t.GetByteArray("fk"), -1);
					var fragments = Unpack<TileFragmentLook>(t.GetByteArray("fp"), -1);
					int count = Math.Min(keys.Length, fragments.Length / WorldScale.TileArea);
					if (count != keys.Length || fragments.Length != keys.Length * WorldScale.TileArea) damagedLayers++;
					if (count > 0) {
						c.Fragments = new Dictionary<int, TileFragmentLook[]>(count);
						for (int n = 0; n < count; n++) {
							if ((uint)keys[n] >= (uint)Area) { damagedLayers++; continue; }
							c.Fragments[keys[n]] = fragments.AsSpan(n * WorldScale.TileArea, WorldScale.TileArea).ToArray();
						}
						if (c.Fragments.Count == 0) c.Fragments = null;
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or IndexOutOfRangeException) {
					c.Fragments = null;
					damagedLayers++;
				}
			}
			if (t.ContainsKey("ok")) {
				try {
					int[] keys = Unpack<int>(t.GetByteArray("ok"), -1);
					ulong[] px = Unpack<ulong>(t.GetByteArray("op"), -1);
					int count = Math.Min(keys.Length, px.Length);
					if (count != keys.Length || px.Length != keys.Length) damagedLayers++;
					if (count > 0) {
						c.Made = new Dictionary<int, ulong>(count);
						for (int n = 0; n < count; n++) {
							if ((uint)keys[n] >= (uint)Area) { damagedLayers++; continue; }
							c.Made[keys[n]] = px[n];
						}
						if (c.Made.Count == 0) c.Made = null;
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or IndexOutOfRangeException) {
					c.Made = null;
					damagedLayers++;
				}
			}
			if (t.ContainsKey("sk")) {
				try {
					int[] keys = Unpack<int>(t.GetByteArray("sk"), -1);
					uint[] px = Unpack<uint>(t.GetByteArray("sp"), -1);
					int count = Math.Min(keys.Length, px.Length / WorldScale.TileArea);
					if (count != keys.Length || px.Length != keys.Length * WorldScale.TileArea) damagedLayers++;
					if (count > 0) {
						c.Stain = new Dictionary<int, uint[]>(count);
						for (int n = 0; n < count; n++) {
							if ((uint)keys[n] >= (uint)Area) { damagedLayers++; continue; }
							c.Stain[keys[n]] = px.AsSpan(n * WorldScale.TileArea, WorldScale.TileArea).ToArray();
						}
						if (c.Stain.Count == 0) c.Stain = null;
					}
				}
				catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or ArgumentException or IndexOutOfRangeException) {
					c.Stain = null;
					damagedLayers++;
				}
			}
			// No simulator or renderer can hold these newly loaded arrays yet. Colours stay independently cold
			// when subsequent server biome/material scans restore the terrain arrays.
			if (coldTerrain) c.Compact();
			Chunks[Key(c.CX, c.CY)] = c;
		}
		if (damagedChunks > 0 || damagedLayers > 0)
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn($"NoitaTileData: skipped {damagedChunks} damaged chunks and repaired/discarded {damagedLayers} damaged auxiliary tile layers.");
		foreach (TagCompound t in tag.GetList<TagCompound>("sceneBackdrops")) {
			int[] clip = t.GetIntArray("clip");
			if (clip.Length == 4 && t.GetString("f") is { Length: > 0 } f)
				SceneBackdrops.Add(new SceneBackdrop(f, t.GetInt("x"), t.GetInt("y"), clip[0], clip[1], clip[2], clip[3]));
		}
		SceneBackdropVersion++;
	}

	internal static void ApplyReplica(ReplicaWorld replica)
	{
		var touched = new HashSet<Chunk>();
		foreach (var key in Applied.Keys.Where(k => !replica.Chunks.ContainsKey(k)).ToArray()) {
			Applied.Remove(key);
			for (int n = 0; n < CellChunk.TileCount; n++) {
				int x = key.X * CellChunk.TilesPerSide + (n & CellChunk.TileSideMask), y = key.Y * CellChunk.TilesPerSide + (n >> CellChunk.TileSideBits), i = Index(x, y);
				if (GetChunk(x >> Bits, y >> Bits) is not { } c) continue;
				c.Mat[i] = 0; c.Px[i] = 0; c.Biome[i] = 0; c.Visual?.Remove(i); c.Made?.Remove(i); c.Fragments?.Remove(i); touched.Add(c);
			}
			NoitaTileRenderer.Invalidate(key.X * CellChunk.TilesPerSide, key.Y * CellChunk.TilesPerSide, CellChunk.TilesPerSide, CellChunk.TilesPerSide);
		}
		foreach (var key in replica.Changed) {
			var chunk = replica.Get(key);
			if (Applied.GetValueOrDefault(key) == chunk.Terrain) continue;
			Applied[key] = chunk.Terrain;
			for (int n = 0; n < CellChunk.TileCount; n++) {
				int x = key.X * CellChunk.TilesPerSide + (n & CellChunk.TileSideMask), y = key.Y * CellChunk.TilesPerSide + (n >> CellChunk.TileSideBits), i = Index(x, y);
				Chunk c = Ensure(x, y); touched.Add(c);
				var t = chunk.Terrain[n];
				// bitten since this client had it: how it was made, for the edge decals
				if (c.Mat[i] != 0 && c.Mat[i] == t.Material && c.Px[i] != t.Pixels) (c.Made ??= new()).TryAdd(i, c.Px[i]);
				else if (c.Mat[i] != t.Material) c.Made?.Remove(i);
				c.Mat[i] = t.Material; c.Px[i] = t.Pixels; c.Biome[i] = t.Biome;
				if (!chunk.Terrain.Visual(n).IsEmpty) (c.Visual ??= new())[i] = chunk.Terrain.Visual(n).ToArray();
				else c.Visual?.Remove(i);
				if (!chunk.Terrain.Fragments(n).IsEmpty) (c.Fragments ??= new())[i] = chunk.Terrain.Fragments(n).ToArray();
				else c.Fragments?.Remove(i);
			}
		}
		foreach (var c in touched) c.Version++;
		// Metadata can hand a host tile's drawing to the native layer. Refresh the host cache with that same state.
		if (touched.Count > 0 && !Main.dedServ && !Lighting.UpdateEveryFrame) Main.renderNow = true;
		var retained = new HashSet<Core.CoordKey>();
		foreach (var key in replica.Chunks.Keys) retained.Add(Key(key.X * CellChunk.TilesPerSide >> Bits, key.Y * CellChunk.TilesPerSide >> Bits));
		foreach (var k in new List<Core.CoordKey>(Chunks.Keys)) if (!retained.Contains(k)) {
			NoitaTileRenderer.Forget(Chunks[k]); Chunks.Remove(k); _chunkRevision++;
		}
	}

	[ThreadStatic] private static MemoryStream t_packStream;

	private static byte[] Pack<T>(T[] data) where T : unmanaged
	{
		var ms = t_packStream ??= new MemoryStream(16384);
		ms.SetLength(0);
		using (var z = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
			z.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()));
		return ms.GetBuffer().AsSpan(0, (int)ms.Length).ToArray();
	}

	/// <summary>Inflates an array packed by <see cref="Pack{T}"/>; <paramref name="count"/> &lt; 0: whatever length it has.</summary>
	private static T[] Unpack<T>(byte[] packed, int count) where T : unmanaged
	{
		if (packed == null || packed.Length == 0) {
			if (count > 0) throw new InvalidDataException("Missing packed NoitaTileData array.");
			return Array.Empty<T>();
		}
		int size = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
		using var input = new MemoryStream(packed, writable: false);
		using var z = new DeflateStream(input, CompressionMode.Decompress);
		if (count >= 0) {
			var result = new T[count];
			Span<byte> dest = System.Runtime.InteropServices.MemoryMarshal.AsBytes(result.AsSpan());
			int offset = 0, read;
			while (offset < dest.Length && (read = z.Read(dest[offset..])) > 0)
				offset += read;
			if (offset != dest.Length)
				throw new InvalidDataException($"Truncated NoitaTileData array ({offset}/{dest.Length} bytes).");
			return result;
		}
		var ms = t_packStream ??= new MemoryStream(16384);
		ms.SetLength(0);
		z.CopyTo(ms);
		int len = (int)ms.Length / size;
		var dynamicResult = new T[len];
		ms.GetBuffer().AsSpan(0, len * size).CopyTo(System.Runtime.InteropServices.MemoryMarshal.AsBytes(dynamicResult.AsSpan()));
		return dynamicResult;
	}
}
