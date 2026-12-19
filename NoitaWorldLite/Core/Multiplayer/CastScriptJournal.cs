using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

internal enum CastScriptKind : byte { Global, RunFlag, PersistentFlag, Stat, RawStat, WorldField, WorldObject, RandomCursor }

internal readonly record struct CastScriptAddress(CastScriptKind Kind, string Name, string Object = null)
{
	internal ulong CallbackHigh { get; init; }
	internal ulong CallbackLow { get; init; }
	internal uint Draw { get; init; }
	internal static CastScriptAddress Cursor(CastEventKey callback, uint draw) => new(CastScriptKind.RandomCursor, "Lua") {
		CallbackHigh = callback.PathHigh, CallbackLow = callback.PathLow, Draw = draw };
	internal void Write(BinaryWriter writer)
	{
		writer.Write((byte)Kind);
		if (Kind == CastScriptKind.RandomCursor) {
			writer.Write(CallbackHigh); writer.Write(CallbackLow); writer.Write7BitEncodedInt(checked((int)Draw)); return;
		}
		EntityTransferCodec.Text(writer, Name);
		if (Kind == CastScriptKind.WorldObject) EntityTransferCodec.Text(writer, Object);
	}
	internal static CastScriptAddress Read(BinaryReader reader)
	{
		var kind = (CastScriptKind)reader.ReadByte();
		if (kind > CastScriptKind.RandomCursor) throw new InvalidDataException("cast Lua property kind");
		if (kind == CastScriptKind.RandomCursor) {
			ulong high=reader.ReadUInt64(), low=reader.ReadUInt64(); int draw=reader.Read7BitEncodedInt();
			if (draw < 0) throw new InvalidDataException("cast Lua draw ordinal");
			return new(kind,"Lua") {CallbackHigh=high, CallbackLow=low, Draw=(uint)draw};
		}
		return new(kind, EntityTransferCodec.Text(reader), kind == CastScriptKind.WorldObject ? EntityTransferCodec.Text(reader) : null);
	}
}

internal readonly record struct CastScriptFact(long Sequence, CastEventKey? Event, bool Write, CastScriptAddress Address, object Value)
{
	internal void Encode(BinaryWriter writer)
	{
		writer.Write(Sequence); writer.Write(Event.HasValue); Event?.Write(writer); writer.Write(Write);
		Address.Write(writer); EntityTransferCodec.Value(writer, Value);
	}
	internal static CastScriptFact Decode(BinaryReader reader)
	{
		long order = reader.ReadInt64();
		if (order <= 0) throw new InvalidDataException("cast Lua observation sequence");
		CastEventKey? key = reader.ReadBoolean() ? CastEventKey.Read(reader) : null;
		return new(order, key, reader.ReadBoolean(), CastScriptAddress.Read(reader), EntityTransferCodec.Value(reader));
	}
}

// A field is shared by all of a player's pending casts. An authoritative observation can precede its
// local callback. An intervening snapshot replaces only the baseline; unconfirmed writes keep their order.
internal sealed class CastScriptJournal
{
	private sealed record Access(CastEventKey Key, CastEventKey Branch, CastScriptAddress Address, object Value, bool Write);
	private readonly Dictionary<CastScriptAddress, object> _baseline = new();
	private readonly Dictionary<CastScriptAddress, long> _versions = new();
	private readonly Dictionary<CastEventKey, Access> _local = new();
	private readonly Dictionary<CastEventKey, CastScriptFact> _early = new();
	private readonly Dictionary<CastInputKey, HashSet<CastEventKey>> _byInput = new();
	private readonly Dictionary<CastScriptAddress, List<Access>> _writes = new();
	private long _snapshot;
	internal bool HasEarly => _early.Count != 0;
	internal bool HasEarlyFact(CastEventKey key) => _early.ContainsKey(key);
	private bool _waiting, _complete = true;
	internal void Invalidate(ISet<CastEventKey> affected)
	{
		_waiting = true;
		foreach (var access in _local.Values) affected.Add(access.Branch);
		_local.Clear(); _early.Clear(); _byInput.Clear(); _writes.Clear();
	}
	internal void Sample(long through, IReadOnlyDictionary<CastScriptAddress,object> snapshot, bool complete = true)
	{
		if (through < _snapshot) return;
		_snapshot = through; _waiting = false; _complete = complete;
		foreach (var address in _baseline.Keys)
			if (!_versions.TryGetValue(address, out long order) || order <= through) _baseline.Remove(address);
		foreach (var (address, value) in snapshot)
			if (!_versions.TryGetValue(address, out long order) || order <= through) _baseline[address] = value;
		foreach (var (address, order) in _versions) if (order <= through) _versions.Remove(address);
	}
	internal object Local(CastEventKey? key, CastEventKey branch, CastScriptAddress address, bool write, object value,
		Action<CastEventKey, CastEventKey> link)
	{
		if (_waiting) throw new InvalidOperationException("waiting for the Lua world-state checkpoint");
		if (key.HasValue && _early.Remove(key.Value, out var early)) {
			Unindex(key.Value);
			if (early.Write != write || early.Address != address || write && !Same(early.Value, value))
				throw new InvalidOperationException("official Lua access differs for " + address.Name);
			return early.Value;
		}
		if (!write && address.Kind != CastScriptKind.RandomCursor) {
			if (_writes.TryGetValue(address, out var writers)) {
				var from = writers[^1];
				value = from.Value;
				if (key.HasValue && from.Key != branch) link(from.Key, branch);
			}
			else if (_baseline.TryGetValue(address, out var saved)) value = saved;
			else if (!_complete) throw new InvalidOperationException("missing sampled Lua property " + address.Name);
		}
		if (key is not { } eventKey) return value;
		if (_local.TryGetValue(eventKey, out var previous)) {
			if (previous.Branch != branch || previous.Address != address || previous.Write != write || !Same(previous.Value, value))
				throw new InvalidOperationException("replayed Lua access differs for " + address.Name);
			return previous.Value;
		}
		var local = new Access(eventKey, branch, address, value, write);
		_local.Add(eventKey, local); Index(eventKey);
		if (write) {
			if (!_writes.TryGetValue(address, out var list)) _writes.Add(address, list = new());
			list.Add(local);
		}
		return value;
	}
	internal CastEventKey? Receive(CastScriptFact fact, bool canStillRun)
	{
		if (fact.Address.Kind != CastScriptKind.RandomCursor && fact.Sequence > _snapshot && fact.Sequence > _versions.GetValueOrDefault(fact.Address)) {
			_versions[fact.Address] = fact.Sequence; _baseline[fact.Address] = fact.Value;
		}
		if (fact.Event is not { } key) return null;
		if (!_local.Remove(key, out var local)) {
			if (canStillRun && _early.TryAdd(key, fact)) Index(key);
			return null;
		}
		RemoveWrite(local); Unindex(key);
		return fact.Address == local.Address && fact.Write == local.Write && Same(fact.Value, local.Value) ? null : local.Branch;
	}
	internal void Unconfirmed(CastInputKey input, ISet<CastEventKey> result)
	{
		if (_byInput.TryGetValue(input, out var keys))
			foreach (var key in keys) if (_local.TryGetValue(key, out var local)) result.Add(local.Branch);
	}
	internal void Reject(IReadOnlySet<CastEventKey> events)
	{
		if (events.Count == 0 || (_local.Count == 0 && _early.Count == 0)) return;
		if (events.Count > _local.Count + _early.Count) {
			if (_local.Count > 0) {
				List<CastEventKey> removeLocal = null;
				foreach (var key in _local.Keys)
					if (events.Contains(key)) (removeLocal ??= new()).Add(key);
				if (removeLocal != null) {
					foreach (var key in removeLocal) {
						if (_local.Remove(key, out var local)) RemoveWrite(local);
						Unindex(key);
					}
				}
			}
			if (_early.Count > 0) {
				List<CastEventKey> removeEarly = null;
				foreach (var key in _early.Keys)
					if (events.Contains(key)) (removeEarly ??= new()).Add(key);
				if (removeEarly != null) {
					foreach (var key in removeEarly) {
						_early.Remove(key);
						Unindex(key);
					}
				}
			}
			return;
		}
		foreach (var key in events) {
			if (_local.Remove(key, out var local)) RemoveWrite(local);
			_early.Remove(key); Unindex(key);
		}
	}
	internal void Forget(CastInputKey input)
	{
		if (!_byInput.Remove(input, out var keys)) return;
		foreach (var key in keys) {
			if (_local.Remove(key, out var local)) RemoveWrite(local);
			_early.Remove(key);
		}
	}
	private static bool Same(object a, object b) => a is byte[] left && b is byte[] right ? left.AsSpan().SequenceEqual(right) : Equals(a, b);
	private void RemoveWrite(Access op)
	{
		if (!op.Write || !_writes.TryGetValue(op.Address, out var writes)) return;
		writes.Remove(op);
		if (writes.Count == 0) _writes.Remove(op.Address);
	}
	private void Index(CastEventKey key)
	{
		if (!_byInput.TryGetValue(key.Cast, out var keys)) _byInput[key.Cast] = keys = new();
		keys.Add(key);
	}
	private void Unindex(CastEventKey key)
	{
		if (_byInput.TryGetValue(key.Cast, out var keys) && keys.Remove(key) && keys.Count == 0) _byInput.Remove(key.Cast);
	}
}
