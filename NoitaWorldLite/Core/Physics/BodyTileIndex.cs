using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Physics;

/// <summary>Index of the winning body and material at each occupied pixel.</summary>
internal sealed class BodyTileIndex<TBody> where TBody : class
{
	private struct TileEntry
	{
		public ulong Mask;
		public TBody Owner;
		public ushort UniformMaterial;
		public int Split;
	}

	private readonly Dictionary<CoordKey, TileEntry> _tiles = new();
	private readonly Stack<int> _freeSplits = new();
	private (TBody Body, ushort Material)[] _mixed = [];
	private int _mixedUsed;
	private static readonly ulong FirstColumn = MakeFirstColumn();

	public bool HasCells => _tiles.Count != 0;

	/// <summary>An add has lost to an existing pixel since the last clear.</summary>
	public bool HasIgnoredAdditions { get; private set; }

	public void Clear()
	{
		_tiles.Clear();
		_freeSplits.Clear();
		Array.Clear(_mixed, 0, _mixedUsed);
		_mixedUsed = 0;
		HasIgnoredAdditions = false;
	}

	public void ResetIgnoredAdditions(bool value) => HasIgnoredAdditions = value;

	public void RemoveTile(long tileKey) => RemoveTile(CoordKey.FromPackedXHigh(tileKey));

	public void RemoveTile(CoordKey tileKey)
	{
		if (_tiles.Remove(tileKey, out TileEntry old) && old.Split >= 0) {
			Array.Clear(_mixed, old.Split, WorldScale.TileArea);
			_freeSplits.Push(old.Split);
		}
	}

	public (ulong Mask, ushort UniformMaterial) Coverage(int tileX, int tileY)
	{
		ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrNullRef(_tiles, new CoordKey(tileX, tileY));
		return Unsafe.IsNullRef(ref tile) ? default : (tile.Mask, tile.UniformMaterial);
	}

	public void Add(long coordinate, TBody body, ushort material) => Write(coordinate, body, material, replace: false);

	public void Set(long coordinate, TBody body, ushort material) => Write(coordinate, body, material, replace: true);

	/// <summary>
	/// Batch-inserts up to 16 uniform pixels of one tile in a single dictionary probe (skipping already-occupied bits).
	/// </summary>
	public void AddTileMask(long tileKey, ulong tileMask, TBody body, ushort material) =>
		WriteTileMask(CoordKey.FromPackedXHigh(tileKey), tileMask, body, material, replace: false);

	public void AddTileMask(CoordKey tileKey, ulong tileMask, TBody body, ushort material) =>
		WriteTileMask(tileKey, tileMask, body, material, replace: false);

	/// <summary>
	/// Batch-writes up to 16 uniform pixels of one tile in a single dictionary probe (overwriting existing bits).
	/// </summary>
	public void SetTileMask(long tileKey, ulong tileMask, TBody body, ushort material) =>
		WriteTileMask(CoordKey.FromPackedXHigh(tileKey), tileMask, body, material, replace: true);

	public void SetTileMask(CoordKey tileKey, ulong tileMask, TBody body, ushort material) =>
		WriteTileMask(tileKey, tileMask, body, material, replace: true);

	private void WriteTileMask(CoordKey tileKey, ulong tileMask, TBody body, ushort material, bool replace)
	{
		if (tileMask == 0)
			return;
		ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrAddDefault(_tiles, tileKey, out bool exists);
		if (!exists || (replace && (tile.Mask & ~tileMask) == 0 && tile.Split < 0)) {
			tile = new TileEntry { Mask = tileMask, Owner = body, UniformMaterial = material, Split = -1 };
			return;
		}
		ulong overlap = tile.Mask & tileMask;
		ulong incoming = replace ? tileMask : (tileMask & ~tile.Mask);
		if (!replace && overlap != 0)
			HasIgnoredAdditions = true;
		if (incoming == 0)
			return;
		if (tile.Split < 0 && ReferenceEquals(tile.Owner, body) && tile.UniformMaterial == material) {
			tile.Mask |= incoming;
			return;
		}
		if (tile.Split < 0)
			SplitTile(ref tile);
		int baseIndex = tile.Split;
		for (ulong bits = incoming; bits != 0; bits &= bits - 1)
			_mixed[baseIndex + BitOperations.TrailingZeroCount(bits)] = (body, material);
		tile.Mask |= incoming;
		if (tile.UniformMaterial == material)
			return;
		if (overlap != 0 && replace)
			RefreshUniformMaterial(ref tile);
		else
			tile.UniformMaterial = 0;
	}

	private void Write(long coordinate, TBody body, ushort material, bool replace)
	{
		var (key, index) = Address(coordinate);
		ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrAddDefault(_tiles, key, out bool exists);
		ulong bit = 1UL << index;
		if (!exists || (replace && tile.Mask == bit && tile.Split < 0)) {
			tile = new TileEntry { Mask = bit, Owner = body, UniformMaterial = material, Split = -1 };
			return;
		}
		bool occupied = (tile.Mask & bit) != 0;
		if (occupied && !replace) {
			HasIgnoredAdditions = true;
			return;
		}
		if (tile.Split < 0 && (!ReferenceEquals(tile.Owner, body) || tile.UniformMaterial != material))
			SplitTile(ref tile);
		if (tile.Split >= 0) _mixed[tile.Split + index] = (body, material);
		tile.Mask |= bit;
		if (tile.UniformMaterial == material) return;
		if (occupied) RefreshUniformMaterial(ref tile);
		else tile.UniformMaterial = 0;
	}

	private void SplitTile(ref TileEntry tile)
	{
		const int area = WorldScale.TileArea;
		if (_freeSplits.TryPop(out int reused)) {
			tile.Split = reused;
		}
		else {
			if (_mixedUsed + area > _mixed.Length)
				Array.Resize(ref _mixed, Math.Max(_mixed.Length * 2, _mixedUsed + area));
			tile.Split = _mixedUsed;
			_mixedUsed += area;
		}
		for (ulong mask = tile.Mask; mask != 0; mask &= mask - 1)
			_mixed[tile.Split + BitOperations.TrailingZeroCount(mask)] = (tile.Owner, tile.UniformMaterial);
		tile.Owner = null;
	}

	public bool TryGet(long coordinate, out TBody body, out ushort material)
	{
		var (key, index) = Address(coordinate);
		ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrNullRef(_tiles, key);
		if (Unsafe.IsNullRef(ref tile) || (tile.Mask & (1UL << index)) == 0) {
			body = null;
			material = 0;
			return false;
		}
		(body, material) = tile.Split < 0 ? (tile.Owner, tile.UniformMaterial) : _mixed[tile.Split + index];
		return true;
	}

	public void Remove(long coordinate)
	{
		var (key, index) = Address(coordinate);
		ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrNullRef(_tiles, key);
		ulong bit = 1UL << index;
		if (Unsafe.IsNullRef(ref tile) || (tile.Mask & bit) == 0) return;
		tile.Mask &= ~bit;
		if (tile.Split >= 0) _mixed[tile.Split + index] = default;
		if (tile.Mask == 0) {
			if (tile.Split >= 0)
				_freeSplits.Push(tile.Split);
			_tiles.Remove(key);
			return;
		}
		if (tile.Split >= 0) RefreshUniformMaterial(ref tile);
	}

	private void RefreshUniformMaterial(ref TileEntry tile)
	{
		int baseIndex = tile.Split;
		ushort material = _mixed[baseIndex + BitOperations.TrailingZeroCount(tile.Mask)].Material;
		tile.UniformMaterial = material;
		for (ulong mask = tile.Mask; mask != 0; mask &= mask - 1) {
			if (_mixed[baseIndex + BitOperations.TrailingZeroCount(mask)].Material == material) continue;
			tile.UniformMaterial = 0;
			break;
		}
	}

	/// <summary>Occupied pixels that may lack an immediate left neighbour of the same material.</summary>
	public void VisitLeftEdges(Predicate<TBody> rotated, Action<long, TBody, ushort> visit)
	{
		int size = WorldScale.NoitaPixelsPerTile;
		foreach (var (key, tile) in _tiles)
			VisitTileLeftEdges(size, key.X, key.Y, in tile, rotated, visit);
	}

	public void VisitLeftEdgesInBox(int minTileX, int minTileY, int maxTileX, int maxTileY, Predicate<TBody> rotated, Action<long, TBody, ushort> visit)
	{
		if (minTileX > maxTileX || minTileY > maxTileY || _tiles.Count == 0)
			return;
		int size = WorldScale.NoitaPixelsPerTile;
		long boxArea = (maxTileX - (long)minTileX + 1L) * (maxTileY - (long)minTileY + 1L);
		if (boxArea > 0 && boxArea < _tiles.Count) {
			for (int ty = minTileY; ty <= maxTileY; ty++)
				for (int tx = minTileX; tx <= maxTileX; tx++) {
					ref TileEntry tile = ref CollectionsMarshal.GetValueRefOrNullRef(_tiles, new CoordKey(tx, ty));
					if (!Unsafe.IsNullRef(ref tile))
						VisitTileLeftEdges(size, tx, ty, in tile, rotated, visit);
				}
			return;
		}
		foreach (var (key, tile) in _tiles) {
			if (key.X >= minTileX && key.X <= maxTileX && key.Y >= minTileY && key.Y <= maxTileY)
				VisitTileLeftEdges(size, key.X, key.Y, in tile, rotated, visit);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void VisitTileLeftEdges(int size, int tx, int ty, in TileEntry tile, Predicate<TBody> rotated, Action<long, TBody, ushort> visit)
	{
		ulong candidates = tile.Mask;
		bool uniform = tile.Split < 0;
		if (uniform) {
			if (!rotated(tile.Owner)) return;
			ulong adjacent = (tile.Mask << 1) & ~FirstColumn;
			if (_tiles.TryGetValue(new CoordKey(tx - 1, ty), out var left) && left.Split < 0 && left.UniformMaterial == tile.UniformMaterial)
				adjacent |= (left.Mask >> (size - 1)) & FirstColumn;
			candidates &= ~adjacent;
		}
		for (; candidates != 0; candidates &= candidates - 1) {
			int bit = BitOperations.TrailingZeroCount(candidates);
			var (body, material) = uniform ? (tile.Owner, tile.UniformMaterial) : _mixed[tile.Split + bit];
			if (uniform || rotated(body))
				visit(Key(tx * size + bit % size, ty * size + bit / size), body, material);
		}
	}

	private static ulong MakeFirstColumn()
	{
		ulong column = 0;
		for (int row = 0; row < WorldScale.NoitaPixelsPerTile; row++)
			column |= 1UL << (row * WorldScale.NoitaPixelsPerTile);
		return column;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static (CoordKey Key, int Index) Address(long coordinate)
	{
		int x = (int)(coordinate >> 32), y = (int)coordinate;
		return (new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits),
			(y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));
	}

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;
}
