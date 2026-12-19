using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>
/// Electrified cells for a client (MP S3): the cells the server's electricity walkers stamped on one matter frame, and where
/// walkers made their first step's spark sound, around the client's player. The client lays the stamps over its matter
/// copy when the copy reaches that frame (<see cref="Electricity.Inject"/>), so it draws the server's electrified cells and
/// plays the sound with them; no walker runs on a client. Cells are grouped by 64×64 block (the matter chunks) as sorted
/// indices inside the block, each written as the gap from the one before (a byte for gaps under 128).
/// </summary>
public sealed class SparkBatch
{
	public const int MaxCells = 8192, MaxRegions = 512, MaxSounds = 64;

	public long Frame;
	/// <summary>Blocks (chunk coordinates) and the cells stamped in each (indices y × 64 + x, ascending, no repeats).</summary>
	public readonly List<(ushort CX, ushort CY, ushort[] Cells)> Regions = new();
	/// <summary>Where walkers took their first step (cells).</summary>
	public readonly List<(float X, float Y)> Sounds = new();

	public int CellCount
	{
		get {
			int n = 0;
			foreach (var r in Regions)
				n += r.Cells.Length;
			return n;
		}
	}

	public bool Empty => Regions.Count == 0 && Sounds.Count == 0;

	/// <summary>Stamped cells over the limits (<see cref="MaxCells"/>, <see cref="MaxRegions"/>) left out of the batch (not sent).</summary>
	public int Dropped;

	/// <summary>
	/// Stamped cells (x, y in cells) grouped into blocks; repeats count once. Past <see cref="MaxCells"/> cells or
	/// <see cref="MaxRegions"/> blocks the rest are left out: the ones farthest from <paramref name="near"/> when it is given.
	/// </summary>
	public static SparkBatch Of(long frame, IEnumerable<(int X, int Y)> cells, IEnumerable<(float X, float Y)> sounds = null, (float X, float Y)? near = null)
	{
		var b = new SparkBatch { Frame = frame };
		var blocks = new SortedDictionary<long, SortedSet<ushort>>();
		int n = 0, offered = 0;
		var distinct = new HashSet<(int, int)>(cells);
		IEnumerable<(int X, int Y)> order = distinct;
		if (near is var (nx, ny) && distinct.Count > MaxCells)
			order = distinct.OrderBy(c => (c.Item1 - nx) * (c.Item1 - nx) + (c.Item2 - ny) * (c.Item2 - ny));
		foreach (var (x, y) in order) {
			offered++;
			if (x < 0 || y < 0 || (x >> CellChunk.Bits) > ushort.MaxValue || (y >> CellChunk.Bits) > ushort.MaxValue)
				continue;
			long key = (long)(y >> CellChunk.Bits) << 16 | (uint)(x >> CellChunk.Bits);
			if (!blocks.TryGetValue(key, out var set)) {
				if (blocks.Count == MaxRegions)
					continue;
				blocks[key] = set = new SortedSet<ushort>();
			}
			if (n < MaxCells && set.Add((ushort)((y & CellChunk.Mask) << CellChunk.Bits | x & CellChunk.Mask)))
				n++;
		}
		foreach (var (key, set) in blocks)
			if (set.Count > 0)
				b.Regions.Add(((ushort)(key & 0xFFFF), (ushort)(key >> 16), new List<ushort>(set).ToArray()));
		b.Dropped = offered - b.CellCount;
		if (sounds != null)
			foreach (var s in sounds)
				if (b.Sounds.Count < MaxSounds && MathF.Abs(s.X) <= 1e7f && MathF.Abs(s.Y) <= 1e7f)
					b.Sounds.Add(s);
		return b;
	}

	public void Write(BinaryWriter w)
	{
		w.Write(Frame);
		w.Write((ushort)Regions.Count);
		foreach (var (cx, cy, cells) in Regions) {
			w.Write(cx);
			w.Write(cy);
			w.Write((ushort)cells.Length);
			int last = -1;
			foreach (ushort c in cells) {
				int gap = c - last - 1;
				if (gap < 0x80)
					w.Write((byte)gap);
				else {
					w.Write((byte)(0x80 | gap >> 8));
					w.Write((byte)gap);
				}
				last = c;
			}
		}
		w.Write((byte)Sounds.Count);
		foreach (var (x, y) in Sounds) {
			w.Write(x);
			w.Write(y);
		}
	}

	/// <summary>A batch for a world <paramref name="chunksX"/> × <paramref name="chunksY"/> chunks large.</summary>
	public static SparkBatch Read(BinaryReader r, int chunksX, int chunksY)
	{
		var b = new SparkBatch { Frame = r.ReadInt64() };
		if (b.Frame < 0)
			throw new InvalidDataException("spark frame");
		int regions = r.ReadUInt16(), total = 0;
		if (regions > MaxRegions)
			throw new InvalidDataException("spark regions");
		for (int i = 0; i < regions; i++) {
			ushort cx = r.ReadUInt16(), cy = r.ReadUInt16();
			int n = r.ReadUInt16();
			total += n;
			if (cx >= chunksX || cy >= chunksY || n == 0 || total > MaxCells)
				throw new InvalidDataException("spark region");
			var cells = new ushort[n];
			int last = -1;
			for (int k = 0; k < n; k++) {
				int gap = r.ReadByte();
				if ((gap & 0x80) != 0)
					gap = (gap & 0x7F) << 8 | r.ReadByte();
				last += gap + 1;
				if (last >= CellChunk.Area)
					throw new InvalidDataException("spark cell");
				cells[k] = (ushort)last;
			}
			b.Regions.Add((cx, cy, cells));
		}
		int sounds = r.ReadByte();
		if (sounds > MaxSounds)
			throw new InvalidDataException("spark sounds");
		for (int i = 0; i < sounds; i++)
			b.Sounds.Add((Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e7f)));
		return b;
	}
}
