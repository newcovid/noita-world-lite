using System;
using System.Collections.Generic;
using System.Text.Json;

namespace NoitaWorld.Core.WorldGen;

/// <summary>The main world's dimensions and Terraria choices, copied before a parallel world is generated.</summary>
public sealed record FusedWorldState
{
	public int Width { get; init; }
	public int Height { get; init; }
	public int MapLayoutRevision { get; init; }
	public string MapNativeData { get; init; } = "";
	public WorldGenerator.Kind MapSourceMode { get; init; }
	public int Seed { get; init; }
	public bool Crimson { get; init; }
	public bool Hardmode { get; init; }
	public int Altars { get; init; }
	public int[] Ores { get; init; } = Array.Empty<int>();
	public Dictionary<string, bool> Flags { get; init; } = new();
	public byte[] Save() => JsonSerializer.SerializeToUtf8Bytes(this);
	public static FusedWorldState Load(byte[] bytes) => JsonSerializer.Deserialize<FusedWorldState>(bytes);

	public int ParallelSeed(int index)
	{
		if (!SubworldArea.IsParallel(index))
			throw new ArgumentOutOfRangeException(nameof(index));
		// A fixed integer hash: stable across processes, runtimes and world-entry order.
		uint n = unchecked((uint)Seed ^ (uint)index * 0x9e3779b9u);
		n ^= n >> 16;
		n = unchecked(n * 0x85ebca6bu);
		n ^= n >> 13;
		n = unchecked(n * 0xc2b2ae35u);
		n ^= n >> 16;
		return (int)(n & int.MaxValue);
	}
}
