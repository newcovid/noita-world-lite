using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A single input's observations for one server update. A missing periodic position is harmless;
/// a contact that cannot be transmitted hands the named projectile to its ordinary replica.</summary>
internal sealed class CastTrajectoryBatch
{
	internal const int PerPacket = 256;
	private const int MaxContacts = PerPacket * 2;
	private const int MaxHandovers = PerPacket / 2;
	internal readonly record struct Entry(CastEventKey Key, CastTrajectory Point);
	private readonly Dictionary<(CastEventKey Key, int Age), CastTrajectory> _points = new();
	private readonly HashSet<CastEventKey> _handovers = new();
	private readonly HashSet<(CastEventKey Key, int Age)> _send = new();
	private int _bytes;
	internal readonly List<Entry> Selected = new();
	internal IReadOnlyCollection<CastEventKey> Handovers => _handovers;
	internal bool WholeInput { get; private set; }

	internal void Add(CastEventKey key, CastTrajectory point)
	{
		if (WholeInput || _handovers.Contains(key)) return;
		var id = (key, point.Age);
		if (_points.TryGetValue(id, out var old)) {
			_bytes += point.WireBytes - old.WireBytes;
			_points[id] = point;
		}
		else if (_points.Count < MaxContacts) {
			_points.Add(id, point);
			_bytes += point.WireBytes + 16;
		}
		else if (point.Flags != CastContact.None) Handover(key);
	}

	private void Handover(CastEventKey key)
	{
		_handovers.Add(key);
		if (_handovers.Count <= MaxHandovers) return;
		WholeInput = true;
		_handovers.Clear();
	}

	internal void Select(int available)
	{
		if (WholeInput) return;
		if (_bytes <= available) {
			foreach (var (id, point) in _points)
				if (!_handovers.Contains(id.Key)) Selected.Add(new(id.Key, point));
			return;
		}
		// Contacts take precedence over periodic positions within one update. Emit selected rows in the
		// original order, since a projectile can move and die during different components of the same tick.
		for (int pass = 0; pass < 2 && !WholeInput; pass++) {
			foreach (var (id, point) in _points) {
				bool contact = point.Flags != CastContact.None;
				if (contact != (pass == 0) || _handovers.Contains(id.Key)) continue;
				int wire = point.WireBytes + 16;
				if (wire <= available) { available -= wire; _send.Add(id); }
				else if (contact) Handover(id.Key);
				if (WholeInput) return;
			}
		}
		foreach (var (id, point) in _points)
			if (_send.Contains(id) && !_handovers.Contains(id.Key)) Selected.Add(new(id.Key, point));
	}

	internal void Clear()
	{
		_points.Clear(); _send.Clear(); _handovers.Clear(); Selected.Clear();
		WholeInput = false; _bytes = 0;
	}
}
