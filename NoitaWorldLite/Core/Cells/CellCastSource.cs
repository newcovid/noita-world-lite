using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace NoitaWorld.Core.Cells;

/// <summary>Local numbers are only a storage representation. A receipt, callback or comparison between
/// hosts use a typed identity. Formal workers can retain only the input while the writer retains its exact operation key.</summary>
internal sealed class CellCastDomain(bool byInput = false)
{
	internal sealed class Family(CellCastDomain domain, CastInputKey cast)
	{
		internal readonly CellCastDomain Domain = domain;
		internal readonly CastInputKey Cast = cast;
		private readonly Dictionary<(ulong, ulong), CellCastSource> _events = new();
		private Page _page;
		private object _retirement;

		internal bool Closed(CellCastRetirement retired, CellCastRetirement.Revision revision)
		{
			var known = Volatile.Read(ref _retirement);
			if (known == revision) return false;
			if (known == revision.Empty) return true;
			bool closed = retired.Closed(Cast);
			Volatile.Write(ref _retirement, closed ? revision.Empty : revision);
			return closed;
		}

		internal CellCastSource Find(CastEventKey key)
		{
			lock (_events) return _events.GetValueOrDefault((key.PathHigh, key.PathLow));
		}

		internal void FindMatching(IReadOnlySet<CastEventKey> keys, List<CellCastSource> result)
		{
			lock (_events) {
				foreach (var source in _events.Values)
					if (keys.Contains(source.First))
						result.Add(source);
			}
		}

		internal CellCastSource Get(CastEventKey key)
		{
			lock (_events) {
				var path = (key.PathHigh, key.PathLow);
				if (_events.TryGetValue(path, out var saved)) return saved;
				int bit = _events.Count & 63;
				if (bit == 0) _page = new(this, System.Threading.Interlocked.Increment(ref Domain._nextPage));
				_page.Paths[bit] = path;
				var head = new CellCastSource.Word(_page, 1UL << bit);
				var source = new CellCastSource(key, head, null, CellCastSource.ComputeSignature(head, default));
				_events.Add(path, source);
				return source;
			}
		}
	}

	internal sealed class Page(Family family, long number)
	{
		internal readonly Family Family = family;
		internal readonly long Number = number;
		internal readonly (ulong High, ulong Low)[] Paths = new (ulong, ulong)[64];
		internal CastEventKey Key(int bit) => new(Family.Cast, Paths[bit].High, Paths[bit].Low);
	}

	private readonly Dictionary<CastInputKey, WeakReference<Family>> _families = new();
	private long _nextPage;
	private int _births;
	internal const int UnionWayBits = 2, UnionWays = 1 << UnionWayBits, UnionSets = CellChunk.Area;
	private CellCastSource[] _unions;
	internal sealed record PairMemo(CellCastSource First, CellCastSource Second, CellCastSource Union);
	private PairMemo[] _pairs;
	// 4-way set-associative union table for the whole world. Lookups verify every word before reuse.
	internal CellCastSource[] UnionSlots =>
		LazyInitializer.EnsureInitialized(ref _unions, static () => new CellCastSource[UnionSets * UnionWays]);
	internal PairMemo[] PairSlots =>
		LazyInitializer.EnsureInitialized(ref _pairs, static () => new PairMemo[2048]);
	internal void ClearUnions()
	{
		if (_unions != null) Array.Clear(_unions);
		if (_pairs != null) Array.Clear(_pairs);
	}

	internal CellCastSource Source(CastEventKey key)
	{
		if (byInput) key = CastEventKey.Root(key.Cast);
		Family family;
		lock (_families) {
			if (!_families.TryGetValue(key.Cast, out var weak) || !weak.TryGetTarget(out family)) {
				if (++_births % 128 == 0) foreach (var (cast, reference) in _families)
					if (!reference.TryGetTarget(out _)) _families.Remove(cast);
				family = new(this, key.Cast);
				_families[key.Cast] = new(family);
			}
		}
		return family.Get(key);
	}

	internal CellCastSource Find(CastEventKey key)
	{
		if (byInput) key = CastEventKey.Root(key.Cast);
		Family family;
		lock (_families)
			if (!_families.TryGetValue(key.Cast, out var weak) || !weak.TryGetTarget(out family)) return null;
		return family.Find(key);
	}

	internal void FindMatching(IReadOnlySet<CastEventKey> keys, List<CellCastSource> result)
	{
		if (byInput || keys.Count <= 32) {
			foreach (var key in keys)
				if (Find(key) is { } source)
					result.Add(source);
			return;
		}
		List<Family> active = null;
		lock (_families) {
			foreach (var weak in _families.Values)
				if (weak.TryGetTarget(out var family))
					(active ??= new(_families.Count)).Add(family);
		}
		if (active == null) return;
		for (int i = 0; i < active.Count; i++)
			active[i].FindMatching(keys, result);
	}

	internal CellCastSource Import(CellCastSource source)
	{
		if (source == null || source.Domain == this) return source;
		if (source.Domain == null) return Source(source.First);
		CellCastSource result = null;
		foreach (var key in source) result = CellCastSource.Join(result, Source(key));
		return result;
	}
}

/// <summary>Exact immutable set of the casts which produced a cell, vacancy or flight. Swapping two
/// moving cells unions the occupied 64-event words; nearby cells share immutable results.</summary>
public sealed class CellCastSource
{
	internal readonly record struct Word(CellCastDomain.Page Page, ulong Bits);
	private const int RetainedMergeCapacity = 1024;
	[ThreadStatic] private static Word[] _mergeWords;
	private readonly Word _firstWord;
	private readonly Word[] _more;
	private readonly ulong _signature;
	public CastEventKey First { get; }
	public CellCastSource(CastEventKey first) => First = first;
	internal CellCastSource(CastEventKey first, Word head, Word[] more, ulong signature = 0)
	{
		First = first; _firstWord = head; _more = more; _signature = signature;
	}
	internal CellCastDomain Domain => _firstWord.Page?.Family.Domain;
	internal int Words => _firstWord.Page == null ? 0 : 1 + (_more?.Length ?? 0);
	internal bool IsSingle => _more == null && (_firstWord.Page == null || BitOperations.IsPow2(_firstWord.Bits));
	internal int Count {
		get {
			if (_firstWord.Page == null) return 1;
			int count = BitOperations.PopCount(_firstWord.Bits);
			if (_more != null) foreach (var word in _more) count += BitOperations.PopCount(word.Bits);
			return count;
		}
	}
	internal Word At(int i) => i == 0 ? _firstWord : _more[i - 1];

	public struct Enumerator
	{
		private readonly CellCastSource _source;
		private int _index;
		private Word _word;
		public CastEventKey Current { get; private set; }
		internal Enumerator(CellCastSource source) { _source = source; _index = -1; }
		public bool MoveNext()
		{
			if (_source._firstWord.Page == null) { Current = _source.First; return ++_index == 0; }
			if (_word.Bits == 0) {
				if (++_index >= _source.Words) return false;
				_word = _source.At(_index);
			}
			Current = _word.Page.Key(BitOperations.TrailingZeroCount(_word.Bits));
			_word = new(_word.Page, _word.Bits & (_word.Bits - 1));
			return true;
		}
	}
	public Enumerator GetEnumerator() => new(this);
	public void Collect(ISet<CastEventKey> keys) { foreach (var key in this) keys.Add(key); }
	internal bool Intersects(IReadOnlySet<CastEventKey> keys)
	{
		foreach (var key in this) if (keys.Contains(key)) return true;
		return false;
	}

	// Both operands already use this world's storage. Numeric page addresses are local to that world.
	internal bool OverlapsLocal(CellCastSource other)
	{
		if (other == null || Domain == null || Domain != other.Domain) return false;
		if (ReferenceEquals(this, other)) return true;
		var scan = Words <= other.Words ? this : other;
		var search = ReferenceEquals(scan, this) ? other : this;
		for (int i = 0; i < scan.Words; i++)
			if (search.HasMatchingBits(scan.At(i))) return true;
		return false;
	}

	private bool HasMatchingBits(Word probe)
	{
		int low = 0, high = Words - 1;
		while (low <= high) {
			int middle = low + (high - low) / 2;
			var word = At(middle);
			if (word.Page.Number == probe.Page.Number) return (word.Bits & probe.Bits) != 0;
			if (word.Page.Number < probe.Page.Number) low = middle + 1;
			else high = middle - 1;
		}
		return false;
	}
	// A moving cell, its prior vacancy and its flight can all share this immutable set.
	// Publish both the retirement revision and the result together across grid workers.
	private sealed record Reduction(CellCastRetirement.Revision Revision, CellCastSource Value);
	private object _reduction;

	// A closing input can leave the same mixed source on many cells and pages. This memo
	// lasts for one reconciliation, alongside the ordinary world-wide retirement cache.
	internal sealed class InputRemoval(CastInputKey input)
	{
		private readonly Dictionary<CellCastSource, CellCastSource> _remaining = new();

		internal CellCastSource Apply(CellCastSource source)
		{
			if (source.IsSingle) return source.First.Cast == input ? null : source;
			if (!_remaining.TryGetValue(source, out var value))
				_remaining.Add(source, value = source.Filter(input: input));
			return value;
		}
	}

	internal CellCastSource Without(CellCastRetirement retired)
	{
		var revision = retired.Current;
		var saved = System.Threading.Volatile.Read(ref _reduction);
		if (saved == revision) return this;
		if (saved == revision.Empty) return null;
		if (saved is Reduction previous && previous.Revision == revision) return previous.Value;
		var active = Filter(retired, revision);
		object result = active == this ? revision : active == null ? revision.Empty : new Reduction(revision, active);
		System.Threading.Volatile.Write(ref _reduction, result);
		return active;
	}
	private CellCastSource Filter(CellCastRetirement retired = null, CellCastRetirement.Revision revision = null, CastInputKey input = default)
	{
		// Many distinct cell sources contain words from the same handful of casts.
		// Resolve their closure once per family and world revision.
		bool Closed(CellCastDomain.Family family) => retired == null ? family.Cast == input : family.Closed(retired, revision);
		if (_more == null) {
			bool closed = _firstWord.Page is { } page ? Closed(page.Family) : retired?.Closed(First.Cast) ?? First.Cast == input;
			return closed ? null : this;
		}
		bool replaceFirst = retired?.Closed(First.Cast) ?? First.Cast == input;
		int keep = 0;
		CellCastDomain.Family firstFamily = null;
		for (int i = 0; i < Words; i++) {
			var family = At(i).Page.Family;
			if (Closed(family)) continue;
			if (replaceFirst && family != firstFamily && (firstFamily == null || Compare(family.Cast, firstFamily.Cast) < 0)) firstFamily = family;
			keep++;
		}
		if (keep == Words) return this;
		if (keep == 0) return null;
		bool rented = keep > RetainedMergeCapacity;
		var words = rented ? ArrayPool<Word>.Shared.Rent(keep) : _mergeWords;
		if (words == null || words.Length < keep)
			words = _mergeWords = new Word[(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, keep))];
		int count = 0;
		try {
			(ulong High, ulong Low) minimum = (ulong.MaxValue, ulong.MaxValue);
			for (int i = 0; i < Words; i++) {
				var word = At(i);
				var family = word.Page.Family;
				if (Closed(family)) continue;
				words[count++] = word;
				// The input orders before the event path. Higher input keys cannot supply First.
				if (!replaceFirst || family != firstFamily) continue;
				for (ulong bits = word.Bits; bits != 0; bits &= bits - 1) {
					var path = word.Page.Paths[BitOperations.TrailingZeroCount(bits)];
					if (path.High < minimum.High || path.High == minimum.High && path.Low < minimum.Low) minimum = path;
				}
			}
			CastEventKey firstKey = replaceFirst ? new(firstFamily.Cast, minimum.High, minimum.Low) : First;
			if (count == 1 && BitOperations.IsPow2(words[0].Bits)) {
				int bit = BitOperations.TrailingZeroCount(words[0].Bits);
				if (words[0].Page.Family.Find(words[0].Page.Key(bit)) is { } singleton)
					return singleton;
			}
			return Intern(Domain, firstKey, words[0], words.AsSpan(1, count - 1));
		}
		finally {
			Array.Clear(words, 0, count);
			if (rented) ArrayPool<Word>.Shared.Return(words);
		}
	}

	internal static ulong ComputeSignature(Word head, ReadOnlySpan<Word> tail)
	{
		ulong signature = NoitaHashing.Fnv64OffsetBasis;
		signature = NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv1a64Step(signature, (ulong)head.Page.Number), head.Bits);
		for (int i = 0; i < tail.Length; i++) {
			var w = tail[i];
			signature = NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv1a64Step(signature, (ulong)w.Page.Number), w.Bits);
		}
		return signature;
	}

	private static CellCastSource Intern(CellCastDomain domain, CastEventKey firstKey, Word head, ReadOnlySpan<Word> tail, ulong precomputedSignature = 0)
	{
		ulong signature = precomputedSignature != 0 ? precomputedSignature : ComputeSignature(head, tail);
		if (domain == null)
			return new CellCastSource(firstKey, head, tail.IsEmpty ? null : tail.ToArray(), signature);
		var slots = domain.UnionSlots;
		int baseSlot = ((int)(signature ^ (signature >> 32)) & (CellCastDomain.UnionSets - 1)) << CellCastDomain.UnionWayBits;
		int emptyWay = -1;
		for (int way = 0; way < CellCastDomain.UnionWays; way++) {
			var hit = Volatile.Read(ref slots[baseSlot + way]);
			if (hit == null) {
				if (emptyWay < 0) emptyWay = way;
				continue;
			}
			if (hit._signature == signature && hit._firstWord == head &&
				(tail.IsEmpty ? hit._more == null : hit._more != null && tail.SequenceEqual(hit._more)))
				return hit;
		}
		var union = new CellCastSource(firstKey, head, tail.IsEmpty ? null : tail.ToArray(), signature);
		int targetWay = emptyWay >= 0 ? emptyWay : (int)((signature >> 16) & (CellCastDomain.UnionWays - 1));
		Volatile.Write(ref slots[baseSlot + targetWay], union);
		return union;
	}

	public static CellCastSource Join(CellCastSource first, CellCastSource second)
	{
		if (first == second || second == null) return first;
		if (first == null) return second;
		if (first.Domain == null || first.Domain != second.Domain) {
			if (first.Words == 0 && second.Words == 0 && first.First == second.First) return first;
			var domain = first.Domain ?? second.Domain ?? new CellCastDomain();
			first = domain.Import(first); second = domain.Import(second);
			if (first == second) return first;
		}
		var a = first._firstWord;
		var b = second._firstWord;
		if (first._more == null && second._more == null && a.Page == b.Page) {
			ulong both = a.Bits | b.Bits;
			if (both == a.Bits) return first;
			if (both == b.Bits) return second;
			return Intern(first.Domain, Min(first, second), new(a.Page, both), default);
		}
		var pairs = first.Domain.PairSlots;
		int pairSlot = unchecked(RuntimeHelpers.GetHashCode(first) + RuntimeHelpers.GetHashCode(second)) & (pairs.Length - 1);
		var memo = Volatile.Read(ref pairs[pairSlot]);
		if (memo != null && (memo.First == first && memo.Second == second || memo.First == second && memo.Second == first))
			return memo.Union;
		var merged = Merge(first, second);
		Volatile.Write(ref pairs[pairSlot], new(first, second, merged));
		return merged;
	}

	// Sweeping gas repeatedly encounters the same sources on adjacent cells. The sparse
	// owner step is serial and can share these exact results until the current sweep ends.
	internal sealed class SweepUnions
	{
		private readonly CellCastSourcePair[] _entries = new CellCastSourcePair[1024];

		private readonly record struct CellCastSourcePair(CellCastSource First, CellCastSource Second, CellCastSource Union);

		internal CellCastSource Join(CellCastSource first, CellCastSource second)
		{
			if (first == second || second == null) return first;
			if (first == null) return second;
			if (first._more == null && second._more == null) return CellCastSource.Join(first, second);
			int slot = unchecked(RuntimeHelpers.GetHashCode(first) + RuntimeHelpers.GetHashCode(second)) & (_entries.Length - 1);
			ref var entry = ref _entries[slot];
			if (entry.First == first && entry.Second == second || entry.First == second && entry.Second == first)
				return entry.Union;
			var union = CellCastSource.Join(first, second);
			entry = new(first, second, union);
			return union;
		}

		internal void Clear() => Array.Clear(_entries);
	}

	private static CellCastSource Merge(CellCastSource first, CellCastSource second)
	{
		int aWords = first.Words, bWords = second.Words;
		// Fast read-only subset check: avoids touching _mergeWords and Array.Clear when first ⊇ second or second ⊇ first.
		{
			bool subIncludesA = aWords >= bWords, subIncludesB = bWords >= aWords;
			int sa = 0, sb = 0;
			while ((subIncludesA || subIncludesB) && (sa < aWords || sb < bWords)) {
				Word wa = sa < aWords ? first.At(sa) : default;
				Word wb = sb < bWords ? second.At(sb) : default;
				long pa = wa.Page?.Number ?? long.MaxValue;
				long pb = wb.Page?.Number ?? long.MaxValue;
				if (pa < pb) {
					subIncludesB = false;
					sa++;
				}
				else if (pb < pa) {
					subIncludesA = false;
					sb++;
				}
				else {
					ulong u = wa.Bits | wb.Bits;
					subIncludesA &= u == wa.Bits;
					subIncludesB &= u == wb.Bits;
					sa++;
					sb++;
				}
			}
			if (subIncludesA) return first;
			if (subIncludesB) return second;
		}

		// Reuse the ordered output for both cache comparison and materialization. Dense reactions
		// can carry hundreds of words, so avoid repeating the two-list merge on every cache miss.
		int capacity = aWords + bWords;
		bool rented = capacity > RetainedMergeCapacity;
		var words = rented ? ArrayPool<Word>.Shared.Rent(capacity) : _mergeWords;
		if (words == null || words.Length < capacity)
			words = _mergeWords = new Word[(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, capacity))];
		int count = 0;
		try {
			int ia = 0, ib = 0;
			ulong signature = NoitaHashing.Fnv64OffsetBasis;
			while (ia < aWords || ib < bWords) {
				var word = MergeWord(first, second, aWords, bWords, ref ia, ref ib, out _, out _);
				signature = NoitaHashing.Fnv1a64Step(NoitaHashing.Fnv1a64Step(signature, (ulong)word.Page.Number), word.Bits);
				words[count++] = word;
			}
			return Intern(first.Domain, Min(first, second), words[0], words.AsSpan(1, count - 1), signature);
		}
		finally {
			// Scratch must never keep an old world's source pages alive on a game or worker thread.
			Array.Clear(words, 0, count);
			if (rented) ArrayPool<Word>.Shared.Return(words);
		}
	}

	private static Word MergeWord(CellCastSource a, CellCastSource b, int aWords, int bWords, ref int ia, ref int ib, out ulong left, out ulong right)
	{
		Word wa = ia < aWords ? a.At(ia) : default, wb = ib < bWords ? b.At(ib) : default;
		long pa = wa.Page?.Number ?? long.MaxValue, pb = wb.Page?.Number ?? long.MaxValue;
		left = right = 0;
		if (pa <= pb) { left = wa.Bits; ia++; }
		if (pb <= pa) { right = wb.Bits; ib++; }
		return new(pa <= pb ? wa.Page : wb.Page, left | right);
	}
	private static void Put(Word word, ref int count, ref Word head, Word[] tail)
	{
		if (count == 0) head = word;
		else tail[count - 1] = word;
		count++;
	}
	private static CastEventKey Min(CellCastSource a, CellCastSource b) => Compare(a.First, b.First) <= 0 ? a.First : b.First;
	// Host liquid reads the union of all occupied pixels before changing a tile. A sequence
	// of binary merges used to allocate several intermediate arrays for this one read.
	private sealed class BlockUnion
	{
		internal readonly Dictionary<CellCastDomain.Page, ulong> Words = new();
		internal readonly List<CellCastDomain.Page> Pages = new();
	}
	[ThreadStatic] private static BlockUnion _block;
	internal static CellCastSource JoinBlock(ReadOnlySpan<CellCastSource> sources)
	{
		if (sources.Length < 2) return sources.IsEmpty ? null : sources[0];
		if (sources.Length == 2) return Join(sources[0], sources[1]);
		var domain = sources[0].Domain;
		foreach (var source in sources) {
			if (domain != null && source.Domain == domain) continue;
			CellCastSource imported = null;
			foreach (var value in sources) imported = Join(imported, value);
			return imported;
		}
		var scratch = _block ??= new();
		var smallest = sources[0];
		CellCastSource largest = null;
		int total = 0, largestCount = 0;
		try {
			foreach (var source in sources) {
				int count = 0;
				if (Compare(source.First, smallest.First) < 0) smallest = source;
				for (int i = 0; i < source.Words; i++) {
					var word = source.At(i);
					ref ulong saved = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(scratch.Words, word.Page, out bool existed);
					if (!existed) scratch.Pages.Add(word.Page);
					total += BitOperations.PopCount(word.Bits & ~saved);
					count += BitOperations.PopCount(word.Bits);
					saved |= word.Bits;
				}
				if (count > largestCount) { largest = source; largestCount = count; }
			}
			if (total == largestCount) return largest;
			scratch.Pages.Sort(static (a, b) => a.Number.CompareTo(b.Number));
			var pages = scratch.Pages;
			int pageCount = pages.Count;
			var head = new Word(pages[0], scratch.Words[pages[0]]);
			if (pageCount == 1)
				return Intern(domain, smallest.First, head, default);
			int tailLen = pageCount - 1;
			bool rented = tailLen > RetainedMergeCapacity;
			var words = rented ? ArrayPool<Word>.Shared.Rent(tailLen) : _mergeWords;
			if (words == null || words.Length < tailLen)
				words = _mergeWords = new Word[(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(16, tailLen))];
			try {
				for (int i = 1; i < pageCount; i++) words[i - 1] = new(pages[i], scratch.Words[pages[i]]);
				return Intern(domain, smallest.First, head, words.AsSpan(0, tailLen));
			}
			finally {
				Array.Clear(words, 0, tailLen);
				if (rented) ArrayPool<Word>.Shared.Return(words);
			}
		}
		finally {
			scratch.Words.Clear();
			scratch.Pages.Clear();
		}
	}
	private static int Compare(CastInputKey a, CastInputKey b)
	{
		int order = a.WorldSession.CompareTo(b.WorldSession);
		if (order == 0) order = a.ActorSession.CompareTo(b.ActorSession);
		if (order == 0) order = a.Wand.CompareTo(b.Wand);
		return order != 0 ? order : a.Input.CompareTo(b.Input);
	}

	private static int Compare(CastEventKey a, CastEventKey b)
	{
		int order = Compare(a.Cast, b.Cast);
		if (order == 0) order = a.PathHigh.CompareTo(b.PathHigh);
		return order != 0 ? order : a.PathLow.CompareTo(b.PathLow);
	}
}

/// <summary>Expand each physical event at most once per collection. Subsequent writes to the same page
/// cost one bitwise union per occupied word even when several hundred blasts contributed.</summary>
internal sealed class CellCastCollector
{
	private readonly Dictionary<CellCastDomain.Page, ulong> _seen = new();
	private CellCastSource _last;
	private CellCastRetirement.Revision _swept;
	internal bool Empty => _seen.Count == 0 && _last == null;
	internal void Add(CellCastSource source, ISet<CastEventKey> keys, ISet<CastInputKey> casts = null, List<CastEventKey> additions = null)
	{
		if (ReferenceEquals(_last, source)) return;
		_last = source;
		if (source.Words == 0) {
			if (keys.Add(source.First)) { casts?.Add(source.First.Cast); additions?.Add(source.First); }
			return;
		}
		for (int i = 0; i < source.Words; i++) {
			var word = source.At(i);
			Add(word.Page, word.Bits, keys, casts, additions);
		}
	}
	internal void Add(CellCastDomain.Page page, ulong bits, ISet<CastEventKey> keys, ISet<CastInputKey> casts = null,
		List<CastEventKey> additions = null)
	{
		ref ulong seen = ref CollectionsMarshal.GetValueRefOrAddDefault(_seen, page, out _);
		ulong added = bits & ~seen;
		if (added == 0) return;
		seen |= added;
		casts?.Add(page.Family.Cast);
		for (; added != 0; added &= added - 1) {
			var key = page.Key(BitOperations.TrailingZeroCount(added));
			if (keys.Add(key)) additions?.Add(key);
		}
	}
	internal void Forget(CellCastSource single)
	{
		_last = null;
		if (single == null || single.Words == 0) return;
		var word = single.At(0);
		if (!_seen.TryGetValue(word.Page, out ulong bits)) return;
		bits &= ~word.Bits;
		if (bits == 0) _seen.Remove(word.Page);
		else _seen[word.Page] = bits;
	}
	internal void Prune(CellCastRetirement retired)
	{
		if (retired == null || _swept == retired.Current) return;
		_swept = retired.Current;
		foreach (var page in _seen.Keys) if (retired.Closed(page.Family.Cast)) _seen.Remove(page);
		_last = null;
	}
	internal void Clear() { _seen.Clear(); _last = null; _swept = null; }
}
