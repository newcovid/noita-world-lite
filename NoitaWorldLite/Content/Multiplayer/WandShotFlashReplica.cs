using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>A short server-owned cast appearance, independent of prediction and wand state replies.</summary>
internal static class WandShotFlashReplica
{
	internal sealed record Pending(NetworkPeer Source, Player Owner, object Life, WandShotFlash Shot);
	private const int TrafficReserve = 4096;

	internal static void Submit(NetworkPeer peer, byte slot, Guid wand, uint rgb, uint input)
	{
		if (Main.netMode != NetmodeID.Server || peer.Guard is not { Ready: true, Sender: >= 0 and < byte.MaxValue } guard)
			return;
		var shot = new WandShotFlash((byte)guard.Sender, guard.ActorSession, Main.GameUpdateCount, Environment.TickCount64, slot, wand, rgb) { Input = input };
		if (!shot.Valid) return;
		Player owner = Main.player[shot.Player];
		if (!MatchesWand(owner, shot)) return;
		var next = new Pending(peer, owner, owner.GetModPlayer<MatterContactPlayer>().Life, shot);
		// Standalone casts may be received on a socket thread. Only the main update sends the receipt.
		Pending previous;
		do {
			previous = Volatile.Read(ref peer.PendingWandShotFlash);
			if (previous != null && unchecked((int)(shot.Tick - previous.Shot.Tick)) <= 0)
				return;
		} while (!ReferenceEquals(Interlocked.CompareExchange(ref peer.PendingWandShotFlash, next, previous), previous));
	}

	internal static List<Pending> Collect(NetworkPeer[] peers)
	{
		List<Pending> pending = null;
		long now = Environment.TickCount64;
		foreach (NetworkPeer source in peers) {
			Pending item = Interlocked.Exchange(ref source.PendingWandShotFlash, null);
			if (item != null && Current(item, now))
				(pending ??= new()).Add(item);
		}
		return pending;
	}

	internal static void Send(NetworkPeer peer, List<Pending> pending)
	{
		if (pending == null || !peer.Guard.Ready || !Main.player[peer.Guard.Sender].active ||
			!ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(peer.Guard.Sender), peer))
			return;
		int observer = peer.Guard.Sender;
		long now = Environment.TickCount64;
		foreach (Pending item in pending) {
			if (item.Shot.Player != observer) continue;
			if (Current(item, now) && !SendOne(peer, item.Shot, now)) return;
			break;
		}
		ChunkRect? visible = null;
		foreach (Pending item in pending) {
			if (item.Shot.Player == observer || !Current(item, now)) continue;
			visible ??= WorldReplication.Visible(peer);
			if (!InView(item.Owner, visible.Value)) continue;
			if (!SendOne(peer, item.Shot, now)) break;
		}
	}

	private static bool SendOne(NetworkPeer peer, WandShotFlash shot, long now)
	{
		int bytes = WandShotFlash.Bytes + Protocol.Header + NetworkSession.EnvelopeBytes;
		if (bytes > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - TrafficReserve)
			return false;
		NetworkSession.Send(peer, PacketKind.WandShotFlash, shot.Write);
		return true;
	}

	private static bool Current(Pending item, long now)
	{
		WandShotFlash shot = item.Shot;
		return now >= shot.CastAt && now - shot.CastAt < WandShotFlash.FreshMilliseconds &&
			item.Source.Guard.Ready && item.Source.Guard.World == NetworkSession.Identity &&
			ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(shot.Player), item.Source) &&
			ReferenceEquals(Main.player[shot.Player], item.Owner) && MatchesWand(item.Owner, shot) &&
			ReferenceEquals(item.Owner.GetModPlayer<MatterContactPlayer>().Life, item.Life);
	}

	private static bool MatchesWand(Player owner, in WandShotFlash shot) => owner.active && !owner.dead &&
		owner.selectedItem == shot.Slot && owner.HeldItem?.ModItem is NoitaWand wand && wand.NetworkId == shot.Wand;

	private static bool InView(Player owner, ChunkRect area)
	{
		const int chunkPixels = CellChunk.TilesPerSide * WorldScale.TileWorldPixels;
		int x = (int)(owner.Center.X / chunkPixels), y = (int)(owner.Center.Y / chunkPixels);
		// Match the same bounded margin used for other projected player appearance.
		return x >= area.X0 - 1 && x <= area.X1 + 1 && y >= area.Y0 - 1 && y <= area.Y1 + 1;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		WandShotFlash shot = WandShotFlash.Read(reader);
		long receivedAt = Environment.TickCount64;
		if ((shot.Player == Main.myPlayer) != (shot.Actor == peer.Guard.ActorSession))
			throw new InvalidDataException("wand shot flash actor");
		Player player = Main.player[shot.Player];
		if (!peer.Guard.Ready || !player.active || player.dead) return;
		object life = player.GetModPlayer<MatterContactPlayer>().Life;
		WorldIdentity world = peer.Guard.World;
		void Apply()
		{
			if (Main.netMode != NetmodeID.MultiplayerClient || Main.gameMenu || !peer.Guard.Ready ||
				!ReferenceEquals(NetworkSession.Client, peer) || NetworkSession.Identity != world ||
				!player.active || player.dead || !ReferenceEquals(Main.player[shot.Player], player) ||
				!ReferenceEquals(player.GetModPlayer<MatterContactPlayer>().Life, life))
				return;
			// EstimatedAge is zero before the first clock sample. Count at least the measured main-thread wait.
			double age = Math.Max(Environment.TickCount64 - receivedAt, WorldReplication.EstimatedAge(shot.CastAt));
			player.GetModPlayer<HeldWandPlayer>().ApplyRemoteShot(peer, shot, age);
		}
		if (Program.IsMainThread) Apply();
		else Main.QueueMainThreadAction(Apply);
	}
}
