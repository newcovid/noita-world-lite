using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

internal static partial class TerrainPrediction
{
	private sealed class GroundEvent(CastEventKey key, NetworkPeer owner)
	{
		internal readonly CastEventKey Key = key;
		internal readonly NetworkPeer Owner = owner;
		internal readonly Dictionary<(int, int), CastGroundChange> Writes = new();
		internal Dictionary<(int, int), PredictedTerrainTile> Before;
		internal GroundEvent Outer;
		internal List<NativeGroundSend> Native;
		internal uint CaptureRevision;
		internal CastEventKey[] Aliases;
		internal (ushort Part, ushort Parts)? OwnerPage;
		internal bool Includes(NetworkPeer peer)
		{
			if (peer == null) return false;
			if (peer == Owner) return true;
			if (Aliases != null) foreach (var key in Aliases)
				if (peer.Guard.World.Session == key.Cast.WorldSession && peer.Guard.ActorSession == key.Cast.ActorSession) return true;
			return false;
		}
	}

	[ThreadStatic] private static GroundEvent _formal;
	[ThreadStatic] private static CastEventKey? _privateGround;
	private static ulong _groundSerial;
	private static readonly CastGroundOrder Order = new(65536);
	private static readonly Dictionary<CastEventKey, HashSet<ushort>> Parts = new();
	private static readonly HashSet<CastEventKey> Completed = new();
	private static readonly Queue<CastEventKey> CompletedOrder = new();
	// Another cast/native edit only needs a message when it supersedes an owner's recent private write.
	private sealed class RecentGround
	{
		internal NetworkPeer First;
		internal (ulong Frame, ulong Serial) Seen;
		internal Dictionary<NetworkPeer, (ulong Frame, ulong Serial)> Others;
	}
	private static readonly Dictionary<(int, int), RecentGround> RecentOwner = new();
	private static readonly Queue<(int X, int Y, ulong Frame, ulong Serial, NetworkPeer Peer)> RecentOrder = new();

	internal readonly struct AuthoritativeScope : IDisposable
	{
		private readonly GroundEvent _previous;
		private readonly bool _entered;
		private readonly CastEventKey? _local, _priorLocal;
		internal AuthoritativeScope(CastEventKey key, CastEventKey[] aliases = null, (ushort Part, ushort Parts)? ownerPage = null,
			NetworkPeer owner = null)
		{
			_previous = _formal;
			_priorLocal = _privateGround;
			_local = Simulating && key.Cast.IsValid && _priorLocal != key && Runtime.OwnerCastReconciliation.TracksGround(key) ? key : null;
			if (_local.HasValue) _privateGround = _local;
			_entered = Main.netMode == NetmodeID.Server && key.Cast.IsValid && !CastOwnerGround.SuppressesFormal(key);
			if (!_entered) return;
			_formal = new(key, owner ?? OwnerOf(key)) { Aliases = aliases, Outer = _previous?.Outer ?? _previous, OwnerPage = ownerPage };
		}
		public void Dispose()
		{
			if (_local is { } local) { _privateGround = _priorLocal; ReachedGround(local); }
			if (!_entered) return;
			var pending = _formal;
			_formal = _previous;
			try { Publish(pending); }
			finally { DispatchGround(pending); }
		}
		private static void Publish(GroundEvent pending)
		{
			if (pending.OwnerPage is { } submitted) {
				var tiles = pending.Writes.Values.ToArray();
				var view = tiles.Length != 0 ? new CastGroundReceipt(pending.Key, submitted.Part, submitted.Parts, tiles) : null;
				var reply = new CastOwnerGroundReply(pending.Key, submitted.Part, submitted.Parts, view);
				NetworkSession.Send(pending.Owner, PacketKind.CastOwnerGroundReply, reply.Write);
				if (view != null) Content.Diagnostics.RuntimeTestHooks.CastGroundTransfer?.Invoke("published", view);
				return;
			}
			HashSet<NetworkPeer> sent = pending.Aliases == null ? null : new();
			int parts = Math.Max(1, (pending.Writes.Count + CastGroundReceipt.PerPage - 1) / CastGroundReceipt.PerPage);
			using var changes = pending.Writes.Values.GetEnumerator();
			for (int part = 0; part < parts; part++) {
				int count = Math.Min(pending.Writes.Count - part * CastGroundReceipt.PerPage, CastGroundReceipt.PerPage);
				var page = new CastGroundChange[count];
				for (int i = 0; i < count; i++) { changes.MoveNext(); page[i] = changes.Current; }
				sent?.Clear();
				Send(pending.Key, pending.Owner);
				if (pending.Aliases != null)
					foreach (var key in pending.Aliases) Send(key, OwnerOf(key));
				void Send(CastEventKey key, NetworkPeer owner)
				{
					if (owner == null) return;
					if (part == 0) Remember(key);
					if (sent != null && !sent.Add(owner)) return;
					int age = key.IsSettlement ? -1 : Runtime.TWorld.Instance?.CastElapsedUpdates(key.Cast) ?? -1;
					var receipt = new CastGroundReceipt(key, (ushort)part, checked((ushort)parts), page) { CastAge = age };
					NetworkSession.Send(owner, PacketKind.PredictionTerrain, receipt.Write);
					if (receipt.Tiles.Length != 0) Content.Diagnostics.RuntimeTestHooks.CastGroundTransfer?.Invoke("published", receipt);
				}
			}
		}
	}

	private static NetworkPeer OwnerOf(CastEventKey key)
	{
		foreach (var peer in NetworkSession.Peers.Values)
			if (peer.Projection.InitialReady && peer.Guard.ActorSession == key.Cast.ActorSession && peer.Guard.World.Session == key.Cast.WorldSession)
				return peer;
		return null;
	}

	internal static AuthoritativeScope BeginAuthoritative(CastEventKey key) => new(key);
	internal static AuthoritativeScope BeginOwnerWrite(NetworkPeer owner, CastEventKey key, ushort part, ushort parts) =>
		new(key, ownerPage: (part, parts), owner: owner);
	internal static AuthoritativeScope ContinueAuthoritative(CastEventKey? key) =>
		_formal == null && _privateGround == null && key is { } active ? new(active) : default;
	private static CastEventKey CompletionKey(CastEventKey key) =>
		Main.netMode == NetmodeID.MultiplayerClient ? key.ForegroundIdentity : key;
	internal static bool EventSettled(CastEventKey key) => Completed.Contains(CompletionKey(key));
	internal static void MatterCaptured(CastEventKey key) => Remember(key);

	internal static void BeforeAuthoritative(int x, int y)
	{
		if (_formal == null || _formal.Owner == null && _formal.Aliases == null) return;
		var before = _formal.Before ??= new();
		if (!before.ContainsKey((x, y))) before.Add((x, y), ReadNative(x, y, false));
	}

	internal static void NoteAuthoritative(int x, int y) => NoteAuthoritative(x, y, -1);
	internal static void NotePartialCut(int x, int y, ulong removed) => NoteAuthoritative(x, y, -1, (ushort)removed);
	internal static void NoteAuthoritative(int x, int y, int shadePixel, ushort removed = 0)
	{
		if (Main.netMode != NetmodeID.Server) return;
		var at = (x, y);
		if (_formal == null && !RecentOwner.ContainsKey(at)) return;
		if (_formal != null && _formal.CaptureRevision == 0) _formal.CaptureRevision = WorldReplication.ReserveCaptureRevision();
		uint capture = _formal?.CaptureRevision ?? WorldReplication.ReserveCaptureRevision();
		var tile = ReadNative(x, y);
		var stains = _formal?.Writes.GetValueOrDefault(at).Stains;
		if (shadePixel >= 0 && tile.HasTile) {
			var values = stains?.Values ?? new uint[WorldScale.TileArea];
			values[shadePixel] = World.NoitaTileData.StainsAt(x, y)?[shadePixel] ?? 0;
			stains = new((ushort)((stains?.Mask ?? 0) | 1 << shadePixel), values);
		}
		PredictedTerrainTile? before = _formal?.Before != null && _formal.Before.TryGetValue(at, out var prior) ? prior : null;
		if (tile.HasTile && _formal != null && _formal.Writes.TryGetValue(at, out var priorChange)) removed |= priorChange.CutPixels;
		removed &= (ushort)~tile.Pixels;
		var change = new CastGroundChange((ushort)x, (ushort)y, ++_groundSerial, tile, capture, tile.HasTile ? stains : null, removed, before);
		var scope = _formal;
		if (RecentOwner.TryGetValue(at, out var recent)) {
			SendReplacement(recent.First);
			if (recent.Others != null) foreach (var peer in recent.Others.Keys) SendReplacement(peer);
		}
		if (_formal != null) _formal.Writes[at] = change;
		ulong frame = Main.GameUpdateCount;
		Watch(scope?.Owner);
		if (scope?.Aliases != null) foreach (var key in scope.Aliases) Watch(OwnerOf(key));
		while (RecentOrder.Count > 65536 || RecentOrder.Count > 0 && frame - RecentOrder.Peek().Frame > 600) {
			var old = RecentOrder.Dequeue();
			if (!RecentOwner.TryGetValue((old.X, old.Y), out var cell)) continue;
			if (cell.First == old.Peer && cell.Seen.Serial == old.Serial) cell.First = null;
			else if (cell.Others?.GetValueOrDefault(old.Peer).Serial == old.Serial) cell.Others.Remove(old.Peer);
			if (cell.First == null && !(cell.Others?.Count > 0)) RecentOwner.Remove((old.X, old.Y));
		}
		void SendReplacement(NetworkPeer peer) {
			if (peer == null || scope?.Includes(peer) == true || NetworkSession.Peers.GetValueOrDefault(peer.Guard.Sender) != peer) return;
			var replacement = new CastGroundReceipt(null, 0, 1, [change]);
			NetworkSession.Send(peer, PacketKind.PredictionTerrain, replacement.Write);
		}
		void Watch(NetworkPeer peer) {
			if (peer == null) return;
			if (recent == null) RecentOwner[at] = recent = new();
			if (recent.First == peer || recent.First == null && recent.Others?.ContainsKey(peer) != true) {
				if (recent.First == peer && recent.Seen.Frame == frame) return;
				recent.First = peer;
				recent.Seen = (frame, change.Serial);
			}
			else {
				recent.Others ??= new();
				if (recent.Others.TryGetValue(peer, out var seen) && seen.Frame == frame) return;
				recent.Others[peer] = (frame, change.Serial);
			}
			RecentOrder.Enqueue((x, y, frame, change.Serial, peer));
		}
	}

	private static void Remember(CastEventKey key)
	{
		key = CompletionKey(key);
		if (!Completed.Add(key)) return;
		CompletedOrder.Enqueue(key);
		if (CompletedOrder.Count > 16384) Completed.Remove(CompletedOrder.Dequeue());
	}

	internal static void ReceiveGround(BinaryReader reader)
	{
		var receipt = CastGroundReceipt.Read(reader, Main.maxTilesX, Main.maxTilesY, Main.tileSolid.Length);
		var peer = NetworkSession.Client;
		if (receipt.Event is { } key && (key.Cast.ActorSession != peer.Guard.ActorSession || key.Cast.WorldSession != peer.Guard.World.Session))
			throw new InvalidDataException("cast terrain owner");
		// GamePacket already dispatches this receiver on the game thread, in TCP order.
		// A second dispatch could put this receipt after the cast's closure in the same batch.
		if (!StageGround(receipt)) {
			if (receipt.Tiles.Length != 0) TraceGround("received-current", receipt);
			ApplyGround(receipt);
		}
	}

	private static void ApplyGround(CastGroundReceipt page, bool flush = true)
	{
		if (page.Event is { } already && EventSettled(already)) return;
		ApplyGroundTiles(page);
		if (page.Event is { } key) {
			if (!Parts.TryGetValue(key, out var parts)) Parts[key] = parts = new();
			parts.Add(page.Part);
			if (parts.Count == page.Parts) {
				Parts.Remove(key);
				Remember(key);
				LocalReached.Remove(key);
				Runtime.OwnerCastReconciliation.FinishEffect(key);
				Finish(key);
			}
		}
		if (flush) Runtime.OwnerCastReconciliation.FlushLocal();
	}

	internal static void ApplyOwnerGround(CastGroundReceipt page)
	{
		TraceGround("received-current", page);
		ApplyGroundTiles(page);
	}

	internal static void FinishOwnerGround(CastEventKey key)
	{
		LocalReached.Remove(key);
		Runtime.OwnerCastReconciliation.FinishEffect(key);
		Finish(key);
	}

	private static void ApplyGroundTiles(CastGroundReceipt page)
	{
		bool localCommit = page.Event is { } owner && CastOwnerGround.HasLocal(owner.Cast);
		foreach (var change in page.Tiles) {
			int x = change.X, y = change.Y;
			if (!Order.Advance(x, y, change.Serial) || !Known(x, y)) continue;
			var raw = ReadNative(x, y, change.Stains != null || LocalGround.NeedsLook(x, y));
			LocalGround.ReleaseThrough(x, y, change.Serial);
			PredictedTerrainTile? previousView = localCommit && Runtime.OwnerCastReconciliation.Watches(x, y) &&
				LocalGround.TracksWrite(page.Event.Value, x, y) && LocalGround.TryRead(x, y, out var beforeCommit) ? beforeCommit : null;
			var chunk = NetworkSession.Replica.Get(new((ushort)(x >> Core.Cells.CellChunk.TileSideBits), (ushort)(y >> Core.Cells.CellChunk.TileSideBits)));
			bool later = chunk.Revision > change.CaptureRevision && !LocalGround.ExpectedNative(x, y, raw) &&
				!(page.Event.HasValue && change.Before is { } before && raw.SameForeground(before));
			if (page.Event == null && (change.Stains == null || !raw.SameForeground(change.Tile))) {
				ushort cut = later && raw.Type != change.Tile.Type ? (ushort)0 : change.CutPixels;
				Runtime.OwnerCastReconciliation.ChangedByOther(x, y, later ? raw : change.Tile, cut);
				if (cut == 0) LocalGround.ReplaceWrites(x, y);
			}
			LocalGround.Commit(page.Event ?? default, x, y, raw, later ? raw : change.Tile, change.CaptureRevision, later ? null : change.Stains);
			if (previousView is { } previous)
				Runtime.OwnerCastReconciliation.ChangedAtGroundCommit(x, y, previous,
					LocalGround.TryRead(x, y, out var current) ? current : raw);
		}
		if (page.Tiles.Length > 0) Invalidate();
	}

	internal static void OnResolved(CastInputKey key, CastStatus result) { if (result != CastStatus.Accepted) Reject(key); }
	internal static void ObserveNativeOperation(On_MessageBuffer.orig_GetData orig, MessageBuffer buffer, int start, int length, out int messageType)
	{
		bool server = Main.netMode == NetmodeID.Server;
		bool watching = !server && Runtime.OwnerCastReconciliation.Watching;
		if (length < 6 || buffer.readBuffer[start] != MessageID.TileManipulation ||
			(server ? RecentOwner.Count == 0 : LocalGround.Count == 0 && !watching)) {
			orig(buffer, start, length, out messageType);
			return;
		}
		int x = BitConverter.ToInt16(buffer.readBuffer, start + 2), y = BitConverter.ToInt16(buffer.readBuffer, start + 4);
		if (!WorldGen.InWorld(x, y, 0)) {
			orig(buffer, start, length, out messageType);
			return;
		}
		int pad = Core.Cells.BuildingProtection.BorderTiles;
		int x0 = Math.Max(0, x - pad), y0 = Math.Max(0, y - pad);
		int x1 = Math.Min(Main.maxTilesX - 1, x + pad), y1 = Math.Min(Main.maxTilesY - 1, y + pad);
		bool centerRelevant = server ? RecentOwner.ContainsKey((x, y)) : LocalGround.Tracks(x, y) || Runtime.OwnerCastReconciliation.Watches(x, y);
		bool anyRelevant = centerRelevant;
		if (!anyRelevant) {
			for (int nx = x0; nx <= x1 && !anyRelevant; nx++)
				for (int ny = y0; ny <= y1; ny++)
					if (server ? RecentOwner.ContainsKey((nx, ny)) : LocalGround.Tracks(nx, ny) || Runtime.OwnerCastReconciliation.Watches(nx, ny)) {
						anyRelevant = true;
						break;
					}
		}
		if (!anyRelevant) {
			orig(buffer, start, length, out messageType);
			return;
		}
		bool tileInBounds = (uint)x < Main.tile.Width && (uint)y < Main.tile.Height;
		bool hadHouseWall = tileInBounds && Runtime.TerrainProtection.IsHouseWall(Main.tile[x, y].WallType);
		var before = centerRelevant ? ReadNative(x, y) : default;
		orig(buffer, start, length, out messageType);
		if (messageType != MessageID.TileManipulation) return;
		bool wallChanged = tileInBounds && Runtime.TerrainProtection.IsHouseWall(Main.tile[x, y].WallType) != hadHouseWall;
		if (wallChanged) {
			if (server) {
				for (int nx = x0; nx <= x1; nx++)
					for (int ny = y0; ny <= y1; ny++)
						if (RecentOwner.ContainsKey((nx, ny)))
							NoteAuthoritative(nx, ny);
			}
			else {
				ObserveRegion(x, y, 1, 1);
				if (centerRelevant) {
					var after = ReadNative(x, y);
					if (before.HasTile != after.HasTile || before.Type != after.Type) {
						LocalGround.NativeChanged(x, y, after, replaced: true);
						Invalidate();
					}
				}
			}
			return;
		}
		if (!centerRelevant) return;
		var afterTile = ReadNative(x, y);
		if (before.SameForeground(afterTile)) return;
		if (server) NoteAuthoritative(x, y);
		else {
			Runtime.OwnerCastReconciliation.RegionChanged(x, y, 1, 1);
			ObserveUnrelated(x, y, afterTile);
			LocalGround.NativeChanged(x, y, afterTile, replaced: before.HasTile != afterTile.HasTile || before.Type != afterTile.Type);
			Invalidate();
		}
	}

	internal static void ResetReceipts()
	{
		CastOwnerGround.Reset();
		_formal = null; _privateGround = null; _groundSerial = 0;
		FutureGround.Clear(); LocalReached.Clear(); MaterialPhases.Clear(); EntityPhases.Clear(); GroundDue.Clear(); _heldCost = 0;
		Order.Clear(); Completed.Clear(); CompletedOrder.Clear(); Parts.Clear(); RecentOwner.Clear(); RecentOrder.Clear();
		Clear();
	}
}

internal sealed class CastTerrainSystem : ModSystem
{
	public override void Load()
	{
		CastPredictionBridge.TerrainReceived = TerrainPrediction.ReceiveGround;
		CastPredictionBridge.Resolved += TerrainPrediction.OnResolved;
		CastPredictionBridge.Resetting += TerrainPrediction.ResetReceipts;
		On_MessageBuffer.GetData += TerrainPrediction.ObserveNativeOperation;
		On_NetMessage.SendData += TerrainPrediction.OrderNativeGroundSend;
		On_NetMessage.CheckBytes += TerrainPrediction.OrderNativeGroundRead;
	}
	public override void Unload()
	{
		CastPredictionBridge.TerrainReceived = null;
		CastPredictionBridge.Resolved -= TerrainPrediction.OnResolved;
		CastPredictionBridge.Resetting -= TerrainPrediction.ResetReceipts;
		On_MessageBuffer.GetData -= TerrainPrediction.ObserveNativeOperation;
		On_NetMessage.SendData -= TerrainPrediction.OrderNativeGroundSend;
		On_NetMessage.CheckBytes -= TerrainPrediction.OrderNativeGroundRead;
		TerrainPrediction.ResetReceipts();
	}
}
