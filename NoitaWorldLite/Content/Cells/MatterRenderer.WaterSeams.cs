using System;
using System.Collections.Generic;
using System.Numerics;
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
using Vector2 = Microsoft.Xna.Framework.Vector2;
using Vector4 = Microsoft.Xna.Framework.Vector4;

namespace NoitaWorld.Content.Cells;

public sealed partial class MatterRenderer
{
	private const int SeamSide = WaterSeamCoverage.Side;
	private const int SeamGrid = WorldScale.NoitaPixelsPerTile;
	private const int SeamStep = WorldScale.WorldPixelsPerNoitaPixel;
	private static readonly HashSet<Point> SeamCandidates = new();
	private static readonly Dictionary<Point, SeamTile> Seams = new();
	private static readonly List<Point> VisibleSeams = new(), OldSeams = new();
	private static readonly Color[] SeamLitPixels = new Color[SeamSide * SeamSide];
	private static readonly Color[] SeamGlowPixels = new Color[SeamSide * SeamSide];
	private static readonly Color[] SeamEmissionPixels = new Color[SeamSide * SeamSide];
	private static bool _hasSeamEmission, _hasSeamRestingLava;

	private readonly record struct RestingLavaRun(byte X, byte Y, byte Len, Color Color);

	private sealed record SeamTile(
		ushort[] Rows,
		ushort[] HostOwnedRows,
		WaterSeamCoverage.LiquidSource[] Sources,
		NoitaMaterials Rules,
		Texture2D LitTexture,
		Texture2D GlowTexture,
		Texture2D EmissionTexture,
		RestingLavaRun[] RestingLavaRuns)
	{
		public int LastDrawn;

		public bool IsDisposed =>
			LitTexture is { IsDisposed: true } || GlowTexture is { IsDisposed: true } || EmissionTexture is { IsDisposed: true };

		public void Dispose()
		{
			LitTexture?.Dispose();
			GlowTexture?.Dispose();
			EmissionTexture?.Dispose();
		}

		public void CollectDisposables(List<IDisposable> old)
		{
			if (LitTexture != null) old.Add(LitTexture);
			if (GlowTexture != null) old.Add(GlowTexture);
			if (EmissionTexture != null) old.Add(EmissionTexture);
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

	private static ushort ReadRow(int x, int y, int worldRow, Span<WaterSeamCoverage.LiquidSource> dst)
	{
		if (x < 0 || y < 0) return 0;
		ChunkTex chunk = DrawnChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (chunk?.RealWater is not { } water || chunk.RealLiquidSources is not { } cellSources) return 0;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		var tile = water[by * CellChunk.TilesPerSide + bx];
		if (!tile.Any) return 0;
		ushort mask = tile.Row(worldRow);
		if (mask == 0) return 0;
		int cellRow = ((by << WorldScale.TileBits) + worldRow / SeamStep) << CellChunk.Bits;
		int cellCol0 = bx << WorldScale.TileBits;
		for (int lx = 0; lx < SeamGrid; lx++) {
			int px0 = lx * SeamStep;
			if ((mask >> px0 & 1) == 0) continue;
			var src = cellSources[cellRow | (cellCol0 + lx)];
			dst[px0] = dst[px0 + 1] = dst[px0 + 2] = dst[px0 + 3] = src;
		}
		return mask;
	}

	private static ushort ReadSide(int x, int y, int worldCol, Span<WaterSeamCoverage.LiquidSource> dst)
	{
		if (x < 0 || y < 0) return 0;
		ChunkTex chunk = DrawnChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (chunk?.RealWater is not { } water || chunk.RealLiquidSources is not { } cellSources) return 0;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		var tile = water[by * CellChunk.TilesPerSide + bx];
		if (!tile.Any) return 0;
		ushort mask = tile.SidePixels(worldCol);
		if (mask == 0) return 0;
		int cellCol = (bx << WorldScale.TileBits) + worldCol / SeamStep;
		int cellRow0 = by << WorldScale.TileBits;
		int bits = mask;
		while (bits != 0) {
			int wy = BitOperations.TrailingZeroCount((uint)bits);
			bits &= bits - 1;
			dst[wy] = cellSources[((cellRow0 + wy / SeamStep) << CellChunk.Bits) | cellCol];
		}
		return mask;
	}

	private static WaterSeamCoverage.TileWater ReadInside(int x, int y, Span<WaterSeamCoverage.LiquidSource> insideCells)
	{
		if (x < 0 || y < 0) return default;
		ChunkTex chunk = DrawnChunk(x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
		if (chunk?.RealWater is not { } water || chunk.RealLiquidSources is not { } cellSources) return default;
		int bx = x & CellChunk.TileSideMask, by = y & CellChunk.TileSideMask;
		var tile = water[by * CellChunk.TilesPerSide + bx];
		if (!tile.Any) return default;
		int cellCol0 = bx << WorldScale.TileBits, cellRow0 = by << WorldScale.TileBits;
		int wetCells = tile.Full | tile.Surface;
		while (wetCells != 0) {
			int cell = BitOperations.TrailingZeroCount((uint)wetCells);
			wetCells &= wetCells - 1;
			insideCells[cell] = cellSources[((cellRow0 + (cell >> WorldScale.TileBits)) << CellChunk.Bits) | (cellCol0 + (cell & WorldScale.TileMask))];
		}
		return tile;
	}

	private static void PrepareWaterSeams(Rectangle visible)
	{
		VisibleSeams.Clear();
		SeamCandidates.Clear();
		_hasSeamEmission = false;
		_hasSeamRestingLava = false;
		if (RuntimeTestHooks.SkipWaterSeams || ScenePostEffects.TerrainGeometry is not { } geometry ||
			MatterSystem.Rules is not { } rules) return;
		for (int cy = Math.Max(0, visible.Top); cy < visible.Bottom; cy++)
			for (int cx = Math.Max(0, visible.Left); cx < visible.Right; cx++) {
				if (DrawnChunk(cx, cy)?.RealWater is not { } water) continue;
				for (int block = 0; block < water.Length; block++) {
					if (!water[block].Any) continue;
					int x = cx * CellChunk.TilesPerSide + (block & CellChunk.TileSideMask);
					int y = cy * CellChunk.TilesPerSide + (block >> CellChunk.TileSideBits);
					Consider(x, y);
					Consider(x - 1, y);
					Consider(x + 1, y);
					Consider(x, y - 1);
					Consider(x, y + 1);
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
			if (!geometry.ReadTileOpenPixels(x, y, tile, open)) continue;
			ushort aboveMask = ReadRow(x, y - 1, SeamSide - 1, above);
			ushort leftMask = ReadSide(x - 1, y, SeamSide - 1, left);
			ushort rightMask = ReadSide(x + 1, y, 0, right);
			ushort belowMask = ReadRow(x, y + 1, 0, below);
			var inside = ReadInside(x, y, insideCells);
			var source = new WaterSeamCoverage.LiquidInputs(
				aboveMask, above, leftMask, left, rightMask, right, belowMask, below, inside, insideCells);
			if (!WaterSeamCoverage.Fill(open, (ushort)TileSolids.SolidMask(x, y, out _), source, mask, seamSources)) continue;
			if (!Seams.TryGetValue(at, out var seam) || seam.IsDisposed || !ReferenceEquals(seam.Rules, rules) ||
				!mask.SequenceEqual(seam.Rows) || !seamSources.SequenceEqual(seam.Sources)) {
				seam?.Dispose();
				Seams[at] = seam = MakeSeam(at, mask, seamSources, rules);
			}
			seam.LastDrawn = _frame;
			_hasSeamEmission |= seam.EmissionTexture != null;
			_hasSeamRestingLava |= seam.RestingLavaRuns != null;
			VisibleSeams.Add(at);
		}
		if (_frame % 120 == 0) {
			OldSeams.Clear();
			foreach (var (at, seam) in Seams)
				if (_frame - seam.LastDrawn > 120) OldSeams.Add(at);
			foreach (Point at in OldSeams) {
				Seams[at].Dispose();
				Seams.Remove(at);
			}
		}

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

	private static SeamTile MakeSeam(Point at, ReadOnlySpan<ushort> mask,
		ReadOnlySpan<WaterSeamCoverage.LiquidSource> sources, NoitaMaterials rules)
	{
		Array.Clear(SeamLitPixels);
		Array.Clear(SeamGlowPixels);
		Array.Clear(SeamEmissionPixels);
		ushort[] hostOwned = new ushort[SeamSide];
		bool hasLit = false, hasGlow = false, hasEmission = false;
		List<RestingLavaRun> restingLava = null;
		NoitaMap.TexturePhase phase = NoitaMap.Phase;
		for (int y = 0; y < SeamSide; y++) {
			int rowBits = mask[y];
			if (rowBits == 0) continue;
			int runStart = -1;
			uint runPacked = 0;
			for (int x = 0; x < SeamSide; x++) {
				if ((rowBits >> x & 1) == 0) {
					FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
					continue;
				}
				int idx = y * SeamSide + x;
				WaterSeamCoverage.LiquidSource src = sources[idx];
				var renderKind = WaterSeamCoverage.Classify(src);
				if (renderKind == WaterSeamCoverage.SeamRenderKind.None) {
					FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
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
						FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
						break;
					case WaterSeamCoverage.SeamRenderKind.LitPixelLiquid:
						SeamLitPixels[idx].PackedValue = premul;
						hasLit = true;
						FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
						break;
					case WaterSeamCoverage.SeamRenderKind.EmissiveLiquid:
						SeamGlowPixels[idx].PackedValue = premul;
						hasGlow = true;
						uint emission = src.Burning ? premul & 0x00FFFFFF : rules.EncodeGlow(src.Material, col);
						if (emission != 0) {
							SeamEmissionPixels[idx].PackedValue = emission;
							hasEmission = true;
						}
						FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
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
							FlushLavaRun(ref restingLava, y, ref runStart, x, runPacked);
							runStart = x;
							runPacked = lavaPacked;
						}
						break;
				}
			}
			FlushLavaRun(ref restingLava, y, ref runStart, SeamSide, runPacked);
		}
		GraphicsDevice device = Main.graphics.GraphicsDevice;
		Texture2D litTex = hasLit ? UploadSeamTexture(device, SeamLitPixels) : null;
		Texture2D glowTex = hasGlow ? UploadSeamTexture(device, SeamGlowPixels) : null;
		Texture2D emissionTex = hasEmission ? UploadSeamTexture(device, SeamEmissionPixels) : null;
		return new(mask.ToArray(), hostOwned, sources.ToArray(), rules, litTex, glowTex, emissionTex, restingLava?.ToArray());
	}

	private static void FlushLavaRun(ref List<RestingLavaRun> runs, int y, ref int start, int end, uint packed)
	{
		if (start < 0) return;
		(runs ??= new()).Add(new((byte)start, (byte)y, (byte)(end - start), new Color { PackedValue = packed }));
		start = -1;
	}

	private static Texture2D UploadSeamTexture(GraphicsDevice device, Color[] pixels)
	{
		var texture = new Texture2D(device, SeamSide, SeamSide);
		texture.SetData(pixels);
		return texture;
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
			if (Seams[at].RestingLavaRuns is not { } runs) continue;
			int baseX = at.X * SeamSide, baseY = at.Y * SeamSide;
			for (int i = 0; i < runs.Length; i++) {
				RestingLavaRun run = runs[i];
				batch.Draw(pixel, new Rectangle(baseX + run.X, baseY + run.Y, run.Len, 1), one, run.Color);
			}
		}
	}

	private static void ClearWaterSeams(List<IDisposable> old)
	{
		foreach (var seam in Seams.Values) seam.CollectDisposables(old);
		Seams.Clear();
		VisibleSeams.Clear();
		_hasSeamEmission = false;
		_hasSeamRestingLava = false;
	}
}
