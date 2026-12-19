using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Cells;

/// <summary>Only the casting client's short-lived electrical marks. Overlapping walkers keep separate claims
/// and a moving mark follows the physical pixel. Confirmed remote charge can still be read underneath.</summary>
internal sealed class CastChargeHistory
{
	private readonly record struct Pulse(CastEventKey Cause, int Frame, int Source, Electricity.CellStamp Pixel)
	{
		internal bool At(int x, int y, int now) => Frame <= now && now - Frame < Electricity.Recent &&
			(Pixel == null || Pixel.Placed && Pixel.X == x && Pixel.Y == y);
	}
	private struct Entry { internal Pulse Last; internal List<Pulse> Prior; }
	private readonly Dictionary<long, Entry> _cells = new();
	internal delegate int ReadStamp(int x, int y, out int source);
	internal ReadStamp Baseline;
	internal Action<CastEventKey> Observed;

	internal void Set(int x, int y, int frame, int source, Electricity.CellStamp pixel, CastEventKey cause)
	{
		ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(_cells, Electricity.Key(x, y), out bool exists);
		int newest = exists ? Math.Max(frame, entry.Last.Frame) : frame;
		if (exists && entry.Last.Cause != cause && entry.Last.At(x, y, newest)) {
			var prior = entry.Prior ??= new();
			var previous = entry.Last.Cause;
			prior.RemoveAll(p => p.Cause == cause || p.Cause == previous || !p.At(x, y, newest));
			prior.Add(entry.Last);
		}
		entry.Last = new(cause, frame, source, pixel);
	}

	private bool Latest(int x, int y, int now, out Pulse hit, Electricity.CellStamp pixel = null)
	{
		hit = default;
		if (!_cells.TryGetValue(Electricity.Key(x, y), out var entry)) return false;
		bool found = entry.Last.At(x, y, now) && (pixel == null || entry.Last.Pixel == pixel);
		if (found) hit = entry.Last;
		for (int i = (entry.Prior?.Count ?? 0) - 1; i >= 0; i--) {
			var before = entry.Prior[i];
			if (found && before.Frame <= hit.Frame || !before.At(x, y, now) || pixel != null && before.Pixel != pixel) continue;
			hit = before; found = true;
		}
		return found;
	}

	private int Confirmed(int x, int y, int now, out int source)
	{
		source = 0;
		int baseline = Baseline?.Invoke(x, y, out source) ?? Electricity.Never;
		if (baseline <= now) return baseline;
		source = 0;
		return Electricity.Never;
	}

	internal bool Owns(int x, int y, int now) =>
		Latest(x, y, now, out var hit) && hit.Frame >= Confirmed(x, y, now, out _);

	internal int At(int x, int y, int now, out int source)
	{
		int baseline = Confirmed(x, y, now, out source);
		if (!Latest(x, y, now, out var hit) || hit.Frame < baseline) return baseline;
		source = hit.Source;
		Observed?.Invoke(hit.Cause);
		return hit.Frame;
	}

	internal bool Restore(Electricity.CellStamp mark, int now)
	{
		if (!Latest(mark.X, mark.Y, now, out var hit, mark)) return false;
		mark.Cast = hit.Cause; mark.Frame = hit.Frame; mark.Source = hit.Source;
		return true;
	}

	internal void Prune(int now, CastInputKey? input = null, IReadOnlySet<CastEventKey> rejected = null)
	{
		bool Drop(Pulse p) => now - p.Frame >= Electricity.Recent || p.Cause.Cast == input || rejected?.Contains(p.Cause) == true;
		foreach (var (key, old) in _cells) {
			var entry = old;
			entry.Prior?.RemoveAll(Drop);
			if (!Drop(entry.Last)) continue;
			if (entry.Prior is not { Count: > 0 } prior) { _cells.Remove(key); continue; }
			entry.Last = prior[^1]; prior.RemoveAt(prior.Count - 1); _cells[key] = entry;
		}
	}
}
