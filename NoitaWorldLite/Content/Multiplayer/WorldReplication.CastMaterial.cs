using System;
using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

public static partial class WorldReplication
{
	internal const int MatterFrontierInterval = 15;
	internal const int MatterFrontiersPerHint = 8;

	internal static void SendMatterFrontiers(NetworkPeer peer, ChunkKey[] anchors, int count) =>
		NetworkSession.Send(peer, PacketKind.CastMatterFrontier, w => {
			w.Write((byte)count);
			for (int i = 0; i < count; i++) anchors[i].Write(w);
		});

	internal static void ReceiveMatterFrontiers(NetworkPeer peer, BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (Main.netMode != Terraria.ID.NetmodeID.Server || count is < 1 or > MatterFrontiersPerHint)
			throw new InvalidDataException("cast material frontier");
		Span<ChunkKey> anchors = stackalloc ChunkKey[count];
		for (int i = 0; i < count; i++) anchors[i] = ChunkKey.Read(reader, Main.maxTilesX, Main.maxTilesY);
		Protocol.End(reader);
		var now = Main.GameUpdateCount;
		if (!peer.Projection.InitialReady || now < peer.NextMatterFrontierHint ||
			peer.Projection.AppliedChunks is not { } applied) return;
		peer.NextMatterFrontierHint = now + MatterFrontierInterval / 2;
		// Hints can only expand acknowledged edges of this peer's view. The capture queue
		// and material horizon still choose and cap all data that leaves the server.
		foreach (var anchor in anchors)
			if (applied.ContainsKey(anchor) && AtMatterFrontier(peer, anchor) && FollowMatterFrontier(peer, anchor, out _))
				peer.MatterFrontiersExpanded++;
	}

	internal static bool AtMatterFrontier(NetworkPeer peer, ChunkKey page) =>
		peer.Projection.InitialReady && peer.CaptureInterest is { } shown && shown.Contains(page) &&
		peer.NativeInterest is { } normal && (page.X <= normal.X0 || page.X >= normal.X1 || page.Y <= normal.Y0 || page.Y >= normal.Y1);

	internal static void PrefetchMaterialTrail(NoitaEntity projectile, Vector2 velocity)
	{
		if (!CastPredictionBridge.TryKey(projectile, out var eventKey)) return;
		float speed = velocity.Length();
		if (!(speed > 0) || !float.IsFinite(speed)) return;
		var input = eventKey.Cast;
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!peer.Projection.InitialReady || peer.Guard.ActorSession != input.ActorSession ||
				peer.Guard.World.Session != input.WorldSession) continue;
			var limit = MaterialHorizon(peer);
			// A real trail can enter the next page while every particle is still airborne.
			// Reserve room from the authoritative carrier before the first landing can request it.
			var ahead = velocity * Math.Min(.45f, 3 * CellChunk.Size / speed);
			var page = new ChunkKey(
				(ushort)Math.Clamp((int)((projectile.X + ahead.X) / CellChunk.Size), limit.X0, limit.X1),
				(ushort)Math.Clamp((int)((projectile.Y + ahead.Y) / CellChunk.Size), limit.Y0, limit.Y1));
			if (FollowMatterFrontier(peer, page, out _))
				RuntimeDiagnostics.Observer?.Event("cast_material_trail_prefetch", new { input.Input, page });
			break;
		}
	}

	// Each worker can access its immediate neighbours. Preload them when an accepted cast's
	// material is still inside existing coverage, before the next worker enters a new page.
	internal static bool FollowMatterFrontier(NetworkPeer peer, ChunkKey page, out ChunkRect expanded)
	{
		var normal = NormalInterest(peer);
		var limit = MaterialHorizon(peer);
		expanded = IncludeMatterHalo(peer, normal, limit);
		if (!limit.Contains(page)) return false;
		var neighbours = new ChunkRect((ushort)Math.Max(limit.X0, page.X - 1), (ushort)Math.Max(limit.Y0, page.Y - 1),
			(ushort)Math.Min(limit.X1, page.X + 1), (ushort)Math.Min(limit.Y1, page.Y + 1));
		if (normal.Covers(neighbours)) return false;
		var halo = LiveMatterHalo(peer, limit) is { } prior ? Union(prior, neighbours) : neighbours;
		var next = Union(normal, halo);
		if (next.Count > 1536) return false;
		peer.CastMatterHalo = (halo, Main.GameUpdateCount);
		if (next == expanded) return false;
		expanded = next;
		RuntimeDiagnostics.Observer?.Event("cast_matter_interest_extended", new { page, normal, expanded });
		return true;
	}

	private static ChunkRect IncludeMatterHalo(NetworkPeer peer, ChunkRect normal) =>
		HasLiveMatterHalo(peer) ? IncludeMatterHalo(peer, normal, MaterialHorizon(peer)) : normal;

	private static ChunkRect IncludeMatterHalo(NetworkPeer peer, ChunkRect normal, ChunkRect limit)
	{
		if (LiveMatterHalo(peer, limit) is not { } halo) return normal;
		var result = Union(normal, halo);
		return result.Count <= 1536 ? result : normal;
	}

	private static bool HasLiveMatterHalo(NetworkPeer peer) => peer.CastMatterHalo is { } halo &&
		Main.GameUpdateCount - halo.Updated <= 2 * MaxFacts;

	private static ChunkRect? LiveMatterHalo(NetworkPeer peer, ChunkRect limit)
	{
		if (!HasLiveMatterHalo(peer)) return null;
		var area = peer.CastMatterHalo.Value.Area;
		var x0 = Math.Max(area.X0, limit.X0); var y0 = Math.Max(area.Y0, limit.Y0);
		var x1 = Math.Min(area.X1, limit.X1); var y1 = Math.Min(area.Y1, limit.Y1);
		return x0 <= x1 && y0 <= y1 ? new(x0, y0, x1, y1) : null;
	}

	private static ChunkRect Union(ChunkRect a, ChunkRect b) =>
		new(Math.Min(a.X0, b.X0), Math.Min(a.Y0, b.Y0), Math.Max(a.X1, b.X1), Math.Max(a.Y1, b.Y1));

	private static ChunkRect MaterialHorizon(NetworkPeer peer)
	{
		var at = Main.player[peer.Guard.Sender].Center;
		int x = (int)(at.X / 16) * WorldScale.NoitaPixelsPerTile;
		int y = (int)(at.Y / 16) * WorldScale.NoitaPixelsPerTile;
		var (x0, y0, x1, y1) = MatterSystem.UpdateRange(x, y);
		int lastX = (Main.maxTilesX - 1) / CellChunk.TilesPerSide, lastY = (Main.maxTilesY - 1) / CellChunk.TilesPerSide;
		return new((ushort)Math.Clamp(x0 - 1, 0, lastX), (ushort)Math.Clamp(y0 - 1, 0, lastY),
			(ushort)Math.Clamp(x1 + 1, 0, lastX), (ushort)Math.Clamp(y1 + 1, 0, lastY));
	}
}
