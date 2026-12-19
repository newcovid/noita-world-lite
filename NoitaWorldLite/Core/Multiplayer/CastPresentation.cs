using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Claims one presentation per logical birth. Rebuilding a live local particle exchanges its visible
/// slot; one-shot sounds, lights and shakes stay played. A server receipt can arrive before the local simulation.</summary>
public sealed class CastPresentation
{
	private sealed class Input
	{
		private CastInputKey? _root;
		private Dictionary<CastInputKey, int> _otherRoots;
		private List<CastInputKey> _rootsById;
		internal readonly Dictionary<MemberAddress, Member> Seen = new();
		internal HashSet<CastEventKey> Physical;
		internal bool FormalOnly;
		internal bool Rejected;

		// The normal case stores the full cast identity once. A second root with the
		// same input number still gets separate claims, including across world sessions.
		internal MemberAddress Address(CastEventKey key, bool register = false)
		{
			if (_root == null && register) _root = key.Cast;
			if (_root == key.Cast) return new(key.PathHigh, key.PathLow, 0);
			if (_otherRoots?.TryGetValue(key.Cast, out int root) == true) return new(key.PathHigh, key.PathLow, root);
			if (!register) return new(key.PathHigh, key.PathLow, -1);
			_otherRoots ??= new();
			_rootsById ??= new();
			root = _otherRoots.Count + 1;
			_otherRoots.Add(key.Cast, root);
			_rootsById.Add(key.Cast);
			return new(key.PathHigh, key.PathLow, root);
		}

		internal CastEventKey KeyOf(MemberAddress address) =>
			new(address.Root == 0 ? _root.GetValueOrDefault() : _rootsById[address.Root - 1], address.High, address.Low);
	}
	private readonly record struct MemberAddress(ulong High, ulong Low, int Root);
	private record struct Member(bool Local, bool Live, CastStamp Stamp, bool Retired = false, Action Restore = null);
	private readonly Dictionary<uint, Input> _inputs = new();
	private readonly SortedSet<uint> _open = new();
	private readonly Input _material = new();
	private readonly Dictionary<CastEventKey,uint> _materialThrough = new();
	private readonly PriorityQueue<CastEventKey,uint> _retireMaterial = new();
	private uint _latestCast, _materialBarrier;
	private uint _through;
	private int _count;
	public int Count => _count;
	public const int MaxMembers = 65536;

	// A physical event can reach us under another contributing wand before its local reaction runs.
	// Only casts already in flight when that event arrived can still produce the same member.
	public void Predicting(uint input) => _latestCast = Math.Max(_latestCast,input);
	private uint MaterialClosed => _open.Count==0 ? _through : Math.Min(_through,_open.Min-1);
	private Input For(uint input)
	{
		if (!_inputs.TryGetValue(input,out var owner)) _inputs.Add(input,owner=new());
		return owner;
	}
	private void KeepMaterial(CastEventKey physical,uint through)
	{
		if (_materialThrough.TryGetValue(physical,out uint prior) && prior>=through) return;
		_materialThrough[physical]=through;
		_retireMaterial.Enqueue(physical,through);
	}
	private void DrainMaterial()
	{
		uint complete=MaterialClosed;
		while (_retireMaterial.TryPeek(out var key,out uint until) && until<=complete) {
			_retireMaterial.Dequeue();
			if (_materialThrough.GetValueOrDefault(key)!=until) continue;
			_materialThrough.Remove(key);
			if (_material.Seen.Remove(_material.Address(key))) _count--;
		}
	}

	public bool Claim(CastStamp stamp, bool local, bool live = false, bool foreign = false)
	{
		if (stamp == null) return true;
		uint input = stamp.Key.Cast.Input;
		Input owner;
		var key = stamp.Key;
		if (key.TryPhysicalEffectIdentity(out var physical)) {
			bool own = !foreign;
			if (own && input<=_through && !_open.Contains(input) && local) return false;
			if (own) Predicting(input);
			if (local && For(input).Rejected) return false;
			if (!_material.Seen.ContainsKey(_material.Address(physical))) {
				if (_latestCast<=MaterialClosed) return !local;
				if (_count>=MaxMembers) _materialBarrier=_latestCast;
				if (_materialBarrier>MaterialClosed) return !local;
			}
			if (local) (For(input).Physical??=new()).Add(key);
			KeepMaterial(physical,_latestCast);
			key=physical;
			owner=_material;
		}
		else {
			if (input<=_through && !_open.Contains(input)) return !local;
			owner=For(input);
			if (local && owner.Rejected) return false;
		}
		var address = owner.Address(key);
		if (owner.Seen.TryGetValue(address, out var old)) {
			if (old.Retired) {
				if (local || old.Stamp != null && !old.Live) return false;
				owner.Seen[address] = new(false, live, stamp);
				return true;
			}
			if (live && old.Local == local) {
				old.Stamp.Hidden = true;
				owner.Seen[address] = old with { Stamp = stamp };
				return true;
			}
			return false;
		}
		// Once saturated, new members of this input use server presentation. Known members retain their claims.
		if (_count>=MaxMembers && owner!=_material) owner.FormalOnly=true;
		if (owner.FormalOnly) return !local;
		if (address.Root < 0) address = owner.Address(key, register: true);
		owner.Seen.Add(address, new(local, live, stamp));
		_count++;
		return true;
	}

	// Keep only the official birth parameters. There is no second simulated or drawn particle.
	// The receiver reconstructs its elapsed age if a later authoritative branch takes over.
	private Input Existing(ref CastEventKey key)
	{
		if (!key.TryPhysicalEffectIdentity(out var physical)) return _inputs.GetValueOrDefault(key.Cast.Input);
		key=physical;
		return _material;
	}
	public bool NeedsStandby(CastEventKey key) => Existing(ref key) is { Rejected:false } owner &&
		owner.Seen.TryGetValue(owner.Address(key),out var member) && member.Local && member.Live && !member.Retired;

	public void Standby(CastEventKey key, Action restore)
	{
		if (Existing(ref key) is not { Rejected:false } owner) return;
		var address = owner.Address(key);
		if (!owner.Seen.TryGetValue(address,out var member) ||
			!member.Local || !member.Live || member.Retired || member.Restore!=null) return;
		owner.Seen[address] = member with { Restore=restore };
	}

	public void RetireLocal(CastEventKey key) => RetireLocal(key, recordMissing: true);

	internal void RetireBranch(IReadOnlySet<CastEventKey> affected)
	{
		if (affected.Count == 0) return;
		if (affected is CastRetiredSet compact && compact.HasTerminalRanges) {
			RetireKeySet(compact.Keys);
			if (_count > 0 && _inputs.Count > 0) {
				List<(MemberAddress Addr, Member Value)> matched = null;
				foreach (uint input in compact.TerminalInputs) {
					if ((input <= _through && !_open.Contains(input)) || !_inputs.TryGetValue(input, out var owner) || owner.Rejected || owner.Seen.Count == 0)
						continue;
					matched?.Clear();
					foreach (var (addr, m) in owner.Seen) {
						if (!m.Local || m.Retired) continue;
						if (compact.ContainsTerminalStamp(m.Stamp))
							(matched ??= new()).Add((addr, m));
					}
					if (matched is { Count: > 0 }) {
						for (int i = 0; i < matched.Count; i++) {
							var (addr, m) = matched[i];
							m.Stamp.Hidden = true;
							owner.Seen[addr] = m with { Retired = true, Restore = null };
							m.Restore?.Invoke();
						}
					}
				}
			}
			return;
		}
		RetireKeySet(affected);
	}

	private void RetireKeySet(IReadOnlySet<CastEventKey> keys)
	{
		if (keys.Count == 0) return;
		if (keys.Count <= Math.Max(64, _count * 2)) {
			foreach (var key in keys)
				RetireLocal(key, recordMissing: false);
			return;
		}
		if (_count > 0 && _inputs.Count > 0) {
			List<(MemberAddress Addr, Member Value)> matched = null;
			foreach (var (input, owner) in _inputs) {
				if ((input <= _through && !_open.Contains(input)) || owner.Rejected || owner.Seen.Count == 0)
					continue;
				matched?.Clear();
				foreach (var (addr, m) in owner.Seen) {
					if (!m.Local || m.Retired) continue;
					if (keys.Contains(owner.KeyOf(addr)))
						(matched ??= new()).Add((addr, m));
				}
				if (matched is { Count: > 0 }) {
					for (int i = 0; i < matched.Count; i++) {
						var (addr, m) = matched[i];
						m.Stamp.Hidden = true;
						owner.Seen[addr] = m with { Retired = true, Restore = null };
						m.Restore?.Invoke();
					}
				}
			}
		}
		foreach (var key in keys) {
			if (key.IsSettlement || key.IsSettlementChild)
				RetireLocal(key, recordMissing: false);
		}
	}

	internal void RetireLocal(CastEventKey key, bool recordMissing)
	{
		uint input=key.Cast.Input;
		if (input<=_through && !_open.Contains(input)) return;
		bool sharesMatter = key.TryPhysicalEffectIdentity(out var physical);
		if (!recordMissing && !sharesMatter) {
			if (_count == 0 || !_inputs.TryGetValue(input, out var existing) || existing.Rejected || existing.Seen.Count == 0)
				return;
		}
		var owner = recordMissing || sharesMatter ? For(input) : _inputs.GetValueOrDefault(input);
		if (owner == null) return;
		if (owner.Rejected) return;
		if (sharesMatter) {
			if (_count>=MaxMembers && !_material.Seen.ContainsKey(_material.Address(physical))) return;
			(owner.Physical??=new()).Add(key);
			Predicting(input);
			KeepMaterial(physical,_latestCast);
			owner=_material;
			key=physical;
		}
		var address = owner.Address(key);
		if (!owner.Seen.TryGetValue(address, out var m)) {
			if (!recordMissing && !sharesMatter) return;
			if (_count >= MaxMembers) { owner.FormalOnly = true; return; }
			if (address.Root < 0) address = owner.Address(key, register: true);
			owner.Seen.Add(address, new(false, false, null, true));
			_count++;
			return;
		}
		if (!m.Local || m.Retired) return;
		m.Stamp.Hidden = true;
		owner.Seen[address] = m with { Retired = true, Restore = null };
		m.Restore?.Invoke();
	}

	public void Reject(uint input)
	{
		if (input<=_through && !_open.Contains(input)) return;
		var owner=For(input);
		owner.FormalOnly = true;
		if (owner.Physical!=null) foreach(var key in owner.Physical) RetireLocal(key);
		owner.Rejected = true;
		foreach (var seen in owner.Seen.Values) if (seen.Local) seen.Stamp.Hidden = true;
	}

	/// <summary>Delivered after the acknowledged cosmetic batch. Long-lived roots are explicit exceptions;
	/// they never pin the independent roots fired after them.</summary>
	public void Lifetime(uint input, bool open)
	{
		if (open) _open.Add(input);
		else {
			_open.Remove(input);
			if (input <= _through && _inputs.Remove(input, out var owner)) _count -= owner.Seen.Count;
			DrainMaterial();
		}
	}

	public void Advance(uint through)
	{
		if (through < _through) throw new InvalidDataException("cast cosmetic watermark");
		for (uint input = _through; input < through;) {
			input++;
			if (!_open.Contains(input) && _inputs.Remove(input, out var owner)) _count -= owner.Seen.Count;
		}
		_through = through;
		DrainMaterial();
	}
}

/// <summary>A sparse tail of owner identities. Members of the same cast share its connection/wand/input on the wire.</summary>
internal sealed class CastMemberWriter(BinaryWriter writer, uint actor)
{
	internal const int MaxEntryBytes = 58;
	private CastInputKey _root;
	private bool _started;
	internal static bool VisibleTo(CastEventKey? key,uint viewer) => key is { } birth &&
		(birth.Cast.ActorSession==viewer || birth.TryPhysicalEffectIdentity(out _));
	internal void Add(int slot, CastStamp stamp) => AddKey(slot, stamp?.Key);
	internal void AddKey(int slot, CastEventKey? birth)
	{
		if (birth is not { } key || actor!=0 && !VisibleTo(key,actor)) return;
		if (!_started) { writer.Write((byte)0xCE); _started = true; }
		bool root = _root != key.Cast;
		writer.Write((ushort)(slot | (root ? 0x8000 : 0)));
		if (root) { key.Cast.Write(writer); _root = key.Cast; }
		writer.Write(key.PathHigh);
		writer.Write(key.PathLow);
	}

	internal static void Read(BinaryReader reader, Action<int, CastStamp> apply)
	{
		if (reader.BaseStream.Position == reader.BaseStream.Length) return;
		if (reader.ReadByte() != 0xCE) { reader.BaseStream.Position--; return; }
		CastInputKey root = default;
		int previous = -1;
		do {
			ushort encoded = reader.ReadUInt16();
			int slot = encoded & 0x7fff;
			if (slot <= previous) throw new InvalidDataException("cast member order");
			previous = slot;
			if ((encoded & 0x8000) != 0) root = CastInputKey.Read(reader);
			if (!root.IsValid) throw new InvalidDataException("cast member root");
			apply(slot, new(new(root, reader.ReadUInt64(), reader.ReadUInt64())));
		} while (reader.BaseStream.Position < reader.BaseStream.Length);
	}
}
