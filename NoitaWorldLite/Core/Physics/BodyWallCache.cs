using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Compact chunk-row and tile-mask cache of a rigid body's occupied grid pixels. Built lazily when a body's
/// pixel placement is retained across frames so unmoved/sleeping bodies stamp temporary walls and rebuild
/// <see cref="BodyTileIndex{TBody}"/> by whole chunk/row/tile bitmasks instead of per-pixel dictionary probes.
/// </summary>
internal sealed class BodyWallCache
{
	public readonly record struct RowSpan(byte Y, ulong Bits);
	public readonly record struct ChunkSpan(int CX, int CY, int RowStart, int RowCount);
	public readonly record struct TileSpan(long TileKey, ulong Mask, ushort UniformMaterial, bool HasMixedMaterials);

	private readonly List<ChunkSpan> _chunks = new();
	private readonly List<RowSpan> _rows = new();
	private readonly List<TileSpan> _tiles = new();
	private readonly List<(long Key, ushort Material)> _mixedTilePixels = new();
	private bool _valid;

	// Scratch buffers reused during Build so rebuilding a cache allocates almost nothing.
	private static readonly Dictionary<CoordKey, ulong[]> ScratchChunks = new();
	private static readonly Dictionary<CoordKey, (ulong Mask, ushort Mat, bool Mixed)> ScratchTiles = new();
	private static readonly Stack<ulong[]> RowPool = new();

	public bool IsValid => _valid;
	public IReadOnlyList<ChunkSpan> Chunks => _chunks;
	public IReadOnlyList<RowSpan> Rows => _rows;
	public IReadOnlyList<TileSpan> Tiles => _tiles;
	public IReadOnlyList<(long Key, ushort Material)> MixedTilePixels => _mixedTilePixels;

	public void Invalidate() => _valid = false;

	public void Clear()
	{
		_valid = false;
		_chunks.Clear();
		_rows.Clear();
		_tiles.Clear();
		_mixedTilePixels.Clear();
	}

	/// <summary>
	/// Builds chunk-row masks and tile-coverage spans from a body's retained pixel entries.
	/// Must be called on the simulation owner thread.
	/// </summary>
	public void Build<TPixel>(Dictionary<long, TPixel> pixels, Func<TPixel, ushort> materialOf)
	{
		_chunks.Clear();
		_rows.Clear();
		_tiles.Clear();
		_mixedTilePixels.Clear();
		if (pixels.Count == 0) {
			_valid = true;
			return;
		}
		ScratchChunks.Clear();
		ScratchTiles.Clear();
		try {
			foreach (var (key, pixel) in pixels) {
				int x = (int)(key >> 32), y = (int)key;
				var chunkKey = new CoordKey(x >> CellChunk.Bits, y >> CellChunk.Bits);
				ref ulong[] rows = ref CollectionsMarshal.GetValueRefOrAddDefault(ScratchChunks, chunkKey, out bool chunkExists);
				if (!chunkExists) {
					rows = RowPool.Count > 0 ? RowPool.Pop() : new ulong[CellChunk.Size];
					Array.Clear(rows, 0, CellChunk.Size);
				}
				rows[y & CellChunk.Mask] |= 1UL << (x & CellChunk.Mask);

				var tileKey = new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
				ulong tBit = 1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));
				ushort mat = materialOf(pixel);
				ref var tile = ref CollectionsMarshal.GetValueRefOrAddDefault(ScratchTiles, tileKey, out bool tileExists);
				if (!tileExists)
					tile = (tBit, mat, false);
				else
					tile = (tile.Mask | tBit, tile.Mat, tile.Mixed || tile.Mat != mat);
			}

			foreach (var (chunkKey, rows) in ScratchChunks) {
				int cx = chunkKey.X, cy = chunkKey.Y;
				int start = _rows.Count;
				for (int ry = 0; ry < CellChunk.Size; ry++) {
					ulong bits = rows[ry];
					if (bits != 0)
						_rows.Add(new RowSpan((byte)ry, bits));
				}
				if (_rows.Count > start)
					_chunks.Add(new ChunkSpan(cx, cy, start, _rows.Count - start));
			}

			bool anyMixed = false;
			foreach (var (tileKey, tile) in ScratchTiles) {
				_tiles.Add(new TileSpan(tileKey.PackedXHigh, tile.Mask, tile.Mixed ? (ushort)0 : tile.Mat, tile.Mixed));
				anyMixed |= tile.Mixed;
			}
			if (anyMixed) {
				foreach (var (key, pixel) in pixels) {
					int x = (int)(key >> 32), y = (int)key;
					var tileKey = new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
					if (ScratchTiles.TryGetValue(tileKey, out var tile) && tile.Mixed)
						_mixedTilePixels.Add((key, materialOf(pixel)));
				}
			}
		}
		finally {
			foreach (ulong[] rows in ScratchChunks.Values)
				RowPool.Push(rows);
			ScratchChunks.Clear();
			ScratchTiles.Clear();
		}
		_valid = true;
	}

	/// <summary>
	/// Builds chunk-row and tile spans for a uniform-material coordinate list (headless tests and uniform bodies).
	/// </summary>
	public void BuildUniform(IReadOnlyList<long> pixelKeys, ushort material)
	{
		_chunks.Clear();
		_rows.Clear();
		_tiles.Clear();
		_mixedTilePixels.Clear();
		if (pixelKeys.Count == 0) {
			_valid = true;
			return;
		}
		ScratchChunks.Clear();
		ScratchTiles.Clear();
		try {
			for (int i = 0; i < pixelKeys.Count; i++) {
				long key = pixelKeys[i];
				int x = (int)(key >> 32), y = (int)key;
				var chunkKey = new CoordKey(x >> CellChunk.Bits, y >> CellChunk.Bits);
				ref ulong[] rows = ref CollectionsMarshal.GetValueRefOrAddDefault(ScratchChunks, chunkKey, out bool chunkExists);
				if (!chunkExists) {
					rows = RowPool.Count > 0 ? RowPool.Pop() : new ulong[CellChunk.Size];
					Array.Clear(rows, 0, CellChunk.Size);
				}
				rows[y & CellChunk.Mask] |= 1UL << (x & CellChunk.Mask);

				var tileKey = new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
				ulong tBit = 1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));
				ref var tile = ref CollectionsMarshal.GetValueRefOrAddDefault(ScratchTiles, tileKey, out bool tileExists);
				tile = tileExists ? (tile.Mask | tBit, material, false) : (tBit, material, false);
			}
			foreach (var (chunkKey, rows) in ScratchChunks) {
				int cx = chunkKey.X, cy = chunkKey.Y;
				int start = _rows.Count;
				for (int ry = 0; ry < CellChunk.Size; ry++) {
					ulong bits = rows[ry];
					if (bits != 0)
						_rows.Add(new RowSpan((byte)ry, bits));
				}
				if (_rows.Count > start)
					_chunks.Add(new ChunkSpan(cx, cy, start, _rows.Count - start));
			}
			foreach (var (tileKey, tile) in ScratchTiles)
				_tiles.Add(new TileSpan(tileKey.PackedXHigh, tile.Mask, material, false));
		}
		finally {
			foreach (ulong[] rows in ScratchChunks.Values)
				RowPool.Push(rows);
			ScratchChunks.Clear();
			ScratchTiles.Clear();
		}
		_valid = true;
	}

	/// <summary>
	/// Stamps all cached chunk rows into <paramref name="world"/>'s temporary solid walls and records ownership
	/// into <paramref name="taken"/> by whole tile masks. Returns the number of stamped pixels.
	/// </summary>
	public int StampUnmoved<TBody>(
		CellWorld world,
		TBody body,
		BodyTileIndex<TBody> taken,
		Func<CellChunk, ulong[]> getWallBits) where TBody : class
		=> StampUnmoved(world, body, taken, getWallBits, out _);

	/// <summary>
	/// Stamps all cached chunk rows and computes a fingerprint of the exact stamped pixel bitmask so callers can
	/// detect occlusion changes on unmoved bodies without rebuilding fire cells every frame.
	/// </summary>
	public int StampUnmoved<TBody>(
		CellWorld world,
		TBody body,
		BodyTileIndex<TBody> taken,
		Func<CellChunk, ulong[]> getWallBits,
		out ulong stampedHash) where TBody : class
	{
		int stamped = 0;
		ulong hash = 14695981039346656037UL;
		for (int ci = 0; ci < _chunks.Count; ci++) {
			ChunkSpan cs = _chunks[ci];
			if (!world.InBounds(cs.CX << CellChunk.Bits, cs.CY << CellChunk.Bits))
				continue;
			CellChunk c = world.GetOrCreateWallChunk(cs.CX, cs.CY);
			if (c == null)
				continue;
			ulong[] wallBits = getWallBits(c);
			bool hasMatter = !c.ReadMaterials().IsEmpty;
			ushort[] mat = hasMatter ? c.Mat : null;
			int baseTileX = cs.CX << CellChunk.TileSideBits;
			int baseTileY = cs.CY << CellChunk.TileSideBits;
			int rowEnd = cs.RowStart + cs.RowCount;

			for (int ri = cs.RowStart; ri < rowEnd; ri++) {
				RowSpan row = _rows[ri];
				int ly = row.Y;
				ulong avail = row.Bits & ~c.Solid[ly];
				if (avail == 0)
					continue;
				if (hasMatter) {
					int rowBase = ly << CellChunk.Bits;
					ulong scan = avail;
					while (scan != 0) {
						int lx = BitOperations.TrailingZeroCount(scan);
						scan &= scan - 1;
						if (mat[rowBase | lx] != 0)
							avail &= ~(1UL << lx);
					}
					if (avail == 0)
						continue;
				}
				c.Solid[ly] |= avail;
				wallBits[ly] |= avail;
				stamped += BitOperations.PopCount(avail);
				hash = (hash ^ (uint)ri) * 1099511628211UL;
				hash = (hash ^ avail) * 1099511628211UL;

				// Record into Taken by 4-pixel horizontal tile slices (up to 4x fewer dictionary probes per row).
				if (taken != null) {
					int ty = baseTileY + (ly >> WorldScale.TileBits);
					int tileRowShift = (ly & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile;
					ulong rem = avail;
					while (rem != 0) {
						int lx = BitOperations.TrailingZeroCount(rem);
						int tileCol = lx >> WorldScale.TileBits;
						int tileColBit = tileCol << WorldScale.TileBits;
						ulong nibble = (rem >> tileColBit) & WorldScale.TileRowMask;
						rem &= ~(WorldScale.TileRowMask << tileColBit);
						taken.SetTileMask(new CoordKey(baseTileX + tileCol, ty), nibble << tileRowShift, body, 0);
					}
				}
			}
		}
		stampedHash = hash;
		return stamped;
	}

	/// <summary>
	/// Adds all cached pixels of this body into <paramref name="index"/> using whole-tile mask writes for uniform tiles.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void AddToTileIndex<TBody>(BodyTileIndex<TBody> index, TBody body) where TBody : class
	{
		for (int i = 0; i < _tiles.Count; i++) {
			TileSpan t = _tiles[i];
			if (!t.HasMixedMaterials)
				index.AddTileMask(t.TileKey, t.Mask, body, t.UniformMaterial);
		}
		for (int i = 0; i < _mixedTilePixels.Count; i++) {
			var (key, mat) = _mixedTilePixels[i];
			index.Add(key, body, mat);
		}
	}
}
