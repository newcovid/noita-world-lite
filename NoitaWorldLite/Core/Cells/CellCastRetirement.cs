using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.Cells;

/// <summary>Closed inputs occupy contiguous number ranges. An actor's disconnect replaces all its wand ranges.</summary>
internal sealed class CellCastRetirement
{
	private sealed record Range(uint Low, uint High);
	internal sealed class Revision { internal readonly object Empty = new(); }
	private Revision _current = new();
	internal Revision Current => Volatile.Read(ref _current);
	private readonly ConcurrentDictionary<(Guid World, uint Actor, Guid Wand), Range[]> _casts = new();
	private readonly ConcurrentDictionary<Guid, Range[]> _actors = new();

	private static bool Contains(Range[] ranges, uint value)
	{
		int lo = 0, hi = ranges.Length - 1;
		while (lo <= hi) {
			int mid = lo + (hi - lo) / 2;
			var span = ranges[mid];
			if (value < span.Low) hi = mid - 1;
			else if (value > span.High) lo = mid + 1;
			else return true;
		}
		return false;
	}

	private static Range[] Add(Range[] ranges, uint value)
	{
		if (Contains(ranges, value)) return ranges;
		var next = new List<Range>(ranges.Length + 1);
		uint lo = value, hi = value;
		bool placed = false;
		foreach (var span in ranges) {
			if ((ulong)span.High + 1 < lo) next.Add(span);
			else if ((ulong)hi + 1 < span.Low) {
				if (!placed) { next.Add(new(lo, hi)); placed = true; }
				next.Add(span);
			}
			else { lo = Math.Min(lo, span.Low); hi = Math.Max(hi, span.High); }
		}
		if (!placed) next.Add(new(lo, hi));
		return next.ToArray();
	}

	internal bool Closed(CastInputKey cast)
	{
		return _actors.TryGetValue(cast.WorldSession, out var closed) && Contains(closed, cast.ActorSession) ||
			_casts.TryGetValue((cast.WorldSession, cast.ActorSession, cast.Wand), out var inputs) && Contains(inputs, cast.Input);
	}
	internal bool Close(CastInputKey key)
	{
		if (_actors.TryGetValue(key.WorldSession, out var closed) && Contains(closed, key.ActorSession)) return false;
		var wand = (key.WorldSession, key.ActorSession, key.Wand);
		var prior = _casts.GetValueOrDefault(wand) ?? [];
		var next = Add(prior, key.Input);
		if (prior == next) return false;
		_casts[wand] = next;
		Volatile.Write(ref _current, new());
		return true;
	}
	internal bool CloseActor(Guid world, uint actor)
	{
		var prior = _actors.GetValueOrDefault(world) ?? [];
		var next = Add(prior, actor);
		if (prior == next) return false;
		_actors[world] = next;
		foreach (var pair in _casts)
			if (pair.Key.World == world && pair.Key.Actor == actor) _casts.TryRemove(pair.Key, out _);
		Volatile.Write(ref _current, new());
		return true;
	}
}

public sealed partial class CellWorld
{
	private CellCastRetirement _castRetirement;
	internal CellCastRetirement CastRetirement => _castRetirement;
	private ConcurrentDictionary<CoordKey, CellChunk> _trackedCastChunks;
	private int _retireVersion, _sweepVersion, _finishedSweep;
	private IEnumerator<KeyValuePair<CoordKey, CellChunk>> _sweep;
	private CellChunk _sweepChunk;
	private int _sweepRow;
	// Retirement is called by the world owner between steps. Filtered reads are also safe inside parallel workers.
	public void RetireCast(CastInputKey key)
	{
		if (key.IsValid && (_castRetirement ??= new()).Close(key)) CastSourcesRetired();
	}
	public void RetireActor(Guid world, uint actor)
	{
		if (world != default && actor != 0 && (_castRetirement ??= new()).CloseActor(world, actor)) CastSourcesRetired();
	}
	private void CastSourcesRetired()
	{
		_retireVersion++;
		_castDomain?.ClearUnions();
	}
	internal CellCastSource ActiveSources(CellCastSource source) =>
		source == null || _castRetirement == null ? source : source.Without(_castRetirement);
	internal void TrackSources(CellChunk chunk)
	{
		var tracked = _trackedCastChunks;
		if (tracked == null) {
			var fresh = new ConcurrentDictionary<CoordKey, CellChunk>();
			tracked = Interlocked.CompareExchange(ref _trackedCastChunks, fresh, null) ?? fresh;
		}
		tracked[new CoordKey(chunk.CX, chunk.CY)] = chunk;
	}
	internal void ForgetSources(CellChunk chunk) => _trackedCastChunks?.TryRemove(new CoordKey(chunk.CX, chunk.CY), out _);

	/// <summary>Bound idle-page cleanup to this many 64-pixel rows per material frame.</summary>
	internal void CleanRetiredSources(int rows = 16)
	{
		if (_finishedSweep == _retireVersion || _trackedCastChunks == null) return;
		if (_sweep == null) { _sweep = _trackedCastChunks.GetEnumerator(); _sweepVersion = _retireVersion; }
		while (rows-- > 0) {
			if (_sweepChunk == null) {
				if (!_sweep.MoveNext()) {
					_sweep.Dispose(); _sweep = null; _finishedSweep = _sweepVersion;
					return;
				}
				_sweepChunk = _sweep.Current.Value;
				_sweepRow = 0;
			}
			if (_sweepChunk.PruneCastRow(_sweepRow) || ++_sweepRow == CellChunk.Size) _sweepChunk = null;
		}
	}
}
