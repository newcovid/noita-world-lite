using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

internal static class CastMatterDelivery
{
	private sealed class PageWrites
	{
		internal readonly HashSet<CastEventKey> Events = new();
		internal readonly CellCastCollector Collected = new();
		internal readonly HashSet<CastEventKey> NewlyCovered = new();
	}

	// Material workers record inputs by page. Only actual operation writes have exact event identities.
	private sealed class PendingPage
	{
		internal readonly Dictionary<CellCastDomain.Page, ulong> Words = new();
		internal readonly HashSet<CastEventKey> Exact = new();
		private CellCastSource _last;
		internal void Add(CellCastSource source)
		{
			if (_last == source) return;
			_last = source;
			for (int i = 0; i < source.Words; i++) {
				var word = source.At(i);
				CollectionsMarshal.GetValueRefOrAddDefault(Words, word.Page, out _) |= word.Bits;
			}
		}
		internal void Clear() { Words.Clear(); Exact.Clear(); _last = null; }
	}

	private sealed class WorkerWrites
	{
		internal readonly Dictionary<ChunkKey, PendingPage> Pages = new();
		private readonly Stack<PendingPage> _spare = new();
		private ChunkKey _lastPage;
		private PendingPage _last;

		internal PendingPage For(ChunkKey page)
		{
			if (_last == null || _lastPage != page) {
				ref var pending = ref CollectionsMarshal.GetValueRefOrAddDefault(Pages, page, out _);
				pending ??= _spare.TryPop(out var reuse) ? reuse : new();
				(_lastPage, _last) = (page, pending);
			}
			return _last;
		}

		internal void Clear()
		{
			foreach (var page in Pages.Values) { page.Clear(); _spare.Push(page); }
			Pages.Clear(); _last = null;
		}
	}

	private static ThreadLocal<WorkerWrites> _pending = new(static () => new());
	private static readonly ConcurrentQueue<WorkerWrites> PendingBatches = new();
	private static readonly Dictionary<ChunkKey, PageWrites> Writes = new();
	private sealed class Handover
	{
		internal readonly Dictionary<(ChunkKey Page, CastEventKey Event), uint> Pages = new();
		internal readonly Dictionary<ChunkKey, uint> Terminal = new();
		internal int PendingTerminal;
		internal bool Sealing, Sealed, Shown;
	}
	private sealed class Owner
	{
		internal readonly Dictionary<CastInputKey, Handover> Inputs = new();
		internal readonly List<CastMatterReceipt> Ready = new();
		internal bool Dirty;
	}
	private static readonly ConditionalWeakTable<NetworkPeer, Owner> Owners = new();
	private static readonly HashSet<(ChunkKey, CastEventKey)> Reserved = new();
	private static readonly ConcurrentQueue<CastInputKey> Applied = new();
	private static readonly Dictionary<ChunkKey, List<(Owner Owner, CastInputKey Key, Handover Handover)>> TerminalCaptures = new();
	private const int AppliedPerPacket = 64;
	private static readonly List<CastMatterReceipt> Received = new(CastMatterReceipt.PerPacket);

	internal static void Wrote(int x, int y)
	{
		var source = Content.Cells.MatterSystem.World?.ActiveSources(CellCastOrigin.Current);
		if (source != null) Wrote(x, y, source);
		if (CellCastOrigin.DirectWrite is { } key) WroteDirect(x >> CellChunk.Bits, y >> CellChunk.Bits, key);
	}

	internal static void Wrote(int x, int y, CellCastSource source) =>
		WrotePage(x >> CellChunk.Bits, y >> CellChunk.Bits, source);

	internal static void WrotePage(int cx, int cy, CellCastSource source)
	{
		if (source == null) return;
		if (source.Words == 0) {
			var world = Content.Cells.MatterSystem.World;
			if (world == null) return;
			source = world.ImportCastSource(source);
		}
		WriteAt(cx, cy).Add(source);
	}

	internal static void WroteDirect(int cx, int cy, CastEventKey key) => WriteAt(cx, cy).Exact.Add(key);

	private static PendingPage WriteAt(int cx, int cy)
	{
		var worker = _pending.Value;
		if (worker.Pages.Count == 0) PendingBatches.Enqueue(worker);
		return worker.For(new((ushort)cx, (ushort)cy));
	}

	internal static void Refresh(HashSet<ChunkKey> interest, HashSet<ChunkKey> refresh)
	{
		var world = Content.Cells.MatterSystem.World;
		// CellWorld.Step has joined every worker before replication. Leaving a page's interest
		// also drops transient off-screen writes without expanding their source bits to event keys.
		while (PendingBatches.TryDequeue(out var worker)) {
			foreach (var (page, pending) in worker.Pages) {
				if (!interest.Contains(page)) continue;
				ExtendMaterialView(page, pending, interest);
				if (!Writes.TryGetValue(page, out var writes)) Writes.Add(page, writes = new());
				foreach (var (word, bits) in pending.Words) writes.Collected.Add(word, bits, writes.NewlyCovered);
				writes.Events.UnionWith(pending.Exact);
			}
			worker.Clear();
		}
		foreach (var (page, writes) in Writes) {
			var events = writes.Events;
			if (!interest.Contains(page)) {
				foreach (var key in events) Release((page, key));
				Writes.Remove(page);
				continue;
			}
			writes.Collected.Prune(world?.CastRetirement);
			foreach (var input in writes.NewlyCovered) {
				var peer = FindOwner(input);
				if (peer == null) world?.RetireCast(input.Cast);
				else if (WorldReplication.Interest(peer).Contains(page)) TrackPage(peer, input.Cast, page);
				else writes.Collected.Forget(world?.CastSource(input));
			}
			writes.NewlyCovered.Clear();
			events.RemoveWhere(key => {
				var address = (page, key);
				var peer = FindOwner(key);
				if (peer == null || !WorldReplication.Interest(peer).Contains(page)) {
					if (peer == null) world?.RetireCast(key.Cast);
					return Release(address);
				}
				var handover = TrackPage(peer, key.Cast, page);
				if (handover.Pages.ContainsKey(address)) return true;
				if (Reserved.Add(address)) CastPredictionBridge.RetainFuture(key);
				return false;
			});
			if (events.Count > 0) refresh.Add(page);
			else if (writes.Collected.Empty) Writes.Remove(page);
		}
		TerminalCaptures.Clear();
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!Owners.TryGetValue(peer, out var owner)) continue;
			var view = WorldReplication.Interest(peer);
			foreach (var (key, handover) in owner.Inputs) {
				if (!handover.Sealing) continue;
				foreach (var (page, revision) in handover.Terminal) {
					if (!view.Contains(page)) { handover.Terminal.Remove(page); continue; }
					if (revision != 0) continue;
					if (!TerminalCaptures.TryGetValue(page, out var requests)) TerminalCaptures.Add(page, requests = new());
					requests.Add((owner, key, handover));
					refresh.Add(page);
				}
			}
		}
	}

	private static void ExtendMaterialView(ChunkKey page, PendingPage pending, HashSet<ChunkKey> interest)
	{
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!WorldReplication.AtMatterFrontier(peer, page)) continue;
			bool belongs = false;
			foreach (var source in pending.Words.Keys) if (Owns(peer, source.Family.Cast)) { belongs = true; break; }
			if (!belongs) foreach (var write in pending.Exact) if (Owns(peer, write.Cast)) { belongs = true; break; }
			if (belongs && WorldReplication.FollowMatterFrontier(peer, page, out var expanded))
				interest.UnionWith(expanded.Keys());
		}
	}

	private static bool Owns(NetworkPeer peer, CastInputKey cast) =>
		peer.Guard.ActorSession == cast.ActorSession && peer.Guard.World.Session == cast.WorldSession;

	private static Handover TrackPage(NetworkPeer peer, CastInputKey key, ChunkKey page)
	{
		var inputs = Owners.GetOrCreateValue(peer).Inputs;
		if (!inputs.TryGetValue(key, out var handover)) inputs.Add(key, handover = new());
		if (!handover.Sealed) handover.Terminal.TryAdd(page, 0);
		return handover;
	}

	private static bool Release((ChunkKey Page, CastEventKey Key) address)
	{
		if (Reserved.Remove(address)) CastPredictionBridge.ReleaseFuture(address.Key);
		return true;
	}

	private static NetworkPeer FindOwner(CastEventKey key)
	{
		foreach (var peer in NetworkSession.Peers.Values)
			if (Owns(peer, key.Cast)) return peer;
		return null;
	}

	internal static void Captured(ChunkKey page, ChunkProjection sample)
	{
		if (sample.CaptureGroup != null && TerminalCaptures.Remove(page, out var captures))
			foreach (var (owner, key, handover) in captures) {
				handover.Terminal[page] = sample.Revision;
				handover.PendingTerminal++;
				owner.Ready.Add(new(CastEventKey.Root(key), page, sample.Revision, sample.Frame, sample.Hash) { Terminal = true });
				owner.Dirty = true;
			}
		if (!Writes.TryGetValue(page, out var writes) || writes.Events.Count == 0) return;
		foreach (var key in writes.Events) {
			var address = (page, key);
			var peer = FindOwner(key);
			if (peer == null || !Owners.TryGetValue(peer, out var owner) || !owner.Inputs.TryGetValue(key.Cast, out var handover)) {
				Release(address); continue;
			}
			if (handover.Pages.TryAdd(address, sample.Revision)) {
				// CastMatter.Prove ignores non-terminal receipts for delegated local casts; keep page tracking
				// and terminal seals while avoiding thousands of dead-on-arrival MaterialFlight receipts.
				if (CastOwnerGround.Delegated(key.Cast)) Release(address);
				else {
					owner.Ready.Add(new(key, page, sample.Revision, sample.Frame, sample.Hash));
					owner.Dirty = true;
				}
				TerrainPrediction.MatterCaptured(key);
			}
		}
		writes.Events.Clear();
	}

	// Delay a lifetime watermark until this owner's receipts precede it in the same ordered stream.
	internal static bool Flush(NetworkPeer peer)
	{
		if (!Owners.TryGetValue(peer, out var owner)) return true;
		var rows = owner.Ready;
		if (rows.Count > 0) {
			if (owner.Dirty && rows.Count > 2) rows.Sort(CastMatterReceipt.CompareForBatch);
			owner.Dirty = false;
			int overhead = Protocol.Header + NetworkSession.EnvelopeBytes;
			int tickAllowance = ReplicationTraffic.PlayerRate / 60;
			int sent = 0;
			while (sent < rows.Count && tickAllowance > overhead) {
				long now = Environment.TickCount64;
				int available = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096;
				int room = Math.Min(Protocol.MaxPacket, Math.Min(available, tickAllowance));
				int bodyRoom = room - overhead;
				int count = CastMatterReceipt.PackBatch(rows, sent, bodyRoom, out int bodyBytes);
				if (count == 0) break;
				int start = sent;
				NetworkSession.Send(peer, PacketKind.CastMatterReceipt, w =>
					CastMatterReceipt.WriteBatch(w, rows, start, count, peer.Guard.World.Session, peer.Guard.ActorSession));
				for (int i = start; i < start + count; i++) {
					var item = rows[i];
					if (item.Terminal) {
						if (owner.Inputs.TryGetValue(item.Event.Cast, out var h) && h.PendingTerminal > 0) h.PendingTerminal--;
					}
					else Release((item.Page, item.Event));
				}
				sent += count;
				tickAllowance -= bodyBytes + overhead;
			}
			if (sent > 0) rows.RemoveRange(0, sent);
		}
		if (owner.Inputs.Count == 0) return rows.Count == 0;
		foreach (var (key, handover) in owner.Inputs) {
			if (handover.Sealing && handover.PendingTerminal == 0 && CastPredictionBridge.CanSealMatter(peer, key, sealing: true) &&
				handover.Terminal.Values.All(static revision => revision != 0)) {
				CastPredictionBridge.ReleaseFuture(CastEventKey.Root(key));
				handover.Sealing = false;
				handover.Sealed = true;
			}
			if (!handover.Sealed && !handover.Sealing && CastPredictionBridge.CanSealMatter(peer, key, sealing: false)) {
				// Order the terminal rows before the cast's ordinary end. The hold is released after sending,
				// independently of the subsequent display acknowledgement.
				CastPredictionBridge.RetainFuture(CastEventKey.Root(key));
				handover.Sealing = true;
			}
			if (!handover.Sealed || !handover.Shown || !CastPredictionBridge.Finished(peer, key)) continue;
			var applied = peer.Projection.AppliedChunks;
			if (applied == null || handover.Pages.Any(p => applied.TryGetValue(p.Key.Page, out var chunk) && chunk.Revision < p.Value)) continue;
			Content.Cells.MatterSystem.World?.RetireCast(key);
			owner.Inputs.Remove(key);
		}
		return rows.Count == 0;
	}

	internal static void Displayed(CastInputKey key) => Applied.Enqueue(key);

	internal static void WriteApplied(BinaryWriter writer)
	{
		int count = Math.Min(Applied.Count, AppliedPerPacket);
		writer.Write((byte)count);
		for (int i = 0; i < count; i++) {
			if (!Applied.TryDequeue(out var key)) throw new InvalidOperationException("cast completion queue");
			writer.Write(key.Wand.ToByteArray()); writer.Write(key.Input);
		}
	}

	internal static void ReadApplied(NetworkPeer peer, BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count > AppliedPerPacket) throw new InvalidDataException("cast display acknowledgements");
		if (count == 0) return;
		var keys = new CastInputKey[count];
		for (int i = 0; i < count; i++) {
			var key = new CastInputKey(peer.Guard.World.Session, peer.Guard.ActorSession, Protocol.Guid(reader), reader.ReadUInt32());
			if (!key.IsValid || key.Input > peer.LastInput) throw new InvalidDataException("cast display acknowledgement");
			keys[i] = key;
		}
		NetworkSession.QueuePeerAction(peer, () => {
			if (!Owners.TryGetValue(peer, out var owner)) return;
			foreach (var key in keys) if (owner.Inputs.TryGetValue(key, out var handover)) handover.Shown = true;
		});
	}

	internal static void Disconnected(NetworkPeer peer)
	{
		var world = Content.Cells.MatterSystem.World;
		var identity = peer.Guard.World.Session;
		uint actor = peer.Guard.ActorSession;
		void Retire() {
			if (Owners.TryGetValue(peer, out var owner)) {
				foreach (var (input, handover) in owner.Inputs) if (handover.Sealing) CastPredictionBridge.ReleaseFuture(CastEventKey.Root(input));
				foreach (var receipt in owner.Ready) if (!receipt.Terminal) Release((receipt.Page, receipt.Event));
			}
			world?.RetireActor(identity, actor); Owners.Remove(peer); CastScriptDelivery.Disconnected(peer);
		}
		if (Program.IsMainThread) Retire(); else Main.QueueMainThreadAction(Retire);
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader, OwnerSpellWorld world)
	{
		CastMatterReceipt.ReadBatch(reader, peer.Guard.World.Session, peer.Guard.ActorSession, Main.maxTilesX, Main.maxTilesY, Received);
		if (world?.Matter is { } matter) foreach (var row in Received) matter.Prove(row);
		Received.Clear();
	}

	internal static void Clear()
	{
		_pending.Dispose();
		_pending = new(static () => new());
		PendingBatches.Clear();
		Writes.Clear(); Received.Clear();
		CastScriptDelivery.Clear();
		Reserved.Clear(); Owners.Clear(); Applied.Clear(); TerminalCaptures.Clear();
	}
}
