using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Combines one displayed authoritative frame with the current private flight. An absent sample can be
/// a viewport/budget omission. Only an explicit landing, rejection, or terminal root retires a private member.</summary>
public sealed class CastFlightView
{
	private sealed class Flight
	{
		public long LocalEnd = long.MaxValue, FormalEnd = long.MaxValue;
		public bool HasLocal, Retired;
		public uint LocalInput, PossibleThrough;
	}
	private readonly Dictionary<CastEventKey, Flight> _flights = new();
	private readonly Dictionary<CastEventKey, int> _local = new();
	private readonly HashSet<CastEventKey> _seen = new();
	private readonly List<MatterFlightPixel> _shown = new();
	private readonly List<CastEventKey> _retire = new();
	private uint _through, _latestCast;
	private readonly SortedSet<uint> _open = new();
	public void Predicting(uint input) => _latestCast = Math.Max(_latestCast, input);
	private readonly HashSet<uint> _rejected = new();

	private bool InputClosed(uint input) => input <= _through && !_open.Contains(input);
	private bool FlightClosed(CastEventKey key, Flight flight) => key.TryPhysicalEffectIdentity(out _)
		? !Unsettled(flight.PossibleThrough)
		: InputClosed(key.Cast.Input);

	public void Local(CastEventKey key, long frame, bool born)
	{
		var identity = key.MatterEffectIdentity;
		if (!born && _flights.TryGetValue(identity, out var existing) && existing.HasLocal) {
			if (!existing.Retired) existing.LocalEnd = Math.Min(existing.LocalEnd, frame);
			return;
		}
		if (InputClosed(key.Cast.Input) || _rejected.Contains(key.Cast.Input)) return;
		Predicting(key.Cast.Input);
		var flight = Entry(identity);
		flight.LocalInput = key.Cast.Input;
		flight.PossibleThrough = _latestCast;
		if (flight.Retired) return;
		flight.HasLocal = true;
		flight.LocalEnd = born ? long.MaxValue : Math.Min(flight.LocalEnd, frame);
	}

	public void End(CastEventKey key, long frame, bool foreign = false)
	{
		if (!foreign) Predicting(key.Cast.Input);
		if (key.TryPhysicalEffectIdentity(out var physical)) {
			if (!_flights.ContainsKey(physical) && !Unsettled(_latestCast)) return;
			key = physical;
		}
		var flight = Entry(key);
		flight.PossibleThrough = Math.Max(flight.PossibleThrough, _latestCast);
		flight.FormalEnd = Math.Min(frame, flight.FormalEnd);
	}
	private bool Unsettled(uint input) => input > _through || _open.Count > 0 && _open.Min <= input;
	public void Retire(CastEventKey key) => Retire(key, recordMissing: true);

	internal bool RetireBranch(IReadOnlySet<CastEventKey> affected)
	{
		if (affected.Count == 0) return false;
		if (affected.Count <= Math.Max(64, _flights.Count * 2)) {
			bool any = false;
			foreach (var key in affected)
				any |= Retire(key, recordMissing: false);
			return any;
		}
		bool changed = false;
		if (_flights.Count > 0) {
			foreach (var (key, existing) in _flights) {
				if (key.IsSettlement || key.IsSettlementChild) continue;
				if (!affected.Contains(key)) continue;
				if (!InputClosed(key.Cast.Input)) {
					Predicting(key.Cast.Input);
					existing.PossibleThrough = Math.Max(existing.PossibleThrough, _latestCast);
				}
				if (!existing.Retired) {
					existing.Retired = true;
					changed = true;
				}
			}
		}
		foreach (var key in affected) {
			if (key.IsSettlement || key.IsSettlementChild)
				changed |= Retire(key, recordMissing: false);
		}
		return changed;
	}

	internal bool Retire(CastEventKey key, bool recordMissing)
	{
		if (!recordMissing && _flights.Count == 0 && !(key.IsSettlement || key.IsSettlementChild))
			return false;
		var physical = key.MatterEffectIdentity;
		if (_flights.TryGetValue(physical, out var existing)) {
			if (!InputClosed(key.Cast.Input)) {
				Predicting(key.Cast.Input);
				existing.PossibleThrough = Math.Max(existing.PossibleThrough, _latestCast);
			}
			bool wasActive = !existing.Retired;
			existing.Retired = true;
			return wasActive;
		}
		if (InputClosed(key.Cast.Input)) return false;
		if (!recordMissing && !key.TryPhysicalEffectIdentity(out _)) return false;
		Predicting(key.Cast.Input);
		var flight = Entry(physical);
		flight.LocalInput = key.Cast.Input;
		flight.PossibleThrough = _latestCast;
		flight.Retired = true;
		return true;
	}
	public void Reject(uint input)
	{
		bool closed = InputClosed(input);
		if (!closed && !_rejected.Add(input)) return;
		foreach (var flight in _flights.Values) if (flight.LocalInput == input) flight.Retired = true;
	}
	public void Lifetime(uint input, bool live)
	{
		if (live) _open.Add(input);
		else {
			_open.Remove(input);
			if (input <= _through) _rejected.Remove(input);
		}
	}
	public void Advance(uint through)
	{
		if (through > _through) _through = through;
		_rejected.RemoveWhere(input => input <= _through && !_open.Contains(input));
	}
	private Flight Entry(CastEventKey key)
	{
		if (!_flights.TryGetValue(key, out var item)) _flights.Add(key, item = new());
		return item;
	}

	public IReadOnlyList<MatterFlightPixel> Present(long shownFrame, long privateFrame,
		IReadOnlyList<MatterFlightPixel> formal, IReadOnlyList<MatterFlightPixel> local)
	{
		_local.Clear(); _shown.Clear(); _seen.Clear(); _retire.Clear();
		for (int i = 0; i < local.Count; i++)
			if (local[i].Stamp is { } stamp) _local[stamp.Key.MatterEffectIdentity] = i;
		foreach (var pixel in formal) {
			if (pixel.Stamp is not { } stamp) { _shown.Add(pixel); continue; }
			var key = stamp.Key.MatterEffectIdentity;
			if (!_seen.Add(key)) continue;
			if (!_flights.TryGetValue(key, out var flight)) { _shown.Add(pixel); continue; }
			if (shownFrame >= flight.FormalEnd) continue;
			if (flight.Retired || !flight.HasLocal || _rejected.Contains(flight.LocalInput)) {
				_shown.Add(pixel); continue;
			}
			if (_local.TryGetValue(key, out int i))
				_shown.Add(shownFrame >= privateFrame || flight.FormalEnd == long.MaxValue && FlightClosed(key, flight) ? pixel : local[i]);
			else if (flight.LocalEnd == long.MaxValue || shownFrame >= flight.LocalEnd)
				_shown.Add(pixel);
		}
		foreach (var (key, i) in _local) {
			if (_seen.Contains(key)) continue;
			if (_flights.TryGetValue(key, out var flight) && !_rejected.Contains(flight.LocalInput) && !flight.Retired &&
				flight.HasLocal && shownFrame < flight.FormalEnd &&
				!(flight.FormalEnd == long.MaxValue && FlightClosed(key, flight)))
				_shown.Add(local[i]);
		}
		foreach (var (key, flight) in _flights) {
			bool formalDone = flight.FormalEnd == long.MaxValue || shownFrame >= flight.FormalEnd;
			bool localLandingDone = flight.Retired || !flight.HasLocal || flight.LocalEnd == long.MaxValue || shownFrame >= flight.LocalEnd;
			if (FlightClosed(key, flight) && formalDone && localLandingDone) _retire.Add(key);
		}
		foreach (var key in _retire) _flights.Remove(key);
		return _shown;
	}
}
