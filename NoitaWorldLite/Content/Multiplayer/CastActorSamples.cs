using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The held-gun checkpoint seeds the actor registry. A movement sample is self-contained. Each collider notice and full actor tree carries its own sample time. Bulk pages yield to movement and damage.</summary>
internal static class CastActorSamples
{
	private enum Kind : byte { Motion, Schema, Hits, Outline, Status }
	internal sealed class Known(Guid generation, CastActorPose pose)
	{
		internal readonly Guid Generation = generation;
		internal CastActorPose Pose = pose;
		internal CastActorSnapshot.Signature SentNotice, SentDetail, BareStamp;
		internal bool HasNotice, HasDetail, HasBare;
		internal byte[] Outline;
		internal CastActorSnapshot.Signature OutlineStamp;

	}
	internal sealed class Schema(int id, Guid generation, CastActorSnapshot.Signature signature, TransferPages.Page[] pages, bool full)
	{
		internal readonly int Id = id;
		internal readonly Guid Generation = generation;
		internal readonly CastActorSnapshot.Signature Signature = signature;
		internal readonly TransferPages.Page[] Pages = pages;
		internal readonly bool Full = full;
		internal int Next;
	}
	internal readonly record struct Hit(CastEventKey Key, int Id, Guid Generation, long Frame, double Hp, double Maximum);
	internal sealed class Delivery
	{
		internal readonly Dictionary<int, Known> Known = new();
		internal readonly HashSet<int> Visible = new();
		internal readonly List<NoitaEntity> Actors = new();
		internal readonly List<(int Id, Guid Generation, CastActorPose? Pose)> Changes = new();
		internal readonly Queue<Hit> Hits = new();
		internal readonly Queue<(CastEventKey Key,int Id,Guid Generation,long Frame,CastActorPose Pose)> Status = new();
		internal readonly List<Schema> Sending = new(2);
		internal int Start, MotionStart, NextStream;
	}

	internal readonly struct HitScope : IDisposable
	{
		private readonly CastEvents.Scope _scope;
		private readonly NoitaEntity _actor;
		private readonly CastEventKey _key;
		internal HitScope(NoitaEntity actor)
		{
			var parent = CastEvents.Current;
			if (CastEvents.NextHit(actor) is not { } source) return;
			if (actor is CastActor { Detailed:false } sampled)
				Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_actor_hit",new { id=sampled.Id, generation=sampled.PersistentId,
					parent, key=source, frame=sampled.World.Frame, received=Main.GameUpdateCount, sampled.GeometryReady,
					sampled.FirstOutlineReceived, sampled.FirstDetailReceived, sampled.HostSlot, sampled.NpcType });
			_actor = actor;
			_key = source;
			_scope = new(_key);
		}
		public void Dispose()
		{
			if (_actor == null) return;
			_scope.Dispose();
			if (_actor.World is not TWorld || Main.netMode != Terraria.ID.NetmodeID.Server) return;
			foreach (var peer in NetworkSession.Peers.Values) {
				if (peer.Guard.ActorSession != _key.Cast.ActorSession ||
					peer.Guard.World.Session != _key.Cast.WorldSession || peer.CastActors is not { } samples) continue;
				samples.Hits.Enqueue(new(_key, _actor.Id, _actor.PersistentId, _actor.World.Frame, NativeDamage.Hp(_actor), NativeDamage.MaxHp(_actor)));
				break;
			}
		}
	}

	internal readonly struct EffectScope : IDisposable
	{
		private readonly CastEvents.Scope _scope;
		private readonly NoitaEntity _target;
		private readonly CastEventKey _key;
		internal EffectScope(NoitaEntity actor,string effect)
		{
			var key=CastEvents.NextStatus(actor);
			_scope=new(key);
			if (key.HasValue && actor?.World is TWorld && Main.netMode==Terraria.ID.NetmodeID.Server && OwnerSpellWorld.NeedsHostEffect(effect)) {
				_key=key.Value; _target=actor;
			}
		}
		public void Dispose()
		{
			_scope.Dispose();
			if (_target==null) return;
			CastActorSnapshot.Invalidate(_target);
			foreach (var peer in NetworkSession.Peers.Values) if (peer.Guard.ActorSession==_key.Cast.ActorSession &&
				peer.Guard.World.Session==_key.Cast.WorldSession && peer.CastActors is { } state) {
				state.Status.Enqueue((_key,_target.Id,_target.PersistentId,_target.World.Frame,CastActorPose.Of(_target))); break;
			}
		}
	}

	internal static bool HitsPublished(NetworkPeer peer) => peer.CastActors is not { } state || state.Hits.Count==0 && state.Status.Count==0;
	private static void SendHits(NetworkPeer peer, Delivery state, int available)
	{
		int count = Math.Min(state.Hits.Count, (Math.Min(Protocol.MaxBody, available) - 3) / 100);
		if (count <= 0) return;
		NetworkSession.Send(peer, PacketKind.CastActorSample, w => {
			w.Write((byte)Kind.Hits); w.Write((ushort)count);
			for (int i = 0; i < count; i++) {
				var hit = state.Hits.Dequeue();
				hit.Key.Write(w); w.Write(hit.Id); w.Write(hit.Generation.ToByteArray());
				w.Write(hit.Frame); w.Write(hit.Hp); w.Write(hit.Maximum);
			}
		});
	}

	internal static void WriteRoster(NetworkPeer peer, NoitaEntity caster, BinaryWriter w)
	{
		bool full = peer.CastActors == null;
		var state = peer.CastActors ??= new();
		w.Write(full);
		var casterStamp = CastActorSnapshot.Measure(caster);
		state.Known[caster.Id] = new(caster.PersistentId, CastActorPose.Of(caster)) {
			HasNotice = true, HasDetail = true, SentNotice = casterStamp, SentDetail = casterStamp
		};
		if (!full) { w.Write((ushort)0); return; }
		Collect(peer, state);
		w.Write(checked((ushort)(state.Actors.Count - 1)));
		foreach (var actor in state.Actors) {
			if (actor == caster) continue;
			CastActorSnapshot.Write(w, actor, actor.World.Factory.Schema, detail:false, bare:true);
			state.Known[actor.Id] = new(actor.PersistentId, CastActorPose.Of(actor)) {
				HasBare = true
			};
		}
	}

	private static readonly Dictionary<NoitaEntity,Rectangle> ColliderRoots = new();
	private static TWorld _colliderWorld;
	private static long _colliderFrame = -1;

	private static void IndexColliders(TWorld world)
	{
		if (_colliderWorld == world && _colliderFrame == world.Frame) return;
		_colliderWorld = world; _colliderFrame = world.Frame; ColliderRoots.Clear();
		foreach (var box in world.Hitboxes) {
			if (!box.Enabled || box.Entity is not { Alive:true } node) continue;
			var root = node.Root;
			if (!root.Alive || CastActorSnapshot.SeparateEntity(root)) continue;
			var part = node;
			while (part != root && !CastActorSnapshot.SeparateEntity(part)) part = part.Parent;
			if (part != root) continue;
			TileRay.HitboxBounds(node,box,out var lo,out var hi);
			int x = (int)MathF.Floor(lo.X * NoitaScale.Px), y = (int)MathF.Floor(lo.Y * NoitaScale.Px);
			var rect = new Rectangle(x,y, Math.Max(1,(int)MathF.Ceiling(hi.X * NoitaScale.Px)-x),
				Math.Max(1,(int)MathF.Ceiling(hi.Y * NoitaScale.Px)-y));
			ColliderRoots[root] = ColliderRoots.TryGetValue(root,out var old) ? Rectangle.Union(old,rect) : rect;
		}
	}

	private static void Collect(NetworkPeer peer, Delivery state)
	{
		var world = TWorld.Instance;
		IndexColliders(world);
		var view = WorldReplication.Interest(peer);
		state.Actors.Clear(); state.Visible.Clear();
		var caster = world.PlayerEntity(Main.player[peer.Guard.Sender]);
		Add(caster, true);
		foreach (Player player in Main.ActivePlayers) if (player != Main.player[peer.Guard.Sender]) Add(world.PlayerEntity(player));
		foreach (NPC npc in Main.ActiveNPCs) if (!TWorld.IsTargetProxy(npc)) Add(world.NpcEntity(npc));
		foreach (var mortal in MortalBehaviour.All) if (mortal.Entity?.Parent == null && mortal.Entity?.World == world) Add(mortal.Entity);
		foreach (var root in ColliderRoots.Keys) Add(root);
		void Add(NoitaEntity e, bool force = false) {
			if (e == null || !e.Alive || state.Visible.Contains(e.Id) || !force && (CastActorSnapshot.SeparateEntity(e) ||
				CastPredictionBridge.TryKey(e,out var key) && key.Cast.ActorSession == peer.Guard.ActorSession)) return;
			int x = (int)MathF.Floor(e.X) >> CellChunk.Bits, y = (int)MathF.Floor(e.Y) >> CellChunk.Bits;
			bool centre = x >= view.X0 && x <= view.X1 && y >= view.Y0 && y <= view.Y1;
			if (!force && !centre) {
				if (!ColliderRoots.TryGetValue(e,out var box)) return;
				const int size = CellChunk.WorldSize;
				if (box.Right <= view.X0*size || box.Bottom <= view.Y0*size || box.Left >= (view.X1+1)*size || box.Top >= (view.Y1+1)*size) return;
			}
			state.Visible.Add(e.Id); state.Actors.Add(e);
		}
	}

	internal static void Send(NetworkPeer peer)
	{
		if (peer.CastActors is not { } state) return;
		bool scan = Main.GameUpdateCount % 3 == 0 &&
			(Main.player[peer.Guard.Sender].HeldItem.ModItem is NoitaWand || CastPredictionBridge.HasActiveInput(peer));
		if (!scan && state.Hits.Count == 0 && state.Status.Count == 0 && state.Sending.Count == 0) return;
		int Room() {
			long now = Environment.TickCount64;
			return Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - 4096 - Protocol.Header - NetworkSession.EnvelopeBytes;
		}
		if (state.Hits.Count != 0 && Room() > 120) SendHits(peer,state,Math.Min(8192,Room()));
		for (int i=0;i<8 && state.Status.Count!=0 && Room()>=300;i++) {
			var result=state.Status.Dequeue();
			NetworkSession.Send(peer,PacketKind.CastActorSample,w=>{
				w.Write((byte)Kind.Status); result.Key.Write(w);w.Write(result.Id);w.Write(result.Generation.ToByteArray());
				w.Write(result.Frame);result.Pose.Write(w);
			});
		}
		long frame = TWorld.Instance.Frame;
		if (scan) {
			Collect(peer,state);
			SendMotion(peer,state,frame,Room());
			// Ordinary motion is already on the wire. A large actor consumes at most one lane;
			// another actor can complete first, and a changed hitbox can travel independently.
			int n = state.Actors.Count;
			for (int i = 0; i < n; i++) {
				var e = state.Actors[(state.Start+i)%n];
				if (!state.Known.TryGetValue(e.Id,out var known)) state.Known.Add(e.Id, known = new(e.PersistentId,CastActorPose.Of(e)));
				if (known.Generation != e.PersistentId) continue;
				if (Room() < 180) break;
				var mark = CastActorSnapshot.Measure(e);
				if ((!known.HasNotice || known.SentNotice != mark) && !state.Sending.Any(stream => !stream.Full && stream.Id == e.Id)) {
					if (known.Outline == null || known.OutlineStamp != mark) {
						try {
							using var raw = new CastIslandFrame.CaptureBuffer(); using var w = new BinaryWriter(raw);
							w.Write((byte)Kind.Outline); w.Write(frame); CastActorSnapshot.Write(w,e,e.World.Factory.Schema,detail:false);
							known.Outline = raw.ToArray(); known.OutlineStamp = mark;
						}
						catch (Exception ex) when (ex is CastIslandFrame.CapacityExceeded or InvalidDataException or OverflowException) {
							known.Outline = Array.Empty<byte>(); known.OutlineStamp = mark;
							NoitaWorldMod.Instance?.Logger.Warn($"Cast actor {e.Id} outline sample deferred: {ex.Message}");
						}
					}
					var outline = known.Outline;
					if (outline.Length > 0 && outline.Length <= Math.Min(Protocol.MaxBody,Room())) {
						NetworkSession.Send(peer,PacketKind.CastActorSample,w => w.Write(outline));
						known.HasBare = known.HasNotice = true; known.BareStamp = known.SentNotice = mark; known.Outline = null;
					}
					else {
						if (!known.HasBare || known.BareStamp.Layout != mark.Layout || known.BareStamp.Geometry != mark.Geometry || known.BareStamp.Collider != mark.Collider) {
							NetworkSession.Send(peer,PacketKind.CastActorSample,w => {
								w.Write((byte)Kind.Outline); w.Write(frame); CastActorSnapshot.Write(w,e,e.World.Factory.Schema,detail:false,bare:true);
							});
							known.HasBare = true; known.BareStamp = mark;
						}
						if (outline.Length == 0) { known.HasNotice = true; known.SentNotice=mark; known.Outline = null; }
						if (outline.Length > Protocol.MaxBody && state.Sending.Count < 2 && !state.Sending.Any(s => !s.Full && s.Id == e.Id)) {
							// Replace the inline kind byte with the captured frame header expected by paged transfers.
							state.Sending.Add(new(e.Id,e.PersistentId,mark,TransferPages.Split(Guid.NewGuid(),outline.AsSpan(1).ToArray()),false));
							known.Outline = null;
						}
					}
				}
				if (state.Sending.Count < 2 && (!known.HasDetail || known.SentDetail.Layout != mark.Layout || known.SentDetail.Scripts != mark.Scripts) &&
					!state.Sending.Any(s => s.Full && s.Id == e.Id)) Queue(e,mark,true,state,frame);
			}
			if (n != 0) state.Start = (state.Start+1)%n;
		}
		if (state.Sending.Count == 0) return;
		int slot = CastActorPages.Fitting(state.Sending,state.NextStream,Room(),static pending => pending.Pages[pending.Next].Bytes+1);
		if (slot < 0) return;
		state.NextStream = slot;
		var stream = state.Sending[slot];
		var page = stream.Pages[stream.Next];
		NetworkSession.Send(peer,PacketKind.CastActorSample,w => { w.Write((byte)Kind.Schema); page.Write(w); });
		if (++stream.Next == stream.Pages.Length) {
			if (state.Known.TryGetValue(stream.Id,out var known) && known.Generation == stream.Generation) {
				if (stream.Full) { known.HasDetail = true; known.SentDetail = stream.Signature; }
				else { known.HasBare = known.HasNotice = true; known.BareStamp = known.SentNotice = stream.Signature; known.Outline = null; }
			}
			state.Sending.RemoveAt(state.NextStream);
		}
		else state.NextStream++;
	}

	private static void Queue(NoitaEntity e, CastActorSnapshot.Signature mark, bool detail, Delivery state, long frame)
	{
		using var raw = new CastIslandFrame.CaptureBuffer(); using var writer = new BinaryWriter(raw);
		try {
			writer.Write(frame); CastActorSnapshot.Write(writer,e,e.World.Factory.Schema,detail);
			state.Sending.Add(new(e.Id,e.PersistentId,mark,TransferPages.Split(Guid.NewGuid(),raw.ToArray()),detail));
		}
		catch (Exception ex) when (ex is CastIslandFrame.CapacityExceeded or InvalidDataException or OverflowException) {
			// A nonportable actor still supplies its geometry and motion. Retry when its schema changes.
			var known = state.Known[e.Id];
			if (detail) { known.SentDetail = mark; known.HasDetail = true; }
			else { known.SentNotice = mark; known.HasNotice = true; }
			NoitaWorldMod.Instance.Logger.Warn($"Cast actor {e.Id} component sample deferred: {ex.Message}");
		}
	}

	private static void SendMotion(NetworkPeer peer, Delivery state, long frame, int available)
	{
		int room = Math.Min(Protocol.MaxBody,available)-16;
		state.Changes.Clear();
		foreach (var (id,previous) in state.Known) {
			if (room < 21) break;
			if (state.Visible.Contains(id)) continue;
			state.Changes.Add((id,previous.Generation,null)); room-=21;
		}
		int n = state.Actors.Count;
		for (int i = 0; i < n; i++) {
			if (room < 96) break;
			int current = state.MotionStart++;
			var e = state.Actors[current%n];
			if (!state.Known.TryGetValue(e.Id,out var previous)) continue;
			if (previous.Generation != e.PersistentId) {
				state.Changes.Add((e.Id,previous.Generation,null)); room-=21;
				continue;
			}
			var pose = CastActorPose.Of(e);
			if (pose == previous.Pose) continue;
			bool combatChanged = pose.Combat != previous.Pose.Combat;
			int cost = combatChanged ? 246 : 96;
			if (room < cost) continue;
			state.Changes.Add((e.Id,e.PersistentId,pose)); room-=cost;
		}
		if (n != 0) state.MotionStart %= n;
		if (state.Changes.Count == 0) return;
		NetworkSession.Send(peer,PacketKind.CastActorSample,w => {
			w.Write((byte)Kind.Motion); w.Write(frame); w.Write(checked((ushort)state.Changes.Count));
			foreach (var (id,generation,pose) in state.Changes) {
				w.Write(id); w.Write(generation.ToByteArray()); w.Write(pose.HasValue);
				if (pose is { } value) value.Write(w,value.Combat!=state.Known[id].Pose.Combat);
			}
		});
		foreach (var (id,generation,pose) in state.Changes) {
			if (pose is { } value) state.Known[id].Pose=value;
			else { state.Known.Remove(id); state.Sending.RemoveAll(item => item.Id == id && item.Generation == generation); }
		}
	}

	private static readonly Dictionary<Guid,TransferPages> Incoming = new();
	private sealed class BeforeRegistry
	{
		internal long MotionAt = -1, OutlineAt = -1, DetailAt = -1, LeftAt = -1;
		internal CastActorPose Pose, CombatPose;
		internal long CombatAt = -1;
		internal CastActor Outline, Detail;
		internal readonly List<Hit> Hits = new();
		internal readonly List<(CastEventKey Key,long Frame,CastActorPose Pose)> Status = new();
	}
	private static readonly Dictionary<(int Id,Guid Generation),BeforeRegistry> Early = new();
	private static BeforeRegistry Before(int id, Guid generation)
	{
		if (!Early.TryGetValue((id,generation),out var entry)) Early.Add((id,generation),entry = new());
		return entry;
	}
	internal static void Reset() { Incoming.Clear(); Early.Clear(); ColliderRoots.Clear(); _colliderWorld = null; _colliderFrame = -1; }
	internal static void Drain(OwnerSpellWorld world)
	{
		foreach (var (handle,entry) in Early) {
			if (entry.LeftAt >= 0) world.RemoveActor(entry.LeftAt,handle.Id,handle.Generation);
			if (entry.Outline != null) world.AdoptActor(entry.OutlineAt,entry.Outline);
			if (entry.Detail != null) world.AdoptActor(entry.DetailAt,entry.Detail);
			if (entry.CombatAt >= 0) world.PoseActor(entry.CombatAt,handle.Id,handle.Generation,entry.CombatPose);
			if (entry.MotionAt >= 0) world.PoseActor(entry.MotionAt,handle.Id,handle.Generation,entry.Pose with { Combat = null });
			foreach (var s in entry.Status) world.StatusKnown(s.Key,handle.Id,handle.Generation,s.Frame,s.Pose);
			foreach (var hit in entry.Hits) world.HitKnown(hit.Key,hit.Id,hit.Generation,hit.Frame,hit.Hp,hit.Maximum);
		}
		Early.Clear();
	}
	private static void Graph(OwnerSpellWorld world, long frame, CastActor actor)
	{
		if (world != null) { world.AdoptActor(frame,actor); return; }
		var entry = Before(actor.Id,actor.PersistentId);
		if (actor.Detailed) {
			if (frame >= entry.DetailAt) { entry.DetailAt = frame; entry.Detail = actor; }
		}
		else if (frame >= entry.OutlineAt) { entry.OutlineAt = frame; entry.Outline = actor; }
	}

	internal static void Receive(NetworkPeer peer, BinaryReader r, OwnerSpellWorld world)
	{
		switch ((Kind)r.ReadByte()) {
			case Kind.Status: {
				var key=CastEventKey.Read(r); int id=r.ReadInt32(); var generation=Protocol.Guid(r);
				long at=r.ReadInt64(); var pose=CastActorPose.Read(r);
				if (id<=0 || generation==Guid.Empty || at<0 || key.Cast.ActorSession!=peer.Guard.ActorSession ||
					key.Cast.WorldSession!=peer.Guard.World.Session || pose.Combat==null) throw new InvalidDataException("host status receipt");
				if (world!=null) world.StatusKnown(key,id,generation,at,pose); else Before(id,generation).Status.Add((key,at,pose));
				break;
			}
			case Kind.Hits:
				int hits = r.ReadUInt16();
				for (int i = 0; i < hits; i++) {
					var key = CastEventKey.Read(r); int id = r.ReadInt32(); var generation = Protocol.Guid(r);
					long at = r.ReadInt64(); double hp = r.ReadDouble(), maximum = r.ReadDouble();
					if (key.Cast.ActorSession != peer.Guard.ActorSession || key.Cast.WorldSession != peer.Guard.World.Session ||
						at < 0 || id <= 0 || generation == Guid.Empty || !double.IsFinite(hp) || !double.IsFinite(maximum))
						throw new InvalidDataException("actor hit sample");
					if (world != null) world.HitKnown(key,id,generation,at,hp,maximum);
					else Before(id,generation).Hits.Add(new(key,id,generation,at,hp,maximum));
				}
				break;
			case Kind.Motion:
				long frame = r.ReadInt64(); int count = r.ReadUInt16();
				for (int i = 0; i < count; i++) {
					int id = r.ReadInt32(); Guid generation = Protocol.Guid(r);
					if (frame < 0 || id <= 0 || generation == Guid.Empty) throw new InvalidDataException("cast actor motion");
					if (r.ReadBoolean()) {
						var pose = CastActorPose.Read(r);
						if (world != null) world.PoseActor(frame,id,generation,pose);
						else {
							var pending = Before(id,generation);
							if (pose.Combat != null && frame >= pending.CombatAt) { pending.CombatAt = frame; pending.CombatPose = pose; }
							if (frame >= pending.MotionAt) { pending.MotionAt = frame; pending.Pose = pose; }
						}
					}
					else if (world != null) world.RemoveActor(frame,id,generation);
					else { var entry = Before(id,generation); entry.LeftAt = Math.Max(entry.LeftAt,frame); }
				}
				break;
			case Kind.Outline:
				long atFrame = r.ReadInt64(); var notice = CastActorSnapshot.Read(r);
				if (notice.Detailed || atFrame < 0) throw new InvalidDataException("cast actor outline");
				Graph(world,atFrame,notice);
				break;
			case Kind.Schema:
				var page = TransferPages.Page.Read(r);
				if (!Incoming.TryGetValue(page.Message, out var transfer)) {
					if (Incoming.Count >= 3) Incoming.Remove(Incoming.MinBy(p => p.Value.LastAt).Key);
					Incoming.Add(page.Message, transfer = new());
				}
				if (transfer.Accept(page, Environment.TickCount64) is { } data) {
					Incoming.Remove(page.Message);
					using var schema = Protocol.Reader(data);
					long captured = schema.ReadInt64();
					if (captured < 0) throw new InvalidDataException("cast actor capture frame");
					var actor = CastActorSnapshot.Read(schema); Protocol.End(schema);
					Graph(world,captured,actor);
				}
				break;
			default: throw new InvalidDataException("actor sample kind");
		}
	}
}
