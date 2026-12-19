using System;
using System.IO;
using System.Security.Cryptography;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Single main-server writer. A server incarnation holds a fenced lease; only a persisted commit moves ownership.</summary>
public sealed class EntityTransferAuthority
{
	public sealed record State(EntityTransferJournal.Record Record, Guid Lease, TravelOrder Order);
	public State Current { get; private set; }
	private readonly Action<State> _persist;
	public EntityTransferAuthority(Action<State> persist, State current = null) { _persist = persist; Current = current; if (current != null) Validate(current); }
	private State Store(State next) { Validate(next); _persist(next); return Current = next; }
	public State Claim(Guid owner, int world, Guid lease, byte[] initial, bool previousLeaseGone)
	{
		if (lease == Guid.Empty) throw new InvalidDataException("empty transfer lease");
		if (Current == null) return Store(new(new(owner, 0, Guid.Empty, EntityTransferPhase.Owned, world, world, initial), lease, new(world, WorldGen.ArrivalKind.Tile, 0, 0, 0, 0, -1)));
		if (Current.Record.Owner != owner) throw new InvalidDataException("transfer claimant");
		if (!Current.Record.Pending && Current.Record.World != world && EntityTransferCodec.Decode(Current.Record.Snapshot).Nodes.Count == 0) {
			if (!previousLeaseGone) throw new InvalidDataException("carrier already has a live lease");
			return Store(new(new(owner, checked(Current.Record.Revision + 1), Guid.Empty, EntityTransferPhase.Owned, world, world, initial), lease, new(world, WorldGen.ArrivalKind.Tile, 0, 0, 0, 0, -1)));
		}
		if (Current.Record.Pending || Current.Record.World != world) return Current;
		if (Current.Lease != lease) {
			if (!previousLeaseGone) throw new InvalidDataException("carrier already has a live lease");
			return Store(Current with { Lease = lease, Record = Current.Record with { Revision = checked(Current.Record.Revision + 1) } });
		}
		return Current;
	}
	public State Prepare(Guid lease, long revision, Guid transfer, int source, TravelOrder order, byte[] snapshot)
	{
		if (Current?.Record.Transfer == transfer && transfer != Guid.Empty) {
			if (Current.Record.Source != source || Current.Order != order || !Current.Record.Snapshot.AsSpan().SequenceEqual(snapshot)) throw new InvalidDataException("conflicting transfer retry");
			return Current;
		}
		Require(lease, revision, source);
		if (transfer == Guid.Empty || source == order.Destination || !TravelOrder.Valid(order.Destination)) throw new InvalidDataException("transfer destination");
		return Store(Current with { Order = order, Record = new(Current.Record.Owner, checked(revision + 1), transfer, EntityTransferPhase.Prepared, source, order.Destination, snapshot) });
	}
	public State Receive(Guid transfer, long revision, int world, float x, float y)
	{
		if (!Match(transfer, revision) || Current.Record.Destination != world) return Current;
		if (Current.Record.Phase != EntityTransferPhase.Prepared) return Current;
		return Store(Current with { Record = Current.Record with { Phase = EntityTransferPhase.Received, TargetX = x, TargetY = y } });
	}
	public State Commit(Guid transfer, long revision, int world, Guid lease)
	{
		if (!Match(transfer, revision) || Current.Record.Destination != world || Current.Record.Phase != EntityTransferPhase.Received) return Current;
		if (lease == Guid.Empty) throw new InvalidDataException("empty target lease");
		return Store(Current with { Lease = lease, Record = Current.Record with { Phase = EntityTransferPhase.Committed } });
	}
	public State Return(Guid transfer, long revision)
	{
		if (!Match(transfer, revision) || !Current.Record.Pending) return Current;
		return Store(Current with { Record = Current.Record with { Phase = EntityTransferPhase.Returned } });
	}
	public State Checkpoint(Guid lease, long revision, int world, byte[] snapshot)
	{
		Require(lease, revision, world);
		var graph = EntityTransferCodec.Decode(snapshot);
		return Store(Current with { Record = Current.Record with { Snapshot = snapshot, Revision = checked(revision + 1), TargetX = graph.OriginX, TargetY = graph.OriginY } });
	}
	private void Require(Guid lease, long revision, int world)
	{
		if (Current == null || Current.Lease != lease || Current.Record.Revision != revision || Current.Record.Pending || Current.Record.World != world)
			throw new InvalidDataException("stale transfer owner lease or revision");
	}
	private bool Match(Guid transfer, long revision) => transfer != Guid.Empty && Current?.Record.Transfer == transfer && Current.Record.Revision == revision;
	private static void Validate(State state)
	{
		_ = new EntityTransferJournal(_ => { }, state.Record);
		if (state.Lease == Guid.Empty || state.Record.Source != 0 && !TravelOrder.Valid(state.Record.Source) || !TravelOrder.Valid(state.Record.Destination)) throw new InvalidDataException("transfer state lease/world");
	}
	public static void Write(BinaryWriter w, State state)
	{
		var r = state.Record;
		w.Write(r.Owner.ToByteArray()); w.Write(r.Revision); w.Write(r.Transfer.ToByteArray()); w.Write((byte)r.Phase); w.Write(r.Source); w.Write(r.Destination);
		w.Write(r.TargetX); w.Write(r.TargetY); w.Write(state.Lease.ToByteArray()); state.Order.Write(w); w.Write(r.Snapshot.Length); w.Write(r.Snapshot);
	}
	public static State Read(BinaryReader r)
	{
		var owner = Protocol.Guid(r); long revision = r.ReadInt64(); var transfer = Protocol.Guid(r); var phase = (EntityTransferPhase)r.ReadByte();
		int source = r.ReadInt32(), destination = r.ReadInt32(); float x = Protocol.Finite(r), y = Protocol.Finite(r); var lease = Protocol.Guid(r); var order = TravelOrder.Read(r);
		int size = r.ReadInt32();
		if (size < 0 || size > EntityTransferSnapshot.MaxBytes || size > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("transfer state snapshot length");
		var result = new State(new(owner, revision, transfer, phase, source, destination, r.ReadBytes(size), x, y), lease, order); Validate(result); return result;
	}
	public static EntityTransferAuthority Open(string path)
	{
		State state = null;
		if (File.Exists(path)) {
			using var file = File.OpenRead(path); using var r = new BinaryReader(file);
			if (file.Length > TransferPages.MaxBytes || r.ReadInt32() != 0x4E574D54 || r.ReadInt32() != 1) throw new InvalidDataException("multiplayer transfer file");
			byte[] hash = r.ReadBytes(32), payload = r.ReadBytes(checked((int)(file.Length - file.Position)));
			if (!CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(payload))) throw new InvalidDataException("multiplayer transfer file checksum");
			using var input = Protocol.Reader(payload); state = Read(input); Protocol.End(input);
		}
		return new(next => Save(path, next), state);
	}
	public static void Save(string path, State next)
	{
		Validate(next);
			using var payload = new MemoryStream(); using (var w = new BinaryWriter(payload, System.Text.Encoding.UTF8, true)) Write(w, next);
			byte[] bytes = payload.ToArray(); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
			string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try {
				using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough)) {
					using var w = new BinaryWriter(output); w.Write(0x4E574D54); w.Write(1); w.Write(SHA256.HashData(bytes)); w.Write(bytes); w.Flush(); output.Flush(true);
				}
				File.Move(temp, path, true);
			}
			finally { if (File.Exists(temp)) File.Delete(temp); }
	}
}
