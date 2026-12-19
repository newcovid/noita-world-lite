using System;
using System.IO;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Items;

internal static class MagicStorageCorePacket
{
	// The original Core fits the stock 16-bit transport. The transaction adds a small receipt envelope.
	private const int Maximum = ushort.MaxValue + 4096;
	private const int ChunkHeader = 9;
	private const int ChunkBytes = Protocol.MaxBody - ChunkHeader;
	private static readonly ConditionalWeakTable<NetworkPeer, Inbound> Pending = new();

	private sealed class Inbound
	{
		internal byte Step;
		internal byte[] Buffer;
		internal int Read;
	}

	internal static bool Send(NetworkPeer peer, PacketKind kind, byte step, TagCompound tag)
	{
		using var stream = new MemoryStream();
		TagIO.ToStream(tag, stream, compress: false);
		if (stream.Length > Maximum) return false;
		byte[] bytes = stream.GetBuffer();
		int size = (int)stream.Length;
		for (int position = 0; position < size; position += ChunkBytes) {
			int offset = position, count = Math.Min(ChunkBytes, size - offset);
			NetworkSession.Send(peer, kind, writer => {
				writer.Write(step);
				writer.Write(size);
				writer.Write(offset);
				writer.Write(bytes, offset, count);
			});
		}
		return true;
	}

	internal static TagCompound Read(NetworkPeer peer, byte step, BinaryReader reader)
	{
		int length = reader.ReadInt32(), offset = reader.ReadInt32();
		int available = checked((int)(reader.BaseStream.Length - reader.BaseStream.Position));
		if (length is <= 0 or > Maximum || offset < 0 || offset >= length || offset % ChunkBytes != 0 ||
			available != Math.Min(ChunkBytes, length - offset))
			throw new InvalidDataException("Invalid Core checkpoint fragment.");
		var incoming = Pending.GetOrCreateValue(peer);
		lock (incoming) {
			if (offset == 0) {
				incoming.Step = step;
				incoming.Buffer = new byte[length];
				incoming.Read = 0;
			}
			if (incoming.Step != step || incoming.Buffer?.Length != length || incoming.Read != offset)
				throw new InvalidDataException("The Core checkpoint fragment does not continue the current transfer.");
			reader.BaseStream.ReadExactly(incoming.Buffer, offset, available);
			incoming.Read += available;
			if (incoming.Read != length) return null;
			using var stream = new MemoryStream(incoming.Buffer, writable: false);
			incoming.Buffer = null;
			var tag = TagIO.FromStream(stream, compressed: false);
			return tag != null && stream.Position == stream.Length ? tag :
				throw new InvalidDataException("Incomplete Core checkpoint.");
		}
	}
}
