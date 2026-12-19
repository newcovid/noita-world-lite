using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Multiplayer;

[Flags]
internal enum CastContact : byte { None = 0, World = 1, Bounce = 2, Trigger = 4, Target = 8, Death = 16, Explosion = 32 }

/// <summary>One completed projectile update, in Noita pixels and native projectile age.</summary>
internal readonly record struct CastTrajectory(int Age, float X, float Y, CastContact Flags, int TileX, int TileY, ulong Targets, ulong Blasts = 0)
{
	internal const int Cadence = 12;
	internal bool Publish => Age <= 1 || Age % Cadence == 0 || Flags != CastContact.None;
	internal bool Dead => (Flags & CastContact.Death) != 0;
	internal int WireBytes => 10 + (Age >= 1 << 7 ? 1 : 0) + (Age >= 1 << 14 ? 1 : 0) +
		(Age >= 1 << 21 ? 1 : 0) + (Age >= 1 << 28 ? 1 : 0) + ((Flags & CastContact.World) != 0 ? 8 : 0) +
		((Flags & CastContact.Target) != 0 ? 8 : 0) + ((Flags & CastContact.Explosion) != 0 ? 8 : 0);
	internal bool Matches(CastTrajectory other)
	{
		if (Flags != other.Flags ||
			(Flags & CastContact.Target) != 0 && Targets != other.Targets ||
			(Flags & CastContact.Explosion) != 0 && Blasts != other.Blasts ||
			(Flags & CastContact.World) != 0 && (TileX != other.TileX || TileY != other.TileY)) return false;
		float dx = X - other.X, dy = Y - other.Y;
		return dx * dx + dy * dy <= .25f * .25f;
	}
	internal void Write(BinaryWriter writer)
	{
		writer.Write7BitEncodedInt(Age); writer.Write(X); writer.Write(Y); writer.Write((byte)Flags);
		if ((Flags & CastContact.World) != 0) { writer.Write(TileX); writer.Write(TileY); }
		if ((Flags & CastContact.Target) != 0) writer.Write(Targets);
		if ((Flags & CastContact.Explosion) != 0) writer.Write(Blasts);
	}
	internal static CastTrajectory Read(BinaryReader reader)
	{
		int age = reader.Read7BitEncodedInt();
		float x = reader.ReadSingle(), y = reader.ReadSingle();
		var flags = (CastContact)reader.ReadByte();
		if (age < 0 || !float.IsFinite(x) || !float.IsFinite(y) || (byte)flags > 63) throw new InvalidDataException("cast trajectory sample");
		bool wall = (flags & CastContact.World) != 0;
		int tx = wall ? reader.ReadInt32() : 0, ty = wall ? reader.ReadInt32() : 0;
		return new(age, x, y, flags, tx, ty, (flags & CastContact.Target) != 0 ? reader.ReadUInt64() : 0,
			(flags & CastContact.Explosion) != 0 ? reader.ReadUInt64() : 0);
	}
	internal static ulong Digest(ulong previous, CastEventKey key) =>
		NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv1a64Step(previous, key.PathHigh), key.PathLow);
	// The target order, persistent identifier and registration distinguish reused NPC slots and piercing hits.
	internal static ulong TargetDigest(ulong prior, Guid persistent, int registration)
	{
		Span<byte> bytes = stackalloc byte[16];
		persistent.TryWriteBytes(bytes);
		ulong hash = NoitaHashing.Fnv1a64Step(prior != 0 ? prior : NoitaHashing.Fnv64OffsetBasis, bytes);
		return NoitaHashing.Fnv1a64Step(hash, (uint)registration);
	}
}

/// <summary>Formal observations seal the ages between them; local independent arrivals are compared at the same age.</summary>
internal sealed class CastTrajectoryHistory
{
	internal sealed record Difference(string Reason, CastTrajectory? Local, CastTrajectory? Formal);
	internal const int Window = 240;
	private readonly Queue<CastTrajectory> _formal = new();
	private readonly record struct LocalStep(CastTrajectory Point, long Order);
	private readonly Dictionary<int, LocalStep> _local = new();
	private LocalStep? _draft;
	private long _sealedOrder;
	private int _lastLocal = -1, _sealed = -1;
	internal int SealedThrough => _sealed;
	internal bool Drawn, Dead, Diverged;
	internal Difference FirstDifference { get; private set; }
	internal bool FormalDeath { get; private set; }
	internal bool OwnsFinishedColour => Drawn && Dead && !Diverged;
	internal bool Drafting => _draft.HasValue;
	// A projectile moved earlier in this update can still emit its death observation when the
	// shared projectile pass or a later component retires it. Compare the completed update.
	internal bool StageLocal(CastTrajectory point, long order)
	{
		if (Diverged) return false;
		var previous = _draft;
		_draft = new(point, order);
		return previous is { } earlier && earlier.Point.Age != point.Age && Local(earlier.Point, earlier.Order);
	}
	internal bool FinishLocal()
	{
		if (_draft is not { } step) return false;
		_draft = null;
		return Local(step.Point, step.Order);
	}
	internal bool Local(CastTrajectory point, long order = 0)
	{
		if (Diverged) return false;
		_lastLocal = Math.Max(_lastLocal, point.Age);
		_local[point.Age] = new(point, order); Dead |= point.Dead;
		_local.Remove(point.Age - Window);
		return Compare();
	}
	internal bool Formal(CastTrajectory point)
	{
		if (Diverged || point.Age < _sealed) return false;
		FormalDeath |= point.Dead;
		_formal.Enqueue(point);
		if (_formal.Count > Window) return Different("formal history exceeded the local window", null, point);
		return Compare();
	}
	private bool Compare()
	{
		while (_formal.TryPeek(out var point)) {
			if (_draft?.Point.Age == point.Age) return false;
			if (point.Age > _lastLocal) return Dead && Different("local lifetime ended earlier", _local.GetValueOrDefault(_lastLocal).Point, point);
			if (!_local.TryGetValue(point.Age, out var local)) return Different("local age unavailable", null, point);
			if (!point.Matches(local.Point)) return Different("same-age contact or motion", local.Point, point);
			// A hit, bounce or death must have produced its own server observation. A later sample seals its absence.
			for (int age = Math.Max(_sealed + 1, point.Age - Window); age < point.Age; age++)
				if (_local.Remove(age, out var earlier) && earlier.Point.Flags != CastContact.None) return Different("local contact absent before formal sample", earlier.Point, point);
			_formal.Dequeue();
			if (_sealed >= 0 && _sealed != point.Age) _local.Remove(_sealed);
			_sealed = point.Age; _sealedOrder = local.Order;
		}
		return false;
	}
	// Only observations that have actually matched at the same age certify the preceding
	// interval. A difference within an unobserved interval transfers its complete suffix.
	internal long AfterVerified => _sealedOrder > 0 ? _sealedOrder + 1 : 0;
	internal long AfterSeal {
		get {
			int age = FirstDifference?.Local?.Age ?? FirstDifference?.Formal?.Age ?? -1;
			return age > _sealed && _sealedOrder > 0 ? _sealedOrder + 1 : 0;
		}
	}
	internal long BeforeRead(int age) =>
		age > _sealed && _sealedOrder > 0 ? _sealedOrder + 1 :
		_local.TryGetValue(age - 1, out var previous) && previous.Order > 0 ? previous.Order + 1 : 0;
	private bool Different(string reason, CastTrajectory? local, CastTrajectory? formal)
	{
		FirstDifference = new(reason, local, formal);
		return Diverged = true;
	}
}

/// <summary>Edges include real parent-child calls and causal reads of writes by another projectile.</summary>
internal sealed partial class CastBranchGraph
{
	private struct Relation
	{
		internal long Birth, FirstRead;
		internal bool Member;
		internal List<long> LaterReads;
		internal void Read(long order)
		{
			if (FirstRead == 0) FirstRead = order;
			else if (order != FirstRead && (LaterReads == null || LaterReads[^1] != order))
				(LaterReads ??= new()).Add(order);
		}
		internal long FirstAtOrAfter(long cutoff)
		{
			if (FirstRead == 0 || FirstRead >= cutoff) return FirstRead;
			if (LaterReads == null || LaterReads[^1] < cutoff) return 0;
			int at = LaterReads.BinarySearch(cutoff);
			return LaterReads[at < 0 ? ~at : at];
		}
	}
	private sealed class Branch(CastEventKey key)
	{
		internal CastEventKey Key = key;
		internal Branch NextInCast;
		private Branch _firstChild;
		private Relation _firstRelation;
		private Dictionary<Branch, Relation> _otherChildren;
		internal long? RetiredFrom;
		internal long? RetiredTerminalsFrom;
		internal TerminalRange FirstTerminal;
		internal List<TerminalRange> LaterTerminals;
		private uint _highestTerminal;

		internal void Reset(CastEventKey nextKey)
		{
			Key = nextKey;
			NextInCast = null;
			_firstChild = null;
			_firstRelation = default;
			_otherChildren = null;
			RetiredFrom = null;
			RetiredTerminalsFrom = null;
			FirstTerminal = default;
			LaterTerminals = null;
			_highestTerminal = 0;
		}

		internal void ScrubForPool()
		{
			NextInCast = null;
			_firstChild = null;
			_firstRelation = default;
			_otherChildren = null;
			RetiredFrom = null;
			RetiredTerminalsFrom = null;
			FirstTerminal = default;
			LaterTerminals = null;
			_highestTerminal = 0;
		}

		internal bool IsTerminalRetired(uint site, uint ordinal)
		{
			if (RetiredFrom is not long cutoff) return false;
			if (FirstTerminal.Count > 0 && FirstTerminal.Order >= cutoff && FirstTerminal.Includes(site, ordinal))
				return true;
			if (LaterTerminals != null) {
				var span = CollectionsMarshal.AsSpan(LaterTerminals);
				for (int i = 0; i < span.Length; i++)
					if (span[i].Order >= cutoff && span[i].Includes(site, ordinal))
						return true;
			}
			return false;
		}

		internal ref Relation Connect(Branch child, out bool exists)
		{
			exists = _firstChild == child;
			if (exists) return ref _firstRelation;
			// A registration or callback with one output needs no dictionary or entry array.
			if (_firstChild == null && _otherChildren == null) {
				_firstChild = child;
				return ref _firstRelation;
			}
			return ref CollectionsMarshal.GetValueRefOrAddDefault(_otherChildren ??= new(), child, out exists);
		}

		internal void FollowChildren(Queue<(Branch, long)> queue, long cutoff)
		{
			if (_firstChild != null) Follow(_firstChild, _firstRelation, queue, cutoff);
			if (_otherChildren != null)
				foreach (var (child, link) in _otherChildren) Follow(child, link, queue, cutoff);
		}

		private static void Follow(Branch child, Relation link, Queue<(Branch, long)> queue, long cutoff)
		{
			// A child born after the cut, later callbacks on a component, and later reads
			// retain the same distinct correction boundaries.
			if (link.Birth != 0 && link.Birth >= cutoff) Schedule(queue, child, 0);
			else if (link.Member) Schedule(queue, child, cutoff);
			else {
				long read = link.FirstAtOrAfter(cutoff);
				if (read != 0) Schedule(queue, child, read);
			}
		}

		internal void ForgetChildren(CastInputKey cast)
		{
			if (_firstChild?.Key.Cast == cast) {
				_firstChild = null;
				_firstRelation = default;
			}
			if (_otherChildren == null) return;
			foreach (var child in _otherChildren.Keys)
				if (child.Key.Cast == cast) _otherChildren.Remove(child);
			if (_otherChildren.Count == 0) _otherChildren = null;
		}

		internal void AddTerminal(uint site, uint ordinal, long order)
		{
			if (FirstTerminal.Count == 0) {
				FirstTerminal = new(site, ordinal, order);
				_highestTerminal = ordinal;
				return;
			}
			var later = CollectionsMarshal.AsSpan(LaterTerminals);
			ref var last = ref (later.IsEmpty ? ref FirstTerminal : ref later[^1]);
			if (last.Includes(site, ordinal)) return;
			// A callback may re-enter with the same address. Keep the original birth order of each leaf.
			if (ordinal <= _highestTerminal) {
				if (FirstTerminal.Includes(site, ordinal)) return;
				foreach (var range in later) if (range.Includes(site, ordinal)) return;
			}
			else _highestTerminal = ordinal;
			if (last.Site == site && last.Order == order && ordinal - last.First == last.Count) {
				last.Count++;
				return;
			}
			(LaterTerminals ??= new()).Add(new(site, ordinal, order));
		}
	}
	private struct TerminalRange(uint site, uint first, long order)
	{
		internal readonly uint Site = site, First = first;
		internal readonly long Order = order;
		internal uint Count = 1;
		internal readonly bool Includes(uint site, uint ordinal) => Site == site && ordinal - First < Count;
	}
	internal long Order { get; private set; } = 1;
	internal long NextOrder() => ++Order;
	internal delegate void Attachments(CastEventKey key, long cutoff, Action<CastEventKey, long> schedule);
	private sealed class CastMembers(CastInputKey input)
	{
		internal readonly CastInputKey Input = input;
		internal readonly Dictionary<(ulong High, ulong Low), Branch> ByPath = new();
		internal HashSet<(ulong High, ulong Low)> RetiredLeaves;
		internal Branch First, Last;
		internal bool HasRetired;
		internal void Append(Branch branch)
		{
			if (Last != null) Last.NextInCast = branch;
			else First = branch;
			Last = branch;
		}
	}
	private readonly Dictionary<CastInputKey, CastMembers> _members = new();
	private readonly Stack<Branch> _branchPool = new();
	private const int MaxPooledBranches = 4096;
	private CastMembers _recentCast;
	// Only a cross-input reader needs removal from a surviving parent's children. Index parents
	// by both inputs so a long-lived projectile cannot retain completed casts.
	private readonly Dictionary<CastInputKey, Dictionary<CastInputKey, HashSet<Branch>>> _foreignParents = new();
	private readonly Dictionary<CastInputKey, HashSet<CastInputKey>> _foreignInputs = new();
	internal void Link(CastEventKey source, CastEventKey dependent) => Add(source, dependent, member: false, read: false);
	internal void Member(CastEventKey source, CastEventKey dependent) => Add(source, dependent, member: true, read: false);
	internal void Read(CastEventKey source, CastEventKey dependent) => Add(source, dependent, member: false, read: true);
	// Decorative births carry their exact ordinary network identity. Their only graph edge is
	// the birth itself, so consecutive members can stay as a range until that parent is withdrawn.
	internal bool Terminal(CastEventKey source, uint site, uint ordinal)
	{
		if (!source.Cast.IsValid) return false;
		var branch = Address(source);
		branch.AddTerminal(site, ordinal, Order);
		return branch.RetiredFrom.HasValue;
	}
	private void Add(CastEventKey source, CastEventKey dependent, bool member, bool read)
	{
		if (source == dependent || !source.Cast.IsValid || !dependent.Cast.IsValid) return;
		var parent = Address(source);
		var child = Address(dependent);
		ref var relation = ref parent.Connect(child, out bool exists);
		if (member) relation.Member = true;
		else if (read) relation.Read(Order);
		else if (relation.Birth == 0) relation.Birth = Order;
		if (exists || source.Cast == dependent.Cast) return;
		if (!_foreignParents.TryGetValue(dependent.Cast, out var byInput)) _foreignParents[dependent.Cast] = byInput = new();
		if (!byInput.TryGetValue(source.Cast, out var parents)) {
			byInput[source.Cast] = parents = new();
			if (!_foreignInputs.TryGetValue(source.Cast, out var inputs)) _foreignInputs[source.Cast] = inputs = new();
			inputs.Add(dependent.Cast);
		}
		parents.Add(parent);
	}
	private CastMembers Members(CastInputKey input)
	{
		if (_recentCast?.Input == input) return _recentCast;
		if (_members.TryGetValue(input, out var members)) _recentCast = members;
		return members;
	}

	private Branch Address(CastEventKey key)
	{
		var members = Members(key.Cast);
		if (members == null) {
			_members.Add(key.Cast, members = new(key.Cast));
			_recentCast = members;
		}
		ref var branch = ref CollectionsMarshal.GetValueRefOrAddDefault(members.ByPath, (key.PathHigh, key.PathLow), out bool exists);
		if (!exists) {
			if (_branchPool.TryPop(out var pooled)) {
				pooled.Reset(key);
				branch = pooled;
			}
			else {
				branch = new(key);
			}
			if (members.RetiredLeaves?.Remove((key.PathHigh, key.PathLow)) == true)
				branch.RetiredFrom = 0;
			members.Append(branch);
		}
		return branch;
	}

	private Branch Find(CastEventKey key) => Members(key.Cast)?.ByPath.GetValueOrDefault((key.PathHigh, key.PathLow));
	internal bool Retired(CastEventKey key) => Members(key.Cast) is { } members &&
		(members.ByPath.TryGetValue((key.PathHigh, key.PathLow), out var branch)
			? branch.RetiredFrom.HasValue
			: members.RetiredLeaves?.Contains((key.PathHigh, key.PathLow)) == true);
	internal bool RetiredTerminal(CastInputKey cast, ulong parentHigh, ulong parentLow, uint site, uint ordinal) =>
		Members(cast) is { } members &&
		members.ByPath.TryGetValue((parentHigh, parentLow), out var parent) &&
		parent.IsTerminalRetired(site, ordinal);
	internal bool RetiredOrUnborn(CastEventKey key) => Members(key.Cast) is { } members &&
		(members.ByPath.TryGetValue((key.PathHigh, key.PathLow), out var branch)
			? branch.RetiredFrom.HasValue
			: members.HasRetired);
	internal bool CanCorrect(CastEventKey key, long cutoff) =>
		Members(key.Cast) is not { } members ||
		(members.ByPath.TryGetValue((key.PathHigh, key.PathLow), out var branch)
			? branch.RetiredFrom is not long previous || cutoff < previous
			: members.RetiredLeaves?.Contains((key.PathHigh, key.PathLow)) != true || cutoff < 0);
	internal HashSet<CastEventKey> Affected(CastEventKey start)
	{
		var queue = new Queue<(Branch, long)>();
		Schedule(queue, Address(start), 0);
		return Affected(queue, null);
	}
	internal HashSet<CastEventKey> Affected(IReadOnlySet<CastEventKey> roots,
		IReadOnlyDictionary<CastEventKey, long> from = null, Attachments attachments = null)
	{
		var queue = new Queue<(Branch, long)>(roots.Count);
		foreach (var key in roots) Schedule(queue, Address(key), from?.GetValueOrDefault(key) ?? 0);
		return Affected(queue, attachments);
	}
	internal HashSet<CastEventKey> Affected(CastInputKey input)
	{
		var queue = new Queue<(Branch, long)>();
		for (var branch = Members(input)?.First; branch != null; branch = branch.NextInCast)
			Schedule(queue, branch, 0);
		Schedule(queue, Address(CastEventKey.Root(input)), 0);
		return Affected(queue, null);
	}
	private static void Schedule(Queue<(Branch, long)> queue, Branch branch, long cutoff)
	{
		if (branch.RetiredFrom is long previous && previous <= cutoff) return;
		branch.RetiredFrom = cutoff;
		queue.Enqueue((branch, cutoff));
	}
	private HashSet<CastEventKey> Affected(Queue<(Branch Branch, long Cutoff)> queue, Attachments attachments)
	{
		var result = new HashSet<CastEventKey>();
		Action<CastEventKey, long> attached = attachments == null ? null : (key, cutoff) => Schedule(queue, Address(key), cutoff);
		while (queue.TryDequeue(out var cursor)) {
			var (branch, cutoff) = cursor;
			// A shared downstream branch need only traverse its strongest queued correction.
			if (branch.RetiredFrom != cutoff) continue;
			if (Members(branch.Key.Cast) is { } members) members.HasRetired = true;
			result.Add(branch.Key);
			attachments?.Invoke(branch.Key, cutoff, attached);
			_materialReads?.Withdraw(branch, cutoff, queue);
			WithdrawTerminalRange(queue, result, branch.Key, cutoff, branch.FirstTerminal);
			if (branch.LaterTerminals is { } terminals)
				foreach (var range in terminals) WithdrawTerminalRange(queue, result, branch.Key, cutoff, range);
			branch.FollowChildren(queue, cutoff);
		}
		return result;
	}

	private void WithdrawTerminalRange(Queue<(Branch, long)> queue, HashSet<CastEventKey> result, CastEventKey parent, long cutoff, TerminalRange range)
	{
		if (range.Count == 0 || range.Order < cutoff) return;
		var members = Members(parent.Cast);
		if (members == null) {
			_members.Add(parent.Cast, members = new(parent.Cast));
			_recentCast = members;
		}
		var leaves = members.RetiredLeaves ??= new();
		for (uint i = 0; i < range.Count; i++) {
			var child = parent.Child(range.Site, range.First + i, 0);
			if (members.ByPath.TryGetValue((child.PathHigh, child.PathLow), out var existing)) {
				Schedule(queue, existing, 0);
			}
			else if (leaves.Add((child.PathHigh, child.PathLow))) {
				members.HasRetired = true;
				result.Add(child);
			}
		}
	}
	internal void Forget(CastInputKey input)
	{
		_materialReads?.Forget(input);
		if (!_members.Remove(input, out var obsolete)) return;
		if (_recentCast == obsolete) _recentCast = null;
		if (_foreignInputs.Remove(input, out var destinations)) foreach (var target in destinations) {
			var parents = _foreignParents[target];
			parents.Remove(input);
			if (parents.Count == 0) _foreignParents.Remove(target);
		}
		if (_foreignParents.Remove(input, out var incoming)) {
			foreach (var (from, parents) in incoming) {
				var targets = _foreignInputs[from];
				targets.Remove(input);
				if (targets.Count == 0) _foreignInputs.Remove(from);
				foreach (var parent in parents) parent.ForgetChildren(input);
			}
		}
		for (var branch = obsolete.First; branch != null;) {
			var next = branch.NextInCast;
			branch.ScrubForPool();
			if (_branchPool.Count < MaxPooledBranches)
				_branchPool.Push(branch);
			branch = next;
		}
	}

	internal CastRetiredSet WithdrawAffected(IReadOnlySet<CastEventKey> roots,
		IReadOnlyDictionary<CastEventKey, long> from = null, Attachments attachments = null)
	{
		var queue = new Queue<(Branch, long)>(roots.Count);
		foreach (var key in roots) Schedule(queue, Address(key), from?.GetValueOrDefault(key) ?? 0);
		return WithdrawCompact(queue, attachments, excludedCast: null);
	}

	internal CastRetiredSet WithdrawForeignConsumers(CastInputKey input)
	{
		var members = Members(input);
		if (members == null)
			return CastRetiredSet.Empty;
		var queue = new Queue<(Branch, long)>();
		for (var branch = members.First; branch != null; branch = branch.NextInCast)
			Schedule(queue, branch, 0);
		Schedule(queue, Address(CastEventKey.Root(input)), 0);
		return WithdrawCompact(queue, null, excludedCast: input);
	}

	private CastRetiredSet WithdrawCompact(Queue<(Branch Branch, long Cutoff)> queue, Attachments attachments, CastInputKey? excludedCast)
	{
		CastRetiredSet result = null;
		Action<CastEventKey, long> attached = attachments == null ? null : (key, cutoff) => Schedule(queue, Address(key), cutoff);
		while (queue.TryDequeue(out var cursor)) {
			var (branch, cutoff) = cursor;
			if (branch.RetiredFrom != cutoff) continue;
			if (excludedCast.HasValue && branch.Key.Cast == excludedCast.Value) {
				attachments?.Invoke(branch.Key, cutoff, attached);
				_materialReads?.Withdraw(branch, cutoff, queue);
				branch.FollowChildren(queue, cutoff);
				continue;
			}
			result ??= new CastRetiredSet();
			if (Members(branch.Key.Cast) is { } members) members.HasRetired = true;
			result.Keys.Add(branch.Key);
			attachments?.Invoke(branch.Key, cutoff, attached);
			_materialReads?.Withdraw(branch, cutoff, queue);
			long? prevTerminals = branch.RetiredTerminalsFrom;
			if (prevTerminals == null || cutoff < prevTerminals.Value)
				branch.RetiredTerminalsFrom = cutoff;
			WithdrawCompactTerminalRange(queue, result, branch.Key, cutoff, prevTerminals, branch.FirstTerminal);
			if (branch.LaterTerminals is { } terminals) {
				var span = CollectionsMarshal.AsSpan(terminals);
				for (int i = 0; i < span.Length; i++)
					WithdrawCompactTerminalRange(queue, result, branch.Key, cutoff, prevTerminals, span[i]);
			}
			branch.FollowChildren(queue, cutoff);
		}
		return result ?? CastRetiredSet.Empty;
	}

	private void WithdrawCompactTerminalRange(Queue<(Branch, long)> queue, CastRetiredSet result, CastEventKey parent,
		long cutoff, long? prevTerminals, TerminalRange range)
	{
		if (range.Count == 0 || range.Order < cutoff) return;
		if (prevTerminals.HasValue && range.Order >= prevTerminals.Value) return;
		if (parent.IsSettlement || parent.IsSettlementChild) {
			WithdrawTerminalRange(queue, result.Keys, parent, cutoff, range);
			return;
		}
		if (Members(parent.Cast) is { } members)
			members.HasRetired = true;
		result.AddTerminalRange(parent, range.Site, range.First, range.Count);
	}
}

internal sealed class CastRetiredSet : IReadOnlySet<CastEventKey>
{
	internal static readonly CastRetiredSet Empty = new();
	private static readonly HashSet<uint> EmptyInputs = new();

	internal readonly record struct RetiredTerminalRange(uint Site, uint First, uint Count);

	internal HashSet<CastEventKey> Keys { get; } = new();
	private Dictionary<(CastInputKey Cast, ulong High, ulong Low), List<RetiredTerminalRange>> _terminalRanges;
	private HashSet<uint> _terminalInputs;
	private int _terminalLeafCount;

	internal int LogicalCount => Keys.Count + _terminalLeafCount;
	internal bool HasTerminalRanges => _terminalLeafCount > 0;
	internal IReadOnlySet<uint> TerminalInputs => (IReadOnlySet<uint>)_terminalInputs ?? EmptyInputs;

	internal void AddTerminalRange(CastEventKey parent, uint site, uint first, uint count)
	{
		if (count == 0) return;
		_terminalRanges ??= new();
		var parentKey = (parent.Cast, parent.PathHigh, parent.PathLow);
		if (!_terminalRanges.TryGetValue(parentKey, out var list)) {
			list = new List<RetiredTerminalRange>(1);
			_terminalRanges.Add(parentKey, list);
		}
		list.Add(new RetiredTerminalRange(site, first, count));
		(_terminalInputs ??= new()).Add(parent.Cast.Input);
		_terminalLeafCount += (int)count;
	}

	internal bool ContainsTerminalStamp(CastStamp stamp)
	{
		if (stamp == null || !stamp.HasTerminalParent || _terminalRanges == null)
			return false;
		if (!_terminalRanges.TryGetValue((stamp.Key.Cast, stamp.TerminalParentHigh, stamp.TerminalParentLow), out var list))
			return false;
		uint site = stamp.TerminalSite, ordinal = stamp.TerminalOrdinal;
		for (int i = 0; i < list.Count; i++) {
			var r = list[i];
			if (r.Site == site && ordinal - r.First < r.Count)
				return true;
		}
		return false;
	}

	public int Count => Keys.Count;
	public bool Contains(CastEventKey item) => Keys.Contains(item);
	public bool IsProperSubsetOf(IEnumerable<CastEventKey> other) => Keys.IsProperSubsetOf(other);
	public bool IsProperSupersetOf(IEnumerable<CastEventKey> other) => Keys.IsProperSupersetOf(other);
	public bool IsSubsetOf(IEnumerable<CastEventKey> other) => Keys.IsSubsetOf(other);
	public bool IsSupersetOf(IEnumerable<CastEventKey> other) => Keys.IsSupersetOf(other);
	public bool Overlaps(IEnumerable<CastEventKey> other) => Keys.Overlaps(other);
	public bool SetEquals(IEnumerable<CastEventKey> other) => Keys.SetEquals(other);
	public IEnumerator<CastEventKey> GetEnumerator() => Keys.GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => Keys.GetEnumerator();
}
