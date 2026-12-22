using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The cast owner proposes foreground changes. The server keeps
/// admission, the order of shared writes, host protection and publication to every observer.</summary>
internal static class CastOwnerGround
{
	private const int MaxPendingPages = 128;
	private const ulong AllowanceFrames = 3600;
	private sealed class Lineage(CastInputKey input)
	{
		internal readonly HashSet<CastEventKey> Roots = new();
		internal readonly HashSet<CastEventKey> Retired = new();
		internal readonly Dictionary<CastEventKey, CastEventKey?> Known = new() { [CastEventKey.Root(input)] = null };
	}
	private sealed class Allowance(CastInputKey input, ulong deadline)
	{
		internal readonly ulong Deadline = deadline;
		internal readonly HashSet<(CastEventKey Key, ushort Part)> Seen = new();
		internal readonly Dictionary<CastEventKey, (CastEventKey? Root, ushort Parts)> Submissions = new();
		internal readonly Lineage Lineage = new(input);
		internal int Changes;
	}
	private sealed class Sender
	{
		internal readonly Dictionary<CastInputKey, Allowance> Granted = new();
		internal readonly Queue<(CastOwnerGroundProposal Proposal, ulong Arrived, uint Number)> Inbox = new();
		internal uint Pages;
	}
	private sealed class PendingEvent(int parts)
	{
		internal readonly int Parts = parts;
		internal uint Outstanding = (1u << parts) - 1;
	}
	internal readonly record struct BasisConflict(int X, int Y);
	private static readonly ConditionalWeakTable<NetworkPeer, Sender> Senders = new();
	private static readonly HashSet<CastInputKey> Local = new();
	private static readonly HashSet<uint> LocalInputs = new();
	private static readonly Dictionary<CastInputKey, Lineage> LocalLineage = new();
	private static readonly Dictionary<CastEventKey, Dictionary<(int X, int Y), CastGroundChange>> Outgoing = new();
	private static readonly HashSet<CastInputKey> Unsent = new();
	private static readonly Dictionary<CastEventKey, PendingEvent> Awaiting = new();
	private static readonly Dictionary<CastInputKey, int> Unconfirmed = new();
	[ThreadStatic] private static bool _installing;

	internal static bool IsClient => Main.netMode == NetmodeID.MultiplayerClient;
	internal static bool HasLocal(CastInputKey input) => IsClient && Local.Contains(input);
	internal static bool HasPresentation(uint input) => LocalInputs.Contains(input);
	internal static bool Pending(CastInputKey input) => Unsent.Contains(input) || Unconfirmed.ContainsKey(input);
	internal static void PrepareLocal(CastInputKey input)
	{
		if (!LocalLineage.ContainsKey(input)) LocalLineage.Add(input, new(input));
	}

	internal static void LocalGrant(CastInputKey input)
	{
		if (!Local.Add(input)) return;
		LocalInputs.Add(input.Input);
		PrepareLocal(input);
	}

	internal static void Forget(CastInputKey input)
	{
		LocalLineage.Remove(input);
		if (Local.Remove(input)) {
			LocalInputs.Remove(input.Input);
			CastPredictionBridge.ReleaseOwnerPresentation(input.Input);
		}
		if (Unsent.Remove(input))
			foreach (var key in Outgoing.Keys) if (key.Cast == input) Outgoing.Remove(key);
		if (Unconfirmed.Remove(input))
			foreach (var key in Awaiting.Keys) if (key.Cast == input) Awaiting.Remove(key);
	}

	internal static void Withdraw(IReadOnlySet<CastEventKey> events)
	{
		if (Outgoing.Count == 0 || events.Count == 0) return;
		HashSet<CastInputKey> changed = null;
		if (events.Count > Outgoing.Count) {
			List<CastEventKey> matched = null;
			foreach (var key in Outgoing.Keys)
				if (events.Contains(key)) (matched ??= new()).Add(key);
			if (matched == null) return;
			foreach (var key in matched)
				if (Outgoing.Remove(key)) (changed ??= new()).Add(key.Cast);
		}
		else {
			foreach (var key in events)
				if (Outgoing.Remove(key)) (changed ??= new()).Add(key.Cast);
		}
		if (changed == null) return;
		foreach (var key in Outgoing.Keys) changed.Remove(key.Cast);
		Unsent.ExceptWith(changed);
	}

	internal static void ReceiveReply(NetworkPeer peer, BinaryReader reader)
	{
		var reply = CastOwnerGroundReply.Read(reader, Main.maxTilesX, Main.maxTilesY, Main.tileSolid.Length);
		var key = reply.Event;
		if (!IsClient || key.Cast.ActorSession != peer.Guard.ActorSession || key.Cast.WorldSession != peer.Guard.World.Session)
			throw new InvalidDataException("cast owner ground reply owner");
		uint bit = 1u << reply.Part;
		if (!Awaiting.TryGetValue(key, out var pending) || pending.Parts != reply.Parts || (pending.Outstanding & bit) == 0)
			return;
		if (reply.Foreground is { } foreground) TerrainPrediction.ApplyOwnerGround(foreground);
		pending.Outstanding &= ~bit;
		if (pending.Outstanding == 0) {
			Awaiting.Remove(key);
			TerrainPrediction.FinishOwnerGround(key);
		}
		int left = Unconfirmed[key.Cast] - 1;
		if (left == 0) Unconfirmed.Remove(key.Cast);
		else Unconfirmed[key.Cast] = left;
		OwnerCastReconciliation.FlushLocal();
	}

	internal static void Grant(NetworkPeer peer, CastInputKey key)
	{
		var sender = Senders.GetOrCreateValue(peer);
		if (sender.Granted.Count >= WandUpdateQueue.RetainedResults) {
			foreach (var next in sender.Granted.Keys.Where(input => input.Input + WandUpdateQueue.RetainedResults <= key.Input).ToArray())
				sender.Granted.Remove(next);
		}
		sender.Granted[key] = new(key, Main.GameUpdateCount + AllowanceFrames);
	}

	internal static void Revoke(NetworkPeer peer, CastInputKey key)
	{
		if (Senders.TryGetValue(peer, out var sender)) sender.Granted.Remove(key);
	}

	internal static bool Delegated(CastInputKey input) => DelegateFor(input) != null;

	private static Allowance AllowanceFor(NetworkPeer peer, CastInputKey input) =>
		Senders.TryGetValue(peer, out var sender) && sender.Granted.TryGetValue(input, out var grant) &&
		grant.Deadline >= Main.GameUpdateCount ? grant : null;

	private static NetworkPeer DelegateFor(CastInputKey input) => DelegateFor(input, out _);

	private static NetworkPeer DelegateFor(CastInputKey input, out Allowance allowed)
	{
		allowed = null;
		if (Main.netMode != NetmodeID.Server) return null;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (peer.Guard.ActorSession != input.ActorSession || peer.Guard.World.Session != input.WorldSession) continue;
			allowed = AllowanceFor(peer, input);
			return allowed != null ? peer : null;
		}
		return null;
	}

	private static Lineage Roles(CastInputKey input)
	{
		if (IsClient) return LocalLineage.GetValueOrDefault(input);
		DelegateFor(input, out var grant);
		return grant?.Lineage;
	}

	internal static void RegisterWandRoot(CastEventKey root)
	{
		if (Roles(root.Cast) is not { } lineage) return;
		lineage.Roots.Add(root);
		lineage.Known[root] = root;
	}

	internal static void RetireWandRoot(NetworkPeer owner, CastEventKey root)
	{
		if (AllowanceFor(owner, root.Cast)?.Lineage is { } lineage && lineage.Roots.Contains(root))
			lineage.Retired.Add(root);
	}

	internal static void InheritRoot(CastEventKey parent, CastEventKey key)
	{
		if (parent.Cast != key.Cast || parent == key || Roles(key.Cast) is not { } lineage ||
			!lineage.Known.TryGetValue(parent, out var root)) return;
		lineage.Known.TryAdd(key, root);
	}

	// A reflection returns unattributed writes of its input to the server. A known live sibling keeps its own writes.
	private static bool KeepsDelegation(Lineage lineage, CastEventKey? root) =>
		lineage.Retired.Count == 0 || root is { } live && !lineage.Retired.Contains(live);

	private static NetworkPeer GroundDelegate(CastEventKey key)
	{
		if (CastEvents.OwnsFormalGround(key) || DelegateFor(key.Cast, out var grant) is not { } peer) return null;
		return KeepsDelegation(grant.Lineage, grant.Lineage.Known.GetValueOrDefault(key)) ? peer : null;
	}

	internal static bool SuppressesFormal(CastEventKey? key) =>
		!_installing && key is { } active && GroundDelegate(active) != null;
	private static NetworkPeer CurrentDelegate => Main.netMode == NetmodeID.Server && !_installing &&
		(CastEvents.Current ?? CellCastOrigin.DirectWrite ?? CellCastOrigin.Current?.First) is { } key
		? GroundDelegate(key) : null;

	private static bool InAppliedPage(NetworkPeer peer, int x, int y) =>
		peer.Projection.AppliedChunks?.ContainsKey(new((ushort)(x >> CellChunk.TileSideBits), (ushort)(y >> CellChunk.TileSideBits))) == true;

	// Scope the transfer to operations the receiver can actually install. The formal cast still
	// owns ore, other special Terraria structures, and all ground outside the confirmed client pages.
	internal static bool DelegatesCut(int x, int y)
	{
		if (CurrentDelegate is not { } peer || !InAppliedPage(peer, x, y) || Runtime.SpellTerrain.HasSupportedCuttableTree(x, y))
			return false;
		Tile tile = Main.tile[x, y];
		return tile.HasUnactuatedTile && CanProposeCut(tile.TileType);
	}

	internal static bool DelegatesPlacement(int x, int y, ushort type) =>
		CurrentDelegate is { } peer && InAppliedPage(peer, x, y) && CanProposePlacement(type);

	private static bool CanProposeCut(ushort type) => Main.tileSolid[type] && !Main.tileSolidTop[type] &&
		!Main.tileFrameImportant[type] && !Main.tileContainer[type] && !FusionMap.DropsInsteadOfMatter(type);

	private static bool CanProposePlacement(ushort type) => type < TileID.Count && FusionMap.CrystalTile.ContainsValue(type) &&
		!FusionMap.DropsInsteadOfMatter(type) && !Main.tileFrameImportant[type];

	internal static void Record(CastEventKey eventKey, int x, int y, PredictedTerrainTile before, PredictedTerrainTile after, bool detailedBreak = false)
	{
		if (!IsClient || CastEvents.OwnsFormalGround(eventKey) || before.SameForeground(after) ||
			before.HasTile && (!before.BlocksRay || !CanProposeCut(before.Type) || Runtime.SpellTerrain.HasSupportedCuttableTree(x, y)) ||
			after.HasTile && (!before.HasTile || before.Type != after.Type) &&
				(after.Pixels != PixelMasks.Full || !CanProposePlacement(after.Type))) return;
		if (!Outgoing.TryGetValue(eventKey, out var batch)) Outgoing.Add(eventKey, batch = new());
		if (batch.TryGetValue((x, y), out var earlier)) before = earlier.Before.GetValueOrDefault();
		else if (batch.Count >= CastOwnerGroundProposal.MaxChanges) return;
		batch[(x, y)] = new((ushort)x, (ushort)y, 1, after, Before: before) { DetailedBreak = detailedBreak && before.HasTile && !after.HasTile };
		Unsent.Add(eventKey.Cast);
	}

	internal static void FlushClient()
	{
		if (Outgoing.Count == 0) return;
		if (IsClient && NetworkSession.Client is { } peer) {
			var sender = Senders.GetOrCreateValue(peer);
			foreach (var (key, writes) in Outgoing) {
				if (!Local.Contains(key.Cast)) continue;
				var changes = writes.Values.ToArray();
				int parts = (changes.Length + CastGroundReceipt.PerPage - 1) / CastGroundReceipt.PerPage;
				if (!Awaiting.TryAdd(key, new(parts))) continue;
				Unconfirmed[key.Cast] = Unconfirmed.GetValueOrDefault(key.Cast) + parts;
				for (int part = 0; part < parts; part++) {
					int start = part * CastGroundReceipt.PerPage;
					var page = new CastGroundReceipt(key, (ushort)part, (ushort)parts,
						changes[start..Math.Min(changes.Length, start + CastGroundReceipt.PerPage)]);
					var proposal = new CastOwnerGroundProposal(page, LocalLineage.GetValueOrDefault(key.Cast)?.Known.GetValueOrDefault(key));
					NetworkSession.Send(peer, PacketKind.CastOwnerGround, proposal.Write);
					sender.Pages = Protocol.Next(sender.Pages);
				}
			}
		}
		Outgoing.Clear();
		Unsent.Clear();
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var proposal = CastOwnerGroundProposal.Read(reader, Main.maxTilesX, Main.maxTilesY, Main.tileSolid.Length);
		var page = proposal.Page;
		var key = page.Event.Value;
		if (Main.netMode != NetmodeID.Server || key.Cast.ActorSession != peer.Guard.ActorSession ||
			key.Cast.WorldSession != peer.Guard.World.Session || key.Cast.Input > peer.LastInput ||
			page.Tiles.Any(static change => !change.Before.HasValue || change.Stains != null))
			throw new InvalidDataException("cast owner ground");
		var sender = Senders.GetOrCreateValue(peer);
		sender.Pages = Protocol.Next(sender.Pages);
		if (sender.Inbox.Count < MaxPendingPages) sender.Inbox.Enqueue((proposal, Main.GameUpdateCount, sender.Pages));
		else Decline(peer, key, page);
	}

	internal static uint PagesThrough(NetworkPeer peer) => Senders.TryGetValue(peer, out var sender) ? sender.Pages : 0;

	internal static bool SettledThrough(NetworkPeer peer, uint pages) => pages == 0 ||
		(Senders.TryGetValue(peer, out var sender) && (!sender.Inbox.TryPeek(out var first) || first.Number > pages));

	internal static void DrainServer()
	{
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!Senders.TryGetValue(peer, out var sender)) continue;
			while (sender.Inbox.TryPeek(out var next)) {
				var page = next.Proposal.Page;
				var key = page.Event.Value;
				if (!NetworkWandTrigger.TryGetResult(peer, key.Cast, out var status)) {
					if (Main.GameUpdateCount - next.Arrived < 480) break;
					sender.Inbox.Dequeue();
					Decline(peer, key, page);
					continue;
				}
				sender.Inbox.Dequeue();
				if (status == CastStatus.Accepted && AllowanceFor(peer, key.Cast) is { } grant &&
					Admit(grant, key, next.Proposal) && grant.Seen.Add((key, page.Part)))
					Install(peer, key, page, grant);
				else Decline(peer, key, page);
			}
		}
	}

	private static bool Admit(Allowance grant, CastEventKey key, CastOwnerGroundProposal request)
	{
		var roots = grant.Lineage;
		if (request.Root is { } root && !roots.Roots.Contains(root) ||
			roots.Known.TryGetValue(key, out var known) && known != request.Root) return false;
		var submission = (request.Root, request.Page.Parts);
		if (grant.Submissions.TryGetValue(key, out var held)) {
			if (held != submission) return false;
		}
		else {
			if (grant.Submissions.Count >= CastOwnerGroundProposal.MaxChanges) return false;
			grant.Submissions.Add(key, submission);
		}
		return KeepsDelegation(roots, request.Root);
	}

	private static void Decline(NetworkPeer peer, CastEventKey key, CastGroundReceipt page)
	{
		var reply = new CastOwnerGroundReply(key, page.Part, page.Parts);
		NetworkSession.Send(peer, PacketKind.CastOwnerGroundReply, reply.Write);
	}

	private static void Install(NetworkPeer peer, CastEventKey key, CastGroundReceipt page, Allowance grant)
	{
		var changed = new List<Point>();
		List<BasisConflict> conflicts = null;
		int accepted = 0;
		_installing = true;
		try {
			using var scope = TerrainPrediction.BeginOwnerWrite(peer, key, page.Part, page.Parts);
			foreach (var edit in page.Tiles) {
				int x = edit.X, y = edit.Y;
				TerrainPrediction.BeforeAuthoritative(x, y);
				var before = TerrainPrediction.ReadNative(x, y);
				bool sameBasis = before.SameForeground(edit.Before.Value);
				if (!sameBasis && RuntimeDiagnostics.Observer != null) (conflicts ??= new()).Add(new(x, y));
				if (grant.Changes++ < CastOwnerGroundProposal.MaxChanges && InAppliedPage(peer, x, y) &&
					sameBasis && Apply(x, y, before, edit.Tile, edit.DetailedBreak)) {
					changed.Add(new(x, y));
					accepted++;
				}
				TerrainPrediction.NoteAuthoritative(x, y);
			}
			if (changed.Count != 0) {
				GroundBites.SettleTiles(changed);
				CooperativeMovement.ForegroundChanged(changed);
			}
		}
		finally { _installing = false; }
		RuntimeDiagnostics.Observer?.Event("cast_owner_ground_applied", new { key, page.Part, proposed = page.Tiles.Length, accepted, conflicts });
	}

	private static bool Apply(int x, int y, PredictedTerrainTile before, PredictedTerrainTile after, bool detailedBreak)
	{
		if (!WorldGen.InWorld(x, y, 10) || !TerrainProtection.CanDamageTile(x, y)) return false;
		if (before.HasTile) {
			if (!before.BlocksRay || !CanProposeCut(before.Type) || !WorldGen.CanKillTile(x, y) || !TileLoader.CanExplode(x, y)) return false;
			if (!after.HasTile || before.Type == after.Type) {
				ulong take = before.Pixels & ~after.Pixels;
				if (take == 0 || (after.Pixels & ~before.Pixels) != 0 ||
					!before.Cut(take, out _, out _).SameForeground(after)) return false;
				// The cut's original operation consumed its detail budget before its edits were paged.
				int detailed = detailedBreak ? 0 : Explosion.DetailedKillsPerExplosion;
				return GroundBites.Take(x, y, take, ref detailed).Taken != 0;
			}
		}
		if (!after.HasTile || after.Pixels != PixelMasks.Full || !CanProposePlacement(after.Type) ||
			Main.tile[x, y].LiquidAmount != 0) return false;
		var box = new Rectangle(x * 16, y * 16, 16, 16);
		foreach (var player in Main.ActivePlayers) if (player.Hitbox.Intersects(box)) return false;
		Tile raw = Main.tile[x, y];
		if (before.HasTile) {
			GroundBites.Forget(x, y);
			raw.ResetToType(after.Type);
			return true;
		}
		return WorldGen.PlaceTile(x, y, after.Type, mute: true, forced: true);
	}

	internal static void Reset()
	{
		Local.Clear(); LocalInputs.Clear(); Outgoing.Clear(); Unsent.Clear(); Awaiting.Clear(); Unconfirmed.Clear(); Senders.Clear();
		LocalLineage.Clear();
	}
}
