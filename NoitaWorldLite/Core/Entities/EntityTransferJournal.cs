using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace NoitaWorld.Core.Entities;

public enum EntityTransferPhase : byte { Owned, Prepared, Received, Committed, Returned }

/// <summary>Single-writer, single-player ownership record. A durable commit is the linearization point. Prepared or
/// received payloads cannot interact; rollback first persists Returned. Older tokens cannot change newer ownership.</summary>
public sealed class EntityTransferJournal
{
	public sealed record Record(Guid Owner, long Revision, Guid Transfer, EntityTransferPhase Phase, int Source, int Destination, byte[] Snapshot, float TargetX = 0, float TargetY = 0)
	{
		public int World => Phase == EntityTransferPhase.Committed ? Destination : Source;
		public bool Pending => Phase is EntityTransferPhase.Prepared or EntityTransferPhase.Received;
		public bool HasArrivalAnchor => Phase == EntityTransferPhase.Committed || Phase == EntityTransferPhase.Owned && (TargetX != 0 || TargetY != 0);
	}
	public Record Current { get; private set; }
	private readonly Action<Record> _persist;
	public EntityTransferJournal(Action<Record> persist, Record current = null) { _persist = persist; Current = current; if (current != null) Validate(current); }
	private void Store(Record next) { Validate(next); _persist(next); Current = next; }
	public void Own(Guid owner, int world, byte[] snapshot)
	{
		if (Current != null) throw new InvalidOperationException("ownership already exists");
		Store(new(owner, 0, Guid.Empty, EntityTransferPhase.Owned, world, world, snapshot));
	}
	public void Enroll(int world, byte[] snapshot)
	{
		if (Current == null || Current.Pending || EntityTransferCodec.Decode(Current.Snapshot).Nodes.Count != 0)
			throw new InvalidOperationException("existing carried graph has not been retired");
		Store(new(Current.Owner, checked(Current.Revision + 1), Guid.Empty, EntityTransferPhase.Owned, world, world, snapshot));
	}
	public Record Prepare(Guid transfer, long expectedRevision, int source, int target, byte[] snapshot)
	{
		if (transfer == Guid.Empty || source == target || Current == null) throw new InvalidOperationException("invalid transfer");
		if (Current.Transfer == transfer) {
			if (Current.Source != source || Current.Destination != target || !snapshot.AsSpan().SequenceEqual(Current.Snapshot)) throw new InvalidOperationException("conflicting transfer retry");
			return Current;
		}
		if (Current.Revision != expectedRevision || Current.Pending || Current.World != source) throw new InvalidOperationException("source revision is not the current owner");
		Store(new(Current.Owner, checked(Current.Revision + 1), transfer, EntityTransferPhase.Prepared, source, target, snapshot));
		return Current;
	}
	public bool Receive(Guid transfer, long revision, float targetX, float targetY)
	{
		if (!Matches(transfer, revision) || !float.IsFinite(targetX) || !float.IsFinite(targetY)) return false;
		if (Current.Phase == EntityTransferPhase.Received) return Current.TargetX == targetX && Current.TargetY == targetY;
		if (Current.Phase != EntityTransferPhase.Prepared) return false;
		Store(Current with { Phase = EntityTransferPhase.Received, TargetX = targetX, TargetY = targetY }); return true;
	}
	public bool Commit(Guid transfer, long revision) => Advance(transfer, revision, EntityTransferPhase.Received, EntityTransferPhase.Committed);
	private bool Advance(Guid transfer, long revision, EntityTransferPhase from, EntityTransferPhase to)
	{
		if (!Matches(transfer, revision)) return false;
		if (Current.Phase == to) return true;
		if (Current.Phase != from) return false;
		Store(Current with { Phase = to }); return true;
	}
	public bool Return(Guid transfer, long revision)
	{
		if (!Matches(transfer, revision)) return false;
		if (Current.Phase == EntityTransferPhase.Returned) return true;
		if (!Current.Pending) return false; // a committed target must never be recreated at source
		Store(Current with { Phase = EntityTransferPhase.Returned }); return true;
	}
	public void Checkpoint(int world, byte[] snapshot)
	{
		if (Current == null || Current.Pending || Current.World != world) throw new InvalidOperationException("checkpoint from inactive owner");
		var graph = EntityTransferCodec.Decode(snapshot);
		Store(Current with { Snapshot = snapshot, TargetX = graph.OriginX, TargetY = graph.OriginY });
	}
	private bool Matches(Guid transfer, long revision) => transfer != Guid.Empty && Current?.Transfer == transfer && Current.Revision == revision;
	/// <summary>NG+ retains carried inventory after every old world has closed. Relative graph and native private state
	/// stay unchanged; only the recovery anchor moves to the retained main world. Old-round files remain recovery evidence.</summary>
	public static Record ForNewRound(Record prior, byte[] snapshot, float x, float y)
	{
		var next = new Record(prior.Owner, checked(prior.Revision + 1), Guid.Empty, EntityTransferPhase.Owned, 0, 0, snapshot, x, y);
		Validate(next); return next;
	}
	public static void Save(string path, Record record) { Validate(record); Write(path, record); }
	private static void Validate(Record r)
	{
		if (r.Owner == Guid.Empty || r.Revision < 0 || !float.IsFinite(r.TargetX) || !float.IsFinite(r.TargetY) || !Enum.IsDefined(r.Phase) || r.Phase != EntityTransferPhase.Owned && (r.Transfer == Guid.Empty || r.Source == r.Destination))
			throw new InvalidDataException("transfer journal header");
		if (EntityTransferCodec.Decode(r.Snapshot).Owner != r.Owner) throw new InvalidDataException("transfer journal owner");
	}

	/// <summary>One checksum-protected record, replaced only after a flushed temporary file on the same volume.
	/// Corruption is an unknown outcome and is never interpreted as permission to recover at source.</summary>
	public static EntityTransferJournal Open(string path)
	{
		Record current = File.Exists(path) ? Read(path) : null;
		return new(r => Write(path, r), current);
	}
	public static Record Read(string path)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		if (stream.Length > EntityTransferSnapshot.MaxBytes + 128) throw new InvalidDataException("transfer journal size");
		using var r = new BinaryReader(stream, Encoding.UTF8, true);
		if (r.ReadInt32() != 0x4E57544A || r.ReadInt32() != 1) throw new InvalidDataException("transfer journal version");
		byte[] expected = EntityTransferCodec.Bytes(r, 32), bytes = EntityTransferCodec.Bytes(r, checked((int)(stream.Length - stream.Position)));
		if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(bytes))) throw new InvalidDataException("transfer journal checksum");
		using var payload = new MemoryStream(bytes, false); using var b = new BinaryReader(payload);
		var record = new Record(EntityTransferCodec.Guid(b), b.ReadInt64(), EntityTransferCodec.Guid(b), (EntityTransferPhase)b.ReadByte(), b.ReadInt32(), b.ReadInt32(),
			EntityTransferCodec.Bytes(b, EntityTransferCodec.Count(b, EntityTransferSnapshot.MaxBytes)), b.ReadSingle(), b.ReadSingle());
		if (payload.Position != payload.Length) throw new InvalidDataException("transfer journal trailing bytes");
		Validate(record); return record;
	}
	private static void Write(string path, Record record)
	{
		using var payload = new MemoryStream();
		using (var b = new BinaryWriter(payload, Encoding.UTF8, true)) {
			EntityTransferCodec.Guid(b, record.Owner); b.Write(record.Revision); EntityTransferCodec.Guid(b, record.Transfer);
			b.Write((byte)record.Phase); b.Write(record.Source); b.Write(record.Destination); b.Write(record.Snapshot.Length); b.Write(record.Snapshot); b.Write(record.TargetX); b.Write(record.TargetY);
		}
		byte[] data = payload.ToArray();
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		string temp = path + "." + System.Guid.NewGuid().ToString("N") + ".tmp";
		try {
			using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)) {
				using var writer = new BinaryWriter(output, Encoding.UTF8, true);
				writer.Write(0x4E57544A); writer.Write(1); writer.Write(SHA256.HashData(data)); writer.Write(data); writer.Flush(); output.Flush(true);
			}
			File.Move(temp, path, true);
		}
		finally { if (File.Exists(temp)) File.Delete(temp); }
	}
}
