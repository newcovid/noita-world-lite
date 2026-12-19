using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Names an exact operation's projection, or the physical page used to release an entire input.</summary>
internal readonly record struct CastMatterReceipt(CastEventKey Event, ChunkKey Page, uint Revision, long Frame, ulong Hash)
{
	internal const int PerPacket = 384;
	internal const int MaxRowBytes = 1 + 16 + sizeof(uint) + 2 * sizeof(ushort) + sizeof(uint) + sizeof(long) + sizeof(ulong) + 2 * sizeof(ulong);
	internal bool Terminal { get; init; }
	[Flags] private enum Changed : byte { Input = 1, Page = 2, PathHigh = 4, Terminal = 8, All = Input | Page | PathHigh }

	/// <summary>Orders terminal seals first (their non-terminal writes have already been sent) and groups rows by
	/// page/cast/path-high so delta encoding stays near 9 bytes per member instead of 37-61 bytes.</summary>
	internal static int CompareForBatch(CastMatterReceipt a, CastMatterReceipt b)
	{
		int cmp = b.Terminal.CompareTo(a.Terminal);
		if (cmp != 0) return cmp;
		cmp = a.Page.X.CompareTo(b.Page.X);
		if (cmp != 0) return cmp;
		cmp = a.Page.Y.CompareTo(b.Page.Y);
		if (cmp != 0) return cmp;
		cmp = a.Revision.CompareTo(b.Revision);
		if (cmp != 0) return cmp;
		cmp = a.Frame.CompareTo(b.Frame);
		if (cmp != 0) return cmp;
		cmp = a.Hash.CompareTo(b.Hash);
		if (cmp != 0) return cmp;
		cmp = a.Event.Cast.Input.CompareTo(b.Event.Cast.Input);
		if (cmp != 0) return cmp;
		cmp = a.Event.Cast.Wand.CompareTo(b.Event.Cast.Wand);
		if (cmp != 0) return cmp;
		cmp = a.Event.Cast.ActorSession.CompareTo(b.Event.Cast.ActorSession);
		if (cmp != 0) return cmp;
		cmp = a.Event.Cast.WorldSession.CompareTo(b.Event.Cast.WorldSession);
		if (cmp != 0) return cmp;
		cmp = a.Event.PathHigh.CompareTo(b.Event.PathHigh);
		return cmp != 0 ? cmp : a.Event.PathLow.CompareTo(b.Event.PathLow);
	}

	internal static int PackBatch(List<CastMatterReceipt> rows, int start, int maxBodyBytes, out int bodyBytes)
	{
		bodyBytes = 0;
		if (start < 0 || start >= rows.Count || maxBodyBytes < sizeof(ushort) + MaxRowBytes) return 0;
		int limit = Math.Min(PerPacket, rows.Count - start);
		int used = sizeof(ushort);
		CastMatterReceipt previous = default;
		int count = 0;
		for (int i = 0; i < limit; i++) {
			var row = rows[start + i];
			int rowBytes = 1 + sizeof(ulong);
			if (i == 0 || previous.Event.Cast != row.Event.Cast) rowBytes += 16 + sizeof(uint);
			if (i == 0 || previous.Page != row.Page || previous.Revision != row.Revision || previous.Frame != row.Frame || previous.Hash != row.Hash)
				rowBytes += 2 * sizeof(ushort) + sizeof(uint) + sizeof(long) + sizeof(ulong);
			if (i == 0 || previous.Event.PathHigh != row.Event.PathHigh) rowBytes += sizeof(ulong);
			if (used + rowBytes > maxBodyBytes) break;
			used += rowBytes;
			previous = row;
			count++;
		}
		bodyBytes = count > 0 ? used : 0;
		return count;
	}

	// The authenticated stream supplies the world and actor. Keep every source path and its
	// order, sharing the capture metadata among consecutive rows of the same physical page.
	internal static void WriteBatch(BinaryWriter writer, List<CastMatterReceipt> rows, int start, int count, Guid world, uint actor)
	{
		if (count is < 1 or > PerPacket || start < 0 || start > rows.Count - count)
			throw new ArgumentOutOfRangeException(nameof(count));
		writer.Write((ushort)count);
		CastMatterReceipt previous = default;
		for (int i = 0; i < count; i++) {
			var row = rows[start + i];
			var key = row.Event.Cast;
			var changed = i == 0 ? Changed.All : (Changed)0;
			if (row.Terminal) {
				if (row.Event != CastEventKey.Root(key)) throw new InvalidDataException("cast matter terminal identity");
				changed |= Changed.Terminal;
			}
			if (previous.Event.Cast != key) changed |= Changed.Input;
			if (previous.Page != row.Page || previous.Revision != row.Revision || previous.Frame != row.Frame || previous.Hash != row.Hash)
				changed |= Changed.Page;
			if (previous.Event.PathHigh != row.Event.PathHigh) changed |= Changed.PathHigh;
			writer.Write((byte)changed);
			if ((changed & Changed.Input) != 0) {
				if (key.WorldSession != world || key.ActorSession != actor || !key.IsValid) throw new InvalidDataException("cast matter owner");
				writer.Write(key.Wand.ToByteArray());
				writer.Write(key.Input);
			}
			if ((changed & Changed.Page) != 0) {
				row.Page.Write(writer); writer.Write(row.Revision); writer.Write(row.Frame); writer.Write(row.Hash);
			}
			if ((changed & Changed.PathHigh) != 0) writer.Write(row.Event.PathHigh);
			writer.Write(row.Event.PathLow);
			previous = row;
		}
	}

	internal static void ReadBatch(BinaryReader reader, Guid world, uint actor, int width, int height, List<CastMatterReceipt> rows)
	{
		rows.Clear();
		int count = reader.ReadUInt16();
		if (count is < 1 or > PerPacket) throw new InvalidDataException("cast matter capture count");
		CastMatterReceipt row = default;
		CastInputKey input = default;
		ulong high = 0;
		for (int i = 0; i < count; i++) {
			var changed = (Changed)reader.ReadByte();
			if ((changed & ~(Changed.All | Changed.Terminal)) != 0 || i == 0 && (changed & Changed.All) != Changed.All)
				throw new InvalidDataException("cast matter header");
			if ((changed & Changed.Input) != 0) {
				input = new(world, actor, Protocol.Guid(reader), reader.ReadUInt32());
				if (!input.IsValid) throw new InvalidDataException("cast matter owner");
			}
			if ((changed & Changed.Page) != 0) {
				row = new(default, ChunkKey.Read(reader, width, height), reader.ReadUInt32(), reader.ReadInt64(), reader.ReadUInt64());
				if (row.Revision == 0 || row.Frame < 0) throw new InvalidDataException("invalid cast matter capture");
			}
			if ((changed & Changed.PathHigh) != 0) high = reader.ReadUInt64();
			var key = new CastEventKey(input, high, reader.ReadUInt64());
			bool terminal = (changed & Changed.Terminal) != 0;
			if (terminal && key != CastEventKey.Root(input)) throw new InvalidDataException("cast matter terminal identity");
			rows.Add(row with { Event = key, Terminal = terminal });
		}
		Protocol.End(reader);
	}

	internal bool Applied(ChunkProjection page) => page != null && (page.Revision > Revision ||
		page.Revision == Revision && page.Hash == Hash);
}
