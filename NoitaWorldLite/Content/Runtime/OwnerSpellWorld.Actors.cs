using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerSpellWorld
{
	private long _actorRosterAt = -1;
	private sealed class PendingActor
	{
		internal long PoseAt = -1;
		internal CastActorPose Pose;
		internal long CombatAt = -1;
		internal CastCombatProfile Combat;
		internal readonly List<Multiplayer.CastActorSamples.Hit> Hits = new();
		internal readonly List<CastEventKey> Status = new();
	}
	private readonly Dictionary<(int,Guid),long> _departures = new();
	private readonly Dictionary<(int,Guid),PendingActor> _earlyActors = new();
	private PendingActor Pending(int id, Guid generation)
	{
		if (!_earlyActors.TryGetValue((id,generation),out var pending)) _earlyActors.Add((id,generation),pending = new());
		return pending;
	}
	private readonly HashSet<uint> _openActorHits = new();
	private uint _hitsThrough;

	private void FollowActors()
	{
		foreach (var actor in Actors) {
			float beforeX = actor.X, beforeY = actor.Y;
			if (actor.PlayerActor && actor.HostSlot >= 0 && actor.HostSlot < Main.maxPlayers &&
				Main.player[actor.HostSlot] is { active: true } player) {
				actor.FollowLocalPlayer(player);
			}
			else if (actor.HostSlot >= 0 && actor.HostSlot < Main.maxNPCs && Main.npc[actor.HostSlot] is { active: true } npc && npc.type == actor.NpcType) {
				// Preserve the native origin's offset from the Terraria character's centre.
				var oldBox = actor.Authoritative.Bounds;
				actor.X = actor.Authoritative.Centre.X + (npc.Center.X - (oldBox.X + oldBox.Width * .5f)) / NoitaScale.Px;
				actor.Y = actor.Authoritative.Centre.Y + (npc.Center.Y - (oldBox.Y + oldBox.Height * .5f)) / NoitaScale.Px;
				actor.Bounds = npc.Hitbox;
				actor.SetVelocity(npc.velocity / (NoitaScale.Px * NoitaScale.Dt));
			}
			TranslateAttachments(actor,actor.X-beforeX,actor.Y-beforeY);
		}
	}

	private static void TranslateAttachments(CastSampleNode node, float dx, float dy)
	{
		if (dx == 0 && dy == 0) return;
		foreach (var child in node.Children) if (child is CastAttachment sampled) {
			sampled.X += dx; sampled.Y += dy;
			TranslateAttachments(sampled,dx,dy);
		}
	}

	internal bool MayHit(CastEventKey key) => key.Cast.Input > _hitsThrough || _openActorHits.Contains(key.Cast.Input);
	internal void HitKnown(CastEventKey key, int id, Guid generation, long frame, double hp, double maximum)
	{
		if (Get(id) is not CastActor actor || actor.PersistentId != generation) {
			if (!_departures.TryGetValue((id,generation),out long left) || frame > left)
				Pending(id,generation).Hits.Add(new(key,id,generation,frame,hp,maximum));
			return;
		}
		actor.UncertainHealth.Remove(key);
		actor.Health.Confirm(key, frame, hp, maximum);
		actor.ApplyHealth();
	}
	internal void HitLifetime(uint input, bool live)
	{
		if (live) _openActorHits.Add(input); else _openActorHits.Remove(input);
	}
	internal void HitsThrough(uint through)
	{
		_hitsThrough = Math.Max(through, _hitsThrough);
		FinishRegistrations(_hitsThrough,_openActorHits);
		foreach (var pair in _earlyActors.ToArray()) {
			var early = pair.Value;
			early.Hits.RemoveAll(hit => hit.Key.Cast.Input <= _hitsThrough && !_openActorHits.Contains(hit.Key.Cast.Input));
			if (early.PoseAt < 0 && early.Hits.Count == 0) _earlyActors.Remove(pair.Key);
		}
		foreach (var actor in Actors) {
			ForgetStatuses(actor,k=>k.Cast.Input<=_hitsThrough && !_openActorHits.Contains(k.Cast.Input),settled:true);
			actor.UncertainHealth.RemoveWhere(k => k.Cast.Input <= _hitsThrough && !_openActorHits.Contains(k.Cast.Input));
			if (!actor.Health.HasEvents) continue;
			actor.Health.Finish(_hitsThrough, _openActorHits);
			actor.ApplyHealth();
		}
	}
	internal void RestoreActorDamage(IReadOnlySet<CastEventKey> rejected)
	{
		foreach (var actor in Actors) {
			ForgetStatuses(actor,rejected.Contains);
			actor.UncertainHealth.RemoveWhere(rejected.Contains);
			if (!actor.Health.HasEvents) continue;
			actor.Health.Reject(rejected);
			actor.ApplyHealth();
		}
	}

	private void SampleActors(long frame, CastActor caster, List<CastActor> actors)
	{
		if (frame < _actorRosterAt && Caster != null) return;
		_actorRosterAt = frame;
		foreach (var pair in _departures.Where(pair => pair.Value < frame).ToArray()) _departures.Remove(pair.Key);
		Caster = AdoptActor(frame, caster) ?? Caster;
		if (Caster == null) throw new InvalidDataException("cast actor roster has no caster");
		var present = new HashSet<int> { Caster.Id };
		foreach (var actor in actors) {
			present.Add(actor.Id);
			AdoptActor(frame, actor);
		}
		for (int i = Actors.Count - 1; i >= 0; i--) {
			var actor = Actors[i];
			if (actor.LastSample <= frame && !present.Contains(actor.Id)) RemoveActor(frame, actor.Id, actor.PersistentId);
		}
		Multiplayer.CastActorSamples.Drain(this);
	}

	internal CastActor AdoptActor(long frame, CastActor sample)
	{
		if (_departures.TryGetValue((sample.Id,sample.PersistentId), out long left) && frame <= left) return null;
		var live = GetPose(sample.Id) as CastActor;
		if (live != null && live.PersistentId != sample.PersistentId) {
			if (Math.Max(live.Timeline.GeometryFrame, live.LastSample) >= frame) return null;
			RemoveActor(frame - 1, live.Id, live.PersistentId);
			live = null;
		}
		bool wasOutline = live?.GeometryReady == true, wasDetailed = live?.Detailed == true;
		if (live == null) {
			if (frame < _actorRosterAt) return null;
			StripRunningAttachments(sample);
			RelieveSampleConflicts(sample);
			live = sample;
			live.SampleCombat(frame,sample.Combat,false);
			RegisterTree(live);
			Actors.Add(live);
			if (live.GeometryReady) { live.SampledCollider=sample.Collider.Parts; live.Timeline.Graph(frame,sample.Layout,sample.Detailed); }
			else live.ProvisionalAt = frame;
			live.Timeline.Pose(frame,false);
			sample.Authoritative.Apply(live);
			sample.RestoreScripts();
		}
		else if (!sample.GeometryReady) {
			live.SampleCombat(frame,sample.Combat,false);
			if (frame > live.Timeline.GeometryFrame && frame >= live.ProvisionalAt) {
				if (sample.HasTag("homing_target")) live.Tags.Add("homing_target");
				else live.Tags.Remove("homing_target");
				live.GeometryReady = live.Detailed = false;
				live.Collider = sample.Collider;
				live.PlayerActor=sample.PlayerActor; live.NativeNpc=sample.NativeNpc; live.HostSlot=sample.HostSlot; live.NpcType=sample.NpcType;
				live.ProvisionalParts = sample.ProvisionalParts; live.ProvisionalCentre = sample.ProvisionalCentre;
				live.ProvisionalAt = frame;
			}
			UpdateEmbeddedPose();
		}
		else {
			live.SampleCombat(frame,sample.Combat,false);
			bool freshGeometry = frame >= live.ProvisionalAt;
			var (geometry,detail) = freshGeometry ? live.Timeline.Graph(frame,sample.Layout,sample.Detailed) : (false,false);
			if (geometry || detail) {
				StripRunningAttachments(sample);
				RelieveSampleConflicts(sample);
				if (geometry) {
					if (live.Layout != sample.Layout) live.Detailed = false;
					live.GeometryReady = true;
					live.Collider=sample.Collider; live.SampledCollider=sample.Collider.Parts;
					live.Layout = sample.Layout;
					live.PlayerActor = sample.PlayerActor; live.NativeNpc = sample.NativeNpc;
					live.HostSlot = sample.HostSlot; live.NpcType = sample.NpcType;
					live.ScriptTokens.Clear(); live.ScriptClocks.Clear();
					foreach (var pair in sample.ScriptTokens) live.ScriptTokens.Add(pair.Key,pair.Value);
					foreach (var pair in sample.ScriptClocks) live.ScriptClocks.Add(pair.Key,pair.Value);
				}
				var detached = new List<(CastAttachment Child,CastSampleNode Parent)>();
				RefreshNode(live,sample,live,sample,geometry,detail,detached);
				foreach (var (child,parent) in detached) if (child.Parent == parent) UnloadSample(child);
				if (detail) { live.Detailed = true; live.ApplyHealth(); live.SetVelocity(live.Authoritative.Velocity); }
				// The incoming children were measured at the root's sampled position, even when a newer root pose is already live.
				if (geometry) TranslateAttachments(live,live.X-sample.Authoritative.Centre.X,live.Y-sample.Authoritative.Centre.Y);
			}
			UpdateEmbeddedPose();
		}
		if (_earlyActors.Remove((live.Id,live.PersistentId),out var pending)) {
			if (pending.Combat != null) live.SampleCombat(pending.CombatAt,pending.Combat,true);
			if (pending.PoseAt >= 0) PoseActor(pending.PoseAt,live.Id,live.PersistentId,pending.Pose with { Combat = null });
			foreach (var key in pending.Status) if (MayHit(key)) { live.WaitingStatus.Remove(key); live.StatusReceived.Add(key); }
			foreach (var hit in pending.Hits) HitKnown(hit.Key,hit.Id,hit.Generation,hit.Frame,hit.Hp,hit.Maximum);
		}
		void UpdateEmbeddedPose() {
			if (!live.Timeline.Pose(frame,false)) return;
			float x = live.X, y = live.Y;
			sample.Authoritative.Apply(live);
			TranslateAttachments(live, live.X-x,live.Y-y);
		}
		Bodies.BindOwner(live.Id);
		long received = (long)Main.GameUpdateCount;
		if (live.GeometryReady && live.FirstOutlineReceived < 0) live.FirstOutlineReceived = received;
		if (live.Detailed && live.FirstDetailReceived < 0) live.FirstDetailReceived = received;
		if (wasOutline != live.GeometryReady || wasDetailed != live.Detailed)
			Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_actor_sample",new { id=live.Id, generation=live.PersistentId, frame=Frame, received,
			captured=frame, detail=sample.Detailed, outline=sample.GeometryReady, actorFile=live.FilePath, live.HostSlot, live.NpcType,
			outlineAt=live.Timeline.GeometryFrame, detailAt=live.Timeline.DetailFrame, complete=live.Detailed });
		return live;
	}

	private void RelieveSampleConflicts(CastSampleNode sample)
	{
		if (GetPose(sample.Id) is { } entity && entity is not CastSampleNode && CastPredictionBridge.TryKey(entity,out var other))
			Relieve(other);
		foreach (var incoming in sample.Components) {
			var prior=GetComponent(incoming.Id);
			if (prior==null || prior.PersistentId==incoming.PersistentId) continue;
			if (DirectKey(prior,out var direct)) {
				if (sample.ComponentBirths?.GetValueOrDefault(incoming.Id)!=direct || prior.Entity.Id!=sample.Id) Relieve(direct);
			}
			else if (CastPredictionBridge.TryKey(prior.Entity,out var birth)) Relieve(birth);
		}
		foreach (var child in sample.Children) if (child is CastSampleNode node) RelieveSampleConflicts(node);
		void Relieve(CastEventKey key) {
			OwnerCastReconciliation.Suspend(key,new InvalidOperationException("authoritative actor registered this handle"));
			if (DirectComponents.ContainsKey(key) || FindIndexed(key) != null) Withdraw(new HashSet<CastEventKey>{key});
		}
	}

	private void StripRunningAttachments(CastSampleNode node)
	{
		for (int i=node.Children.Count-1;i>=0;i--) {
			if (node.Children[i] is not CastAttachment child) continue;
			if (child.Birth is { } key && FindIndexed(key) is { Alive: true }) {
				node.Children.RemoveAt(i); child.Parent=null;
			}
			else StripRunningAttachments(child);
		}
	}
	private void RegisterTree(CastSampleNode node)
	{
		Register(node);
		foreach (var child in node.Children) RegisterTree((CastAttachment)child);
	}

	private void RefreshNode(CastSampleNode live, CastSampleNode sample, CastActor owner, CastActor payload, bool geometry, bool detail,
		List<(CastAttachment Child,CastSampleNode Parent)> detached)
	{
		if (geometry) {
			live.Name = sample.Name; live.FilePath = sample.FilePath;
			if (live != owner || owner.LastSample < owner.Timeline.GeometryFrame) {
				live.X = sample.X; live.Y = sample.Y; live.Rotation = sample.Rotation;
				live.ScaleX = sample.ScaleX; live.ScaleY = sample.ScaleY;
			}
			live.Tags.Clear(); live.Tags.UnionWith(sample.Tags);
		}
		var previous = live.Components.Where(c => live.SampledComponents.Contains(c.Id)).ToDictionary(c => c.Id);
		foreach (var incoming in sample.Components) {
			if (sample.ComponentBirths!=null && sample.ComponentBirths.TryGetValue(incoming.Id,out var birth) &&
				DirectComponents.TryGetValue(birth,out var own) && own.Entity==live && own.Id==incoming.Id) {
				previous.Remove(incoming.Id);
				continue;
			}
			NoitaComponent c = incoming;
			if (previous.Remove(incoming.Id, out var existing)) {
				if (existing.PersistentId != incoming.PersistentId || existing.TypeName != incoming.TypeName)
					throw new InvalidDataException("changed live actor component handle");
				c = existing;
			}
			else AddComponent(live, c);
			if (geometry && !ReferenceEquals(c,incoming)) {
				c.Enabled = incoming.Enabled; c.LifecycleAdded = incoming.LifecycleAdded;
				c.Tags.Clear(); c.Tags.UnionWith(incoming.Tags);
			}
			live.SampledComponents.Add(c.Id);
			using var fire = new NativeStatuses.FireSample(live, c, incoming, geometry);
			if (geometry && c is LuaScriptComponent clocked && owner.ScriptClocks.TryGetValue(c.PersistentId,out var clock))
				clocked.RestoreProgress(clock.Frame,clock.Times,clock.Done);
			if (sample.PartialComponents.Contains(c.Id)) {
				if (geometry) {
					live.PartialComponents.Add(c.Id);
					if (c != incoming) {
						foreach (var field in c.Fields.Keys.Where(k=>CastActorSnapshot.CombatField(c.TypeName,k) && !incoming.Fields.ContainsKey(k)).ToArray())
							c.Fields.Remove(field);
						foreach (var pair in incoming.Fields) c.Set(pair.Key,pair.Value);
						if (c.TypeName == "DamageModelComponent") {
							if (incoming.Objects.TryGetValue("damage_multipliers",out var resistance)) c.Objects["damage_multipliers"] = resistance;
							else c.Objects.Remove("damage_multipliers");
						}
					}
				}
				continue;
			}
			if (!sample.CompleteComponents.Contains(c.Id) || !detail && !geometry ||
				!geometry && CastActorSnapshot.NoticeComponent(c)) continue;
			if (!ReferenceEquals(c,incoming)) {
				if (geometry) c.Fields.Clear();
				foreach (var pair in incoming.Fields) if (geometry || !live.PartialComponents.Contains(c.Id) || !c.Fields.ContainsKey(pair.Key))
					c.Fields[pair.Key] = pair.Value;
				c.Objects.Clear(); foreach (var pair in incoming.Objects) c.Objects.Add(pair.Key,pair.Value);
			}
			live.CompleteComponents.Add(c.Id);
			if (detail && c is LuaScriptComponent script && incoming is LuaScriptComponent captured) {
				if (owner.ScriptTokens.GetValueOrDefault(c.PersistentId) != payload.ScriptTokens[c.PersistentId]) continue;
				if (payload.ScriptState.TryGetValue(captured, out var state)) {
					ulong token = payload.ScriptTokens[c.PersistentId];
					if (owner.RestoredTokens.TryGetValue(c.PersistentId,out ulong retained) && retained == token) continue;
					Scripts.Release(script);
					script.RestoreTransferState(state,new(0,0,0));
					if (owner.ScriptClocks.TryGetValue(c.PersistentId,out var newest)) script.RestoreProgress(newest.Frame,newest.Times,newest.Done);
					owner.RestoredTokens[c.PersistentId] = token;
					owner.DeferredCallbacks.Remove(c.PersistentId);
				}
				else owner.DeferredCallbacks.Add(c.PersistentId);
			}
		}
		if (geometry) {
			if (payload.Detailed) live.ComponentBirths=sample.ComponentBirths;
			else if (sample.ComponentBirths!=null)
				foreach (var pair in sample.ComponentBirths) (live.ComponentBirths??=new())[pair.Key]=pair.Value;
			foreach (var c in previous.Values) {
				if (!payload.Detailed && !CastActorSnapshot.OutlineType(c.TypeName)) continue;
				live.ComponentBirths?.Remove(c.Id);
				Scripts.Release(c); RemoveComponent(c); live.CompleteComponents.Remove(c.Id); live.PartialComponents.Remove(c.Id);
				owner.DeferredCallbacks.Remove(c.PersistentId); owner.RestoredTokens.Remove(c.PersistentId);
			}
			if (payload.Detailed) live.SampledComponents = sample.SampledComponents;
			else {
				live.SampledComponents.RemoveWhere(id => !live.Components.Any(c => c.Id == id));
				live.SampledComponents.UnionWith(sample.SampledComponents);
			}
		}
		var children = live.Children.OfType<CastAttachment>().ToDictionary(n => n.Id);
		foreach (var child in sample.Children.OfType<CastAttachment>()) {
			if (!children.Remove(child.Id,out var current)) {
				if (!geometry) continue;
				current = Get(child.Id) as CastAttachment;
				if (current == null) current = Register(new CastAttachment { Id = child.Id, PersistentId = child.PersistentId });
				live.AddChild(current);
			}
			if (current.PersistentId != child.PersistentId) throw new InvalidDataException("cast attachment generation");
			RefreshNode(current,child,owner,payload,geometry,detail,detached);
		}
		if (geometry) foreach (var removed in children.Values) detached.Add((removed,live));
	}

	private void UnloadSample(CastSampleNode node)
	{
		// A predicted projectile can hang from a remote host through Verlet. Its own birth and death still own its lifetime.
		DetachBirths(node);
		Unload(node);
		static void DetachBirths(CastSampleNode sampled) {
			for (int i = sampled.Children.Count-1; i >= 0; i--) {
				var child = sampled.Children[i];
				if (child is CastAttachment owned) DetachBirths(owned);
				else { sampled.Children.RemoveAt(i); child.Parent = null; }
			}
		}
	}

	internal static void RequireActorGeometry(CastActor actor, Vector2 from, Vector2 to, bool hostCandidate)
	{
		if (actor.ProjectilePartsReady && !actor.PendingCollisionStatus) return;
		static bool Crosses(Rectangle box,Vector2 start,Vector2 end) => !box.IsEmpty &&
			(box.Contains(start.ToPoint()) || TileRay.SegmentBox(start,end,box)>=0);
		if (hostCandidate && !actor.NativeNpc) {
			var body=actor.Bounds;
			if (!actor.PlayerActor) body.Inflate((int)(2*NoitaScale.Px),(int)(2*NoitaScale.Px));
			if (Crosses(body,from,to)) throw MissingCollider(actor);
		}
		if (actor.ProjectilePartsReady || !actor.Collider.HasParts) return;
		var parts=actor.ProvisionalParts;
		parts.Offset((int)MathF.Round((actor.X-actor.ProvisionalCentre.X)*NoitaScale.Px),(int)MathF.Round((actor.Y-actor.ProvisionalCentre.Y)*NoitaScale.Px));
		if (Crosses(parts,from,to)) throw MissingCollider(actor);
	}
	internal static void RequireActorAreaGeometry(CastActor actor, Vector2 minNoita, Vector2 maxNoita, bool hostCandidate)
	{
		if (actor.ProjectilePartsReady && !actor.PendingCollisionStatus) return;
		Vector2 minWorld = minNoita * NoitaScale.Px, maxWorld = maxNoita * NoitaScale.Px;
		static bool Overlaps(Rectangle box, Vector2 min, Vector2 max) => !box.IsEmpty &&
			box.Left <= max.X && box.Top <= max.Y && box.Right >= min.X && box.Bottom >= min.Y;
		if (hostCandidate && !actor.NativeNpc) {
			var body = actor.Bounds;
			body.Inflate(1, 1);
			if (Overlaps(body, minWorld, maxWorld)) throw MissingCollider(actor);
		}
		if (actor.ProjectilePartsReady || !actor.Collider.HasParts) return;
		var parts = actor.ProvisionalParts;
		parts.Offset((int)MathF.Round((actor.X - actor.ProvisionalCentre.X) * NoitaScale.Px),
			(int)MathF.Round((actor.Y - actor.ProvisionalCentre.Y) * NoitaScale.Px));
		if (Overlaps(parts, minWorld, maxWorld)) throw MissingCollider(actor);
	}
	internal static InvalidOperationException MissingCollider(CastActor actor) => new($"actor {actor.Id} is awaiting its collider layout");

	internal sealed class UnavailableActorRead(string reason) : InvalidOperationException(reason)
	{
		internal CastEventKey? LaunchedProjectile;
	}

	internal static UnavailableActorRead MissingActorRead(Exception error)
	{
		for (; error != null; error = error.InnerException)
			if (error is UnavailableActorRead missing) return missing;
		return null;
	}
	private static Exception ActorRead(CastActor actor, string query)
	{
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_actor_read_wait", new { id=actor.Id, generation=actor.PersistentId,
			query, key=CastEvents.Current, frame=actor.World.Frame, outlineAt=actor.Timeline.GeometryFrame, detailAt=actor.Timeline.DetailFrame,
			received=Main.GameUpdateCount, actor.FirstOutlineReceived, actor.FirstDetailReceived, actor.GeometryReady, actor.Detailed,
			pendingStatus=actor.WaitingStatus.Count, stack=new System.Diagnostics.StackTrace(1,false).ToString() });
		return new UnavailableActorRead($"actor {actor.Id} is awaiting {query}");
	}

	internal void RequireActorState(NoitaEntity target, string query)
	{
		if (target is CastSampleNode && target.Root is CastActor actor && (!actor.Detailed || actor.WaitingStatus.Count!=0))
			throw ActorRead(actor, query);
	}
	internal static bool ReadyForEffect(NoitaEntity target, string query)
	{
		if (target is not CastSampleNode || target.Root is not CastActor actor || actor.GeometryReady && actor.WaitingStatus.Count==0) return true;
		var missing=ActorRead(actor,query);
		if (CastEvents.Current is not { } key) throw missing;
		OwnerCastReconciliation.Suspend(key,missing);
		return false;
	}
	internal override void ValidateHandle(NoitaEntity entity, NoitaComponent component = null, string query = null)
	{
		if (!CastEvents.Current.HasValue || entity is not CastSampleNode || entity.Root is not CastActor actor) return;
		if (component!=null && DirectKey(component,out _)) return;
		string type = component?.TypeName;
		if (type == "DamageModelComponent" && (query is null or "hp" or "max_hp")) NativeDamage.RequireSettledHealth(actor);
		if (actor.GeometryReady && actor.WaitingStatus.Count==0) {
			if (component == null && query != null && (CastActorSnapshot.OutlineType(query) || query is "@node" or "@shoot")) return;
			if (component != null && (CastActorSnapshot.NoticeComponent(component) || query=="@header" ||
				query!=null && (CastActorSnapshot.CombatField(type,query) || type=="DamageModelComponent" &&
					(query is "hp" or "max_hp" || query.StartsWith("damage_multipliers.",StringComparison.Ordinal))))) return;
		}
		RequireActorState(entity,type==null ? query??"component list" : $"{type}.{query??"state"}");
	}

	internal void PoseActor(long frame, int id, Guid generation, CastActorPose pose)
	{
		if (Get(id) is not CastActor actor || actor.PersistentId != generation) {
			if (_departures.TryGetValue((id,generation),out long left) && frame <= left) return;
			var pending = Pending(id,generation);
			if (pose.Combat != null && frame >= pending.CombatAt) { pending.CombatAt = frame; pending.Combat = pose.Combat; }
			if (frame >= pending.PoseAt) { pending.PoseAt = frame; pending.Pose = pose; }
			return;
		}
		actor.SampleCombat(frame,pose.Combat,true);
		if (!actor.Timeline.Pose(frame,true)) return;
		float x = actor.X, y = actor.Y;
		pose.Apply(actor);
		TranslateAttachments(actor,actor.X-x,actor.Y-y);
	}

	internal void RemoveActor(long frame, int id, Guid generation)
	{
		var handle = (id,generation);
		if (_departures.TryGetValue(handle, out long old) && old > frame) return;
		var actor = Get(id) as CastActor;
		if (actor?.PersistentId == generation && Math.Max(actor.LastSample,actor.Timeline.GeometryFrame) > frame) return;
		_departures[handle] = frame;
		_earlyActors.Remove(handle);
		if (actor == null || actor.PersistentId != generation) return;
		Actors.Remove(actor);
		UnloadSample(actor);
		Bodies.BindOwner(id);
	}

	internal override void ValidateScriptState(NoitaComponent component)
	{
		if (DirectKey(component,out _)) return;
		if (component.Entity is CastSampleNode && component.Entity.Root is CastActor actor &&
			(!actor.GeometryReady || actor.WaitingStatus.Count!=0 || actor.DeferredCallbacks.Contains(component.PersistentId) ||
			!actor.RestoredTokens.TryGetValue(component.PersistentId,out var actual) ||
			actor.ScriptTokens.GetValueOrDefault(component.PersistentId) != actual))
			throw ActorRead(actor,$"LuaComponent {component.Id} callback VM");
	}
}
