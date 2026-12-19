using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class CastMatter
{
	private readonly Dictionary<ChunkKey, ReceiptPage> _receipts = new();
	private readonly Dictionary<CastInputKey, CellCastSource.InputRemoval> _closingSources = new();

	private readonly record struct Capture(uint Revision, long Frame, ulong Hash)
	{
		internal bool Ready(ChunkProjection page, long shown) => shown >= Frame && page != null &&
			(page.Revision > Revision || page.Revision == Revision && page.Hash == Hash);
	}

	private sealed class InputReceipts
	{
		internal readonly Dictionary<CastEventKey, Capture> Proofs = new();
		internal HashSet<CastEventKey> Unproven;
		internal Capture? Terminal;
		internal int Pending;
	}

	private sealed class ReceiptPage
	{
		internal CellCastCollector Seen;
		internal readonly List<CastEventKey> NewWrites = new();
		internal readonly Dictionary<CastInputKey, InputReceipts> Inputs = new();
		internal readonly Dictionary<Capture, HashSet<CastEventKey>> Waiting = new();
		internal Dictionary<CastInputKey, HashSet<CastEventKey>> ReleasedWrites;
		internal ChunkProjection Previous;
		internal long Shown = -1;
		internal bool NewCapture;

		internal InputReceipts For(CastInputKey key)
		{
			if (!Inputs.TryGetValue(key, out var input)) Inputs.Add(key, input = new());
			return input;
		}
		internal void Await(CastEventKey key, Capture capture, InputReceipts input)
		{
			if (!Waiting.TryGetValue(capture, out var events)) {
				Waiting.Add(capture, events = new()); NewCapture = true;
			}
			if (events.Add(key)) input.Pending++;
		}
		internal void RemoveWait(CastEventKey key, Capture capture, InputReceipts input)
		{
			if (!Waiting.TryGetValue(capture, out var events) || !events.Remove(key)) return;
			input.Pending--;
			if (events.Count == 0) Waiting.Remove(capture);
		}
		internal void Drop(CastInputKey key)
		{
			if (!Inputs.Remove(key, out var input) || input.Pending == 0) return;
			foreach (var (eventKey, capture) in input.Proofs) RemoveWait(eventKey, capture, input);
		}
		// A source can outlive its pending receipt while a different source keeps the page resident.
		// Keep its correction address until the page is returned or its entire input retires.
		internal bool ReleaseWrite(HashSet<CastEventKey> pending, CastEventKey key)
		{
			if (pending?.Remove(key) != true) return false;
			if (pending.Count != 0) {
				var released = ReleasedWrites ??= new();
				if (!released.TryGetValue(key.Cast, out var writes)) released.Add(key.Cast, writes = new());
				writes.Add(key);
			}
			return true;
		}
		internal bool ReleaseUnproven(HashSet<CastEventKey> pending, CastInputKey cast, HashSet<CastEventKey> unmatched)
		{
			if (pending == null) return false;
			unmatched.RemoveWhere(key => !pending.Remove(key));
			if (unmatched.Count == 0) return false;
			if (pending.Count != 0) {
				// The input is done with this set. Keep it as the correction address for this page.
				var released = ReleasedWrites ??= new();
				if (released.TryGetValue(cast, out var writes)) writes.UnionWith(unmatched);
				else released.Add(cast, unmatched);
			}
			return true;
		}
		internal bool HasReleased(IReadOnlySet<CastEventKey> keys)
		{
			if (ReleasedWrites is not { Count: > 0 } released || keys.Count == 0) return false;
			int total = 0;
			foreach (var writes in released.Values) total += writes.Count;
			if (total == 0) return false;
			if (keys.Count > total) {
				foreach (var writes in released.Values)
					foreach (var w in writes)
						if (keys.Contains(w)) return true;
				return false;
			}
			foreach (var key in keys)
				if (released.TryGetValue(key.Cast, out var writes) && writes.Contains(key)) return true;
			return false;
		}
		internal void RejectReleased(IReadOnlySet<CastEventKey> keys)
		{
			if (ReleasedWrites is not { Count: > 0 } released || keys.Count == 0) return;
			int total = 0;
			foreach (var writes in released.Values) total += writes.Count;
			if (total == 0) return;
			if (keys.Count > total) {
				List<CastInputKey> empty = null;
				foreach (var (cast, writes) in released) {
					writes.RemoveWhere(keys.Contains);
					if (writes.Count == 0) (empty ??= new()).Add(cast);
				}
				if (empty != null)
					foreach (var cast in empty) released.Remove(cast);
				return;
			}
			foreach (var key in keys)
				if (released.TryGetValue(key.Cast, out var writes) && writes.Remove(key) && writes.Count == 0) released.Remove(key.Cast);
		}
		internal void ForgetLocal()
		{
			NewWrites.Clear(); Seen = null;
			ReleasedWrites = null;
			foreach (var (key, part) in Inputs) {
				part.Unproven?.Clear();
				if (part.Proofs.Count == 0 && !part.Terminal.HasValue) Inputs.Remove(key);
			}
		}
	}

	private ReceiptPage PageReceipts(ChunkKey key)
	{
		if (!_receipts.TryGetValue(key, out var page)) _receipts.Add(key, page = new());
		return page;
	}

	internal void Prove(CastMatterReceipt proof)
	{
		var key = proof.Event;
		if (!proof.Terminal && CastOwnerGround.HasLocal(key.Cast)) return;
		var page = PageReceipts(proof.Page);
		var input = page.For(key.Cast);
		var capture = new Capture(proof.Revision, proof.Frame, proof.Hash);
		_tracked.Add(key.Cast);
		if (proof.Terminal) {
			// A whole-input page seal can release the page after close. It proves no exact child event.
			if (input.Terminal is not { } before || capture.Revision > before.Revision) input.Terminal = capture;
			return;
		}
		if (input.Proofs.TryGetValue(key, out var previous)) {
			if (capture.Revision < previous.Revision || capture == previous) return;
			page.RemoveWait(key, previous, input);
		}
		input.Proofs[key] = capture;
		input.Unproven?.Remove(key);
		page.Await(key, capture, input);
	}

	// Proofs for one page capture share both the published revision/hash and the display watermark.
	// Ordinary unchanged updates inspect their page and casts. Each exact key is visited on an
	// arrival, a successful transfer, a close, or an actual reset of that page's display history.
	private void ReconcilePage(ChunkKey page, ReceiptPage ledger, HashSet<CastEventKey> events, ChunkProjection sample, long shown)
	{
		var prior = ledger.Previous;
		bool changed = !ReferenceEquals(prior, sample) || shown != ledger.Shown;
		if (shown < ledger.Shown || prior != null && !ReferenceEquals(prior, sample) &&
			(sample == null || prior.Revision > sample.Revision || prior.Revision == sample.Revision && prior.Hash != sample.Hash)) {
			foreach (var input in ledger.Inputs.Values)
				foreach (var (key, capture) in input.Proofs) ledger.Await(key, capture, input);
		}
		ledger.Previous = sample; ledger.Shown = shown;
		bool released = false;
		foreach (var key in ledger.NewWrites) {
			if (events?.Contains(key) != true) continue;
			var input = ledger.For(key.Cast);
			if (!input.Proofs.TryGetValue(key, out var capture)) (input.Unproven ??= new()).Add(key);
			else if (capture.Ready(sample, shown)) released |= ledger.ReleaseWrite(events, key);
			else ledger.Await(key, capture, input);
		}
		ledger.NewWrites.Clear();
		if (changed || ledger.NewCapture) {
			foreach (var (capture, keys) in ledger.Waiting) {
				if (!capture.Ready(sample, shown)) continue;
				foreach (var key in keys) {
					ledger.Inputs[key.Cast].Pending--;
					released |= ledger.ReleaseWrite(events, key);
				}
				ledger.Waiting.Remove(capture);
			}
			ledger.NewCapture = false;
		}
		foreach (var (cast, input) in ledger.Inputs) {
			if (!Closed(cast)) continue;
			if (sample != null && (input.Pending != 0 || input.Terminal is { } terminal && !terminal.Ready(sample, shown))) {
				_liveInputs.Add(cast);
				continue;
			}
			if (input.Unproven is { Count: > 0 } unmatched) {
				if (sample != null && events?.Any(key => key.Cast != cast) == true && !SettleClosedMatter(page, cast, unmatched)) {
					_liveInputs.Add(cast);
					continue;
				}
				released |= ledger.ReleaseUnproven(events, cast, unmatched);
				input.Unproven = null;
			}
			ledger.Drop(cast);
		}
		if (released) ledger.Seen = null;
	}

	// Another cast can still be using this page. In delegated mode it continues through the
	// material already simulated here. Native liquid levels and non-delegated cells still
	// settle against the applied display, and explicit rejection goes through RejectEvents.
	private bool SettleClosedMatter(ChunkKey page, CastInputKey cast, HashSet<CastEventKey> unmatched)
	{
		bool replaceCells = !CastOwnerGround.HasLocal(cast);
		if (!replaceCells && _volumes.Count == 0) return true;
		if (!ClientMatter.TryCastPage(page, long.MaxValue, out var displayed, out var levels)) return false;
		if (!_closingSources.TryGetValue(cast, out var removal)) _closingSources.Add(cast, removal = new(cast));
		bool prior = _hydrating;
		_hydrating = true;
		try {
			if (replaceCells && Cells.SnapshotSelection(unmatched) is { } selected) {
				var chunk = displayed.ResidentChunk(page.X, page.Y);
				var matter = chunk is { Population: > 0 } ? MatterProjection.Of(chunk, displayed.M) : MatterProjection.Air;
				Cells.RestoreSnapshot(page.X, page.Y, matter.Mat, matter.Flags, matter.Heat, matter.Fall, matter.Vx, matter.Rest,
					chunk?.Pending ?? CellRect.None, selected, displayed.Frame, matter.Stain, matter.CellPhase, matter.Made, matter.Fragments,
					removal, matter.GroundSprites, matter.LiquidFallAges, matter.VerticalSpeeds);
			}
			foreach (var (tile, source) in _volumes) {
				if (tile.X >> CellChunk.TileSideBits != page.X || tile.Y >> CellChunk.TileSideBits != page.Y || !source.Intersects(unmatched)) continue;
				int index = LiquidIndex(tile.X, tile.Y);
				_liquids.SetLiquid(tile.X, tile.Y, levels[index], levels[index + 1]);
				if (removal.Apply(source) is { } remaining) _volumes[tile] = remaining;
				else _volumes.Remove(tile);
			}
		}
		finally { _hydrating = prior; }
		return true;
	}
}
