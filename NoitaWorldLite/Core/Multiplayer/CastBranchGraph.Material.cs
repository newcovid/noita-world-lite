using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

internal sealed partial class CastBranchGraph
{
	private MaterialReads _materialReads;

	/// <summary>Record a cell read using the same packed producer bits as the cell. Each reader
	/// keeps exact read orders without expanding its relationship to each contributing event.</summary>
	internal CastEventKey? ReadMaterial(CellCastSource sources, CastEventKey dependent)
	{
		if (sources.IsSingle) {
			var writer = sources.First;
			if (writer == dependent) return null;
			Read(writer, dependent);
			return Retired(writer) ? writer : null;
		}
		if (!dependent.Cast.IsValid) return null;
		return (_materialReads ??= new(this)).Record(sources, Address(dependent), Order);
	}

	private sealed class MaterialReads(CastBranchGraph graph)
	{
		private readonly record struct Sample(long Order, ulong Bits);
		private struct Timeline
		{
			private Sample _first;
			private List<Sample> _later;

			internal void Add(long order, ulong bits)
			{
				if (_first.Order == 0 || _first.Order == order) {
					_first = new(order, _first.Bits | bits);
					return;
				}
				_later ??= new();
				if (_later.Count != 0 && _later[^1].Order == order)
					_later[^1] = new(order, _later[^1].Bits | bits);
				else
					_later.Add(new(order, bits));
			}

			internal long FirstAtOrAfter(long cutoff, ulong bit)
			{
				if (_first.Order >= cutoff && (_first.Bits & bit) != 0) return _first.Order;
				if (_later == null || _later[^1].Order < cutoff) return 0;
				int lo = 0, hi = _later.Count;
				while (lo < hi) {
					int mid = (lo + hi) / 2;
					if (_later[mid].Order < cutoff) lo = mid + 1;
					else hi = mid;
				}
				for (int i = lo; i < _later.Count; i++)
					if ((_later[i].Bits & bit) != 0) return _later[i].Order;
				return 0;
			}
		}

		private sealed class ReadPage
		{
			internal ulong Seen, Withdrawn;
			internal readonly Dictionary<CastInputKey, Dictionary<Branch, Timeline>> Readers = new();
		}
		private readonly Dictionary<CellCastDomain.Page, ReadPage> _pages = new();
		private readonly Dictionary<CastInputKey, HashSet<CellCastDomain.Page>> _produced = new(), _consumed = new();
		private readonly HashSet<CellCastDomain> _domains = new();

		internal CastEventKey? Record(CellCastSource sources, Branch dependent, long order)
		{
			_domains.Add(sources.Domain);
			CastEventKey? withdrawn = null;
			for (int i = 0; i < sources.Words; i++) {
				var (producer, bits) = sources.At(i);
				if (!_pages.TryGetValue(producer, out var page)) {
					_pages.Add(producer, page = new());
					Index(_produced, producer.Family.Cast, producer);
				}
				// Address each producer once, including a source created without a birth link.
				// This lets a rejection of its cast reach the source and all of its readers.
				for (ulong unseen = bits & ~page.Seen; unseen != 0; unseen &= unseen - 1) {
					int bit = BitOperations.TrailingZeroCount(unseen);
					if (graph.Address(producer.Key(bit)).RetiredFrom.HasValue) page.Withdrawn |= 1UL << bit;
				}
				page.Seen |= bits;
				if (!page.Readers.TryGetValue(dependent.Key.Cast, out var readers)) {
					page.Readers.Add(dependent.Key.Cast, readers = new());
					Index(_consumed, dependent.Key.Cast, producer);
				}
				ref var timeline = ref CollectionsMarshal.GetValueRefOrAddDefault(readers, dependent, out _);
				timeline.Add(order, bits);
				if (withdrawn.HasValue) continue;
				for (ulong gone = bits & page.Withdrawn; gone != 0; gone &= gone - 1) {
					var key = producer.Key(BitOperations.TrailingZeroCount(gone));
					if (key != dependent.Key) { withdrawn = key; break; }
				}
			}
			return withdrawn;
		}

		internal void Withdraw(Branch writer, long cutoff, Queue<(Branch, long)> queue)
		{
			if (!_produced.ContainsKey(writer.Key.Cast)) return;
			foreach (var domain in _domains) {
				if (domain.Find(writer.Key) is not { } single) continue;
				var (producer, bit) = single.At(0);
				if (!_pages.TryGetValue(producer, out var page)) continue;
				page.Withdrawn |= bit;
				foreach (var readers in page.Readers.Values)
					foreach (var (reader, reads) in readers) {
						if (reader == writer) continue;
						long at = reads.FirstAtOrAfter(cutoff, bit);
						if (at != 0) Schedule(queue, reader, at);
					}
			}
		}

		internal void Forget(CastInputKey input)
		{
			if (_produced.Remove(input, out var produced))
				foreach (var producer in produced) {
					var page = _pages[producer];
					_pages.Remove(producer);
					foreach (var reader in page.Readers.Keys) Unindex(_consumed, reader, producer);
				}
			if (_consumed.Remove(input, out var consumed))
				foreach (var producer in consumed) {
					var page = _pages[producer];
					page.Readers.Remove(input);
					if (page.Readers.Count != 0) continue;
					_pages.Remove(producer);
					Unindex(_produced, producer.Family.Cast, producer);
				}
			if (_pages.Count == 0) _domains.Clear();
		}

		private static void Index(Dictionary<CastInputKey, HashSet<CellCastDomain.Page>> index,
			CastInputKey cast, CellCastDomain.Page page)
		{
			if (!index.TryGetValue(cast, out var pages)) index.Add(cast, pages = new());
			pages.Add(page);
		}

		private static void Unindex(Dictionary<CastInputKey, HashSet<CellCastDomain.Page>> index,
			CastInputKey cast, CellCastDomain.Page page)
		{
			var pages = index[cast];
			pages.Remove(page);
			if (pages.Count == 0) index.Remove(cast);
		}
	}
}
