using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

internal static partial class TerrainPrediction
{
	private static readonly Dictionary<CastEventKey, List<CastGroundReceipt>> FutureGround = new();
	private static readonly HashSet<CastEventKey> LocalReached = new();
	private static readonly SortedDictionary<long, HashSet<CastEventKey>> MaterialPhases = new();
	private static readonly SortedDictionary<long, HashSet<CastEventKey>> EntityPhases = new();
	private static readonly Dictionary<CastEventKey, long> GroundDue = new();
	private static SortedDictionary<long, HashSet<CastEventKey>> Phases(CastEventKey key) =>
		key.IsSettlement ? MaterialPhases : EntityPhases;
	private static int _heldCost;
	private const int MaxHeld = 16384;

	private static bool StageGround(CastGroundReceipt page)
	{
		if (page.Event is not { } key || EventSettled(key) || LocalReached.Contains(key)) return false;
		var identity = key.ForegroundIdentity;
		if (OwnerCastReconciliation.PendingGroundUpdate(key, page) is not long due) return false;
		if (FutureGround.TryGetValue(identity, out var pages) && pages.Exists(p => p.Part == page.Part)) return true;
		int cost = 1 + page.Tiles.Length;
		while (_heldCost + cost > MaxHeld) {
			// Release an existing reservation of this cast. Suspending an unseen key leaves the full queue intact.
			CastEventKey victim = key;
			foreach (var held in FutureGround.Values)
				if (held[0].Event is { } old && old.Cast == key.Cast) { victim = old; break; }
			OwnerCastReconciliation.Suspend(victim, new InvalidOperationException("Terrain receipts exceeded the local phase window"));
			ReleaseGround(victim, false);
			if (victim.ForegroundIdentity == identity) return false;
		}
		if (pages == null) {
			FutureGround.Add(identity, pages = new());
			GroundDue.Add(identity, due);
			var phases = Phases(identity);
			if (!phases.TryGetValue(due, out var at)) phases.Add(due, at = new());
			at.Add(identity);
		}
		pages.Add(page);
		_heldCost += cost;
		foreach (var change in page.Tiles) {
			int x = change.X, y = change.Y;
			if (!Known(x, y) || !Order.Newer(x, y, change.Serial)) continue;
			var raw = ReadNative(x, y, change.Before is { HasTile: true } || LocalGround.NeedsLook(x, y));
			LocalGround.Hold(change, raw);
		}
		if (page.Tiles.Length != 0) { TraceGround("received-before-local", page); Invalidate(); }
		return true;
	}

	private static void ReachedGround(CastEventKey key)
	{
		if (EventSettled(key) || !OwnerCastReconciliation.TracksGround(key)) return;
		if (!key.IsSettlement) LocalReached.Add(key);
		ReleaseGround(key, true);
	}

	private static void ReleaseGround(CastEventKey key, bool local)
	{
		var identity = key.ForegroundIdentity;
		if (!FutureGround.Remove(identity, out var pages)) return;
		var phases = Phases(identity);
		if (GroundDue.Remove(identity, out long due) && phases.TryGetValue(due, out var at)) {
			at.Remove(identity);
			if (at.Count == 0) phases.Remove(due);
		}
		foreach (var page in pages) {
			_heldCost -= 1 + page.Tiles.Length;
			if (page.Tiles.Length != 0) TraceGround(local ? "local-effect-ended" : "formal-handoff", page);
			ApplyGround(page, flush: false);
		}
	}

	// Once all callbacks of the actual local material frame have returned, that frame has
	// also decided operations which only happened in the authoritative reaction.
	internal static void EndMaterialPhase(long frame) => EndPhase(MaterialPhases, frame);
	internal static void EndOwnerGroundPhase(long update)
	{
		if (EndPhase(EntityPhases, update)) OwnerCastReconciliation.FlushLocal();
	}
	private static bool EndPhase(SortedDictionary<long, HashSet<CastEventKey>> phases, long frame)
	{
		bool released = false;
		while (phases.Count != 0) {
			var (due, at) = phases.First();
			if (due > frame) break;
			phases.Remove(due);
			foreach (var key in at) ReleaseGround(key, false);
			released = true;
		}
		return released;
	}

	internal static void CloseGround(CastInputKey input)
	{
		if (FutureGround.Count != 0)
			foreach (var pages in FutureGround.Values.Where(v => v[0].Event?.Cast == input).ToArray())
				ReleaseGround(pages[0].Event.Value, false);
		LocalReached.RemoveWhere(k => k.Cast == input);
	}

	private static void TraceGround(string phase, CastGroundReceipt page)
	{
		RuntimeTestHooks.CastGroundTransfer?.Invoke(phase, page);
		if (RuntimeDiagnostics.Observer is not { } observer) return;
		observer.Event("cast_chain_ground_phase", new { phase, key = page.Event, page.Part, page.CastAge,
			tiles = page.Tiles.Select(c => new { c.X, c.Y, c.Serial, c.CaptureRevision, before = c.Before?.Pixels,
				after = c.Tile.Pixels, raw = Known(c.X, c.Y) ? (ulong?)ReadNative(c.X,c.Y).Pixels : null,
				local = TryLocalChange(c.X,c.Y, out var tile) ? (ulong?)tile.Pixels : null }).ToArray() });
	}

	internal static bool ExpectedGround(int x, int y, PredictedTerrainTile raw) => LocalGround.ExpectedNative(x, y, raw);

	private static void ObserveUnrelated(int x, int y, PredictedTerrainTile raw)
	{
		ulong held = LocalGround.LatestHeld(x, y);
		if (held == 0 || LocalGround.ExpectedNative(x, y, raw)) return;
		Order.Advance(x, y, held);
		LocalGround.ReleaseThrough(x, y, held);
	}
}
