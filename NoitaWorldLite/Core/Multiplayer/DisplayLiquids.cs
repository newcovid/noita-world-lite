using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// The host's liquid as a client's display copy shows it (<see cref="MatterTimeline"/>): the server's levels for a chunk's
/// tiles come with its snapshots and are laid over at the snapshot's frame, and between them the copy writes its own as the
/// server's step does (matter joining a pool, a resting block handed over, a pool flowing out). Nothing here reaches the
/// client's tiles, which get the server's levels as they arrive; tiles of chunks the copy holds no levels for read
/// <see cref="Outside"/>. A write queues the tile and the eight round it, and the queued ones holding liquid are checked
/// for flowing out at the copy's next step (<see cref="Flush"/>), as the host's liquid queue makes the server do.
/// </summary>
public sealed class DisplayLiquids : IDisplayLiquidHost
{
	/// <summary>Bytes of a chunk's levels: kind and amount for each of its tiles.</summary>
	public const int ChunkBytes = CellChunk.TileCount * 2;

	private readonly Dictionary<ChunkKey, byte[]> _levels = new();
	private readonly HashSet<(int, int)> _queued = new();
	private readonly Func<int, int, (byte Kind, byte Amount)> _outside;
	private readonly Func<int, int, bool> _sealed;
	private readonly Func<int, int, bool> _waterPassage;
	private readonly Func<int, int, byte, bool> _liquidPassage;
	internal Action<int, int> VolumeChanged = null;

	/// <param name="outside">The level of a tile whose chunk has none here (the client's own tile).</param>
	/// <param name="sealedAt">The host's watertight blocks (<see cref="ILiquidHost.Sealed"/>).</param>
	/// <param name="waterPassage">The native slopes that exchange water through their open pixels.</param>
	public DisplayLiquids(Func<int, int, (byte Kind, byte Amount)> outside, Func<int, int, bool> sealedAt = null,
		Func<int, int, bool> waterPassage = null)
		: this(outside, sealedAt, waterPassage, null) { }

	/// <param name="outside">The level of a tile whose chunk has none here (the client's own tile).</param>
	/// <param name="sealedAt">The host's watertight blocks (<see cref="ILiquidHost.Sealed"/>).</param>
	/// <param name="waterPassage">The native slopes that exchange water through their open pixels.</param>
	/// <param name="liquidPassage">Optional per-liquid-kind passage predicate (<see cref="ILiquidHost.LiquidPassage"/>).</param>
	public DisplayLiquids(Func<int, int, (byte Kind, byte Amount)> outside, Func<int, int, bool> sealedAt,
		Func<int, int, bool> waterPassage, Func<int, int, byte, bool> liquidPassage)
	{
		_outside = outside;
		_sealed = sealedAt;
		_waterPassage = waterPassage;
		_liquidPassage = liquidPassage;
	}

	public bool Holds(ChunkKey key) => _levels.ContainsKey(key);
	internal byte[] Capture(ChunkKey key) => _levels.TryGetValue(key, out var levels) ? (byte[])levels.Clone() : null;

	private static ChunkKey KeyOf(int tx, int ty) => new((ushort)(tx / CellChunk.TilesPerSide), (ushort)(ty / CellChunk.TilesPerSide));

	private static int IndexOf(int tx, int ty) => (ty % CellChunk.TilesPerSide * CellChunk.TilesPerSide + tx % CellChunk.TilesPerSide) * 2;

	public byte LiquidAt(int tx, int ty, out byte amount)
	{
		amount = 0;
		if (tx < 0 || ty < 0)
			return 0;
		if (_levels.TryGetValue(KeyOf(tx, ty), out byte[] levels)) {
			int i = IndexOf(tx, ty);
			amount = levels[i + 1];
			return amount == 0 ? (byte)0 : levels[i];
		}
		var (kind, a) = _outside?.Invoke(tx, ty) ?? default;
		amount = kind == 0 ? (byte)0 : a;
		return amount == 0 ? (byte)0 : kind;
	}

	public void SetLiquid(int tx, int ty, byte kind, byte amount)
	{
		if (tx < 0 || ty < 0)
			return;
		ChunkKey key = KeyOf(tx, ty);
		if (!_levels.TryGetValue(key, out byte[] levels))
			_levels[key] = levels = Read(key);
		int i = IndexOf(tx, ty);
		bool none = kind == 0 || amount == 0;
		bool changed = levels[i] != (none ? 0 : kind) || levels[i + 1] != (none ? 0 : amount);
		levels[i] = none ? (byte)0 : kind;
		levels[i + 1] = none ? (byte)0 : amount;
		if (changed) VolumeChanged?.Invoke(tx, ty);
		for (int dx = -1; dx <= 1; dx++)
			for (int dy = -1; dy <= 1; dy++)
				_queued.Add((tx + dx, ty + dy));
	}

	public bool Sealed(int tx, int ty) => _sealed?.Invoke(tx, ty) ?? false;

	public bool WaterPassage(int tx, int ty) => _waterPassage?.Invoke(tx, ty) ?? _liquidPassage?.Invoke(tx, ty, 1) ?? false;

	public bool LiquidPassage(int tx, int ty, byte kind) =>
		kind > 0 && (_liquidPassage != null ? _liquidPassage(tx, ty, kind) : _waterPassage?.Invoke(tx, ty) ?? false);

	/// <summary>The chunk's levels as they read now (its own, else the outside's).</summary>
	private byte[] Read(ChunkKey key)
	{
		var levels = new byte[ChunkBytes];
		int tx0 = key.X * CellChunk.TilesPerSide, ty0 = key.Y * CellChunk.TilesPerSide;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			var (kind, amount) = _outside?.Invoke(tx0 + b % CellChunk.TilesPerSide, ty0 + b / CellChunk.TilesPerSide) ?? default;
			if (kind != 0 && amount != 0) {
				levels[b * 2] = kind;
				levels[b * 2 + 1] = amount;
			}
		}
		return levels;
	}

	/// <summary>
	/// The server's levels for a chunk (<see cref="ChunkBytes"/>: kind, amount per tile, row by row) laid over the copy's:
	/// the tiles whose level changed are told to <paramref name="world"/>. The number of tiles changed.
	/// </summary>
	public int Lay(ChunkKey key, ReadOnlySpan<byte> server, CellWorld world)
	{
		if (server.Length != ChunkBytes)
			throw new ArgumentException("liquid levels size");
		if (!_levels.TryGetValue(key, out byte[] levels))
			_levels[key] = levels = Read(key);
		int changed = 0, tx0 = key.X * CellChunk.TilesPerSide, ty0 = key.Y * CellChunk.TilesPerSide;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			byte kind = server[b * 2 + 1] == 0 ? (byte)0 : server[b * 2], amount = kind == 0 ? (byte)0 : server[b * 2 + 1];
			if (levels[b * 2] == kind && levels[b * 2 + 1] == amount)
				continue;
			levels[b * 2] = kind;
			levels[b * 2 + 1] = amount;
			changed++;
			int tx = tx0 + b % CellChunk.TilesPerSide, ty = ty0 + b / CellChunk.TilesPerSide;
			world?.HostChanged(tx, ty);
			for (int dx = -1; dx <= 1; dx++)
				for (int dy = -1; dy <= 1; dy++)
					_queued.Add((tx + dx, ty + dy));
		}
		return changed;
	}

	/// <summary>A chunk the copy stopped following: its tiles read the outside again.</summary>
	public void Forget(ChunkKey key) => _levels.Remove(key);

	/// <summary>The queued tiles that hold liquid, to the copy's checks for flowing out (before its step).</summary>
	public void Flush(CellWorld world)
	{
		if (_queued.Count == 0)
			return;
		var queued = new (int, int)[_queued.Count];
		_queued.CopyTo(queued);
		_queued.Clear();
		foreach (var (tx, ty) in queued)
			if (LiquidAt(tx, ty, out _) != 0)
				world.Disturb(tx, ty);
	}
}
