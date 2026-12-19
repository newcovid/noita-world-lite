using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A frozen capture of interacting workers, including the empty workers that can receive their cells.</summary>
public sealed class MatterCaptureGroup(uint id, ChunkKey[] keys)
{
	public uint Id { get; } = id;
	public ChunkKey[] Keys { get; } = (ChunkKey[])keys.Clone();
	public IReadOnlyDictionary<ChunkKey, ChunkProjection> Snapshots { get; private set; }
	private bool _sealed;
	public void Seal(IReadOnlyDictionary<ChunkKey, ChunkProjection> captures)
	{
		if (_sealed) throw new InvalidOperationException("capture already sealed");
		var copy = Keys.ToDictionary(k => k, k => captures[k]);
		if (copy.Count == 0 || copy.Values.Any(c => c.CaptureGroup != this || c.Frame != copy.Values.First().Frame))
			throw new ArgumentException("capture members");
		Snapshots = new System.Collections.ObjectModel.ReadOnlyDictionary<ChunkKey, ChunkProjection>(copy);
		_sealed = true;
	}
	/// <summary>Release the source's old full group. Observers already holding it own their member references.</summary>
	public void Retire() => Snapshots = null;
	/// <summary>Follow adjacent occupied workers, then include their one-worker receiving border within interest.</summary>
	public static ChunkKey[] Region(ChunkKey root, IReadOnlySet<ChunkKey> interest, Func<ChunkKey, bool> occupied)
	{
		if (!interest.Contains(root)) return Array.Empty<ChunkKey>();
		var result = new HashSet<ChunkKey> { root };
		var visited = new HashSet<ChunkKey> { root };
		var queue = new Queue<ChunkKey>();
		queue.Enqueue(root);
		while (queue.TryDequeue(out var key)) {
			for (int y = Math.Max(0, key.Y - 1); y <= Math.Min(ushort.MaxValue, key.Y + 1); y++)
				for (int x = Math.Max(0, key.X - 1); x <= Math.Min(ushort.MaxValue, key.X + 1); x++) {
					var next = new ChunkKey((ushort)x, (ushort)y);
					if (!interest.Contains(next)) continue;
					result.Add(next);
					if (visited.Add(next) && occupied(next)) queue.Enqueue(next);
				}
		}
		return result.OrderBy(k => k.Y).ThenBy(k => k.X).ToArray();
	}
}

/// <summary>One observer's frozen delivery. An observer waiting for an ACK cannot hold another observer's captures.</summary>
public sealed class MatterCaptureDelivery
{
	private readonly Dictionary<ChunkKey, ChunkProjection> _held = new();
	private readonly HashSet<MatterCaptureGroup> _groups = new();
	private ChunkRect? _interest;
	public int Count => _held.Count;
	public IEnumerable<ChunkKey> Keys => _held.Keys;
	public IEnumerable<ChunkProjection> Retained => _held.Values;
	public bool TryGet(ChunkKey key, out ChunkProjection capture) => _held.TryGetValue(key, out capture);
	internal void Clear()
	{
		_held.Clear();
		_groups.Clear();
	}

	public bool Advance(ChunkRect interest, IReadOnlyDictionary<ChunkKey, ChunkProjection> applied)
	{
		if (_interest != interest) {
			Clear(); _interest = interest;
			return true;
		}
		foreach (var group in _groups.ToArray()) {
			if (group.Keys.Any(k => interest.Contains(k) &&
				(applied == null || !applied.TryGetValue(k, out var c) || c.Revision < _held[k].Revision))) continue;
			foreach (var key in group.Keys) _held.Remove(key);
			_groups.Remove(group);
		}
		return false;
	}

	public ChunkProjection Select(ChunkKey key, ChunkProjection latest,
		IReadOnlyDictionary<ChunkKey, ChunkProjection> sent, out bool refresh, long currentFrame = 0)
	{
		refresh = false;
		if (_held.TryGetValue(key, out var held)) return held;
		if (latest.CaptureGroup is not { } group) return latest;
		if (_interest is not { } interest) throw new InvalidOperationException("capture delivery without interest");
		if (group.Snapshots == null) { refresh = true; return null; }
		// Unchanged static groups can outlive the receiver's assembly window. A new
		// observer needs a current capture before mixing them with current moving groups.
		if (currentFrame - latest.Frame > MatterTimeline.Window) { refresh = true; return null; }
		var keys = group.Keys.Where(interest.Contains).ToArray();
		if (keys.Any(_held.ContainsKey)) return null;
		// A retained member of an older shared group must never roll back a newer independent baseline.
		if (keys.Any(k => sent.TryGetValue(k, out var c) && c.Revision > group.Snapshots[k].Revision)) {
			refresh = true; return null;
		}
		if (_held.Count + keys.Length > MatterCaptureAssembly.MaxMembers) throw new ArgumentException("capture delivery bounds");
		foreach (var k in keys) _held.Add(k, group.Snapshots[k]);
		_groups.Add(group);
		return _held[key];
	}
}

/// <summary>Transport batches may split a frozen capture. Display only receives it once every member is present.</summary>
public sealed class MatterCaptureAssembly
{
	public const int MaxMembers = 1536, MaxGroups = 64;
	private sealed class Pending(long frame, int count)
	{
		public readonly long Frame = frame;
		public readonly int Count = count;
		public readonly Dictionary<ChunkKey, MatterTimeline.Snapshot> Parts = new();
	}
	private readonly Dictionary<uint, Pending> _pending = new();
	private readonly Dictionary<uint, long> _completed = new();
	private long _newestFrame = long.MinValue;
	private int _parts;
	public int Count => _pending.Count;

	public IReadOnlyList<MatterTimeline.Snapshot> Add(uint group, int members, MatterTimeline.Snapshot snapshot)
	{
		if (group == 0 || members < 1 || members > MaxMembers) throw new ArgumentException("matter capture group");
		if (snapshot.Frame < 0) throw new ArgumentException("matter capture frame");
		_newestFrame = Math.Max(_newestFrame, snapshot.Frame);
		// The display retains this many frames for correction. Old group replay must not recreate a second capture.
		long oldest = _newestFrame - MatterTimeline.Window;
		foreach (uint id in _completed.Where(p => p.Value < oldest).Select(p => p.Key).ToArray()) _completed.Remove(id);
		foreach (uint id in _pending.Where(p => p.Value.Frame < oldest).Select(p => p.Key).ToArray()) {
			_parts -= _pending[id].Parts.Count;
			_pending.Remove(id);
		}
		if (snapshot.Frame < oldest || _completed.ContainsKey(group)) return Array.Empty<MatterTimeline.Snapshot>();
		if (!_pending.TryGetValue(group, out var pending)) {
			if (_pending.Count >= MaxGroups || _parts >= MaxMembers) throw new ArgumentException("matter capture backlog");
			_pending[group] = pending = new(snapshot.Frame, members);
		}
		if (pending.Frame != snapshot.Frame || pending.Count != members) throw new ArgumentException("matter capture metadata");
		if (!pending.Parts.ContainsKey(snapshot.Key)) {
			if (_parts >= MaxMembers) throw new ArgumentException("matter capture parts backlog");
			_parts++;
		}
		pending.Parts[snapshot.Key] = snapshot;
		if (pending.Parts.Count != members) return Array.Empty<MatterTimeline.Snapshot>();
		_pending.Remove(group);
		_parts -= pending.Parts.Count;
		_completed[group] = snapshot.Frame;
		return pending.Parts.Values.OrderBy(s => s.Key.Y).ThenBy(s => s.Key.X).ToArray();
	}

	/// <summary>Discard an incomplete group when its transport baseline is cancelled; late fragments cannot publish it.</summary>
	public void Cancel(uint group)
	{
		if (!_pending.Remove(group, out var pending)) return;
		_parts -= pending.Parts.Count;
		_completed[group] = pending.Frame;
	}

	public void Clear()
	{
		_pending.Clear(); _completed.Clear(); _parts = 0; _newestFrame = long.MinValue;
	}
}
