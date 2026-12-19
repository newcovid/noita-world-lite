using System;
using System.Collections.Generic;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>four camera chunks, each updated in 65 then 63 rows. The camera is pinned for the cycle and each
/// chunk's solid snapshot for both halves.</summary>
public sealed class PathClearanceField
{
	private const int ChunkNodes = 128, HalfNodes = 64, HalfRowsPerStep = 65;
	private const int NodePixels = 4, ChunkBits = 9, ChunkPixels = 1 << ChunkBits, ChunkMask = ChunkPixels - 1, HalfChunkPixels = ChunkPixels / 2;
	private const int Padding = 3, SnapshotSide = ChunkNodes + Padding * 2, SnapshotWordsPerRow = 3, HorizontalWordsPerRow = 6;
	private const byte MaxClearance = 5;
	private readonly Dictionary<Point, byte[]> _chunks;
	public PathClearanceField() : this(new Dictionary<Point, byte[]>()) { }
	private PathClearanceField(Dictionary<Point, byte[]> chunks) => _chunks = chunks;
	/// <summary>Host multiplayer cameras refresh the same authoritative field with independent schedules.</summary>
	public PathClearanceField CreateWorker() => new(_chunks);
	private readonly ulong[] _snapshot = new ulong[SnapshotSide * SnapshotWordsPerRow];
	// For each row and 64-node half: horizontal radii1,2,3 over the pinned solid snapshot.
	private readonly ulong[] _horizontal = new ulong[SnapshotSide * HorizontalWordsPerRow];
	private Point _camera, _chunk;
	public int Phase { get; private set; }
	public int Row { get; private set; }
	public bool CycleComplete { get; private set; } = true;
	public byte At(Point p) => _chunks.TryGetValue(new(p.X >> ChunkBits, p.Y >> ChunkBits), out var values)
		? values[((p.Y & ChunkMask) >> 2) * ChunkNodes + ((p.X & ChunkMask) >> 2)] : (byte)0;
	public bool TryAt(Point p, out byte value)
	{
		bool found = _chunks.TryGetValue(new(p.X >> ChunkBits, p.Y >> ChunkBits), out var values);
		value = found ? values[((p.Y & ChunkMask) >> 2) * ChunkNodes + ((p.X & ChunkMask) >> 2)] : (byte)0;
		return found;
	}

	public void Advance(Point camera, Func<Point, bool> solid, Func<Point, bool> loadedChunk = null,
		Action<Point, ulong[]> captureSnapshot = null)
	{
		if (CycleComplete) { _camera = camera; Phase = 0; Row = 0; CycleComplete = false; }
		_chunk = new((_camera.X + ((Phase & 1) == 0 ? -HalfChunkPixels : HalfChunkPixels)) >> ChunkBits,
			(_camera.Y + ((Phase & 2) == 0 ? -HalfChunkPixels : HalfChunkPixels)) >> ChunkBits);
		if (loadedChunk != null && !loadedChunk(_chunk)) { FinishChunk(); return; }
		if (!_chunks.TryGetValue(_chunk, out var values)) _chunks.Add(_chunk, values = new byte[ChunkNodes * ChunkNodes]);
		if (Row == 0) {
			Array.Clear(_snapshot);
			if (captureSnapshot != null && loadedChunk == null)
				captureSnapshot(new Point((_chunk.X << ChunkBits) - Padding * NodePixels, (_chunk.Y << ChunkBits) - Padding * NodePixels), _snapshot);
			else {
				for (int y = 0; y < SnapshotSide; y++) for (int x = 0; x < SnapshotSide; x++) {
					var p = new Point((_chunk.X << ChunkBits) + (x - Padding) * NodePixels, (_chunk.Y << ChunkBits) + (y - Padding) * NodePixels);
					if (loadedChunk != null && !loadedChunk(new(p.X >> ChunkBits, p.Y >> ChunkBits)) || solid(p))
						_snapshot[y * SnapshotWordsPerRow + (x >> 6)] |= 1UL << (x & 63);
				}
			}
			for (int y = 0; y < SnapshotSide; y++) for (int half = 0; half < 2; half++) {
				ulong lo = _snapshot[y * SnapshotWordsPerRow + half], hi = _snapshot[y * SnapshotWordsPerRow + half + 1];
				ulong one = (lo >> 2 | hi << 62) | (lo >> 3 | hi << 61) | (lo >> 4 | hi << 60);
				ulong two = one | (lo >> 1 | hi << 63) | (lo >> 5 | hi << 59);
				int at = y * HorizontalWordsPerRow + half * SnapshotWordsPerRow;
				_horizontal[at] = one; _horizontal[at + 1] = two;
				_horizontal[at + 2] = two | lo | (lo >> 6 | hi << 58);
			}
		}
		int end = Math.Min(Row + HalfRowsPerStep, ChunkNodes);
		for (int y = Row; y < end; y++) for (int half = 0; half < 2; half++) {
			int c = (y + Padding) * HorizontalWordsPerRow + half * SnapshotWordsPerRow;
			ulong zero = _horizontal[c - 6] | _horizontal[c] | _horizontal[c + 6];
			ulong one = _horizontal[c - 5] | _horizontal[c + 1] | _horizontal[c + 7] |
				_horizontal[c - 12] | _horizontal[c + 12];
			ulong two = _horizontal[c - 4] | _horizontal[c + 2] | _horizontal[c + 8] |
				_horizontal[c - 11] | _horizontal[c + 13] | _horizontal[c - 18] | _horizontal[c + 18];
			ulong three = _horizontal[c - 10] | _horizontal[c + 14] | _horizontal[c - 17] | _horizontal[c + 19];
			for (int x = 0; x < HalfNodes; x++) {
				ulong bit = 1UL << x;
				values[y * ChunkNodes + half * HalfNodes + x] = (zero & bit) != 0 ? (byte)0 : (one & bit) != 0 ? (byte)1 :
					(two & bit) != 0 ? (byte)2 : (three & bit) != 0 ? (byte)3 : MaxClearance;
			}
		}
		Row = end;
		if (Row == ChunkNodes) FinishChunk();
	}
	private void FinishChunk()
	{
		Row = 0;
		if (Phase == 3) CycleComplete = true;
		else Phase++;
	}
}
