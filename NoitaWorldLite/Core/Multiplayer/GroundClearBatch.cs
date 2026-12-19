using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct ClearedGroundTile(ushort X, ushort Y, ushort Type);

/// <summary>Server-confirmed foreground clears sent separately from the bulk chunk snapshot.</summary>
public sealed record GroundClearBatch(uint Revision, ClearedGroundTile[] Tiles)
{
	public const int MaxTiles = 256;

	public void Write(BinaryWriter writer)
	{
		writer.Write(Revision);
		WriteTiles(writer, Tiles);
	}

	internal static void WriteTiles(BinaryWriter writer, ClearedGroundTile[] tiles)
	{
		writer.Write((ushort)tiles.Length);
		foreach (var tile in tiles) {
			writer.Write(tile.X);
			writer.Write(tile.Y);
			writer.Write(tile.Type);
		}
	}

	public static GroundClearBatch Read(BinaryReader reader, int width, int height, int types)
	{
		uint revision = reader.ReadUInt32();
		if (revision == 0) throw new InvalidDataException("ground clear revision");
		return new(revision, ReadTiles(reader, width, height, types));
	}

	internal static ClearedGroundTile[] ReadTiles(BinaryReader reader, int width, int height, int types)
	{
		int count = reader.ReadUInt16();
		if (count is < 1 or > MaxTiles)
			throw new InvalidDataException("ground clear header");
		var tiles = new ClearedGroundTile[count];
		var seen = new HashSet<(ushort X, ushort Y)>();
		for (int i = 0; i < count; i++) {
			var tile = new ClearedGroundTile(reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16());
			if (tile.X >= width || tile.Y >= height || tile.Type >= types || !seen.Add((tile.X, tile.Y)))
				throw new InvalidDataException("ground clear tile");
			tiles[i] = tile;
		}
		return tiles;
	}
}

/// <summary>Prevents a bulk snapshot captured before a foreground clear from restoring that tile.</summary>
public sealed class GroundClearFence
{
	private const int Capacity = 8192;
	private readonly Dictionary<(int X, int Y), uint> _cleared = new();
	private readonly List<(int X, int Y)> _obsolete = new();

	public bool TryAdvance(int x, int y, uint clear, uint snapshot)
	{
		if (clear <= snapshot) return false;
		var position = (x, y);
		if (_cleared.TryGetValue(position, out uint previous)) {
			if (clear <= previous) return false;
		}
		else if (_cleared.Count == Capacity) return false;
		_cleared[position] = clear;
		return true;
	}

	public bool AheadOf(int x, int y, uint revision) =>
		_cleared.Count > 0 && _cleared.TryGetValue((x, y), out uint clear) && clear > revision;

	public void Prune(Func<int, int, uint> snapshotRevision)
	{
		foreach (var (position, clear) in _cleared) {
			uint snapshot = snapshotRevision(position.X, position.Y);
			if (snapshot == 0 || snapshot >= clear) _obsolete.Add(position);
		}
		foreach (var position in _obsolete) _cleared.Remove(position);
		_obsolete.Clear();
	}

	public void Clear() => _cleared.Clear();
}
