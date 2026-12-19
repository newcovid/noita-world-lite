using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Shared storage message bodies after the outer session has authenticated the sender.</summary>
internal static class PotionStorageWire
{
	private enum Kind : byte { Request = 1, Prepared, Staged, Published, Resume, Opened, Prepare, Stage, Publish, Decline, InventoryRequest, Sort, OpenBatchRequest, NearbySegment, NearbyRequest, NearbyFence }

	internal abstract record ServerInput;
	internal enum OpenBatch : byte { Loot = 1, Deposit, QuickStack }

	internal sealed record Request(Guid Open, Guid Group, byte Slot, TagCompound ActualCursor = null, int RoleSlot = -1,
		OpenBatch? Batch = null) : ServerInput;
	internal abstract record Receipt(Guid Group, string Native, string Sidecar, string RoleJournal) : ServerInput;
	internal sealed record Prepared(Guid Group, string Native, string Sidecar, string RoleJournal) : Receipt(Group, Native, Sidecar, RoleJournal);
	internal sealed record Staged(Guid Group, string Native, string Sidecar, string RoleJournal) : Receipt(Group, Native, Sidecar, RoleJournal);
	internal sealed record Published(Guid Group, string Native, string Sidecar, string RoleJournal) : Receipt(Group, Native, Sidecar, RoleJournal);
	internal sealed record Resume(Guid Group) : ServerInput;
	internal sealed record Sort(Guid Open) : ServerInput;
	internal sealed record NearbySegment(Guid Batch, ushort Sequence, byte[] Prefix) : ServerInput;
	internal sealed record NearbyRequest(Guid Batch, ushort Sequence, Guid Group, int RoleSlot, TagCompound Item) : ServerInput;

	internal abstract record ClientInput;
	internal sealed record Opened(Guid World, Guid Open, int X, int Y) : ClientInput;
	internal sealed record Prepare(TagCompound Ledger) : ClientInput;
	internal sealed record Stage(TagCompound Ledger) : ClientInput;
	internal sealed record Publish(TagCompound Ledger) : ClientInput;
	internal sealed record Decline(Guid Group) : ClientInput;
	internal sealed record NearbyFence(Guid Batch, ushort Sequence, string[] Results) : ClientInput;

	internal static byte[] Encode(ServerInput input)
	{
		using var buffer = new MemoryStream();
		using var writer = new BinaryWriter(buffer);
		switch (input) {
			case Request request:
				writer.Write((byte)(request.Batch != null ? Kind.OpenBatchRequest : request.RoleSlot < 0 ? Kind.Request : Kind.InventoryRequest));
				WriteId(writer, request.Open);
				WriteId(writer, request.Group);
				writer.Write(ValidateSlot(request.Slot));
				if (request.Batch is { } batch) {
					writer.Write((byte)ValidateBatch(batch));
					writer.Write(ValidateBatchRoleSlot(batch, request.RoleSlot));
				}
				else if (request.RoleSlot != PotionStorageCarrier.Cursor) writer.Write(ValidateRoleSlot(request.RoleSlot));
				WriteTag(writer, request.ActualCursor, optional: true);
				break;
			case Receipt receipt:
				writer.Write((byte)(receipt switch {
					Prepared => Kind.Prepared, Staged => Kind.Staged, Published => Kind.Published,
					_ => throw new InvalidDataException("unknown storage receipt"),
				}));
				WriteId(writer, receipt.Group);
				WriteDigest(writer, receipt.Native);
				WriteDigest(writer, receipt.Sidecar);
				WriteDigest(writer, receipt.RoleJournal);
				break;
			case Resume resume:
				writer.Write((byte)Kind.Resume);
				WriteId(writer, resume.Group);
				break;
			case Sort sort:
				writer.Write((byte)Kind.Sort);
				WriteId(writer, sort.Open);
				break;
			case NearbySegment segment:
				writer.Write((byte)Kind.NearbySegment);
				WriteId(writer, segment.Batch);
				writer.Write(segment.Sequence);
				ValidatePrefix(segment.Prefix);
				writer.Write((byte)segment.Prefix.Length);
				writer.Write(segment.Prefix);
				break;
			case NearbyRequest request:
				writer.Write((byte)Kind.NearbyRequest);
				WriteId(writer, request.Batch);
				writer.Write(request.Sequence);
				WriteId(writer, request.Group);
				writer.Write(ValidateNearbySlot(request.RoleSlot));
				WriteTag(writer, request.Item);
				break;
			default:
				throw new InvalidDataException("unknown storage request");
		}
		return buffer.ToArray();
	}

	internal static byte[] Encode(ClientInput input)
	{
		using var buffer = new MemoryStream();
		using var writer = new BinaryWriter(buffer);
		switch (input) {
			case Opened opened:
				writer.Write((byte)Kind.Opened);
				WriteId(writer, opened.World);
				WriteId(writer, opened.Open);
				writer.Write(ValidateCoordinate(opened.X));
				writer.Write(ValidateCoordinate(opened.Y));
				break;
			case Prepare prepare:
				writer.Write((byte)Kind.Prepare);
				WriteTag(writer, prepare.Ledger);
				break;
			case Stage stage:
				writer.Write((byte)Kind.Stage);
				WriteTag(writer, stage.Ledger);
				break;
			case Publish publish:
				writer.Write((byte)Kind.Publish);
				WriteTag(writer, publish.Ledger);
				break;
			case Decline decline:
				writer.Write((byte)Kind.Decline);
				WriteId(writer, decline.Group);
				break;
			case NearbyFence fence:
				writer.Write((byte)Kind.NearbyFence);
				WriteId(writer, fence.Batch);
				writer.Write(fence.Sequence);
				if (fence.Results.Length > 80) throw new InvalidDataException("invalid nearby fence length");
				writer.Write((byte)fence.Results.Length);
				foreach (string digest in fence.Results) {
					writer.Write(digest != null);
					if (digest != null) WriteDigest(writer, digest);
				}
				break;
			default:
				throw new InvalidDataException("unknown storage response");
		}
		return buffer.ToArray();
	}

	internal static ServerInput DecodeToServer(byte[] body)
	{
		using var reader = Reader(body);
		Kind kind = (Kind)reader.ReadByte();
		ServerInput input = kind switch {
			Kind.Request or Kind.InventoryRequest or Kind.OpenBatchRequest => ReadRequest(reader, kind),
			Kind.Prepared or Kind.Staged or Kind.Published => ReadReceipt(reader, kind),
			Kind.Resume => new Resume(ReadId(reader)),
			Kind.Sort => new Sort(ReadId(reader)),
			Kind.NearbySegment => ReadSegment(reader),
			Kind.NearbyRequest => new NearbyRequest(ReadId(reader), reader.ReadUInt16(), ReadId(reader),
				ValidateNearbySlot(reader.ReadByte()), ReadTag(reader)),
			_ => throw new InvalidDataException("storage message direction or kind"),
		};
		Protocol.End(reader);
		return input;
	}

	internal static ClientInput DecodeToClient(byte[] body)
	{
		using var reader = Reader(body);
		ClientInput input = (Kind)reader.ReadByte() switch {
			Kind.Opened => new Opened(ReadId(reader), ReadId(reader), ValidateCoordinate(reader.ReadUInt16()), ValidateCoordinate(reader.ReadUInt16())),
			Kind.Prepare => new Prepare(ReadTag(reader)),
			Kind.Stage => new Stage(ReadTag(reader)),
			Kind.Publish => new Publish(ReadTag(reader)),
			Kind.Decline => new Decline(ReadId(reader)),
			Kind.NearbyFence => ReadFence(reader),
			_ => throw new InvalidDataException("storage message direction or kind"),
		};
		Protocol.End(reader);
		return input;
	}

	private static Request ReadRequest(BinaryReader reader, Kind kind)
	{
		Guid open = ReadId(reader), group = ReadId(reader);
		byte slot = ValidateSlot(reader.ReadByte());
		OpenBatch? batch = kind == Kind.OpenBatchRequest ? ValidateBatch((OpenBatch)reader.ReadByte()) : null;
		int roleSlot = batch is { } value ? ValidateBatchRoleSlot(value, reader.ReadByte()) :
			kind == Kind.InventoryRequest ? ValidateRoleSlot(reader.ReadByte()) : PotionStorageCarrier.Cursor;
		return new(open, group, slot, ReadTag(reader, optional: true), roleSlot, batch);
	}

	private static NearbySegment ReadSegment(BinaryReader reader)
	{
		Guid batch = ReadId(reader);
		ushort sequence = reader.ReadUInt16();
		byte[] slots = Protocol.Bytes(reader, reader.ReadByte());
		ValidatePrefix(slots);
		return new(batch, sequence, slots);
	}

	private static NearbyFence ReadFence(BinaryReader reader)
	{
		Guid batch = ReadId(reader);
		ushort sequence = reader.ReadUInt16();
		byte length = reader.ReadByte();
		if (length > 80) throw new InvalidDataException("invalid nearby fence length");
		var results = new string[length];
		for (int index = 0; index < length; index++)
			if (reader.ReadBoolean()) results[index] = ReadDigest(reader);
		return new(batch, sequence, results);
	}

	private static void ValidatePrefix(byte[] slots)
	{
		if (slots.Length > 80 || slots.Where((slot, index) => slot < 10 || !PotionStorageCarrier.IsValid(slot) ||
			index > 0 && slot <= slots[index - 1]).Any())
			throw new InvalidDataException("invalid nearby native stock order");
	}

	private static byte ValidateNearbySlot(int slot) => slot >= 10 && PotionStorageCarrier.IsValid(slot)
		? (byte)slot : throw new InvalidDataException("invalid nearby stock source");

	private static OpenBatch ValidateBatch(OpenBatch batch) => batch is >= OpenBatch.Loot and <= OpenBatch.QuickStack ? batch :
		throw new InvalidDataException("unknown open native chest batch");

	private static byte ValidateBatchRoleSlot(OpenBatch batch, int slot) =>
		slot >= 0 && PotionStorageCarrier.IsValid(slot) && (batch != OpenBatch.Deposit || !PotionStorageCarrier.IsVoid(slot))
			? (byte)slot : throw new InvalidDataException("invalid open native chest batch carrier");

	private static byte ValidateRoleSlot(int slot) => (uint)slot < 50 ? (byte)slot :
		throw new InvalidDataException("invalid shared storage role carrier");

	private static BinaryReader Reader(byte[] body) =>
		body is { Length: >= 1 and <= Protocol.MaxBody } ? Protocol.Reader(body) :
			throw new InvalidDataException("storage message size");

	private static Receipt ReadReceipt(BinaryReader reader, Kind kind)
	{
		Guid group = ReadId(reader);
		string native = ReadDigest(reader), sidecar = ReadDigest(reader), journal = ReadDigest(reader);
		return kind switch {
			Kind.Prepared => new Prepared(group, native, sidecar, journal),
			Kind.Staged => new Staged(group, native, sidecar, journal),
			Kind.Published => new Published(group, native, sidecar, journal),
			_ => throw new InvalidDataException("unknown storage receipt"),
		};
	}

	private static void WriteId(BinaryWriter writer, Guid id) => writer.Write(ValidateId(id).ToByteArray());
	private static Guid ReadId(BinaryReader reader) => ValidateId(Protocol.Guid(reader));
	private static Guid ValidateId(Guid id) => id != Guid.Empty ? id : throw new InvalidDataException("empty storage identity");
	private static byte ValidateSlot(byte slot) => slot < Chest.maxItems ? slot : throw new InvalidDataException("storage slot");
	private static ushort ValidateCoordinate(int value) => (uint)value < Protocol.MaxWorldSide ? (ushort)value :
		throw new InvalidDataException("storage coordinate");

	private const int DigestBytes = 32;
	private static string ReadDigest(BinaryReader reader) => Convert.ToHexString(Protocol.Bytes(reader, DigestBytes));
	private static void WriteDigest(BinaryWriter writer, string hex)
	{
		if (hex == null || hex.Length != DigestBytes * 2)
			throw new InvalidDataException("storage receipt digest");
		try { writer.Write(Convert.FromHexString(hex)); }
		catch (FormatException error) { throw new InvalidDataException("storage receipt digest", error); }
	}

	private static void WriteTag(BinaryWriter writer, TagCompound tag, bool optional = false)
	{
		if (tag == null) {
			if (!optional) throw new InvalidDataException("missing storage tag");
			writer.Write((ushort)0);
			return;
		}
		using var buffer = new MemoryStream();
		TagIO.ToStream(tag, buffer, compress: false);
		if (buffer.Length > Protocol.MaxBody - writer.BaseStream.Position - sizeof(ushort))
			throw new InvalidDataException("storage tag size");
		var data = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
		CheckTag(data);
		writer.Write((ushort)data.Length);
		writer.Write(data);
	}

	private static TagCompound ReadTag(BinaryReader reader, bool optional = false)
	{
		int length = reader.ReadUInt16();
		if (optional && length == 0) return null;
		byte[] data = Protocol.Bytes(reader, length);
		CheckTag(data);
		using var buffer = new MemoryStream(data, writable: false);
		TagCompound tag;
		try { tag = TagIO.FromStream(buffer, compressed: false); }
		catch (Exception error) when (error is IOException or ArgumentException) {
			throw new InvalidDataException("invalid storage tag", error);
		}
		if (buffer.Position != buffer.Length)
			throw new InvalidDataException("trailing storage tag");
		return tag;
	}

	private static void CheckTag(ReadOnlySpan<byte> data)
	{
		var frame = new TagFrame(data);
		if (frame.Byte() != 10 || frame.Short() != 0)
			throw new InvalidDataException("expected one unnamed compound");
		frame.Payload(10, 0);
		if (!frame.Empty)
			throw new InvalidDataException("trailing storage tag");
	}

	// Installed TagIO allocates collections from their declared counts, even when the body is short.
	// Bound that work and its recursive stack before running the actual tML deserializer.
	private ref struct TagFrame(ReadOnlySpan<byte> data)
	{
		private const int MaxDepth = 64;
		private ReadOnlySpan<byte> _remaining = data;
		internal bool Empty => _remaining.IsEmpty;
		internal byte Byte() => Take(1)[0];
		internal short Short() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
		private int Int() => BinaryPrimitives.ReadInt32BigEndian(Take(4));

		private ReadOnlySpan<byte> Take(int count)
		{
			if ((uint)count > (uint)_remaining.Length)
				throw new InvalidDataException("truncated storage tag");
			var part = _remaining[..count];
			_remaining = _remaining[count..];
			return part;
		}

		private void Array(int width)
		{
			int count = Int();
			CheckCount(count, width);
			Take(count * width);
		}

		private void CheckCount(int count, int minimumBytes)
		{
			if ((uint)count > (uint)(_remaining.Length / minimumBytes))
				throw new InvalidDataException("storage tag collection length");
		}

		private static int MinimumBytes(byte kind) => kind switch {
			1 or 10 => 1, 2 or 8 => 2, 3 or 5 or 7 or 11 => 4, 4 or 6 => 8, 9 => 5,
			_ => throw new InvalidDataException("storage tag type"),
		};

		internal void Payload(byte kind, int depth)
		{
			if (depth > MaxDepth)
				throw new InvalidDataException("storage tag nesting");
			switch (kind) {
				case 1: case 2: case 3: case 4: case 5: case 6:
					Take(MinimumBytes(kind));
					break;
				case 7: Array(1); break;
				case 8: Take(Short()); break;
				case 9:
					byte element = Byte();
					int count = Int();
					CheckCount(count, MinimumBytes(element));
					for (int i = 0; i < count; i++)
						Payload(element, depth + 1);
					break;
				case 10:
					byte field;
					while ((field = Byte()) != 0) {
						Take(Short());
						Payload(field, depth + 1);
					}
					break;
				case 11: Array(4); break;
				default: throw new InvalidDataException("storage tag type");
			}
		}
	}
}
