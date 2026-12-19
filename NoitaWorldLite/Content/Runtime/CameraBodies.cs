using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Content.World;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;
using Pool = NoitaWorld.Core.Entities.CameraBoundPool;

namespace NoitaWorld.Content.Runtime;

/// <summary>CameraBound's rigid-entity file pool. Retained entities continue through NoitaPersistence.</summary>
internal static class CameraBodies
{
	private static readonly Pool Pending = new();
	private static readonly Dictionary<int,NoitaComponent> Registered = new();
	private static readonly Dictionary<string,List<NoitaComponent>> Population = new(StringComparer.Ordinal);
	private static readonly Dictionary<string,(float RadiusSquared,int MaxCount)> Files = new(StringComparer.Ordinal);
	internal readonly record struct LoadTransform(float StartX, float StartY, float X, float Y, float Rotation, float ScaleX, float ScaleY);
	private static TWorld _world;
	private static int _scanned;
	private static bool _restoring;
	private static bool _rebuild;
	private static bool _scopeNoted;
	internal static int PendingCount => Pending.Count;

	internal static void ResetRuntime()
	{
		Pending.Clear(); Registered.Clear(); Population.Clear(); Files.Clear(); _world?.BodyLoadTransforms.Clear(); _world=null; _scanned=0; _restoring=false; _rebuild=true;
	}
	private static void Own(TWorld world)
	{
		if (_world==world) return;
		ResetRuntime(); _world=world;
	}
	private static bool Rigid(NoitaEntity entity) => entity.Parent==null && entity.Components.Any(c=>
		c.TypeName is "PhysicsBodyComponent" or "PhysicsBody2Component" or "PhysicsAIComponent");

	internal static void Added(NoitaComponent component)
	{
		if (component.World is not TWorld world) return;
		if (!Rigid(component.Entity)) {
			if (!_scopeNoted) {
				_scopeNoted=true;
				NoitaWorldMod.Instance?.Logger.Warn("CameraBound [rigid_scope]: file pooling covers rigid roots; other owners retain their existing host lifetime.");
			}
			return;
		}
		Own(world);
		if (!Registered.TryAdd(component.Id,component)) return;
		string file=component.Entity.FilePath;
		if (!Population.TryGetValue(file,out var live)) Population.Add(file,live=new());
		live.Add(component);
		int max=component.I("max_count",30);
		if (live.Count<2) Cache(component);
		if (_restoring || max<0 || live.Count<=max) return;
		var views=Views(world).ToArray();
		if (views.Length==0) return;
		float Distance(NoitaComponent c) {var(x,y)=PopulationPosition(c.Entity);return views.Min(v=>DistanceSquared(x,y,v));}
		// The native pass keeps the nearest population and removes the remaining tail.
		var ordered=live.ToArray();
		Pool.SortPopulation(ordered,Distance);
		live.Clear(); live.AddRange(ordered);
		foreach (var excess in ordered.Skip(max)) {
			if (EntityCarry.Owns(excess.Entity) || NaturalPropState.IsWorldOwned(excess.Entity)) continue;
			if (component.B("freeze_on_max_count_kill",true)) Freeze(excess.Entity,component,PopulationPosition(excess.Entity));
			Remove(excess.Entity);
		}
	}
	internal static void CacheLoadTransform(NoitaEntity entity)
	{
		if (!entity.Alive || entity.First("PhysicsBodyComponent") == null || entity.World is not SpellWorld world) return;
		float x=entity.X,y=entity.Y;
		// The native pass subtracts each enabled Body1's first image pivot before Lua runs the item's initialization. The
		// Box2D step still uses the original load request.
		foreach (var body in entity.Components.OfType<PhysicsBodyBehaviour>()) {
			if (!body.Enabled || body.TypeName!="PhysicsBodyComponent" || body.Driven || !body.B("update_entity_transform",true)) continue;
			var image=entity.Components.OfType<PhysicsImageShapeBehaviour>().FirstOrDefault(c=>c.I("body_id")==body.I("uid"));
			if (image==null || NoitaWorld.Content.NoitaRuntime.Image(image.S("image_file")) is not { } bitmap) continue;
			var pivot=PhysicsBodyBehaviour.Pivot(image,bitmap.Width,bitmap.Height,false);
			x-=pivot.X;y-=pivot.Y;
		}
		if (x == entity.X && y == entity.Y) return;
		world.BodyLoadTransforms[entity.Id] = new(entity.X, entity.Y, x, y, entity.Rotation, entity.ScaleX, entity.ScaleY);
	}
	internal static void PublishedPosition(NoitaEntity entity)
	{
		if (entity.World is SpellWorld world) world.BodyLoadTransforms.Remove(entity.Id);
	}
	internal static void PositionBody1ForBuild(NoitaEntity entity, float x, float y)
	{
		// Building the native body from a Lua handle leaves the cached Lua pose readable until publication.
		if (TryLoadedTransform(entity, out var loaded))
			((SpellWorld)entity.World).BodyLoadTransforms[entity.Id] = loaded with { StartX = x, StartY = y };
		entity.X = x;
		entity.Y = y;
	}

	internal static void ValidateTransfer(NoitaEntity entity)
	{
		if (TryLoadedTransform(entity, out _)) throw new System.IO.InvalidDataException("CameraBoundComponent: wait for the initial body pose to be published");
	}
	internal static void RestoreTransfer(NoitaComponent component)
	{
		bool restoring = _restoring;
		try { _restoring = true; Added(component); }
		finally { _restoring = restoring; }
	}
	private static (float x,float y) PopulationPosition(NoitaEntity entity)
	{
		if (TryLoadedTransform(entity, out var loaded)) return (loaded.X, loaded.Y);
		return (entity.X,entity.Y);
	}
	internal static (float X, float Y, float Rotation, float ScaleX, float ScaleY)? LuaTransform(NoitaEntity entity) =>
		TryLoadedTransform(entity, out var t) ? (t.X, t.Y, t.Rotation, t.ScaleX, t.ScaleY) : null;

	internal static bool SetLuaTransform(NoitaEntity entity, float x, float? y, float? rotation, float? scaleX, float? scaleY)
	{
		if (!TryLoadedTransform(entity, out var t)) return false;
		// The native pass updates the entity cache. The native body retains the pose established.
		((SpellWorld)entity.World).BodyLoadTransforms[entity.Id] = t with { X = x, Y = y ?? t.Y, Rotation = rotation ?? t.Rotation,
			ScaleX = scaleX ?? t.ScaleX, ScaleY = scaleY ?? t.ScaleY };
		return true;
	}

	private static bool TryLoadedTransform(NoitaEntity entity, out LoadTransform loaded)
	{
		if (entity.World is not SpellWorld world || world.BodyLoadTransforms.Count == 0 || !world.BodyLoadTransforms.TryGetValue(entity.Id, out loaded)) {
			loaded = default;
			return false;
		}
		if (entity.X == loaded.StartX && entity.Y == loaded.StartY) return true;
		world.BodyLoadTransforms.Remove(entity.Id);
		return false;
	}
	private static void Cache(NoitaComponent component)
	{
		float radius=component.F("distance",500)-component.F("distance_border",20);
		Files[component.Entity.FilePath]=(radius*radius,component.I("max_count",30));
	}
	internal static void Load(TWorld world,string file,float x,float y)
	{
		if (!Core.Multiplayer.Authority.Write() || !LiteRuntimePolicy.AllowsEntity(file)) return;
		Own(world);file=Core.Data.WakArchive.Normalize(file.Trim());
		Guid identity = NoitaSpawnReplay.NextIdentity(file, x, y);
		if (!Files.ContainsKey(file)) {
			var stored=NoitaSpawns.Calls.FirstOrDefault(c=>!c.Done && c.Camera!=null && NoitaSpawns.Name(c.Function)==file);
			if (stored.Camera!=null) Files[file]=(stored.Camera.GetFloat("radiusSquared"),stored.Camera.GetInt("maxCount"));
		}
		// The native pass loads an uncached file once. A known CameraBound file goes directly into the pool even when the
		// requested position is on screen.
		if (Files.TryGetValue(file,out var settings)) Queue(new(file,x,y,settings.RadiusSquared,settings.MaxCount), identity);
		else NoitaSpawnReplay.LoadWorldThing(file,x,y,identity:identity);
	}
	internal static void Removed(NoitaComponent component)
	{
		if (component.World != _world || !Registered.Remove(component.Id)) return;
		if (!Population.TryGetValue(component.Entity.FilePath,out var list)) return;
		int index=list.IndexOf(component);
		if (index>=0) { list[index]=list[^1]; list.RemoveAt(list.Count-1); }
	}
	private static IEnumerable<Pool.View> Views(TWorld world)
	{
		if (Main.netMode!=NetmodeID.Server) {
			var (x,y,w,h)=world.CameraBounds();
			if (w>0 && h>0) yield return new(x+w*.5f,y+h*.5f,w,h);
			yield break;
		}
		foreach (var peer in Multiplayer.NetworkSession.Peers.Values) {
			Player player=Main.player[peer.Guard.Sender];
			if (!player.active || player.dead || peer.ViewWidth<=0 || peer.ViewHeight<=0) continue;
			yield return new(player.Center.X/NoitaScale.Px,player.Center.Y/NoitaScale.Px,
				peer.ViewWidth/NoitaScale.Px,peer.ViewHeight/NoitaScale.Px);
		}
	}
	private static float DistanceSquared(float x,float y,Pool.View view)
	{
		float dx=x-view.X,dy=y-view.Y;return dx*dx+dy*dy;
	}
	private static Pool.Bounds Loaded => new(0,0,Main.maxTilesX*WorldScale.NoitaPixelsPerTile,Main.maxTilesY*WorldScale.NoitaPixelsPerTile);
	private static int Count(string file) => Population.TryGetValue(file,out var list) ? list.Count(c=>c.Entity.Alive) : 0;
	private static bool Outside(Pool.Entry entry,Pool.View view)
	{
		float edge=MathF.Max(view.Width*.6f,view.Height*.6f);
		return DistanceSquared(entry.X,entry.Y,view)>edge*edge;
	}

	internal static void Update(TWorld world)
	{
		Own(world);
		if (_rebuild) {
			foreach (var entity in world.Entities.ToArray()) if (entity.Alive && Rigid(entity))
				foreach (var c in entity.Components.OfType<CameraBoundBehaviour>()) if (c.LifecycleAdded && Registered.TryAdd(c.Id,c)) {
					if (!Population.TryGetValue(entity.FilePath,out var list)) Population.Add(entity.FilePath,list=new());
					list.Add(c);
					if (list.Count<2) Cache(c);
				}
			_rebuild=false;
		}
		foreach (var c in Registered.Values.ToArray()) if (!c.Entity.Alive || !c.Entity.Components.Contains(c)) Removed(c);
		if (_scanned>NoitaSpawns.Calls.Count) { Pending.Clear(); _scanned=0; }
		if (Registered.Count==0 && Pending.Count==0 && _scanned==NoitaSpawns.Calls.Count) return;
		var views=Views(world).ToArray();
		if (views.Length==0) return;
		var added=new List<Pool.Entry>();
		for (;_scanned<NoitaSpawns.Calls.Count;_scanned++) {
			var call=NoitaSpawns.Calls[_scanned];
			if (call.Done || call.Camera==null) continue;
			var tag=call.Camera;
			added.Add(new(NoitaSpawns.Name(call.Function),tag.GetFloat("x"),tag.GetFloat("y"),
				tag.GetFloat("radiusSquared"),tag.GetInt("maxCount"),_scanned));
		}
		foreach (var entry in added.OrderBy(e=>NoitaSpawns.Calls[e.Token].Camera.ContainsKey("ordinal") ?
			NoitaSpawns.Calls[e.Token].Camera.GetInt("ordinal") : int.MaxValue)) {
			Pending.Import(entry);Files.TryAdd(entry.File,(entry.RadiusSquared,entry.MaxCount));
		}
		Pending.RemoveWhere(e=>e.Token>=NoitaSpawns.Calls.Count || NoitaSpawns.Calls[e.Token].Done || NoitaSpawns.Calls[e.Token].Camera==null);
		foreach (var view in views) Pending.Restore(view,Loaded,Count,Spawn,
			e=>NoitaSpawnReplay.CanLoadWorldThing(e.File,e.X,e.Y) &&
				views.All(v=>Outside(e,v)));
		int ordinal=0;
		foreach (var entry in Pending.Entries) NoitaSpawns.Calls[entry.Token].Camera["ordinal"]=ordinal++;
		foreach (var c in Registered.Values.ToArray()) {
			var e=c.Entity;
			if (!e.Alive || !c.Enabled || !c.B("enabled",true) || e.Parent!=null || EntityCarry.Owns(e) || NaturalPropState.IsWorldOwned(e)) continue;
			// These NPCs have their own authoritative distance and visibility timers.
			if (e is NpcProxy { SpawnOrigin: NpcSpawnOrigin.BossEncounter } or
				NpcProxy { SpawnOrigin: NpcSpawnOrigin.Natural, Host: global::NoitaWorld.Content.Creatures.PhysicsCreature }) continue;
			var position=PopulationPosition(e);
			var removal=views.Select(v=>Pool.Check(position.x,position.y,v,Loaded,c.F("distance",500),c.B("freeze_on_distance_kill",true))).ToArray();
			if (removal.Contains(Pool.Removal.Keep)) continue;
			if (removal.Contains(Pool.Removal.Freeze)) Freeze(e,c,position);
			Remove(e);
		}
	}
	private static void Spawn(Pool.Entry entry)
	{
		var call=NoitaSpawns.Calls[entry.Token];
		NoitaSpawns.Calls[entry.Token]=call with {Done=true,Camera=null};
		bool placing=WorldLoot.Placing; _restoring=true; WorldLoot.Placing=true;
		try {
			_world.Random.WorldSeed=NoitaWorldGen.Seed;
			NoitaSpawnReplay.LoadWorldThing(entry.File,entry.X,entry.Y,identity:call.Identity);
		}
		finally { WorldLoot.Placing=placing; _restoring=false; }
	}
	private static void Freeze(NoitaEntity entity,NoitaComponent settings,(float x,float y)? position=null)
	{
		if (entity is NpcProxy npc && npc.SpawnOrigin != NpcSpawnOrigin.WorldPersistent) return;
		var(x,y)=position ?? (entity.X,entity.Y);
		if (!Pool.TryFreeze(entity.FilePath,x,y,settings.F("distance",500),settings.F("distance_border",20),settings.I("max_count",30),out var entry)) return;
		Queue(entry, entity.PersistentId);
	}
	private static void Queue(Pool.Entry entry, Guid identity)
	{
		NoitaSpawns.AddStash(entry.File,(int)entry.X,(int)entry.Y,camera:new TagCompound {
			["x"]=entry.X,["y"]=entry.Y,["radiusSquared"]=entry.RadiusSquared,["maxCount"]=entry.MaxCount,
		}, identity: identity);
	}
	private static void Remove(NoitaEntity entity)
	{
		var(x,y)=PopulationPosition(entity);entity.X=x;entity.Y=y;
		if (entity is NpcProxy transient && transient.SpawnOrigin is NpcSpawnOrigin.Natural or NpcSpawnOrigin.BossEncounter or NpcSpawnOrigin.ScriptSummon) {
			_world.RetireNpcProxy(transient);
			return;
		}
		if (entity is NpcProxy proxy && proxy.Npc.active) {
			proxy.Retired=true; proxy.Npc.active=false;
			if (Main.netMode==NetmodeID.Server) NetMessage.SendData(MessageID.SyncNPC,number:proxy.Npc.whoAmI);
		}
		_world.Kill(entity);
	}
	internal static void ClearForTests()
	{
		for (int i=0;i<NoitaSpawns.Calls.Count;i++) if (NoitaSpawns.Calls[i].Camera!=null)
			NoitaSpawns.Calls[i]=NoitaSpawns.Calls[i] with {Done=true,Camera=null};
		ResetRuntime();
	}
}

internal sealed class CameraBoundBehaviour() : NoitaComponent("CameraBoundComponent"), IEntityTransferState
{
	public Dictionary<string, object> CaptureTransferState() { CameraBodies.ValidateTransfer(Entity); return new(); }
	public void RestoreTransferState(Dictionary<string, object> state, EntityTransferSnapshot.RestoreContext context) { if (LifecycleAdded) CameraBodies.RestoreTransfer(this); }
	// The native pass runs at file load even for the stock disabled wand ghost.
	protected override bool InitializeWhileDisabled => true;
	public override void OnAdded() => CameraBodies.Added(this);
	public override void OnEntityDeath() => CameraBodies.Removed(this);
	public override void OnUnloaded() => CameraBodies.Removed(this);
}
