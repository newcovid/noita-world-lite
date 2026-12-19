using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Current owner-frame values. XY is in Noita pixels. Speed is the authored FMOD parameter.</summary>
public readonly record struct NativeLoopSample(long Frame, float X, float Y, float Volume, float Intensity, float? Intensity2, float? Speed)
{
	internal int Bytes => sizeof(long) + 4 * sizeof(float) + 1 + (Intensity2.HasValue ? sizeof(float) : 0) +
		(Speed.HasValue ? sizeof(float) : 0);

	internal bool Valid => Frame >= 0 && Coordinate(X) && Coordinate(Y) && Volume is >= 0 and <= 1 &&
		float.IsFinite(Intensity) && (!Intensity2.HasValue || float.IsFinite(Intensity2.Value)) &&
		(!Speed.HasValue || float.IsFinite(Speed.Value) && Speed.Value >= 0);

	private static bool Coordinate(float value) => float.IsFinite(value) && Math.Abs(value) <= NativeSoundShot.MaxCoordinate;

	internal bool SameValues(NativeLoopSample other) => this with { Frame = other.Frame } == other;

	internal void Write(BinaryWriter w)
	{
		w.Write(Frame); w.Write(X); w.Write(Y); w.Write(Volume); w.Write(Intensity);
		w.Write((byte)((Intensity2.HasValue ? 1 : 0) | (Speed.HasValue ? 2 : 0)));
		if (Intensity2 is float intensity2) w.Write(intensity2);
		if (Speed is float speed) w.Write(speed);
	}

	internal static NativeLoopSample Read(BinaryReader r)
	{
		long frame = r.ReadInt64();
		float x = r.ReadSingle(), y = r.ReadSingle(), volume = r.ReadSingle(), intensity = r.ReadSingle();
		byte flags = r.ReadByte();
		if ((flags & ~3) != 0) throw new InvalidDataException("native loop parameter flags");
		float? intensity2 = (flags & 1) != 0 ? r.ReadSingle() : null;
		float? speed = (flags & 2) != 0 ? r.ReadSingle() : null;
		return new(frame, x, y, volume, intensity, intensity2, speed);
	}
}

/// <summary>Identifies one authoritative activation. A resumed attach represents an already active source.</summary>
public readonly record struct NativeLoopAttach(uint Id, string Bank, string EventPath, bool MaterialLowpass, bool Resuming, NativeLoopSample Sample)
{
	public CastStamp Stamp { get; init; }
	internal int Bytes => sizeof(uint) + 2 * sizeof(ushort) + Bank.Length + EventPath.Length + 1 + Sample.Bytes +
		(Stamp == null ? 0 : CastMemberWriter.MaxEntryBytes + 1);
	internal bool Valid => Id != 0 && Sample.Valid &&
		new NativeSoundShot(NativeSoundKind.Event, Bank, EventPath, Sample.X, Sample.Y).Valid;

	internal void Write(BinaryWriter w)
	{
		w.Write(Id);
		Protocol.Text(w, Bank, NativeSoundShot.MaxBankLength);
		Protocol.Text(w, EventPath, NativeSoundShot.MaxEventLength);
		w.Write((byte)((MaterialLowpass ? 1 : 0) | (Resuming ? 2 : 0)));
		Sample.Write(w);
	}

	internal static NativeLoopAttach Read(BinaryReader r)
	{
		uint id = r.ReadUInt32();
		string bank = Protocol.Text(r, NativeSoundShot.MaxBankLength), path = Protocol.Text(r, NativeSoundShot.MaxEventLength);
		byte flags = r.ReadByte();
		if ((flags & ~3) != 0) throw new InvalidDataException("native loop attach flags");
		return new(id, bank, path, (flags & 1) != 0, (flags & 2) != 0, NativeLoopSample.Read(r));
	}
}

public readonly record struct NativeLoopUpdate(uint Id, NativeLoopSample Sample)
{
	internal int Bytes => sizeof(uint) + Sample.Bytes;
	internal bool Valid => Id != 0 && Sample.Valid;
}

/// <summary>Reliable, bounded detach/attach/update of current audio state on an established world stream.</summary>
public sealed class NativeLoopDelta
{
	public const int MaxVoices = 32, MaxOps = 24, MaxBytes = 8192;
	internal const int HeaderBytes = 3;
	public readonly List<uint> Detached = new();
	public readonly List<NativeLoopAttach> Attached = new();
	public readonly List<NativeLoopUpdate> Updated = new();
	public int Count => Detached.Count + Attached.Count + Updated.Count;
	internal uint LastDesiredId { get; set; }

	private void CheckCounts()
	{
		if (Count is < 1 or > MaxOps)
			throw new InvalidDataException("native loop operation count");
	}

	private void CheckRecords()
	{
		CheckCounts();
		var ids = new HashSet<uint>();
		int length = HeaderBytes + Detached.Count * sizeof(uint);
		foreach (uint id in Detached)
			if (id == 0 || !ids.Add(id))
				throw new InvalidDataException("native loop detach");
		foreach (NativeLoopAttach attach in Attached) {
			if (!attach.Valid || !ids.Add(attach.Id))
				throw new InvalidDataException("native loop attach");
			length += attach.Bytes;
		}
		foreach (NativeLoopUpdate update in Updated) {
			if (!update.Valid || !ids.Add(update.Id))
				throw new InvalidDataException("native loop update");
			length += update.Bytes;
		}
		if (length > MaxBytes) throw new InvalidDataException("native loop byte limit");
	}

	public void Write(BinaryWriter writer) => Write(writer, 0);
	internal void Write(BinaryWriter writer, uint viewer)
	{
		CheckRecords();
		writer.Write((byte)Detached.Count); writer.Write((byte)Attached.Count); writer.Write((byte)Updated.Count);
		foreach (uint id in Detached) writer.Write(id);
		foreach (NativeLoopAttach attach in Attached) attach.Write(writer);
		foreach (NativeLoopUpdate update in Updated) {
			writer.Write(update.Id);
			update.Sample.Write(writer);
		}
		var tags = new CastMemberWriter(writer,viewer);
		for (int i = 0; i < Attached.Count; i++) tags.Add(i, Attached[i].Stamp);
	}

	public static NativeLoopDelta Read(BinaryReader reader)
	{
		if (reader.BaseStream.Length - reader.BaseStream.Position > MaxBytes)
			throw new InvalidDataException("native loop byte limit");
		int detached = reader.ReadByte(), attached = reader.ReadByte(), updated = reader.ReadByte();
		if (detached + attached + updated is < 1 or > MaxOps)
			throw new InvalidDataException("native loop operation count");
		var delta = new NativeLoopDelta();
		for (int i = 0; i < detached; i++) delta.Detached.Add(reader.ReadUInt32());
		for (int i = 0; i < attached; i++) delta.Attached.Add(NativeLoopAttach.Read(reader));
		for (int i = 0; i < updated; i++) delta.Updated.Add(new(reader.ReadUInt32(), NativeLoopSample.Read(reader)));
		CastMemberWriter.Read(reader, (i, stamp) => {
			if (i >= delta.Attached.Count) throw new InvalidDataException("cast loop activation");
			delta.Attached[i] = delta.Attached[i] with { Stamp = stamp };
		});
		delta.CheckRecords();
		return delta;
	}
}

/// <summary>Audible desired state, independent of the local backend's lifetime and voice handles.</summary>
internal sealed class NativeLoopState
{
	private readonly Dictionary<uint, NativeLoopSample> _active = new();
	internal int Count => _active.Count;

	internal void Apply(NativeLoopDelta delta, Action<NativeLoopAttach> attach, Action<NativeLoopUpdate> update, Action<uint> detach)
	{
		// Validate membership and epochs before delivering any part of the batch to the presenter.
		if (_active.Count - delta.Detached.Count + delta.Attached.Count > NativeLoopDelta.MaxVoices)
			throw new InvalidDataException("native loop active limit");
		foreach (uint id in delta.Detached)
			if (!_active.ContainsKey(id))
				throw new InvalidDataException("unknown native loop detach");
		foreach (NativeLoopAttach entry in delta.Attached)
			if (_active.ContainsKey(entry.Id))
				throw new InvalidDataException("duplicate native loop activation");
		foreach (NativeLoopUpdate entry in delta.Updated)
			if (!_active.TryGetValue(entry.Id, out var previous) || entry.Sample.Frame < previous.Frame)
				throw new InvalidDataException("unknown or out of order native loop update");

		foreach (uint id in delta.Detached) {
			_active.Remove(id);
			detach?.Invoke(id);
		}
		foreach (NativeLoopAttach entry in delta.Attached) {
			_active.Add(entry.Id, entry.Sample);
			attach?.Invoke(entry);
		}
		foreach (NativeLoopUpdate entry in delta.Updated) {
			_active[entry.Id] = entry.Sample;
			update?.Invoke(entry);
		}
	}

	internal void Clear(Action<uint> detach)
	{
		foreach (uint id in _active.Keys)
			detach?.Invoke(id);
		_active.Clear();
	}
}

internal readonly record struct NativeLoopSource(NativeLoopAttach Attach, long BornFrame, long? EndsAt = null)
{
	internal bool Alive(long frame) => EndsAt is not { } end || frame < end;
}

/// <summary>Tracks the last successfully sent state for one stream. A congested stream regenerates its delta from current sources.</summary>
internal sealed class NativeLoopPeer
{
	private const float EnterReach = 600, LeaveReach = 640;
	private readonly Dictionary<uint, NativeLoopSample> _sent = new();
	private uint _lastSent;
	private uint? _observedThrough;

	internal NativeLoopDelta Prepare(SortedDictionary<uint, NativeLoopSource> active, uint lastId, long frame,
		float x, float y, int budget, int desiredBudget)
	{
		uint? previous = _observedThrough;
		_observedThrough = lastId;
		bool InRange(NativeLoopSample sample, float reach)
		{
			float dx = sample.X - x, dy = sample.Y - y;
			return dx * dx + dy * dy < reach * reach;
		}

		var delta = new NativeLoopDelta();
		budget = Math.Min(budget, NativeLoopDelta.MaxBytes);
		desiredBudget = Math.Min(desiredBudget, budget);
		int bytes = NativeLoopDelta.HeaderBytes;
		foreach (uint id in _sent.Keys) {
			if (active.TryGetValue(id, out var source) && source.Alive(frame) && InRange(source.Attach.Sample, LeaveReach))
				continue;
			if (delta.Count == NativeLoopDelta.MaxOps || bytes + sizeof(uint) > budget)
				return delta;
			delta.Detached.Add(id);
			bytes += sizeof(uint);
		}

		if (bytes >= desiredBudget || delta.Count == NativeLoopDelta.MaxOps)
			return delta;
		for (int pass = 0; pass < 2; pass++) {
			foreach (var (id, source) in active) {
				if ((pass == 0) != (id > _lastSent) || !source.Alive(frame)) continue;
				NativeLoopSample sample = source.Attach.Sample;
				if (_sent.TryGetValue(id, out var sent)) {
					if (!InRange(sample, LeaveReach) || sample.SameValues(sent))
						continue;
					var update = new NativeLoopUpdate(id, sample);
					if (bytes + update.Bytes > desiredBudget) continue;
					delta.Updated.Add(update);
					bytes += update.Bytes;
				}
				else {
					bool live = previous is uint seen && id > seen && source.BornFrame >= frame - 1;
					if (_sent.Count - delta.Detached.Count + delta.Attached.Count >= NativeLoopDelta.MaxVoices ||
						!InRange(sample, EnterReach) || !live && source.EndsAt.HasValue ||
						bytes + source.Attach.Bytes > desiredBudget)
						continue;
					delta.Attached.Add(source.Attach with { Resuming = !live });
					bytes += source.Attach.Bytes;
				}
				delta.LastDesiredId = id;
				if (delta.Count == NativeLoopDelta.MaxOps || bytes >= desiredBudget)
					return delta;
			}
		}
		return delta;
	}

	internal void Commit(NativeLoopDelta delta)
	{
		foreach (uint id in delta.Detached) _sent.Remove(id);
		foreach (NativeLoopAttach attach in delta.Attached) _sent.Add(attach.Id, attach.Sample);
		foreach (NativeLoopUpdate update in delta.Updated) _sent[update.Id] = update.Sample;
		if (delta.LastDesiredId != 0) _lastSent = delta.LastDesiredId;
	}
}
