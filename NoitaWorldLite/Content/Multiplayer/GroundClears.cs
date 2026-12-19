using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Fully removed ordinary blocks can reach collision before an outstanding matter batch is acknowledged.</summary>
internal static class GroundClears
{
	private const int MaxPending = 1024, MaxRecentChunks = 256;
	private const int RecentMilliseconds = 5000;
	// Leave ordinary capture room after the replication batch's own header/control reserve.
	private const int BulkReserve = 8192;
	private static readonly Dictionary<(int X, int Y), ushort> Pending = new();
	private static readonly GroundClearFence Fence = new();
	private static readonly Dictionary<ChunkKey, long> Recent = new();

	internal static void Mark(int x, int y, ushort type)
	{
		if (Main.netMode != NetmodeID.Server || type >= TileID.Count || !Main.tileSolid[type] ||
			Main.tileFrameImportant[type] || Pending.Count >= MaxPending)
			return;
		Pending.TryAdd((x, y), type);
		var key = Key(x, y);
		WorldReplication.RefreshForeground(key);
		if (Recent.Count < MaxRecentChunks || Recent.ContainsKey(key))
			Recent[key] = Environment.TickCount64 + RecentMilliseconds;
	}

	internal static uint BeginFrame()
	{
		if (Recent.Count > 0 && Main.GameUpdateCount % 60 == 0) {
			long now = Environment.TickCount64;
			foreach (var key in Recent.Where(entry => entry.Value <= now).Select(entry => entry.Key).ToArray())
				Recent.Remove(key);
		}
		return Pending.Count == 0 ? 0 : WorldReplication.ReserveCaptureRevision();
	}

	// Vanilla can exclude the placer from a successful place relay. Refresh its live foreground
	// as well when an in-flight clear could have replaced the client's optimistic placement.
	internal static void NativeEdit(int x, int y)
	{
		if (!WorldGen.InWorld(x, y, 0)) return;
		var key = Key(x, y);
		if (Recent.GetValueOrDefault(key) > Environment.TickCount64) WorldReplication.RefreshForeground(key);
	}

	internal static void Publish(NetworkPeer peer, uint revision)
	{
		if (revision == 0 || !peer.Guard.Ready || peer.Projection.AppliedChunks is not { } chunks)
			return;
		long now = Environment.TickCount64;
		int available = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now));
		int limit = Math.Min(GroundClearBatch.MaxTiles, (available - BulkReserve - Protocol.Header - NetworkSession.EnvelopeBytes - 6) / 6);
		if (limit <= 0) return;
		var tiles = new List<ClearedGroundTile>();
		foreach (var ((x, y), type) in Pending) {
			if (Main.tile[x, y].HasTile || !chunks.ContainsKey(Key(x, y))) continue;
			tiles.Add(new((ushort)x, (ushort)y, type));
			if (tiles.Count == limit) break;
		}
		if (tiles.Count == 0) return;
		var batch = new GroundClearBatch(revision, tiles.ToArray());
		NetworkSession.Send(peer, PacketKind.GroundClear, batch.Write);
		RuntimeDiagnostics.Observer?.Event("ground_clear_sent", new { player = peer.Guard.Sender, revision, tiles = tiles.Count });
	}

	internal static void EndFrame() => Pending.Clear();

	internal static void Receive(BinaryReader reader)
	{
		var batch = GroundClearBatch.Read(reader, Main.maxTilesX, Main.maxTilesY, TileID.Count);
		Protocol.End(reader);
		var replica = NetworkSession.Replica;
		int applied = 0;
		int left = Main.maxTilesX, top = Main.maxTilesY, right = 0, bottom = 0;
		foreach (var (x, y, type) in batch.Tiles) {
			var chunk = replica.Get(Key(x, y));
			Tile tile = Main.tile[x, y];
			if (chunk == null || !Main.tileSolid[type] || Main.tileFrameImportant[type] ||
				tile.HasTile && tile.TileType != type || !Fence.TryAdvance(x, y, batch.Revision, chunk.Revision))
				continue;
			tile.HasTile = false;
			GroundBites.ForgetReplica(x, y);
			TerrainPrediction.ObserveFastGround(x, y, batch.Revision);
			left = Math.Min(left, x);
			top = Math.Min(top, y);
			right = Math.Max(right, x);
			bottom = Math.Max(bottom, y);
			applied++;
		}
		if (applied == 0) return;
		NoitaTileRenderer.Invalidate(left, top, right - left + 1, bottom - top + 1);
		if (!Lighting.UpdateEveryFrame) Main.renderNow = true;
		RuntimeDiagnostics.Observer?.Event("ground_clear_applied", new { revision = batch.Revision, tiles = applied });
	}

	private static ChunkKey Key(int x, int y) => new((ushort)(x >> CellChunk.TileSideBits), (ushort)(y >> CellChunk.TileSideBits));

	internal static bool AheadOf(int x, int y, uint revision) => Fence.AheadOf(x, y, revision);

	internal static void Reconcile(ReplicaWorld replica) => Fence.Prune((x, y) => replica.Get(Key(x, y))?.Revision ?? 0);

	internal static void Clear()
	{
		Pending.Clear();
		Fence.Clear();
		Recent.Clear();
	}
}
