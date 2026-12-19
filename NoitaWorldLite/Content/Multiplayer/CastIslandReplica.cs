using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;
internal sealed class CastIslandReplica : ModSystem
{
	private sealed class Stream
	{
		internal CastIslandFrame Applied, Pending;
		internal TransferPages.Page[] Pages;
		internal int Next;
		internal long SentAt, CapturedAt;
		internal uint Revision;
		internal bool Empty, PendingEvidence;
		internal readonly HashSet<CastEventKey> Births = new();
		internal readonly HashSet<CastEventKey> Changed = new();
		internal readonly HashSet<CastEventKey> Rebuilding = new();
	}

	private static readonly ConditionalWeakTable<NetworkPeer, Stream> Senders = new();
	private static readonly Dictionary<CastEventKey, long> Facts = new();
	private static TransferPages _pages = new();
	internal static CastIslandFrame Current { get; private set; }

	public override void Load() => CastPredictionBridge.Resetting += Clear;
	public override void Unload()
	{
		CastPredictionBridge.Resetting -= Clear;
		Clear();
	}

	public override void OnWorldUnload() => Clear();
	private static void Clear()
	{
		Senders.Clear();
		Facts.Clear();
		Current = null;
		_pages = new();
	}

	internal static CastEventKey? Mutation(PhysicsWorld world, Body body, uint operation, bool deferred = false)
	{
		if (CastEvents.Current is not { } source || body == null || world == null)
			return null;
		CastEventKey? born = null;
		int slot = 0;
		if (OwnerBodies.Current is { } privateBodies && privateBodies.TryBody(body, out var mirror) && mirror.Birth is { } known) { born = known; slot = mirror.Slot; }
		else if (body.UserData is Core.Entities.NoitaEntity owner && CastPredictionBridge.TryKey(owner, out var origin)) {
			born = origin;
			slot = OwnerBodyImage.Slot(owner, body);
		}
		var key = born is { } same && same.Cast.ActorSession == source.Cast.ActorSession
			? source.Child((uint)CastEventSite.Body, operation, (uint)slot, (int)same.Cast.Input)
				.Child((uint)same.PathHigh, (uint)(same.PathHigh >> 32), (uint)same.PathLow, (int)(same.PathLow >> 32))
			: source.Child((uint)CastEventSite.Body, operation, (uint)world.PublishedId(body));
		if (operation <= 5 || operation == PhysicsBodyApi.TransformOperation) CastBodyContacts.Remember(body, key);
		if (Main.netMode != NetmodeID.Server)
			return OwnerCastReconciliation.Link(source, key);
		if (deferred)
		{
			var peer = Peer(key);
			if (peer != null)
				Senders.GetOrCreateValue(peer).Rebuilding.Add(key);
		}
		else
			Commit(key);
		return key;
	}

	private static NetworkPeer Peer(CastEventKey key)
	{
		foreach (var peer in NetworkSession.Peers.Values)
			if (peer.Guard.ActorSession == key.Cast.ActorSession && peer.Guard.World.Session == key.Cast.WorldSession)
				return peer;
		return null;
	}

	internal static void Commit(CastEventKey key, bool rebuilt = false)
	{
		if (Peer(key)is not { } peer)
			return;
		var state = Senders.GetOrCreateValue(peer);
		if (rebuilt) state.Rebuilding.Remove(key);
		else if (state.Rebuilding.Contains(key)) return;
		if (Facts.TryAdd(key, (long)Main.GameUpdateCount))
			state.Changed.Add(key);
	}

	internal static void FormalForce(Body body, System.Numerics.Vector2 force, System.Numerics.Vector2? point, bool continuous) => Mutation(PhysicsSystem.World, body, continuous ? 1u : 0u);
	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server || PhysicsSystem.World is not { } physics || TWorld.Instance == null)
			return;
		long now = Environment.TickCount64;
		foreach (var peer in NetworkSession.Peers.Values)
		{
			if (!peer.Guard.Ready)
				continue;
			var state = Senders.GetOrCreateValue(peer);
			if (state.Pending == null && state.Changed.Count == 0 && Main.player[peer.Guard.Sender].HeldItem.ModItem is not NoitaWand)
				continue;
			if (state.Pending == null && state.Rebuilding.Count == 0 && (state.Changed.Count != 0 || now - state.CapturedAt >= 200))
				Capture(peer, state, physics, now);
			if (state.Pages == null)
				continue;
			if (state.Next == state.Pages.Length)
			{
				if (now - state.SentAt < 2000)
					continue;
				state.Next = 0;
			}

			var page = state.Pages[state.Next];
			if (page.Bytes + NetworkSession.EnvelopeBytes + Protocol.Header + 4096 > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)))
				continue;
			NetworkSession.Send(peer, PacketKind.CastIsland, page.Write);
			if (++state.Next == state.Pages.Length)
				state.SentAt = now;
		}

		if (Main.GameUpdateCount % 60 == 0)
			foreach (var k in Facts.Where(p => (long)Main.GameUpdateCount - p.Value > 600).Select(p => p.Key).ToArray())
				Facts.Remove(k);
	}

	private static void Capture(NetworkPeer peer, Stream state, PhysicsWorld physics, long now)
	{
		var view = WorldReplication.Interest(peer);
		state.CapturedAt = now;
		bool InView(Body b)
		{
			var box = PhysicsWorld.CoveredChunks(b, 2);
			return box.x1 >= view.X0 && box.y1 >= view.Y0 && box.x0 <= view.X1 && box.y0 <= view.Y1;
		}

		var bodies = physics.IslandBodies(InView);
		foreach (var body in bodies) {
			if (BodyDamage.OwnerOf(body) is not { } e || !CastPredictionBridge.TryKey(e, out var birth) ||
				birth.Cast.ActorSession != peer.Guard.ActorSession || !state.Births.Add(birth)) continue;
			Commit(birth);
		}
		if (state.Births.Count > 32768) state.Births.RemoveWhere(k => !Facts.ContainsKey(k));
		if (bodies.Count == 0 && state.Empty && state.Applied?.View == view && state.Changed.Count == 0)
			return;
		using var raw = new CastIslandFrame.CaptureBuffer();
		using var w = new BinaryWriter(raw);
		state.PendingEvidence = state.Changed.Count != 0;
		w.Write7BitEncodedInt(state.Changed.Count);
		foreach (var key in state.Changed)
			key.Write(w);
		long geometry = raw.Position;
		w.Write(true);
		try { physics.WriteIsland(w, bodies, (writer, body) => OwnerBodyImage.WriteImages(writer, body, peer.Guard.ActorSession)); }
		catch (CastIslandFrame.CapacityExceeded) {
			// Revoke geometry atomically; the already-committed event facts precede this flag.
			raw.SetLength(geometry);
			w.Write(false);
		}

		var frame = new CastIslandFrame(Protocol.Next(state.Revision), state.Applied?.Revision ?? 0, TWorld.Instance.Frame, (uint)Main.GameUpdateCount, NetworkWandTrigger.LastResolved(peer), view, raw.ToArray());
		state.Pages = TransferPages.Split(Guid.NewGuid(), frame.Encode(state.Applied?.Raw));
		state.Revision = frame.Revision;
		state.Pending = frame;
		state.Next = 0;
		state.Empty = bodies.Count == 0;
		state.Changed.Clear();
	}

	internal static bool Published(NetworkPeer peer) => !Senders.TryGetValue(peer, out var state) || state.Rebuilding.Count == 0 && state.Changed.Count == 0 && (!state.PendingEvidence || state.Pages == null || state.Next == state.Pages.Length);
	internal static void Receive(NetworkPeer peer, BinaryReader r, OwnerSpellWorld world)
	{
		var page = TransferPages.Page.Read(r);
		Protocol.End(r);
		var data = _pages.Accept(page, Environment.TickCount64);
		if (data == null)
			return;
		var received = CastIslandFrame.Decode(data, Current);
		if (received != null)
		{
			received.View.Validate(Main.maxTilesX, Main.maxTilesY);
			world?.Bodies.Apply(received);
			Current = received;
		}

		if (Current != null)
			NetworkSession.Send(peer, PacketKind.IslandApplied, w => w.Write(Current.Revision));
	}

	internal static void Applied(NetworkPeer peer, BinaryReader r)
	{
		uint revision = r.ReadUInt32();
		Protocol.End(r);
		if (!Senders.TryGetValue(peer, out var s) || s.Pending?.Revision != revision)
			return;
		s.Applied = s.Pending;
		s.Pending = null;
		s.Pages = null;
	}
}
