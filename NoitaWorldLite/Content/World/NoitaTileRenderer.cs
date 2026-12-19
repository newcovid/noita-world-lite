using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.World;

/// <summary>
/// Draws Noita tiles and backdrop walls. Per 64×64-tile chunk of <see cref="NoitaTileData"/> one texture of
/// Noita pixels (material texture at world position, or the painted colour; uncovered pixels clear; Noita's edge decals
/// painted from the ground as it was made, <see cref="EdgeDecals"/>), rebuilt when the chunk changes. Each tile then draws its native pixels
/// at WorldScale with Terraria's light, in the normal tile pass. Backdrop walls the same way, from a texture per chunk of the
/// biomes' backgrounds meeting with Noita's own edges and the pixel scenes' background images over them
/// (<see cref="NoitaTileData.SceneBackdrops"/>).
/// </summary>
public sealed class NoitaTileRenderer : ModSystem
{
	private sealed class ChunkTex
	{
		public Texture2D Tex;
		public int Version = -1, StainVersion;
		public uint LastUsed, Built;
	}

	private static readonly Dictionary<NoitaTileData.Chunk, ChunkTex> Textures = new();
	private static readonly Dictionary<string, string> BackdropFile = new();
	private const int TextureSide = NoitaTileData.Size * WorldScale.NoitaPixelsPerTile;
	private static uint[] _pixels;
	private static uint _frame;
	private static int _epoch;
	internal static int Epoch => _epoch;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load() => Rendering.NativeTerrainBacking.Install(base.Mod);

	public override void OnWorldUnload() => Clear();

	public override void Unload()
	{
		Rendering.NativeTerrainBacking.Uninstall();
		Clear();
	}

	/// <summary>
	/// Detach this world's textures immediately. Dispose the captured textures on the graphics thread.
	/// </summary>
	private static void Clear()
	{
		_epoch++;
		EdgeRules.Forget();
		_probes.Clear();
		var old = new List<Texture2D>(Textures.Count + BackdropChunks.Count);
		foreach (ChunkTex t in Textures.Values)
			old.Add(t.Tex);
		Textures.Clear();
		foreach (BackdropChunk b in BackdropChunks.Values)
			old.Add(b.Tex);
		BackdropChunks.Clear();
		Main.QueueMainThreadAction(() => old.ForEach(x => x?.Dispose()));
		BackdropLight.Clear();
		_ambient = Array.Empty<Vector3>();
		_styles = Array.Empty<BackdropStyle>();
	}

	internal static void InvalidateBiomes()
	{
		if (Main.dedServ) return;
		Clear();
	}
	internal static void Forget(NoitaTileData.Chunk chunk)
	{
		if (Textures.Remove(chunk, out var ground)) Main.QueueMainThreadAction(() => ground.Tex?.Dispose());
		long key = Key(chunk.CX, chunk.CY);
		if (BackdropChunks.Remove(key, out var background)) Main.QueueMainThreadAction(() => background.Tex?.Dispose());
		BackdropLight.TryRemove(key, out _);
	}

	internal static void Invalidate(int x, int y, int width, int height)
	{
		if (Main.dedServ) return;
		const int margin = BackdropComposer.Margin;
		for (int cy = (y - margin) >> NoitaTileData.Bits; cy <= (y + height - 1 + margin) >> NoitaTileData.Bits; cy++)
			for (int cx = (x - margin) >> NoitaTileData.Bits; cx <= (x + width - 1 + margin) >> NoitaTileData.Bits; cx++) {
				long key = Key(cx, cy);
				if (BackdropChunks.TryGetValue(key, out var b)) { b.Grid = null; b.Version++; }
				BackdropLight.TryRemove(key, out _);
			}
	}

	public override void PostUpdateEverything()
	{
		UpdateAmbient();
		if (++_frame % 30 == 0)
			RefreshBackdrops();
		if (_frame % 300 != 0)
			return;
		List<NoitaTileData.Chunk> stale = null;
		foreach (var (c, t) in Textures)
			if (_frame - t.LastUsed > 1200)
				(stale ??= new()).Add(c);
		foreach (NoitaTileData.Chunk c in stale ?? new()) {
			Textures[c].Tex?.Dispose();
			Textures.Remove(c);
		}
		List<long> gone = null;
		foreach (var (key, b) in BackdropChunks)
			if (_frame - b.LastUsed > 1200)
				(gone ??= new()).Add(key);
		foreach (long key in gone ?? new()) {
			BackdropChunks[key].Tex?.Dispose();
			BackdropChunks.Remove(key);
			BackdropLight.TryRemove(key, out _);
		}
	}

	private static Vector2 Zero => Main.drawToScreen ? Vector2.Zero : new Vector2(Main.offScreenRange, Main.offScreenRange);

	private static readonly FieldInfo BatchSamplerField = typeof(SpriteBatch).GetField("samplerState", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly Func<SpriteBatch, SamplerState> BatchSampler = BatchSamplerGetter();
	private static readonly Action<SpriteBatch, SamplerState> SetBatchSampler = BatchSamplerSetter();

	/// <summary>
	/// Terraria draws walls and tiles into their render targets in a batch that samples linearly: its own textures are
	/// drawn there at their size, where that makes no difference, but Noita's are drawn <see cref="WorldScale.WorldPixelsPerNoitaPixel"/>
	/// times theirs, and linear sampling would blur each Noita pixel into its neighbours. Once a Noita texture is in the
	/// batch it samples by point, so Noita's pixels stay as sharp as Noita draws them. (Drawn straight to the screen,
	/// Terraria samples everything linearly and the batch is left so.)
	/// </summary>
	private static void SharpPixels(SpriteBatch sb)
	{
		if (!Main.drawToScreen && SetBatchSampler != null && BatchSampler(sb) != SamplerState.PointClamp)
			SetBatchSampler(sb, SamplerState.PointClamp);
	}

	private static Func<SpriteBatch, SamplerState> BatchSamplerGetter()
	{
		if (BatchSamplerField == null)
			return null;
		ParameterExpression batch = Expression.Parameter(typeof(SpriteBatch));
		return Expression.Lambda<Func<SpriteBatch, SamplerState>>(Expression.Field(batch, BatchSamplerField), batch).Compile();
	}

	private static Action<SpriteBatch, SamplerState> BatchSamplerSetter()
	{
		if (BatchSamplerField == null)
			return null;
		ParameterExpression batch = Expression.Parameter(typeof(SpriteBatch)), sampler = Expression.Parameter(typeof(SamplerState));
		return Expression.Lambda<Action<SpriteBatch, SamplerState>>(Expression.Assign(Expression.Field(batch, BatchSamplerField), sampler), batch, sampler).Compile();
	}

	public static void DrawTile(int i, int j, SpriteBatch sb)
	{
		NoitaTileData.Chunk c = NoitaTileData.GetChunk(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits);
		int localX = i & NoitaTileData.ChunkMask, localY = j & NoitaTileData.ChunkMask;
		Vector2 at = new Vector2(i * 16, j * 16) - Main.screenPosition + Zero;
		Color light = Lighting.GetColor(i, j);
		if (c == null || c.Mat[(localY << NoitaTileData.Bits) | localX] == 0) {
			// A host tile can arrive before its material. Use a full stone frame from the installed atlas until then.
			Main.instance.LoadTiles(TileID.Stone);
			sb.Draw(Terraria.GameContent.TextureAssets.Tile[TileID.Stone].Value, at, new Rectangle(18, 18, 16, 16), light);
			return;
		}
		Texture2D tex = TextureOf(c);
		var src = new Rectangle(localX * WorldScale.NoitaPixelsPerTile, localY * WorldScale.NoitaPixelsPerTile, WorldScale.NoitaPixelsPerTile, WorldScale.NoitaPixelsPerTile);
		SharpPixels(sb);
		sb.Draw(tex, at, src, light, 0f, Vector2.Zero, WorldScale.WorldPixelsPerNoitaPixel, SpriteEffects.None, 0f);
	}

	internal static void DrawMask(int i, int j, ulong mask, SpriteBatch batch)
	{
		var chunk = NoitaTileData.GetChunk(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits);
		if (chunk == null || mask == 0) return;
		Texture2D tex = TextureOf(chunk);
		const int side = WorldScale.NoitaPixelsPerTile, scale = WorldScale.WorldPixelsPerNoitaPixel;
		int sourceX = (i & NoitaTileData.ChunkMask) * side, sourceY = (j & NoitaTileData.ChunkMask) * side;
		Vector2 at = new Vector2(i * 16, j * 16) - Main.screenPosition + Zero;
		Color light = Lighting.GetColor(i, j);
		SharpPixels(batch);
		for (int y = 0; y < side; y++) {
			int row = (int)(mask >> (y * side) & WorldScale.TileRowMask);
			for (int x = 0; x < side;) {
				if ((row >> x & 1) == 0) { x++; continue; }
				int left = x++;
				while (x < side && (row >> x & 1) != 0) x++;
				batch.Draw(tex, at + new Vector2(left * scale, y * scale),
					new Rectangle(sourceX + left, sourceY + y, x - left, 1), light, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
			}
		}
	}

	private static Texture2D TextureOf(NoitaTileData.Chunk c)
	{
		if (!Textures.TryGetValue(c, out ChunkTex t))
			Textures[c] = t = new ChunkTex();
		t.LastUsed = _frame;
		// a stain alone rebuilds it at most every StainEvery frames (water running over the ground restains it every frame)
		if (t.Version != c.Version || t.Tex == null || t.StainVersion != c.StainVersion && _frame - t.Built >= StainEvery) {
			t.Version = c.Version;
			t.StainVersion = c.StainVersion;
			t.Built = _frame;
			Build(c);
			// a fresh texture each time: the old one may already be queued in this sprite batch
			var tex = new Texture2D(Main.graphics.GraphicsDevice, TextureSide, TextureSide);
			tex.SetData(_pixels);
			Texture2D old = t.Tex;
			t.Tex = tex;
			if (old != null)
				Main.QueueMainThreadAction(old.Dispose);
		}
		return t.Tex;
	}

	/// <summary>Frames between rebuilds of a chunk whose stains alone changed.</summary>
	private const int StainEvery = 10;

	private static void Build(NoitaTileData.Chunk c)
	{
		Compose(c, _pixels ??= new uint[TextureSide * TextureSide]);
		// Compose and the terrain records use straight RGBA; the host tile batch uses premultiplied alpha.
		for (int i = 0; i < _pixels.Length; i++)
			_pixels[i] = MatterPixelColors.Premultiply(_pixels[i]);
	}

	/// <summary>Seeds the decals' random streams: the same in every world and on every client, as the ground's are.</summary>
	private const uint DecalSeed = 0x0E06E5;

	private static readonly TileEdgeRules EdgeRules = new();
	private static ushort[] _now, _made;

	/// <summary>
	/// A chunk's pixels before light: each covered Noita pixel its painted colour or its material's texture at the pixel,
	/// then Noita's edge decals (<see cref="EdgeDecals"/>), from the ground round it as it was made (bites since leave bare
	/// edges, as in Noita, which paints them once when an area is made).
	/// </summary>
	private static void Compose(NoitaTileData.Chunk c, uint[] into)
	{
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		ComposeInto(c, into);
		lock (_composeMs) {
			if (_composeMs.Count >= 4096)
				_composeMs.RemoveAt(0);
			_composeMs.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
		}
	}

	private static readonly List<double> _composeMs = new();

	/// <summary>How long the last chunks took to compose (tests): how many, the median and the most, in ms.</summary>
	internal static (int chunks, double median, double max) ComposeTimes()
	{
		lock (_composeMs) {
			if (_composeMs.Count == 0)
				return (0, 0, 0);
			var sorted = new List<double>(_composeMs);
			sorted.Sort();
			return (sorted.Count, sorted[sorted.Count / 2], sorted[^1]);
		}
	}

	/// <summary>The biome skips Noita's edge decals (its topology's skip_edge_textures).</summary>
	internal static bool SkipsEdges(string biomeFile) => TileEdgeRules.SkipsEdges(biomeFile);

	private static void ComposeInto(NoitaTileData.Chunk c, uint[] into)
	{
		Array.Clear(into);
		_now ??= new ushort[TextureSide * TextureSide];
		Array.Clear(_now);
		int wx0 = c.CX * TextureSide, wy0 = c.CY * TextureSide; // Noita px of the chunk's corner
		NoitaMap.TexturePhase phase = NoitaMap.Phase;
		bool decals = false, bodies = false;
		for (int k = 0; k < NoitaTileData.Area; k++) {
			ushort m = c.Mat[k];
			if (m == 0)
				continue;
			int tx = k & NoitaTileData.ChunkMask, ty = k >> NoitaTileData.Bits;
			ulong px = c.Px[k];
			uint[] visual = c.Visual != null && c.Visual.TryGetValue(k, out uint[] v) ? v : null;
			uint[] stain = c.Stain != null && c.Stain.TryGetValue(k, out uint[] st) ? st : null;
			PngImage img = MatterRenderer.MaterialImage(m);
			uint plain = MatterSystem.Rules.Table.Color[m];
			decals |= EdgeRules.Graphics(m) != null;
			bodies |= BodyEdges(m) != null;
			for (int b = 0; b < WorldScale.TileArea; b++) {
				if ((px >> b & 1) == 0)
					continue;
				int lx = b & WorldScale.TileMask, ly = b >> WorldScale.TileBits, x = tx * WorldScale.NoitaPixelsPerTile + lx, y = ty * WorldScale.NoitaPixelsPerTile + ly;
				// a stained pixel shows its stain; edge decals land only on the unstained ones
				if (stain != null && stain[b] != 0) {
					into[y * TextureSide + x] = stain[b];
					continue;
				}
				// a pixel scene's own colours take no decals (the world tree's edges in Noita are as painted)
				if (visual != null && visual[b] >> 24 != 0) {
					into[y * TextureSide + x] = visual[b];
					continue;
				}
				if (img is { Width: > 0 }) {
					var (sx, sy) = phase.Point(wx0 + x, wy0 + y);
					into[y * TextureSide + x] = img.GetPixel(Mod(sx, img.Width), Mod(sy, img.Height));
				}
				else
					into[y * TextureSide + x] = plain;
				_now[y * TextureSide + x] = m;
			}
		}
		// decals land only on their own material: none of this chunk's has any, none land here
		if (decals) {
			FillMade(wx0, wy0);
			EdgeDecals.Paint(EdgeRules, wx0, wy0, TextureSide, TextureSide, _made, _now, into, DecalSeed);
		}
		if (bodies)
			PaintBodyEdges(c, wx0, wy0, into);
	}

	private static uint[][] _bodyEdges;
	private static bool[] _bodyEdgesRead;

	/// <summary>A rigid-body material's pixel_* colours (<see cref="BodyEdgeColours"/>), or null.</summary>
	internal static uint[] BodyEdges(ushort m)
	{
		if (MatterSystem.Rules is not { } rules || m >= rules.Defs.Count || !rules.IsBox2D[m])
			return null;
		if (_bodyEdgesRead == null || _bodyEdgesRead.Length != rules.Defs.Count) {
			_bodyEdgesRead = new bool[rules.Defs.Count];
			_bodyEdges = new uint[rules.Defs.Count][];
		}
		if (!_bodyEdgesRead[m]) {
			_bodyEdges[m] = BodyEdgeColours.Parse(rules.Defs[m]?.Graphics);
			_bodyEdgesRead[m] = true;
		}
		return _bodyEdges[m];
	}

	/// <summary>
	/// Noita builds a body from the rigid-body pixels a generated area holds, and its cells take their material's pixel_*
	/// colour by the side neighbours of the same body (<see cref="BodyEdgeColours"/>): here the Noita pixels of rigid-body
	/// materials now, so a mined edge takes its colour as a body's cut edge does. Pixels a scene colours keep their own.
	/// </summary>
	private static void PaintBodyEdges(NoitaTileData.Chunk c, int wx0, int wy0, uint[] into)
	{
		for (int k = 0; k < NoitaTileData.Area; k++) {
			if (BodyEdges(c.Mat[k]) is not { } colours)
				continue;
			int tx = k & NoitaTileData.ChunkMask, ty = k >> NoitaTileData.Bits;
			ulong px = c.Px[k];
			uint[] visual = c.Visual != null && c.Visual.TryGetValue(k, out uint[] v) ? v : null;
			for (int b = 0; b < WorldScale.TileArea; b++) {
				if ((px >> b & 1) == 0 || visual != null && visual[b] >> 24 != 0)
					continue;
				int x = tx * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask), y = ty * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
				int wx = wx0 + x, wy = wy0 + y, i = y * TextureSide + x;
				into[i] = BodyEdgeColours.Colour(colours, BodyEdgeColours.Index(BodyCell(wx, wy - 1), BodyCell(wx - 1, wy), BodyCell(wx + 1, wy), BodyCell(wx, wy + 1)), into[i]);
			}
		}
	}

	/// <summary>A Noita pixel of a rigid-body material at Noita world pixel (x, y): a cell of the body a neighbour is in.</summary>
	internal static bool BodyCell(int x, int y)
	{
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (NoitaTileData.GetChunk(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits) is not { } c)
			return false;
		int k = (j & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (i & NoitaTileData.ChunkMask);
		ushort m = c.Mat[k];
		return m != 0 && (c.Px[k] >> ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)) & 1) != 0 &&
			MatterSystem.Rules is { } rules && m < rules.IsBox2D.Length && rules.IsBox2D[m];
	}

	/// <summary>
	/// The ground round a chunk's window as it was made, per Noita pixel (<see cref="EdgeDecals.Margin"/> round it): Noita
	/// tiles by the pixels they covered then (<see cref="NoitaTileData.MadePixels"/>; mined ones still count), other solid
	/// tiles as Terraria ground (static ground to Noita's edges: no decal between them), the rest open.
	/// </summary>
	private static void FillMade(int wx0, int wy0)
	{
		const int m = EdgeDecals.Margin, side = TextureSide + 2 * m;
		_made ??= new ushort[side * side];
		Array.Clear(_made);
		int gx = wx0 - m, gy = wy0 - m;
		NoitaTileData.Chunk last = null;
		for (int j = gy >> WorldScale.TileBits; j <= (gy + side - 1) >> WorldScale.TileBits; j++)
			for (int i = gx >> WorldScale.TileBits; i <= (gx + side - 1) >> WorldScale.TileBits; i++) {
				if (last == null || last.CX != i >> NoitaTileData.Bits || last.CY != j >> NoitaTileData.Bits)
					last = NoitaTileData.GetChunk(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits);
				int k = (j & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (i & NoitaTileData.ChunkMask);
				ushort mat;
				ulong px;
				if (last != null && last.Mat[k] != 0) {
					mat = last.Mat[k];
					px = NoitaTileData.MadePixels(last, k);
				}
				else if (WorldGen.InWorld(i, j) && Main.tile[i, j] is { HasTile: true } t && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) {
					mat = TileEdgeRules.TerrariaGround;
					px = WorldScale.FullTileMask;
				}
				else
					continue;
				for (int b = 0; b < WorldScale.TileArea; b++) {
					if ((px >> b & 1) == 0)
						continue;
					int x = (i << WorldScale.TileBits) + (b & WorldScale.TileMask) - gx, y = (j << WorldScale.TileBits) + (b >> WorldScale.TileBits) - gy;
					if ((uint)x < side && (uint)y < side)
						_made[y * side + x] = mat;
				}
			}
	}

	/// <summary>
	/// Noita's rules for the decals on its tiles: materials.xml, the decal images, the biomes' skip_edge_textures; a pixel
	/// scene's own colours take none.
	/// </summary>
	private sealed class TileEdgeRules : IEdgeRules
	{
		/// <summary>A solid tile of Terraria's (or another mod's) in the ground round a Noita tile.</summary>
		public const ushort TerrariaGround = ushort.MaxValue;

		private EdgeGraphic[][] _graphics;
		private bool[] _read;
		private int[] _type;
		private readonly Dictionary<string, PngImage> _images = new();
		private bool[] _skip = Array.Empty<bool>();

		public (int x, int y) TexturePoint(int x, int y) => NoitaMap.Phase.Point(x, y);

		public EdgeGraphic[] Graphics(ushort material)
		{
			if (material == TerrariaGround || MatterSystem.Rules is not { } rules || material >= rules.Defs.Count)
				return null;
			if (_read == null || _read.Length != rules.Defs.Count) {
				_read = new bool[rules.Defs.Count];
				_graphics = new EdgeGraphic[rules.Defs.Count][];
			}
			if (!_read[material]) {
				_graphics[material] = EdgeGraphic.Parse(rules.Defs[material].Graphics);
				_read[material] = true;
			}
			return _graphics[material];
		}

		public int TypeOf(ushort material)
		{
			if (material == TerrariaGround || MatterSystem.Rules is not { } rules || material >= rules.Defs.Count)
				return Type("liquid", false, true);
			if (_type == null || _type.Length != rules.Defs.Count) {
				_type = new int[rules.Defs.Count];
				for (int n = 0; n < _type.Length; n++) {
					// a merged duplicate leaves its number without a definition
					MaterialDef d = rules.Defs[n];
					_type[n] = d == null ? Type("liquid", false, true) : Type(d.S("cell_type", "liquid"), d.B("liquid_sand"), d.B("liquid_static"));
				}
			}
			return _type[material];
		}

		/// <summary>Noita's "same type": the cell type, sand or not, static or not.</summary>
		private static int Type(string cellType, bool sand, bool isStatic) =>
			(cellType switch { "gas" => 1, "fire" => 2, "solid" => 3, _ => 0 }) * 4 + (sand ? 2 : 0) + (isStatic ? 1 : 0);

		public PngImage Image(EdgeImage image)
		{
			if (!_images.TryGetValue(image.File, out PngImage p))
				_images[image.File] = p = NoitaRuntime.Image(image.File);
			return p;
		}

		public bool Allowed(int x, int y)
		{
			// a pixel scene's own colours take no decals
			if (NoitaTileData.VisualAt(x >> WorldScale.TileBits, y >> WorldScale.TileBits) is { } visual &&
				visual[(y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask)] >> 24 != 0)
				return false;
			byte biome = NoitaTileData.BiomeAt(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
			if (biome >= _skip.Length) {
				var skip = new bool[NoitaTileData.Biomes.Count];
				for (int n = 0; n < skip.Length; n++)
					skip[n] = n < _skip.Length ? _skip[n] : SkipsEdges(NoitaTileData.Biomes[n]);
				_skip = skip;
			}
			return biome >= _skip.Length || !_skip[biome];
		}

		/// <summary>The biome's topology says skip_edge_textures.</summary>
		public static bool SkipsEdges(string biomeFile)
		{
			try {
				return !string.IsNullOrEmpty(biomeFile) && NoitaRuntime.Vfs.Exists(biomeFile) &&
					BiomeDef.Parse(biomeFile, NoitaRuntime.Vfs.ReadText(biomeFile)).TopologyAttrs.TryGetValue("skip_edge_textures", out string v) && v is "1" or "true";
			}
			catch (Exception) {
				return false;
			}
		}

		/// <summary>The world's biome list is the world's own.</summary>
		public void Forget() => _skip = Array.Empty<bool>();
	}

	/// <summary>Chunks composed for <see cref="PixelColor"/>, with the version they were composed at.</summary>
	private static readonly Dictionary<NoitaTileData.Chunk, (long version, uint[] pixels)> _probes = new();

	/// <summary>
	/// The straight RGBA of a Noita tile at cell (x, y), before GPU premultiplication and light (tests); null where
	/// no Noita tile covers that cell.
	/// </summary>
	internal static uint? PixelColor(int x, int y)
	{
		int i = x >> WorldScale.TileBits, j = y >> WorldScale.TileBits;
		if (NoitaTileData.GetChunk(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits) is not { } c)
			return null;
		int k = (j & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (i & NoitaTileData.ChunkMask), b = (y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask);
		if (c.Mat[k] == 0 || (c.Px[k] >> b & 1) == 0)
			return null;
		long version = (long)c.Version << 32 | (uint)c.StainVersion;
		if (!_probes.TryGetValue(c, out var probe) || probe.version != version) {
			if (_probes.Count >= 16)
				_probes.Clear();
			Compose(c, probe.pixels ??= new uint[TextureSide * TextureSide]);
			_probes[c] = probe = (version, probe.pixels);
		}
		int lx = (i & NoitaTileData.ChunkMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask), ly = (j & NoitaTileData.ChunkMask) * WorldScale.NoitaPixelsPerTile + (y & WorldScale.TileMask);
		return probe.pixels[ly * TextureSide + lx];
	}

	private static new int Mod(int a, int n) => (a % n + n) % n;

	// ---- backdrop walls -----------------------------------------------------------------------------------------

	/// <summary>
	/// A chunk's Noita background composed with Noita's own seams (<see cref="BackdropComposer"/>),
	/// from the backdrop walls in and round it. Composed again when those change, on a worker thread: chunks
	/// near the screen are checked every half second, so a chunk is ready before it comes into view.
	/// </summary>
	private sealed class BackdropChunk
	{
		public int[] Grid;
		/// <summary>Counts the grid's changes; the texture and a pending composition are of a version.</summary>
		public int Version, TexVersion = -1, PendingVersion, PendingEpoch;
		public Texture2D Tex;
		public Task<uint[]> Pending;
		public uint LastUsed;
	}

	private static readonly Dictionary<long, BackdropChunk> BackdropChunks = new();

	/// <summary>Per chunk, the light of Noita's open space per tile; written on the main thread, read by the lighting threads.</summary>
	private static readonly ConcurrentDictionary<long, Vector3[]> BackdropLight = new();

	private static BackdropStyle[] _styles = Array.Empty<BackdropStyle>();

	private static long Key(int cx, int cy) => (long)cx << 32 | (uint)cy;

	public static void DrawWall(int i, int j, SpriteBatch sb, bool unlit = false)
	{
		Vector2 at = new Vector2(i * 16, j * 16) - Main.screenPosition + Zero;
		Color light = unlit ? Color.White : Lighting.GetColor(i, j);
		Texture2D tex = NoitaRuntime.Available ? BackdropTexture(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits) : null;
		if (tex == null) {
			sb.Draw(Terraria.GameContent.TextureAssets.MagicPixel.Value, at, new Rectangle(0, 0, 1, 1), new Color(28, 26, 30).MultiplyRGB(light),
				0f, Vector2.Zero, new Vector2(16, 16), SpriteEffects.None, 0f);
			return;
		}
		var src = new Rectangle((i & NoitaTileData.ChunkMask) * WorldScale.NoitaPixelsPerTile, (j & NoitaTileData.ChunkMask) * WorldScale.NoitaPixelsPerTile, WorldScale.NoitaPixelsPerTile, WorldScale.NoitaPixelsPerTile);
		SharpPixels(sb);
		sb.Draw(tex, at, src, light, 0f, Vector2.Zero, WorldScale.WorldPixelsPerNoitaPixel, SpriteEffects.None, 0f);
	}

	private static BackdropChunk ChunkOf(int cx, int cy)
	{
		long key = Key(cx, cy);
		if (!BackdropChunks.TryGetValue(key, out BackdropChunk b)) {
			BackdropChunks[key] = b = new BackdropChunk();
			Refresh(cx, cy, b);
		}
		b.LastUsed = _frame;
		return b;
	}

	private static Texture2D BackdropTexture(int cx, int cy)
	{
		BackdropChunk b = ChunkOf(cx, cy);
		if (b.Grid == null)
			Refresh(cx, cy, b);
		// never drawn yet (a world just entered, a teleport): wait for it rather than show a flat colour
		Compose(cx, cy, b, wait: b.Tex == null);
		return b.Tex;
	}

	/// <summary>
	/// Main thread: takes in a finished composition, and starts one on a worker when the texture is behind the walls
	/// (until it's done, the old texture is drawn).
	/// </summary>
	private static void Compose(int cx, int cy, BackdropChunk b, bool wait)
	{
		if (b.Pending == null && b.TexVersion != b.Version && b.Grid != null) {
			int[] grid = b.Grid;
			IReadOnlyList<BackdropStyle> styles = BackdropStyles();
			int x0 = cx * NoitaTileData.Size, y0 = cy * NoitaTileData.Size;
			NoitaMap.TexturePhase phase = NoitaMap.Phase;
			var scenes = BackdropImages(x0, y0, NoitaTileData.Size, NoitaTileData.Size);
			b.PendingVersion = b.Version;
			b.PendingEpoch = _epoch;
			b.Pending = Task.Run(() => {
				var px = new uint[TextureSide * TextureSide];
				BackdropComposer.Compose(grid, x0, y0, NoitaTileData.Size, NoitaTileData.Size, styles, px, phase.Point);
				SceneBackdrop.Overlay(grid, x0, y0, NoitaTileData.Size, NoitaTileData.Size, scenes, px);
				return px;
			});
		}
		if (b.Pending == null || !b.Pending.IsCompleted && !wait)
			return;
		Task<uint[]> done = b.Pending;
		b.Pending = null;
		try {
			done.Wait();
		}
		catch (AggregateException e) {
			NoitaWorldMod.Instance.Logger.Warn($"Noita backdrop of chunk ({cx},{cy}) not composed: {e.InnerException?.Message}");
			b.TexVersion = b.PendingVersion;
			return;
		}
		if (b.PendingEpoch != _epoch || b.PendingVersion != b.Version) return;
		// a fresh texture each time: the old one may already be queued in this sprite batch
		var tex = new Texture2D(Main.graphics.GraphicsDevice, TextureSide, TextureSide);
		tex.SetData(done.Result);
		Texture2D old = b.Tex;
		b.Tex = tex;
		b.TexVersion = b.PendingVersion;
		if (old != null)
			Main.QueueMainThreadAction(old.Dispose);
	}

	internal static List<(SceneBackdrop, PngImage)> BackdropImages(int x, int y, int width, int height)
	{
		const int n = WorldScale.NoitaPixelsPerTile;
		var result = new List<(SceneBackdrop, PngImage)>();
		foreach (SceneBackdrop scene in NoitaTileData.SceneBackdropsIn(x, y, width, height))
			if (NoitaRuntime.Image(scene.File) is { } image && scene.X < (x + width) * n && scene.X + image.Width > x * n &&
				scene.Y < (y + height) * n && scene.Y + image.Height > y * n)
				result.Add((scene, image));
		return result;
	}

	/// <summary>Main thread: the chunk's grid again; when the walls changed, its light now and its texture when next drawn.</summary>
	private static void Refresh(int cx, int cy, BackdropChunk b)
	{
		int[] g = BackdropGrid(cx, cy);
		if (b.Grid != null && g.AsSpan().SequenceEqual(b.Grid))
			return;
		b.Grid = g;
		b.Version++;
		BackdropLight[Key(cx, cy)] = LightOf(g);
	}

	/// <summary>The chunks round the screen (Terraria lights a bit beyond it).</summary>
	private static void RefreshBackdrops()
	{
		if (Main.gameMenu || !NoitaRuntime.Available)
			return;
		const int span = NoitaTileData.Size * 16;
		int cx0 = (int)(Main.screenPosition.X / span) - 1, cx1 = (int)((Main.screenPosition.X + Main.screenWidth) / span) + 1;
		int cy0 = (int)(Main.screenPosition.Y / span) - 1, cy1 = (int)((Main.screenPosition.Y + Main.screenHeight) / span) + 1;
		for (int cy = cy0; cy <= cy1; cy++)
			for (int cx = cx0; cx <= cx1; cx++) {
				if (NoitaTileData.GetChunk(cx, cy) == null)
					continue;
				if (BackdropChunks.TryGetValue(Key(cx, cy), out BackdropChunk b))
					Refresh(cx, cy, b);
				else
					b = ChunkOf(cx, cy);
				Compose(cx, cy, b, wait: false);
			}
	}

	private static int[] BackdropGrid(int cx, int cy) => BackdropGrid(cx * NoitaTileData.Size, cy * NoitaTileData.Size, NoitaTileData.Size, NoitaTileData.Size);

	/// <summary>
	/// Each tile's background over an area and <see cref="BackdropComposer.Margin"/> tiles round it, as
	/// <see cref="BackdropComposer.Compose"/> takes it: its Noita biome where the backdrop wall is,
	/// <see cref="SceneBackdrop.SceneOnly"/> where a scene's image alone is (<see cref="NoitaSceneWall"/>), else -1.
	/// </summary>
	public static int[] BackdropGrid(int x0, int y0, int w, int h)
	{
		const int m = BackdropComposer.Margin;
		int gw = w + 2 * m, gh = h + 2 * m;
		var g = new int[gw * gh];
		ushort wall = (ushort)ModContent.WallType<NoitaBackdropWall>(), scene = (ushort)ModContent.WallType<NoitaSceneWall>();
		for (int gy = 0; gy < gh; gy++)
			for (int gx = 0; gx < gw; gx++) {
				int x = x0 - m + gx, y = y0 - m + gy;
				ushort type = WorldGen.InWorld(x, y) ? Main.tile[x, y].WallType : (ushort)0;
				g[gy * gw + gx] = type == wall ? NoitaTileData.BiomeAt(x, y) : type == scene ? SceneBackdrop.SceneOnly : -1;
			}
		return g;
	}

	/// <summary>Tests: makes sure a chunk's background and light are known now (as drawing near it would).</summary>
	public static void KnowBackdrop(int cx, int cy) => Refresh(cx, cy, ChunkOf(cx, cy));

	/// <summary>The backgrounds of the world's Noita biomes, by biome index.</summary>
	public static IReadOnlyList<BackdropStyle> BackdropStyles()
	{
		int n = NoitaTileData.Biomes.Count;
		if (_styles.Length != n) {
			var s = new BackdropStyle[n];
			for (int k = 0; k < n; k++)
				s[k] = k < _styles.Length ? _styles[k] : StyleOf(NoitaTileData.Biomes[k]);
			_styles = s;
		}
		return _styles;
	}

	private static BackdropStyle StyleOf(string biomeFile)
	{
		BiomeDef def = null;
		try {
			if (!string.IsNullOrEmpty(biomeFile) && NoitaRuntime.Vfs.Exists(biomeFile))
				def = BiomeDef.Parse(biomeFile, NoitaRuntime.Vfs.ReadText(biomeFile));
		}
		catch (Exception) {
			def = null;
		}
		BackdropStyle style = BackdropStyle.For(def, NoitaRuntime.Image);
		return style;
	}

	/// <summary>
	/// The faint light of Noita's open space per tile of a chunk: the tone of the backgrounds in the 17×17 tiles round it
	/// (the grid's whole margin), as strong as their share there. It fades out across the band where Terraria's walls
	/// begin (the 5×5 share; 9×9 still rose by 35% within 4 tiles at a large world's straighter sides) and blends
	/// where two biomes meet, instead of changing at a tile line. A straight edge rises by 4/17 within 4 tiles.
	/// </summary>
	private static Vector3[] LightOf(int[] g)
	{
		const int m = BackdropComposer.Margin, s = NoitaTileData.Size, n = s + 2 * m, r = m, k = n + 1;
		// the tone summed over the grid: each tile's window is four lookups
		var sum = new Vector3[k * k];
		for (int y = 0; y < n; y++) {
			Vector3 row = Vector3.Zero;
			for (int x = 0; x < n; x++) {
				int v = g[y * n + x];
				if (v >= 0)
					row += AmbientOf((byte)v);
				sum[(y + 1) * k + x + 1] = sum[y * k + x + 1] + row;
			}
		}
		var light = new Vector3[s * s];
		const float area = (2 * r + 1) * (2 * r + 1);
		for (int ty = 0; ty < s; ty++)
			for (int tx = 0; tx < s; tx++) {
				if (g[(ty + m) * n + tx + m] < 0)
					continue;
				int x0 = tx + m - r, y0 = ty + m - r, x1 = tx + m + r + 1, y1 = ty + m + r + 1;
				light[ty * s + tx] = (sum[y1 * k + x1] - sum[y0 * k + x1] - sum[y1 * k + x0] + sum[y0 * k + x0]) / area;
			}
		return light;
	}

	/// <summary>The light of Noita's open space at a tile (any thread); false while its chunk isn't known yet.</summary>
	public static bool BackdropLightAt(int i, int j, out Vector3 light)
	{
		if (BackdropLight.TryGetValue(Key(i >> NoitaTileData.Bits, j >> NoitaTileData.Bits), out Vector3[] a)) {
			light = a[(j & NoitaTileData.ChunkMask) << NoitaTileData.Bits | (i & NoitaTileData.ChunkMask)];
			return true;
		}
		light = default;
		return false;
	}

	/// <summary>Per biome index; replaced whole on the main thread, read by Terraria's lighting threads.</summary>
	private static Vector3[] _ambient = Array.Empty<Vector3>();
	private static readonly Vector3 DefaultAmbient = new(0.16f, 0.15f, 0.17f);

	/// <summary>The faint light of a Noita biome's open space (any thread): its backdrop's colour at a dim, even level.</summary>
	public static Vector3 AmbientOf(byte biome)
	{
		Vector3[] table = _ambient;
		return biome < table.Length ? table[biome] : DefaultAmbient;
	}

	/// <summary>Main thread: (re)builds the ambient table when the world's biome list grew, and the chunks' light with it.</summary>
	private static void UpdateAmbient()
	{
		int n = NoitaTileData.Biomes.Count;
		if (_ambient.Length == n)
			return;
		var table = new Vector3[n];
		for (int k = 0; k < n; k++) {
			Vector3 v = DefaultAmbient;
			string file = BackgroundOf(NoitaTileData.Biomes[k]);
			if (file != null && NoitaRuntime.Image(file) is { Width: > 0 } img) {
				Vector3 sum = Vector3.Zero;
				int count = img.Width * img.Height;
				for (int q = 0; q < count; q++) {
					uint p = img.GetPixel(q % img.Width, q / img.Width);
					sum += new Vector3(p & 0xFF, p >> 8 & 0xFF, p >> 16 & 0xFF);
				}
				sum /= count * 255f;
				float max = Math.Max(0.01f, Math.Max(sum.X, Math.Max(sum.Y, sum.Z)));
				v = Vector3.Lerp(new Vector3(0.16f), sum / max * 0.2f, 0.5f);
			}
			table[k] = v;
		}
		_ambient = table;
		foreach (BackdropChunk b in BackdropChunks.Values)
			b.Grid = null;
	}

	public override void OnWorldLoad()
	{
		_ambient = Array.Empty<Vector3>();
		_styles = Array.Empty<BackdropStyle>();
	}

	private static string BackgroundOf(string biomeFile)
	{
		if (string.IsNullOrEmpty(biomeFile) || !NoitaRuntime.Available)
			return null;
		if (BackdropFile.TryGetValue(biomeFile, out string f))
			return f;
		f = null;
		try {
			string bg = BiomeDef.Parse(biomeFile, NoitaRuntime.Vfs.ReadText(biomeFile)).BackgroundImage;
			if (bg.StartsWith("data/", StringComparison.Ordinal) && NoitaRuntime.Vfs.Exists(bg))
				f = bg;
		}
		catch (Exception) {
			f = null;
		}
		return BackdropFile[biomeFile] = f ?? "data/weather_gfx/background_cave_02.png";
	}
}
