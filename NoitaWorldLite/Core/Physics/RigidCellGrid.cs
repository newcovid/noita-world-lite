using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Incrementally maintained spatial grid of active <see cref="RigidCell"/> entries across rigid bodies.
/// Unmoved, unmodified bodies retain their entries in <see cref="Cells"/> and chunk ref-counts in
/// <see cref="Chunks"/> across frames instead of clearing and re-inserting tens of thousands of dictionary
/// entries every frame.
/// </summary>
internal sealed class RigidCellGrid
{
	public readonly Dictionary<long, RigidCell> Cells = new(CoordinateKeyComparer.Instance);
	public readonly HashSet<(int, int)> Chunks = new();
	private readonly Dictionary<CoordKey, int> _chunkCounts = new();

	public int Count => Cells.Count;

	public void Clear()
	{
		Cells.Clear();
		Chunks.Clear();
		_chunkCounts.Clear();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static CoordKey ChunkCoord(long pixelKey) =>
		new((int)(pixelKey >> 32) >> CellChunk.Bits, (int)pixelKey >> CellChunk.Bits);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static long ChunkKey(long pixelKey) =>
		(long)((int)(pixelKey >> 32) >> CellChunk.Bits) << 32 | (uint)((int)pixelKey >> CellChunk.Bits);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void ApplyChunkDelta(CoordKey chunkKey, int delta)
	{
		if (delta > 0) {
			ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(_chunkCounts, chunkKey, out bool exists);
			if (!exists || count == 0)
				Chunks.Add((chunkKey.X, chunkKey.Y));
			count += delta;
		}
		else if (delta < 0) {
			ref int count = ref CollectionsMarshal.GetValueRefOrNullRef(_chunkCounts, chunkKey);
			if (!Unsafe.IsNullRef(ref count)) {
				count += delta;
				if (count <= 0) {
					_chunkCounts.Remove(chunkKey);
					Chunks.Remove((chunkKey.X, chunkKey.Y));
				}
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void FlushChunkDelta(ref long lastChunkKey, ref int pendingDelta)
	{
		if (pendingDelta != 0) {
			ApplyChunkDelta(CoordKey.FromPackedXHigh(lastChunkKey), pendingDelta);
			pendingDelta = 0;
		}
		lastChunkKey = long.MinValue;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TryAdd(long key, RigidCell cell)
	{
		if (!Cells.TryAdd(key, cell))
			return false;
		ApplyChunkDelta(ChunkCoord(key), 1);
		return true;
	}

	/// <summary>
	/// Batched add for sequential body-pixel loops: coalesces per-chunk ref-count dictionary probes across
	/// consecutive pixels in the same chunk. Caller must call <see cref="FlushChunkDelta"/> after the loop.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TryAdd(long key, RigidCell cell, ref long lastChunkKey, ref int pendingDelta)
	{
		if (!Cells.TryAdd(key, cell))
			return false;
		long ck = ChunkKey(key);
		if (ck == lastChunkKey) {
			pendingDelta++;
			return true;
		}
		if (pendingDelta != 0)
			ApplyChunkDelta(CoordKey.FromPackedXHigh(lastChunkKey), pendingDelta);
		lastChunkKey = ck;
		pendingDelta = 1;
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Remove(long key, RigidCell expected)
	{
		if (!Cells.Remove(key, out var existing))
			return false;
		if (!ReferenceEquals(existing, expected)) {
			Cells[key] = existing;
			return false;
		}
		ApplyChunkDelta(ChunkCoord(key), -1);
		return true;
	}

	/// <summary>
	/// Batched remove for body-pixel cleanup loops. Caller must call <see cref="FlushChunkDelta"/> after the loop.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool Remove(long key, RigidCell expected, ref long lastChunkKey, ref int pendingDelta)
	{
		if (!Cells.Remove(key, out var existing))
			return false;
		if (!ReferenceEquals(existing, expected)) {
			Cells[key] = existing;
			return false;
		}
		long ck = ChunkKey(key);
		if (ck == lastChunkKey) {
			pendingDelta--;
			return true;
		}
		if (pendingDelta != 0)
			ApplyChunkDelta(CoordKey.FromPackedXHigh(lastChunkKey), pendingDelta);
		lastChunkKey = ck;
		pendingDelta = -1;
		return true;
	}

	public bool RemoveAny(long key)
	{
		if (!Cells.Remove(key))
			return false;
		ApplyChunkDelta(ChunkCoord(key), -1);
		return true;
	}
}
