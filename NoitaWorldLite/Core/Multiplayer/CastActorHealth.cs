using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The authoritative health of one sampled actor plus this owner's ordered hits. An earlier hit
/// can be acknowledged after a later pose without restoring the obsolete health or losing an independent hit.</summary>
internal sealed class CastActorHealth
{
	private readonly List<(CastEventKey Key, double Amount)> _pending = new();
	private readonly HashSet<CastEventKey> _received = new();
	private long _frame = -1;
	private double _hp, _max;
	internal double Value { get; private set; }
	internal double Maximum => _max;
	internal bool HasEvents => _pending.Count != 0 || _received.Count != 0;

	internal bool Received(CastEventKey key) => _received.Contains(key);

	internal void Observe(long frame, double hp, double maximum)
	{
		if (frame < _frame) return;
		_frame = frame; _hp = hp; _max = maximum;
		Recalculate();
	}

	internal bool Predict(CastEventKey key, double amount)
	{
		if (_received.Contains(key)) return false;
		foreach (var hit in _pending) if (hit.Key == key) return false;
		_pending.Add((key, amount));
		Value = Math.Min(_max, Value - amount);
		return true;
	}

	internal void Confirm(CastEventKey key, long frame, double hp, double maximum)
	{
		if (!_received.Add(key)) return;
		for (int i = 0; i < _pending.Count; i++) if (_pending[i].Key == key) { _pending.RemoveAt(i); break; }
		if (frame >= _frame) Observe(frame, hp, maximum);
		else Recalculate();
	}

	internal void Reject(IReadOnlySet<CastEventKey> events)
	{
		if (_pending.RemoveAll(h => events.Contains(h.Key)) != 0) Recalculate();
	}
	internal void Reject(CastInputKey input)
	{
		if (_pending.RemoveAll(h => h.Key.Cast == input) != 0) Recalculate();
	}
	internal void Finish(uint through, IReadOnlySet<uint> open)
	{
		if (_pending.RemoveAll(h => h.Key.Cast.Input <= through && !open.Contains(h.Key.Cast.Input)) != 0) Recalculate();
		_received.RemoveWhere(k => k.Cast.Input <= through && !open.Contains(k.Cast.Input));
	}

	private void Recalculate()
	{
		double value = _hp;
		foreach (var hit in _pending) value = Math.Min(_max, value - hit.Amount);
		Value = value;
	}
}
