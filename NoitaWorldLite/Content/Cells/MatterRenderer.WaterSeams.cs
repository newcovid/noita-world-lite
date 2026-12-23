using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics;
using Terraria.ID;
using Terraria.ModLoader;
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector4 = Microsoft.Xna.Framework.Vector4;

namespace NoitaWorld.Content.Cells;

public sealed partial class MatterRenderer
{
	private const int SeamSide = WaterSeamCoverage.Side;
	private const int SeamGrid = WorldScale.NoitaPixelsPerTile;
	private const int SeamStep = WorldScale.WorldPixelsPerNoitaPixel;
	private const int MaxPooledSeamTextures = 256;
	private const int MaxPooledSeamTiles = 256;
	private static readonly HashSet<Point> SeamCandidates = new();
	private static readonly Dictionary<Point, SeamTile> Seams = new();
	private static readonly Stack<Texture2D> SeamTexturePool = new();
	private static readonly Stack<SeamTile> SeamTilePool = new();
	private static readonly Dictionary<Point, OpenCacheEntry> SeamOpenCache = new();
	private static readonly List<Point> VisibleSeams = new(), OldSeams = new(), OldOpenEntries = new();
	private static readonly Color[] SeamLitPixels = new Color[SeamSide * SeamSide];
	private static readonly Color[] SeamGlowPixels = new Color[SeamSide * SeamSide];
	private static readonly Color[] SeamEmissionPixels = new Color[SeamSide * SeamSide];
	private static readonly List<RestingLavaRun> SeamRestingLavaScratch = new();
	private static ChunkTex[] _seamChunkGrid;
	private static int _seamGridLeft, _seamGridTop, _seamGridWidth, _seamGridHeight;
	private static bool _hasSeamEmission, _hasSeamRestingLava;

	private readonly record struct RestingLavaRun(byte X, byte Y, byte Len, Color Color);

	private static readonly FieldInfo TileLoaderSpriteEffectsHook =
		typeof(TileLoader).GetField("HookSetSpriteEffects", BindingFlags.NonPublic | BindingFlags.Static);

	private sealed class OpenCacheEntry
	{
		public HostTileAlbedo Geometry;
		public Texture2D Texture;
		public int AnimFrame;
		public int AnimCounter;
		public ulong Center, Up, Left, Right, Down;
		public readonly ushort[] Open = new ushort[SeamSide];
		public bool AnyOpen;
		public int LastUsed;
	}

	private static bool CanUseSeamOpenCache() =>
		TileLoaderSpriteEffectsHook?.GetValue(null) is Array { Length: 0 };

	private sealed class SeamTile
	{
		public readonly ushort[] Rows = new ushort[SeamSide];
		public readonly ushort[] HostOwnedRows = new ushort[SeamSide];
		public readonly WaterSeamCoverage.LiquidSource[] Sources = new WaterSeamCoverage.LiquidSource[SeamSide * SeamSide];
		public NoitaMaterials Rules;
		public Texture2D LitTexture;
		public Texture2D GlowTexture;
		public Texture2D EmissionTexture;
		public List<RestingLavaRun> RestingLavaRuns;
		public int LastDrawn;

		public bool HasRestingLava => RestingLavaRuns is { Count: > 0 };

		public bool IsDisposed =>
			LitTexture is { IsDisposed: true } || GlowTexture is { IsDisposed: true } || EmissionTexture is { IsDisposed: true };

		public void ReleaseTextures()
		{
			ReleaseSeamTexture(ref LitTexture);
			ReleaseSeamTexture(ref GlowTexture);
			ReleaseSeamTexture(ref EmissionTexture);
		}

		public void CollectDisposables(List<IDisposable> old)
		{
			if (LitTexture != null) old.Add(LitTexture);
			if (GlowTexture != null) old.Add(GlowTexture);
			if (EmissionTexture != null) old.Add(EmissionTexture);
			LitTexture = GlowTexture = EmissionTexture = null;
		}
	}

	internal static int WaterSeamPixelsAt(int x, int y) =>
		Seams.TryGetValue(new(x, y), out var seam) && seam.LastDrawn == _frame ? Count(seam.Rows) : 0;

	internal static bool TryWaterSeamSourceAt(int x, int y, out WaterSeamCoverage.LiquidSource firstSource, out int pixels)
	{
		firstSource = default;
		pixels = 0;
		if (!Seams.TryGetValue(new(x, y), out var seam) || seam.LastDrawn != _frame)
			return false;
		pixels = Count(seam.Rows);
		if (pixels == 0)
			return false;
		for (int i = 0; i < seam.Sources.Length; i++) {
			if (!seam.Sources[i].IsEmpty) {
				firstSource = seam.Sources[i];
				return true;
			}
		}
		return false;
	}

	private static int Count(ReadOnlySpan<ushort> rows)
	{
		int total = 0;
		foreach (ushort row in rows) total += BitOperations.PopCount((uint)row);
		return total;
	}

	private static void NoteRealLiquid(ChunkTex chunk, int index, WaterSeamCoverage.LiquidSource source, byte height = 0)
	{
		if (source.IsEmpty) return;
		chunk.RealWater ??= new WaterSeamCoverage.TileWater[CellChunk.TileCount];
		chunk.RealLiquidSources ??= new WaterSeamCoverage.LiquidSource[CellChunk.Area];
		int x = index & CellChunk.Mask, y = index >> CellChunk.Bits;
		ushort bit = (ushort)(1 << ((y & WorldScale.TileMask) * SeamGrid + (x & WorldScale.TileMask)));
		ref var water = ref chunk.RealWater[CellChunk.BlockOf(x, y)];
		water = height == 0 ? water with { Full = (ushort)(water.Full | bit) } :
			water with { Surface = (ushort)(water.Surface | bit), SurfaceHeight = height };
		chunk.RealLiquidSources[index] = source;
	}

	private static ChunkTex SeamChunk(int cx, int cy)
	{
		if (cx < 0 || cy < 0) return null;
		int gx = cx - _seamGridLeft, gy = cy - _seamGridTop;
		if ((uint)gx < (uint)_seamGridWidth && (uint)gy < (uint)_seamGridHeight)
			return _seamChunkGrid[gy * _seamGridWidth + gx];
		return DrawnChunk(cx, cy);
	}

	private static ushort ReadRowMask(int x, int y, int worldRow, out ChunkTex chunk)
	{
		chunk = null;
		if (x < 0 || y < 0) return 0;
		ChunkTex c = SeamChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (c?.RealWater is not { } water || c.RealLiquidSources == null) return 0;
		var tile = water[(y & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (x & CellChunk.TileSideMask)];
		if (!tile.Any) return 0;
		ushort mask = tile.Row(worldRow);
		if (mask == 0) return 0;
		chunk = c;
		return mask;
	}

	private static void FillRowSources(ChunkTex chunk, int x, int y, int worldRow, ushort mask, Span<WaterSeamCoverage.LiquidSource> dst)
	{
		var cellSources = chunk.RealLiquidSources;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		int cellRow = ((by << WorldScale.TileBits) + worldRow / SeamStep) << CellChunk.Bits;
		int cellCol0 = bx << WorldScale.TileBits;
		for (int lx = 0; lx < SeamGrid; lx++) {
			int px0 = lx * SeamStep;
			if ((mask >> px0 & 1) == 0) continue;
			var src = cellSources[cellRow | (cellCol0 + lx)];
			dst[px0] = dst[px0 + 1] = dst[px0 + 2] = dst[px0 + 3] = src;
		}
	}

	private static ushort ReadSideMask(int x, int y, int worldCol, out ChunkTex chunk)
	{
		chunk = null;
		if (x < 0 || y < 0) return 0;
		ChunkTex c = SeamChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (c?.RealWater is not { } water || c.RealLiquidSources == null) return 0;
		var tile = water[(y & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (x & CellChunk.TileSideMask)];
		if (!tile.Any) return 0;
		ushort mask = tile.SidePixels(worldCol);
		if (mask == 0) return 0;
		chunk = c;
		return mask;
	}

	private static void FillSideSources(ChunkTex chunk, int x, int y, int worldCol, ushort mask, Span<WaterSeamCoverage.LiquidSource> dst)
	{
		var cellSources = chunk.RealLiquidSources;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		int cellCol = (bx << WorldScale.TileBits) + worldCol / SeamStep;
		int cellRow0 = by << WorldScale.TileBits;
		int bits = mask;
		while (bits != 0) {
			int wy = BitOperations.TrailingZeroCount((uint)bits);
			bits &= bits - 1;
			dst[wy] = cellSources[((cellRow0 + wy / SeamStep) << CellChunk.Bits) | cellCol];
		}
	}

	private static WaterSeamCoverage.TileWater ReadInsideMask(int x, int y, out ChunkTex chunk)
	{
		chunk = null;
		if (x < 0 || y < 0) return default;
		ChunkTex c = SeamChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (c?.RealWater is not { } water || c.RealLiquidSources == null) return default;
		var tile = water[(y & CellChunk.TileSideMask) * CellChunk.TilesPerSide + (x & CellChunk.TileSideMask)];
		if (!tile.Any) return default;
		chunk = c;
		return tile;
	}

	private static void FillInsideSources(ChunkTex chunk, int x, int y, WaterSeamCoverage.TileWater tile, Span<WaterSeamCoverage.LiquidSource> insideCells)
	{
		var cellSources = chunk.RealLiquidSources;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		int cellCol0 = bx << WorldScale.TileBits, cellRow0 = by << WorldScale.TileBits;
		int wetCells = tile.Full | tile.Surface;
		while (wetCells != 0) {
			int cell = BitOperations.TrailingZeroCount((uint)wetCells);
			wetCells &= wetCells - 1;
			insideCells[cell] = cellSources[((cellRow0 + (cell >> WorldScale.TileBits)) << CellChunk.Bits) | (cellCol0 + (cell & WorldScale.TileMask))];
		}
	}

	private static ulong PackTileKey(Tile t) =>
		(ulong)t.TileType |
		((ulong)(ushort)t.TileFrameX << 16) |
		((ulong)(ushort)t.TileFrameY << 32) |
		((ulong)(byte)t.BlockType << 48) |
		((ulong)(t.TileFrameNumber & 3) << 51) |
		(t.HasTile ? 1UL << 53 : 0) |
		(t.IsActuated ? 1UL << 54 : 0) |
		(t.IsTileInvisible ? 1UL << 55 : 0) |
		((ulong)t.TileColor << 56);

	private static Texture2D ResolveTileOpenTexture(Tile tile, ushort type, int x, int y)
	{
		if (type >= TextureAssets.Tile.Length || !TextureAssets.Tile[type].IsLoaded)
			return null;
		// Solid non-frameImportant vanilla tiles without paint always use TextureAssets.Tile[type].Value directly.
		return tile.TileColor == PaintID.None ? TextureAssets.Tile[type].Value : Main.instance.TilesRenderer.GetTileDrawTexture(tile, x, y);
	}

	private static bool ReadCachedOpenPixels(HostTileAlbedo geometry, Point at, int x, int y, Tile tile, Span<ushort> open,
		bool allowCache, out bool anyOpen)
	{
		anyOpen = false;
		if (x < 1 || y < 1 || x >= Main.tile.Width - 1 || y >= Main.tile.Height - 1)
			return false;
		ushort type = tile.TileType;
		// EchoBlock depends on TileDrawing._shouldShowInvisibleBlocks (Spectre Goggles); GlobalTile.SetSpriteEffects may depend on external state.
		if (!allowCache || type == TileID.EchoBlock) {
			SeamOpenCache.Remove(at);
			if (!geometry.ReadTileOpenPixels(x, y, tile, open))
				return false;
			int uncachedBits = 0;
			for (int r = 0; r < SeamSide; r++) uncachedBits |= open[r];
			anyOpen = uncachedBits != 0;
			return true;
		}
		int animFrame = Main.tileFrame[type];
		int animCounter = Main.tileFrameCounter[type];
		Texture2D tex = ResolveTileOpenTexture(tile, type, x, y);
		ulong center = PackTileKey(tile);
		// DrawBasicTile for solid non-platform vanilla tiles only reads the 4 cardinal neighbors.
		ulong up = PackTileKey(Main.tile[x, y - 1]);
		ulong left = PackTileKey(Main.tile[x - 1, y]);
		ulong right = PackTileKey(Main.tile[x + 1, y]);
		ulong down = PackTileKey(Main.tile[x, y + 1]);
		if (tex is { IsDisposed: false } && SeamOpenCache.TryGetValue(at, out var cached) &&
			ReferenceEquals(cached.Geometry, geometry) && ReferenceEquals(cached.Texture, tex) &&
			cached.AnimFrame == animFrame && cached.AnimCounter == animCounter && cached.Center == center &&
			cached.Up == up && cached.Left == left && cached.Right == right && cached.Down == down) {
			cached.LastUsed = _frame;
			anyOpen = cached.AnyOpen;
			if (anyOpen)
				cached.Open.CopyTo(open);
			return true;
		}
		if (!geometry.ReadTileOpenPixels(x, y, tile, open)) {
			SeamOpenCache.Remove(at);
			return false;
		}
		int bits = 0;
		for (int r = 0; r < SeamSide; r++) bits |= open[r];
		anyOpen = bits != 0;
		tex = ResolveTileOpenTexture(tile, type, x, y);
		if (tex is { IsDisposed: false }) {
			if (!SeamOpenCache.TryGetValue(at, out cached))
				SeamOpenCache[at] = cached = new OpenCacheEntry();
			cached.Geometry = geometry;
			cached.Texture = tex;
			cached.AnimFrame = animFrame;
			cached.AnimCounter = animCounter;
			cached.Center = center;
			cached.Up = up; cached.Left = left; cached.Right = right; cached.Down = down;
			open.CopyTo(cached.Open);
			cached.AnyOpen = anyOpen;
			cached.LastUsed = _frame;
		}
		return true;
	}

	private static void PrepareWaterSeams(Rectangle visible)
	{
		VisibleSeams.Clear();
		SeamCandidates.Clear();
		_hasSeamEmission = false;
		_hasSeamRestingLava = false;
		if (RuntimeTestHooks.SkipWaterSeams || ScenePostEffects.TerrainGeometry is not { } geometry ||
			MatterSystem.Rules is not { } rules) return;
		int minCx = Math.Max(0, visible.Left), minCy = Math.Max(0, visible.Top);
		int maxCx = visible.Right, maxCy = visible.Bottom;
		if (maxCx <= minCx || maxCy <= minCy) {
			PruneStaleSeams();
			return;
		}
		_seamGridLeft = Math.Max(0, minCx - 1);
		_seamGridTop = Math.Max(0, minCy - 1);
		_seamGridWidth = maxCx + 1 - _seamGridLeft;
		_seamGridHeight = maxCy + 1 - _seamGridTop;
		int gridArea = _seamGridWidth * _seamGridHeight;
		if (_seamChunkGrid == null || _seamChunkGrid.Length < gridArea)
			_seamChunkGrid = new ChunkTex[Math.Max(gridArea, 64)];
		for (int gy = 0; gy < _seamGridHeight; gy++) {
			int cy = _seamGridTop + gy;
			int rowOff = gy * _seamGridWidth;
			for (int gx = 0; gx < _seamGridWidth; gx++)
				_seamChunkGrid[rowOff + gx] = DrawnChunk(_seamGridLeft + gx, cy);
		}

		bool allowOpenCache = CanUseSeamOpenCache();
		try {
			for (int cy = minCy; cy < maxCy; cy++) {
				int rowOff = (cy - _seamGridTop) * _seamGridWidth;
				for (int cx = minCx; cx < maxCx; cx++) {
					if (_seamChunkGrid[rowOff + (cx - _seamGridLeft)]?.RealWater is not { } water) continue;
					int baseX = cx * CellChunk.TilesPerSide, baseY = cy * CellChunk.TilesPerSide;
					for (int block = 0; block < water.Length; block++) {
						WaterSeamCoverage.TileWater tw = water[block];
						if (!tw.Any) continue;
						int x = baseX + (block & CellChunk.TileSideMask);
						int y = baseY + (block >> CellChunk.TileSideBits);
						ushort full = tw.Full;
						ushort wet = tw.SurfaceHeight > 0 ? (ushort)(full | tw.Surface) : full;
						if (full != ushort.MaxValue)
							Consider(x, y);
						if ((wet & 0x1111) != 0)
							Consider(x - 1, y);
						if ((wet & 0x8888) != 0)
							Consider(x + 1, y);
						if ((full & 0x000F) != 0 || (tw.SurfaceHeight >= SeamStep && (tw.Surface & 0x000F) != 0))
							Consider(x, y - 1);
						if ((wet & 0xF000) != 0)
							Consider(x, y + 1);
					}
				}
			}
			Span<ushort> mask = stackalloc ushort[SeamSide], open = stackalloc ushort[SeamSide];
			Span<WaterSeamCoverage.LiquidSource> above = stackalloc WaterSeamCoverage.LiquidSource[SeamSide];
			Span<WaterSeamCoverage.LiquidSource> left = stackalloc WaterSeamCoverage.LiquidSource[SeamSide];
			Span<WaterSeamCoverage.LiquidSource> right = stackalloc WaterSeamCoverage.LiquidSource[SeamSide];
			Span<WaterSeamCoverage.LiquidSource> below = stackalloc WaterSeamCoverage.LiquidSource[SeamSide];
			Span<WaterSeamCoverage.LiquidSource> insideCells = stackalloc WaterSeamCoverage.LiquidSource[WorldScale.TileArea];
			Span<WaterSeamCoverage.LiquidSource> seamSources = stackalloc WaterSeamCoverage.LiquidSource[SeamSide * SeamSide];
			foreach (Point at in SeamCandidates) {
				int x = at.X, y = at.Y;
				Tile tile = Main.tile[x, y];
				if (GroundBites.TryGetBite(x, y, out _) || CrystallizedAppearance.Draws(x, y) ||
					TerrainPrediction.TryLocalChange(x, y, out _)) continue;
				ushort aboveMask = ReadRowMask(x, y - 1, SeamSide - 1, out ChunkTex aboveChunk);
				ushort leftMask = ReadSideMask(x - 1, y, SeamSide - 1, out ChunkTex leftChunk);
				ushort rightMask = ReadSideMask(x + 1, y, 0, out ChunkTex rightChunk);
				ushort belowMask = ReadRowMask(x, y + 1, 0, out ChunkTex belowChunk);
				var inside = ReadInsideMask(x, y, out ChunkTex insideChunk);
				if ((aboveMask | leftMask | rightMask | belowMask) == 0 && !inside.Any) continue;
				if (!ReadCachedOpenPixels(geometry, at, x, y, tile, open, allowOpenCache, out bool anyOpen) || !anyOpen) continue;
				if (aboveMask != 0) FillRowSources(aboveChunk, x, y - 1, SeamSide - 1, aboveMask, above);
				if (leftMask != 0) FillSideSources(leftChunk, x - 1, y, SeamSide - 1, leftMask, left);
				if (rightMask != 0) FillSideSources(rightChunk, x + 1, y, 0, rightMask, right);
				if (belowMask != 0) FillRowSources(belowChunk, x, y + 1, 0, belowMask, below);
				if (inside.Any) FillInsideSources(insideChunk, x, y, inside, insideCells);
				var source = new WaterSeamCoverage.LiquidInputs(
					aboveMask, above, leftMask, left, rightMask, right, belowMask, below, inside, insideCells);
				if (!WaterSeamCoverage.Fill(open, (ushort)TileSolids.SolidMaskOnly(x, y), source, mask, seamSources)) continue;
				if (!Seams.TryGetValue(at, out var seam)) {
					seam = SeamTilePool.Count > 0 ? SeamTilePool.Pop() : new SeamTile();
					try { UpdateSeam(seam, at, mask, seamSources, rules); }
					catch { seam.ReleaseTextures(); throw; }
					Seams[at] = seam;
				}
				else if (!SeamMatches(seam, rules, mask, seamSources)) {
					UpdateSeam(seam, at, mask, seamSources, rules);
				}
				seam.LastDrawn = _frame;
				_hasSeamEmission |= seam.EmissionTexture != null;
				_hasSeamRestingLava |= seam.HasRestingLava;
				VisibleSeams.Add(at);
			}
		}
		finally {
			Array.Clear(_seamChunkGrid, 0, gridArea);
			_seamGridWidth = _seamGridHeight = 0;
		}
		PruneStaleSeams();

		static void Consider(int x, int y)
		{
			if (!WorldGen.InWorld(x, y, 1)) return;
			Tile tile = Main.tile[x, y];
			ushort type = tile.TileType;
			if (tile.HasUnactuatedTile && !tile.IsTileInvisible && type < TileID.Count && Main.tileSolid[type] &&
				!Main.tileSolidTop[type] && !Main.tileFrameImportant[type] &&
				(Main.netMode != NetmodeID.MultiplayerClient || Main.sectionManager.TileLoaded(x, y)))
				SeamCandidates.Add(new(x, y));
		}
	}

	private static void PruneStaleSeams()
	{
		if (_frame % 120 != 0) return;
		OldSeams.Clear();
		foreach (var (at, seam) in Seams)
			if (_frame - seam.LastDrawn > 120) OldSeams.Add(at);
		foreach (Point at in OldSeams) {
			SeamTile seam = Seams[at];
			Seams.Remove(at);
			seam.ReleaseTextures();
			seam.Rules = null;
			seam.RestingLavaRuns?.Clear();
			if (SeamTilePool.Count < MaxPooledSeamTiles)
				SeamTilePool.Push(seam);
		}
		OldOpenEntries.Clear();
		foreach (var (at, entry) in SeamOpenCache)
			if (_frame - entry.LastUsed > 120) OldOpenEntries.Add(at);
		foreach (Point at in OldOpenEntries)
			SeamOpenCache.Remove(at);
	}

	private static bool SeamMatches(SeamTile seam, NoitaMaterials rules, ReadOnlySpan<ushort> mask,
		ReadOnlySpan<WaterSeamCoverage.LiquidSource> sources)
	{
		if (seam.IsDisposed || !ReferenceEquals(seam.Rules, rules) || !mask.SequenceEqual(seam.Rows))
			return false;
		var cached = seam.Sources;
		for (int y = 0; y < SeamSide; y++) {
			int bits = mask[y];
			if (bits == 0) continue;
			int rowBase = y * SeamSide;
			while (bits != 0) {
				int x = BitOperations.TrailingZeroCount((uint)bits);
				bits &= bits - 1;
				int idx = rowBase + x;
				if (sources[idx] != cached[idx])
					return false;
			}
		}
		return true;
	}

	private static void UpdateSeam(SeamTile seam, Point at, ReadOnlySpan<ushort> mask,
		ReadOnlySpan<WaterSeamCoverage.LiquidSource> sources, NoitaMaterials rules)
	{
		Array.Clear(SeamLitPixels);
		Array.Clear(SeamGlowPixels);
		Array.Clear(SeamEmissionPixels);
		SeamRestingLavaScratch.Clear();
		Span<ushort> hostOwned = stackalloc ushort[SeamSide];
		hostOwned.Clear();
		bool hasLit = false, hasGlow = false, hasEmission = false;
		NoitaMap.TexturePhase phase = NoitaMap.Phase;
		for (int y = 0; y < SeamSide; y++) {
			int rowBits = mask[y];
			if (rowBits == 0) continue;
			int runStart = -1;
			uint runPacked = 0;
			for (int x = 0; x < SeamSide; x++) {
				if ((rowBits >> x & 1) == 0) {
					FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
					continue;
				}
				int idx = y * SeamSide + x;
				WaterSeamCoverage.LiquidSource src = sources[idx];
				var renderKind = WaterSeamCoverage.Classify(src);
				if (renderKind == WaterSeamCoverage.SeamRenderKind.None) {
					FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
					continue;
				}
				int wx = at.X * SeamGrid + x / SeamStep, wy = at.Y * SeamGrid + y / SeamStep;
				uint col = src.ExplicitColor ? src.Color : CellColor(src.Material, wx, wy, phase);
				if (src.Shimmer && !src.ExplicitColor)
					col = Blend(col, ShimmerTint[CellWorldHash(wx, wy, 7) % (uint)ShimmerTint.Length], 70) & 0x00FFFFFF | col & 0xFF000000;
				uint premul = MatterPixelColors.Premultiply(col);
				switch (renderKind) {
					case WaterSeamCoverage.SeamRenderKind.LitHostLiquid:
						SeamLitPixels[idx].PackedValue = premul;
						hostOwned[y] |= (ushort)(1 << x);
						hasLit = true;
						FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
						break;
					case WaterSeamCoverage.SeamRenderKind.LitPixelLiquid:
						SeamLitPixels[idx].PackedValue = premul;
						hasLit = true;
						FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
						break;
					case WaterSeamCoverage.SeamRenderKind.EmissiveLiquid:
						SeamGlowPixels[idx].PackedValue = premul;
						hasGlow = true;
						uint emission = src.Burning ? premul & 0x00FFFFFF : rules.EncodeGlow(src.Material, col);
						if (emission != 0) {
							SeamEmissionPixels[idx].PackedValue = emission;
							hasEmission = true;
						}
						FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
						break;
					case WaterSeamCoverage.SeamRenderKind.RestingLava:
						SeamGlowPixels[idx].PackedValue = premul;
						hasGlow = true;
						uint lavaPacked = rules.EncodeGlow(src.Material, col) | (col & 0xFF000000);
						if (runStart < 0) {
							runStart = x;
							runPacked = lavaPacked;
						}
						else if (runPacked != lavaPacked) {
							FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, x, runPacked);
							runStart = x;
							runPacked = lavaPacked;
						}
						break;
				}
			}
			FlushLavaRun(SeamRestingLavaScratch, y, ref runStart, SeamSide, runPacked);
		}
		// Invalidate cache key before GPU uploads so any partial upload exception forces a full retry
		// regardless of whether the next frame matches the new or previous liquid state.
		seam.Rules = null;
		GraphicsDevice device = Main.graphics.GraphicsDevice;
		try {
			if (hasLit) UploadOrReuseSeamTexture(device, ref seam.LitTexture, SeamLitPixels);
			else ReleaseSeamTexture(ref seam.LitTexture);
			if (hasGlow) UploadOrReuseSeamTexture(device, ref seam.GlowTexture, SeamGlowPixels);
			else ReleaseSeamTexture(ref seam.GlowTexture);
			if (hasEmission) UploadOrReuseSeamTexture(device, ref seam.EmissionTexture, SeamEmissionPixels);
			else ReleaseSeamTexture(ref seam.EmissionTexture);
		}
		catch {
			seam.Rules = null;
			Array.Clear(seam.Rows);
			Array.Clear(seam.HostOwnedRows);
			seam.RestingLavaRuns?.Clear();
			seam.ReleaseTextures();
			throw;
		}
		mask.CopyTo(seam.Rows);
		hostOwned.CopyTo(seam.HostOwnedRows);
		sources.CopyTo(seam.Sources);
		if (SeamRestingLavaScratch.Count > 0) {
			var runs = seam.RestingLavaRuns ??= new List<RestingLavaRun>(SeamRestingLavaScratch.Count);
			runs.Clear();
			runs.AddRange(SeamRestingLavaScratch);
		}
		else {
			seam.RestingLavaRuns?.Clear();
		}
		seam.Rules = rules;
	}

	private static void FlushLavaRun(List<RestingLavaRun> runs, int y, ref int start, int end, uint packed)
	{
		if (start < 0) return;
		runs.Add(new((byte)start, (byte)y, (byte)(end - start), new Color { PackedValue = packed }));
		start = -1;
	}

	private static void UploadOrReuseSeamTexture(GraphicsDevice device, ref Texture2D texture, Color[] pixels)
	{
		Texture2D target = texture;
		if (target is not { IsDisposed: false } || !ReferenceEquals(target.GraphicsDevice, device)) {
			target?.Dispose();
			texture = null;
			target = null;
			while (SeamTexturePool.Count > 0) {
				Texture2D pooled = SeamTexturePool.Pop();
				if (pooled is { IsDisposed: false } && ReferenceEquals(pooled.GraphicsDevice, device)) {
					target = pooled;
					break;
				}
				pooled?.Dispose();
			}
			target ??= new Texture2D(device, SeamSide, SeamSide);
		}
		try {
			target.SetData(pixels);
		}
		catch {
			if (ReferenceEquals(target, texture))
				texture = null;
			target.Dispose();
			throw;
		}
		texture = target;
	}

	private static void ReleaseSeamTexture(ref Texture2D texture)
	{
		if (texture == null) return;
		if (!texture.IsDisposed && SeamTexturePool.Count < MaxPooledSeamTextures)
			SeamTexturePool.Push(texture);
		else
			texture.Dispose();
		texture = null;
	}

	private static void DrawWaterSeams(bool unlit)
	{
		if (VisibleSeams.Count == 0) return;
		TileBatch batch = Main.tileBatch;
		batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None,
			Main.Rasterizer, null, Main.GameViewMatrix.TransformationMatrix);
		try {
			foreach (Point at in VisibleSeams) {
				SeamTile seam = Seams[at];
				Vector2 pos = new Vector2(at.X * SeamSide, at.Y * SeamSide) - Main.screenPosition;
				Vector4 rect = new(pos.X, pos.Y, SeamSide, SeamSide);
				if (seam.LitTexture != null) {
					VertexColors light = unlit ? Color.White : Lighting.GetColor(at.X, at.Y);
					if (!unlit && Lighting.NotRetro) Lighting.GetCornerColors(at.X, at.Y, out light);
					batch.Draw(seam.LitTexture, rect, null, light);
				}
				if (seam.GlowTexture != null)
					batch.Draw(seam.GlowTexture, rect, null, Color.White);
			}
		}
		finally { batch.End(); }
	}

	private static void DrawWaterSeamMask(SpriteBatch batch, Color tint)
	{
		Color hostTint = tint.MultiplyRGB(Color.Magenta);
		Color otherTint = tint.MultiplyRGB(Color.Red);
		foreach (Point at in VisibleSeams) {
			SeamTile seam = Seams[at];
			int baseX = at.X * SeamSide, baseY = at.Y * SeamSide;
			for (int y = 0; y < SeamSide; y++) {
				int hostBits = seam.HostOwnedRows[y];
				if (hostBits != 0) DrawMaskRow(batch, baseX, baseY + y, hostBits, hostTint);
				int otherBits = seam.Rows[y] & ~hostBits;
				if (otherBits != 0) DrawMaskRow(batch, baseX, baseY + y, otherBits, otherTint);
			}
		}
	}

	private static void DrawMaskRow(SpriteBatch batch, int baseX, int y, int filled, Color color)
	{
		Texture2D pixel = TextureAssets.MagicPixel.Value;
		var one = new Rectangle(0, 0, 1, 1);
		while (filled != 0) {
			int start = BitOperations.TrailingZeroCount((uint)filled);
			int len = BitOperations.TrailingZeroCount(~((uint)filled >> start));
			batch.Draw(pixel, new Rectangle(baseX + start, y, len, 1), one, color);
			filled &= ~(((1 << len) - 1) << start);
		}
	}

	private static void DrawWaterSeamEmission(SpriteBatch batch, Color tint)
	{
		foreach (Point at in VisibleSeams) {
			if (Seams[at].EmissionTexture is not { IsDisposed: false } emission) continue;
			batch.Draw(emission, new Rectangle(at.X * SeamSide, at.Y * SeamSide, SeamSide, SeamSide), tint);
		}
	}

	private static void DrawWaterSeamRestingLavaGlow(SpriteBatch batch)
	{
		Texture2D pixel = TextureAssets.MagicPixel.Value;
		var one = new Rectangle(0, 0, 1, 1);
		foreach (Point at in VisibleSeams) {
			if (Seams[at].RestingLavaRuns is not { Count: > 0 } runs) continue;
			int baseX = at.X * SeamSide, baseY = at.Y * SeamSide;
			for (int i = 0; i < runs.Count; i++) {
				RestingLavaRun run = runs[i];
				batch.Draw(pixel, new Rectangle(baseX + run.X, baseY + run.Y, run.Len, 1), one, run.Color);
			}
		}
	}

	private static void ClearWaterSeams(List<IDisposable> old)
	{
		foreach (var seam in Seams.Values) seam.CollectDisposables(old);
		while (SeamTexturePool.Count > 0) old.Add(SeamTexturePool.Pop());
		Seams.Clear();
		SeamTilePool.Clear();
		SeamOpenCache.Clear();
		OldSeams.Clear();
		OldOpenEntries.Clear();
		SeamCandidates.Clear();
		VisibleSeams.Clear();
		SeamRestingLavaScratch.Clear();
		_seamChunkGrid = null;
		_seamGridWidth = _seamGridHeight = 0;
		_hasSeamEmission = false;
		_hasSeamRestingLava = false;
	}
}
