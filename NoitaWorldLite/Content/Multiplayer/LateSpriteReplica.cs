using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Complete resource views share the normal traffic budgets; short hits are optional hints.</summary>
internal static class LateSpriteReplica
{
	private readonly record struct PendingHit(NoitaEntity Entity, uint Tick, SpriteHitColor Colour);
	private static readonly List<PendingHit> QueuedHits = new();
	private static PendingHit[] _hits = Array.Empty<PendingHit>();
	private static readonly HashSet<string> Warnings = new(StringComparer.Ordinal);
	private static LateSpriteCapture.Frame _frame;
	private static uint _revision;
	internal static long Captured, SentPages, Committed, RejectedCaptures;

	internal static void Clear()
	{
		lock (QueuedHits) QueuedHits.Clear();
		_hits = Array.Empty<PendingHit>(); _frame = null; _revision = 0;
		Warnings.Clear(); Captured = SentPages = Committed = RejectedCaptures = 0;
		LateSpriteClient.Clear();
	}

	internal static void QueueHit(NoitaEntity entity, uint tick, SpriteHitColor colour)
	{
		if (Main.netMode != NetmodeID.Server) return;
		lock (QueuedHits)
			if (QueuedHits.Count < LateSpriteHitBatch.MaxHits) QueuedHits.Add(new(entity, tick, colour));
	}

	internal static void Collect()
	{
		lock (QueuedHits) { _hits = QueuedHits.ToArray(); QueuedHits.Clear(); }
		if (TWorld.Instance is not { } world || !NetworkSession.Peers.Values.Any(p => p.Guard.Ready)) return;
		try {
			var identity = NetworkSession.Identity;
			var stream = new LateSpriteStream(identity.Session, identity.Key.RunEpoch, world.LateSprites.RegistryEpoch);
			_revision = Protocol.Next(_revision);
			_frame = LateSpriteCapture.Capture(world, stream, _revision, Main.GameUpdateCount, Environment.TickCount64);
			Captured++;
		}
		catch (Exception error) when (error is InvalidDataException or ArgumentException or OverflowException) {
			RejectedCaptures++;
			if (Warnings.Add(error.Message)) NoitaWorldMod.Instance.Logger.Warn("Late sprite capture retained its previous complete view: " + error.Message);
		}
	}

	private static LateSpriteCapture.InterestArea Interest(NetworkPeer peer)
	{
		Vector2 at = Main.player[peer.Guard.Sender].Center;
		return new(at.X, at.Y, Math.Clamp(peer.ViewWidth / 2f + 640, 1200, 2600),
			Math.Clamp(peer.ViewHeight / 2f + 480, 800, 1800));
	}

	internal static void Send(NetworkPeer peer)
	{
		long now = Environment.TickCount64;
		if (_frame is { } frame) {
			var snapshot = frame.Complete;
			if (peer.LateSprites == null || peer.LateSprites.Stream != snapshot.Stream) {
				peer.LateSprites = new(snapshot.Stream); peer.LateSpriteRevision = 0;
			}
			if (peer.LateSpriteRevision != snapshot.Revision) {
				peer.LateSprites.Stage(frame.ForInterest(Interest(peer), snapshot.Revision, viewer: peer.Guard.ActorSession));
				peer.LateSpriteRevision = snapshot.Revision;
			}
			peer.LateSprites.Expire(now);
			while (peer.LateSprites.TrySendNext(now, peer.Budget.Available(now), ReplicationTraffic.Server.Available(now),
				4096, NetworkSession.EnvelopeBytes, page => {
					NetworkSession.Send(peer, PacketKind.LateSprites, writer => writer.Write(page.Encode())); SentPages++; return true;
				})) { }
		}
	}

	internal static void SendHits(NetworkPeer peer)
	{
		if (_hits.Length == 0 || TWorld.Instance is not { } world) return;
		var area = Interest(peer);
		var hits = _hits.Where(h => h.Entity.Id > 0 && unchecked(Main.GameUpdateCount - h.Tick) < EntitySpriteFlashBatch.Lifetime &&
			h.Entity.Components.OfType<SpriteBehaviour>().Any(s => s.HasLateColourOwnership) &&
			area.Intersects(new(h.Entity.X * NoitaScale.Px, h.Entity.Y * NoitaScale.Px, 0)))
			.GroupBy(h => h.Entity.Id).Select(g => g.Last()).Select(h => new LateSpriteEntityHit(h.Entity.Id, h.Tick, h.Colour)).ToArray();
		if (hits.Length == 0) return;
		var identity = NetworkSession.Identity;
		long now = Environment.TickCount64;
		var batch = new LateSpriteHitBatch(new(identity.Session, identity.Key.RunEpoch, world.LateSprites.RegistryEpoch), Main.GameUpdateCount, now, hits);
		if (batch.Bytes + Protocol.Header + NetworkSession.EnvelopeBytes <= Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096)
			NetworkSession.Send(peer, PacketKind.LateSpriteHits, batch.Write);
	}

	private static bool Stream(NetworkPeer peer, LateSpriteStream stream)
	{
		if (stream.WorldSession != peer.Guard.World.Session || stream.RunEpoch != peer.Guard.World.Key.RunEpoch)
			throw new InvalidDataException("late sprite world");
		if (peer.LateSpriteAssembly?.Stream == stream) return true;
		if (peer.LateSpriteAssembly != null) throw new InvalidDataException("late sprite registry changed within connection");
		peer.LateSpriteAssembly = new(stream);
		NetworkSession.QueueClientAction(peer, () => LateSpriteClient.BeginStream(peer, stream));
		return true;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var page = LateSpritePage.Decode(Protocol.Bytes(reader, checked((int)(reader.BaseStream.Length - reader.BaseStream.Position))));
		Protocol.End(reader); Stream(peer, page.Stream);
		long receivedAt = Environment.TickCount64;
		if (!peer.LateSpriteAssembly.Accept(page, receivedAt)) return;
		var snapshot = peer.LateSpriteAssembly.Committed;
		NetworkSession.QueueClientAction(peer, () => LateSpriteClient.Offer(peer, snapshot, receivedAt));
	}

	internal static void ReceiveHits(NetworkPeer peer, BinaryReader reader)
	{
		var batch = LateSpriteHitBatch.Read(reader); Protocol.End(reader); Stream(peer, batch.Stream);
		NetworkSession.QueueClientAction(peer, () => LateSpriteClient.Hits(peer, batch));
	}
}
