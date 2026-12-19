using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

internal enum HookPullResolution { Apply, Matched, Superseded, Duplicate, ReachedAnchor }

/// <summary>A retirement can be observed before its wand receipt. Only accepted observations can move the owner.</summary>
internal sealed class HookPullHistory
{
	private enum State { Pending, Applied, Skipped, Superseded, Settled }
	private sealed class Entry(HookPullMotion motion, long order)
	{
		private const int MaxReachedSamples = 8;
		internal readonly HookPullMotion Motion = motion;
		internal readonly long Order = order;
		internal ulong AppliedFrame;
		internal State State;
		private List<HookPullBody> _reached;

		internal void RecordReach(HookPullBody body)
		{
			if (!body.Reaches(Motion.Contact)) return;
			_reached ??= new(4);
			if (_reached.Count > 0 && _reached[^1] == body) return;
			if (_reached.Count == MaxReachedSamples) _reached.RemoveAt(0);
			_reached.Add(body);
		}

		internal bool ReachedBoth(Entities.Vec2 officialContact, HookPullBody? current)
		{
			if (current is { } now && now.Reaches(Motion.Contact) && now.Reaches(officialContact)) return true;
			if (_reached == null) return false;
			foreach (var sample in _reached)
				if (sample.Reaches(officialContact)) return true;
			return false;
		}
	}

	private const int RetainedEvents = 4 * WandUpdateQueue.RetainedResults;
	private readonly Dictionary<CastEventKey, Entry> _events = new();
	private readonly Queue<CastEventKey> _order = new();
	private long _clock, _latestMotion;
	private Entry _active;

	internal bool Predict(HookPullMotion motion, bool accepted, ulong frame = 0)
	{
		if (_events.ContainsKey(motion.Event)) return false;
		var entry = Remember(motion);
		if (!accepted) return false;
		entry.State = State.Applied;
		entry.AppliedFrame = frame;
		_latestMotion = entry.Order;
		_active = entry;
		return true;
	}

	internal IEnumerable<HookPullMotion> Awaiting(CastInputKey input)
	{
		foreach (var key in _order)
			if (key.Cast == input && _events[key] is { State: State.Pending } entry)
				yield return entry.Motion;
	}

	internal bool Resolve(CastEventKey key, bool accepted, ulong frame = 0)
	{
		if (!_events.TryGetValue(key, out var entry) || entry.State != State.Pending) return false;
		if (!accepted || entry.Order < _latestMotion) {
			entry.State = State.Skipped;
			return false;
		}
		entry.State = State.Applied;
		entry.AppliedFrame = frame;
		_latestMotion = entry.Order;
		_active = entry;
		return true;
	}

	internal void ObserveOwner(HookPullBody body)
	{
		if (_active is { State: State.Applied } active && active.Order == _latestMotion)
			active.RecordReach(body);
	}

	internal bool DeferPositionReport(ulong frame, ulong maxGap) =>
		_active is { State: State.Applied } active && active.Order == _latestMotion &&
		frame >= active.AppliedFrame && frame - active.AppliedFrame < maxGap;

	internal HookPullResolution Confirm(HookPullMotion official, HookPullBody? owner = null)
	{
		if (!_events.TryGetValue(official.Event, out var entry)) {
			entry = Remember(official);
			entry.State = State.Settled;
			_latestMotion = entry.Order;
			_active = null;
			return HookPullResolution.Apply;
		}
		if (entry.State == State.Settled) return HookPullResolution.Duplicate;
		bool matched = entry.State == State.Applied && entry.Motion.Matches(official);
		bool superseded = entry.State == State.Superseded || entry.Order < _latestMotion;
		bool reached = !superseded && entry.State == State.Applied && entry.Motion.SameAnchor(official) &&
			entry.ReachedBoth(official.Contact, owner);
		entry.State = State.Settled;
		if (ReferenceEquals(_active, entry)) _active = null;
		if (matched) return HookPullResolution.Matched;
		if (superseded) return HookPullResolution.Superseded;
		if (reached) return HookPullResolution.ReachedAnchor;
		_latestMotion = entry.Order;
		_active = null;
		return HookPullResolution.Apply;
	}

	internal void Supersede()
	{
		_latestMotion = ++_clock;
		_active = null;
	}

	// Compare only retirements already seen. A projectile still in flight can retire later.
	internal void ConfirmRecoil(CastInputKey cast)
	{
		foreach (var (key, entry) in _events)
			if (key.Cast.Input <= cast.Input && key.Cast != cast && entry.State != State.Settled) {
				entry.State = State.Superseded;
				if (ReferenceEquals(_active, entry)) _active = null;
			}
	}

	private Entry Remember(HookPullMotion motion)
	{
		var entry = new Entry(motion, ++_clock);
		_events.Add(motion.Event, entry);
		_order.Enqueue(motion.Event);
		if (_order.Count > RetainedEvents) _events.Remove(_order.Dequeue());
		return entry;
	}
}
