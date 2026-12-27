using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// The entity/component registry Lua scripts talk to. The host (Terraria side, or a test world) subclasses it to
/// provide spawning, damage, flags and spatial queries backed by the real game.
/// </summary>
public partial class EntityWorld
{
	private readonly Dictionary<int, NoitaEntity> _entities = new();
	private readonly Dictionary<int, NoitaComponent> _components = new();
	private readonly Dictionary<string, TagVector> _tagged = new(StringComparer.Ordinal);
	internal List<NoitaComponent> Hitboxes { get; } = new();
	internal uint HitboxVersion;
	public uint TagVersion { get; protected set; }
	internal void NotifyTagChanged() => TagVersion++;
	internal void NotifyHitboxDirtied(NoitaEntity entity) => OnHitboxDirtied(entity);
	protected internal virtual void OnHitboxDirtied(NoitaEntity entity) { }
	protected internal virtual void OnHitboxesChanged() { }
	internal ComponentSlots ProjectileSlots { get; } = new();
	private int _nextEntityId = 1;
	private int _nextComponentId = 1;
	private readonly HashSet<int> _incomingComponents = new();
	private long _hitboxFrame = long.MinValue;
	private int _hitboxesThisFrame;

	private CastHandleHistory _castEntityIds, _castComponentIds;
	private int NextOrdinaryHandle(bool component, HashSet<int> incoming = null)
	{
		ref int next = ref (component ? ref _nextComponentId : ref _nextEntityId);
		var issued = component ? _castComponentIds : _castEntityIds;
		while (next > 0 && (issued?.Contains(next)==true || incoming?.Contains(next)==true || (component ? _components.ContainsKey(next) : _entities.ContainsKey(next)))) next++;
		if (next <= 0) throw new InvalidOperationException("entity registry handle range exhausted");
		return next++;
	}
	internal int IssueCastHandle(CastEventKey key, bool component, int? replay, out bool conflicted)
	{
		int candidate = replay ?? CastHandleHistory.Candidate(key);
		bool occupied = component ? _components.ContainsKey(candidate) : _entities.ContainsKey(candidate);
		if (!occupied && replay.HasValue) { conflicted=false; return candidate; }
		ref var history = ref (component ? ref _castComponentIds : ref _castEntityIds);
		history ??= new();
		// An ordinary handle below the sequencer has already been issued, including retired entities.
		int next = component ? _nextComponentId : _nextEntityId;
		bool takenBySequencer = !IsPrivateCast && candidate<next;
		bool fresh = !takenBySequencer && history.Claim(candidate);
		if (!occupied && !takenBySequencer && fresh) { conflicted=false; return candidate; }
		conflicted=true;
		return NextOrdinaryHandle(component);
	}
	// Only authored births take this hook. WorldState, character proxies, restored graphs and received samples register normally.
	internal virtual void PrepareAuthoredEntity(NoitaEntity entity) { }
	internal virtual void FinishScriptBirth(NoitaEntity entity) { }
	internal T RegisterAuthored<T>(T entity) where T:NoitaEntity
	{
		PrepareAuthoredEntity(entity);
		return Register(entity);
	}
	internal NoitaComponent AddAuthoredComponent(NoitaEntity entity,NoitaComponent component) => AddPreparedComponent(entity,component,authored:true);
	internal NoitaComponent AddAuthoredBatchMember(NoitaEntity entity, NoitaComponent component, ref List<NoitaComponent> writableList, bool authoredOwner)
	{
		CheckRegistry(component.Entity?.World);
		if (authoredOwner) {
			var selected = PrepareLiveComponent(entity, component);
			if (selected != component) return selected;
		}
		writableList = entity.EnsureWritableComponents(writableList, 1);
		writableList.Add(component);
		return RegisterComponent(entity, component);
	}
	internal virtual bool AuthoredOwner(NoitaEntity entity) => false;
	internal virtual NoitaComponent PrepareLiveComponent(NoitaEntity entity,NoitaComponent component) => component;
	internal virtual void ObserveHandle(NoitaEntity entity,NoitaComponent component=null) { }

	public long FrameCounter { get; set; }
	public virtual long Frame => FrameCounter;
	internal virtual long ScriptFrame => Frame;
	internal virtual void BeginLuaRandom() { }
	internal virtual void EndLuaRandom() { }
	internal readonly struct LuaRandomScope : IDisposable
	{
		private readonly EntityWorld _world;
		internal LuaRandomScope(EntityWorld world) { _world = world; world.BeginLuaRandom(); }
		public void Dispose() => _world.EndLuaRandom();
	}
	internal LuaRandomScope UseLuaRandom() => new(this);
	internal virtual object ScriptClockField(NoitaComponent c,string field,object value,bool write) => value;
	internal virtual void SetScriptVector(NoitaComponent component, string field, Vec2 value) => component.Set(field, value);
	internal virtual void BindInventoryClock(NoitaComponent c) { }

	public virtual DateTime LocalCalendar => DateTime.Now;

	/// <summary>The entity / component whose script is currently running (GetUpdatedEntityID / GetUpdatedComponentID).</summary>
	public NoitaEntity UpdatedEntity { get; set; }
	public NoitaComponent UpdatedComponent { get; set; }

	public Dictionary<string, string> Globals { get; } = new(StringComparer.Ordinal);
	public HashSet<string> RunFlags { get; } = new(StringComparer.Ordinal);
	public virtual string ReadGlobal(string name) => Globals.GetValueOrDefault(name);
	public virtual void WriteGlobal(string name, string value)
	{
		if (value == null) Globals.Remove(name);
		else Globals[name] = value;
	}
	public virtual bool HasRunFlag(string name) => RunFlags.Contains(name);
	public virtual void WriteRunFlag(string name, bool present)
	{
		if (present) RunFlags.Add(name);
		else RunFlags.Remove(name);
	}
	public virtual string ReadRawStat(string name) => Stats.GetValueOrDefault(name, "0");
	public virtual int NewGamePlusCount { get; set; }
	/// <summary>A host can select a fixed combat RNG variant without changing the saved run or network epoch.</summary>
	public virtual int RandomNewGamePlusCount => NewGamePlusCount;

	public NoitaRandom Random { get; }

	public EntityWorld() : this(privateCast: false) { }

	// Set at construction. A prediction world owns its entities, Lua state and random stream for its whole lifetime.
	internal EntityWorld(bool privateCast)
	{
		IsPrivateCast = privateCast;
		// Actor snapshots keep their authoritative numeric handles, including handles stored inside Lua.
		// New local objects use a different positive range and preserve relative registration order.
		if (privateCast) _nextEntityId = _nextComponentId = 1 << 30;
		Random = new NoitaRandom(() => RandomNewGamePlusCount);
	}

	internal bool IsPrivateCast { get; }

	internal void CheckRegistry(EntityWorld other)
	{
		if (other != null && other != this && (IsPrivateCast || other.IsPrivateCast))
			throw new InvalidOperationException("cast prediction cannot borrow a live entity or component");
	}

	public IEnumerable<NoitaEntity> Entities => _entities.Values;

	public T Register<T>(T entity) where T : NoitaEntity
	{
		CheckRegistry(entity.World);
		_incomingComponents.Clear();
		var comps = entity.Components;
		int compCount = comps.Count;
		for (int i = 0; i < compCount; i++) {
			NoitaComponent component = comps[i];
			CheckRegistry(component.Entity?.World);
			if (component.Id == 0) continue;
			CheckExplicitComponent(entity, component);
			if (!_incomingComponents.Add(component.Id)) throw new InvalidOperationException("duplicate component registration in entity");
		}
		if (entity.Id == 0)
			entity.Id = NextOrdinaryHandle(false);
		else if (_entities.TryGetValue(entity.Id, out var existing) && existing != entity)
			throw new InvalidOperationException("cast actor registration already belongs to another entity");
		RememberImportedHandle(entity.Id, false);
		// Allocate the entire XML row before callbacks. A received or restored component may name an ID
		// that an earlier anonymous component would otherwise take before the named one is registered.
		HashSet<int> incoming = _incomingComponents.Count > 0 ? _incomingComponents : null;
		for (int i = 0; i < compCount; i++) {
			NoitaComponent component = comps[i];
			if (component.Id == 0) component.Id = NextOrdinaryHandle(true, incoming);
		}
		if (incoming != null) _incomingComponents.Clear();
		entity.World = this;
		if (entity.HasPrevPose || entity.PreLuaOriginFrame != -1)
			entity.ResetPrevPose();
		entity.CommonTagMask = 0u;
		entity.CommonTagMaskSynced = false;
		_entities[entity.Id] = entity;
		entity.RegisteredInWorld = true;
		TagVersion++;
		foreach (string tag in entity.Tags)
			AddTagRegistered(entity, tag);
		entity.CommonTagMaskSynced = true;
		if (compCount > 0)
			entity.MarkRegisterComponentStateDirty();
		for (int i = 0; i < compCount; i++)
			RegisterComponent(entity, comps[i]);
		OnRegistered(entity);
		return entity;
	}

	private void AddTagRegistered(NoitaEntity entity, string tag)
	{
		if (tag == null) return;
		uint bit = NoitaEntity.CommonTagBit(tag);
		if (bit != 0u) entity.CommonTagMask |= bit;
		if (!_tagged.TryGetValue(tag, out var vector)) _tagged.Add(tag, vector = new TagVector());
		if (vector.Add(entity)) TagVersion++;
	}

	internal void ChangeTag(NoitaEntity entity, string tag, bool added)
	{
		if (tag == null || !_entities.TryGetValue(entity.Id, out var current) || current != entity) return;
		uint bit = NoitaEntity.CommonTagBit(tag);
		if (added) {
			if (bit != 0u) entity.CommonTagMask |= bit;
			if (!_tagged.TryGetValue(tag, out var vector)) _tagged.Add(tag, vector = new TagVector());
			if (vector.Add(entity)) TagVersion++;
		}
		else {
			if (bit != 0u) entity.CommonTagMask &= ~bit;
			RemoveTag(entity, tag);
		}
	}

	private void UnregisterEntity(NoitaEntity entity)
	{
		if (!_entities.TryGetValue(entity.Id, out var current) || current != entity) return;
		_entities.Remove(entity.Id);
		entity.RegisteredInWorld = false;
		entity.CommonTagMaskSynced = false;
		TagVersion++;
		foreach (string tag in entity.Tags)
			if (tag != null) RemoveTag(entity, tag);
	}

	private void RemoveTag(NoitaEntity entity, string tag)
	{
		if (_tagged.TryGetValue(tag, out var vector) && vector.Remove(entity)) {
			TagVersion++;
			if (vector.Members.Count == 0)
				_tagged.Remove(tag);
		}
	}

	private sealed class TagVector
	{
		private readonly Dictionary<NoitaEntity, int> _indices = new(ReferenceEqualityComparer.Instance);
		public List<NoitaEntity> Members { get; } = new();

		public bool Add(NoitaEntity entity)
		{
			if (!_indices.TryAdd(entity, Members.Count)) return false;
			Members.Add(entity);
			return true;
		}

		public bool Remove(NoitaEntity entity)
		{
			if (!_indices.Remove(entity, out int index)) return false;
			// The native tag vector queried fills a removed slot with its tail.
			int last = Members.Count - 1;
			if (index != last) {
				NoitaEntity tail = Members[last];
				Members[index] = tail;
				_indices[tail] = index;
			}
			Members.RemoveAt(last);
			return true;
		}
	}

	protected virtual void OnRegistered(NoitaEntity entity)
	{
	}

	private void RememberImportedHandle(int id, bool component)
	{
		if (id < CastHandleHistory.First || id >= CastHandleHistory.First + CastHandleHistory.Count) return;
		ref var history = ref (component ? ref _castComponentIds : ref _castEntityIds);
		(history ??= new()).Claim(id);
	}

	private void CheckExplicitComponent(NoitaEntity entity, NoitaComponent component)
	{
		if (_components.TryGetValue(component.Id, out var existing) && (existing != component || existing.Entity != entity))
			throw new InvalidOperationException("cast component registration already belongs to another component");
	}

	public NoitaComponent AddComponent(NoitaEntity entity, NoitaComponent component) => AddPreparedComponent(entity,component,authored:false);
	private NoitaComponent AddPreparedComponent(NoitaEntity entity, NoitaComponent component, bool authored)
	{
		CheckRegistry(entity.World);
		CheckRegistry(component.Entity?.World);
		if (component.Id != 0 && _components.TryGetValue(component.Id, out var registered) && registered == component) {
			// A same-world move retains the live registration and its native slot.
			if (component.Entity == entity) return component;
			bool hitboxMoved = component.TypeName == "HitboxComponent";
			if (hitboxMoved) {
				if (component.Entity.HitboxCount > 0) component.Entity.HitboxCount--;
				entity.HitboxCount++;
				HitboxVersion++;
			}
			component.Entity.Components.Remove(component);
			entity.Components.Add(component);
			component.Entity = entity;
			if (hitboxMoved) OnHitboxesChanged();
			return component;
		}
		if (component.Id == 0 && (authored || AuthoredOwner(entity))) {
			var selected=PrepareLiveComponent(entity,component);
			if (selected!=component) return selected;
		}
		if (component.Id != 0) CheckExplicitComponent(entity,component);
		entity.Components.Add(component);
		return RegisterComponent(entity, component);
	}

	private NoitaComponent RegisterComponent(NoitaEntity entity, NoitaComponent component)
	{
		component.Entity = entity;
		if (component.Id == 0)
			component.Id = NextOrdinaryHandle(true);
		RememberImportedHandle(component.Id, true);
		bool hitboxAdded = component.TypeName == "HitboxComponent" && !_components.ContainsKey(component.Id);
		if (hitboxAdded) {
			if (!HitboxRegistration.Has(component)) {
				if (_hitboxFrame != Frame) { _hitboxFrame=Frame; _hitboxesThisFrame=0; }
				HitboxRegistration.Remember(component, Frame, ++_hitboxesThisFrame, authoritative: !IsPrivateCast);
			}
			if (IsPrivateCast && Hitboxes.Count != 0 && HitboxOrder.Compare(Hitboxes[^1],component)>0) {
				int at = Hitboxes.BinarySearch(component, HitboxOrder);
				Hitboxes.Insert(at>=0 ? at : ~at, component);
			}
			else Hitboxes.Add(component);
			entity.HitboxCount++;
			HitboxVersion++;
		}
		if (component.TypeName == "ProjectileComponent") ProjectileSlots.Add(component);
		else if (!hitboxAdded && component.TypeName is "GenomeDataComponent" or "GameEffectComponent") {
			if (entity.HitboxCount > 0) {
				HitboxVersion++;
				NotifyHitboxDirtied(entity);
			}
			if (component.TypeName == "GameEffectComponent" && entity.Root is { HitboxCount: > 0 } root && root != entity && root.World is { } rw) {
				rw.HitboxVersion++;
				rw.NotifyHitboxDirtied(root);
			}
		}
		_components[component.Id] = component;
		component.IsRegisteredInWorld = true;
		if (hitboxAdded) OnHitboxesChanged();
		OnComponentRegistered(component);
		return component;
	}

	protected virtual void OnComponentRegistered(NoitaComponent component)
	{
	}
	private static readonly IComparer<NoitaComponent> HitboxOrder = Comparer<NoitaComponent>.Create(static (a, b) => HitboxRegistration.Compare(a,b,false));

	public void RemoveComponent(NoitaComponent component)
	{
		CheckRegistry(component.Entity?.World);
		if (!_components.TryGetValue(component.Id,out var registered) || registered!=component) return;
		component.Entity?.Components.Remove(component);
		_components.Remove(component.Id);
		component.IsRegisteredInWorld = false;
		OnComponentRemoved(component);
	}

	/// <summary>A registered component has left this world; its owner remains available to the host for resource cleanup.</summary>
	protected virtual void OnComponentRemoved(NoitaComponent component)
	{
		component.IsRegisteredInWorld = false;
		if (component.TypeName == "HitboxComponent") {
			Hitboxes.Remove(component);
			if (component.Entity is { HitboxCount: > 0 } owner) owner.HitboxCount--;
			HitboxVersion++;
			OnHitboxesChanged();
		}
		if (component.TypeName == "ProjectileComponent") ProjectileSlots.Remove(component);
		else if (component.TypeName is "GenomeDataComponent" or "GameEffectComponent") {
			if (component.Entity is { HitboxCount: > 0 } owner) {
				HitboxVersion++;
				NotifyHitboxDirtied(owner);
			}
			if (component.TypeName == "GameEffectComponent" && component.Entity?.Root is { HitboxCount: > 0 } root && root != component.Entity && root.World is { } rw) {
				rw.HitboxVersion++;
				rw.NotifyHitboxDirtied(root);
			}
		}
		if (component is AudioLoopComponent audio)
			audio.Removed();
	}

	internal bool IsRegistered(NoitaComponent component) =>
		component != null && component.IsRegisteredInWorld && component.Entity is { Alive: true } e && ReferenceEquals(e.World, this);

	internal virtual void ValidateHandle(NoitaEntity entity, NoitaComponent component = null, string query = null) { }
	internal NoitaEntity GetPose(int id)
	{
		if (id==0 || !_entities.TryGetValue(id,out var entity) || !entity.Alive) return null;
		if (IsPrivateCast && UpdatedComponent is LuaScriptComponent) ObserveHandle(entity);
		return entity;
	}
	internal virtual NoitaEntity LuaPoseTarget(int id) => GetPose(id);
	internal virtual NoitaEntity LuaTransformTarget(int id) => GetForQuery(id);
	// A registered handle proves identity. Lua APIs validate the fields they actually consume.
	public NoitaEntity Get(int id) => GetPose(id);
	internal NoitaEntity GetForQuery(int id,string type = null)
	{
		var entity = GetPose(id);
		if (entity != null && IsPrivateCast && UpdatedComponent is LuaScriptComponent) ValidateHandle(entity,query:type);
		return entity;
	}
	public NoitaComponent GetComponent(int id)
	{
		if (!_components.TryGetValue(id, out var component) || component.Entity is not { Alive: true } entity) return null;
		if (IsPrivateCast && UpdatedComponent is LuaScriptComponent) ObserveHandle(entity, component);
		return component;
	}
	internal NoitaComponent GetComponentForQuery(int id,string query = null)
	{
		var component = GetComponent(id);
		if (component != null && IsPrivateCast && UpdatedComponent is LuaScriptComponent)
			ValidateHandle(component.Entity,component,query);
		return component;
	}

	/// <summary>Called as an entity starts dying, before its death callbacks (tests: what killed it).</summary>
	public static Action<NoitaEntity> Killing;

	/// <summary>
	/// The death message: the entity died in Noita's sense, its damage model at zero hit points (or its kill_when_empty
	/// inventory drained), and each component hears it once (a LuaComponent runs script_death). EntityKill, a
	/// LifetimeComponent running out and a projectile ending send none (vanilla 2026-10-30), nor does a kill already under
	/// way.
	/// </summary>
	public virtual void SendDeath(NoitaEntity entity)
	{
		CheckRegistry(entity?.World);
		if (entity == null || !entity.Alive || entity.Dying || entity.DeathSent)
			return;
		entity.DeathSent = true;
		using (var components = entity.ReadComponents()) {
			foreach (var component in components) component.OnDeathMessage();
		}
		DropInventoryOnDeath(entity);
	}

	/// <summary>The native pass delivers Message_Shot to the sender and then each attached subtree in order.</summary>
	public void SendShot(NoitaEntity sender, NoitaEntity projectile)
	{
		if (Scripts == null || sender?.Alive != true || projectile?.Alive != true) return;
		List<NoitaComponent> receivers = null;
		GatherShotReceivers(sender, ref receivers);
		if (receivers == null) return;
		foreach (var component in receivers) {
			if (!IsRegistered(component)) continue;
			string file = component.S("script_shot");
			if (file.Length > 0) DeliverShot(component, file, projectile);
		}
	}

	internal virtual void DeliverShot(NoitaComponent component, string file, NoitaEntity projectile) =>
		Scripts.Call(component, file, "shot", projectile.Id);

	private static void GatherShotReceivers(NoitaEntity entity, ref List<NoitaComponent> found)
	{
		foreach (var component in entity.Components)
			if (component.TypeName == "LuaComponent" && component.S("script_shot").Length != 0)
				(found ??= new()).Add(component);
		if (entity.HasChildren)
			foreach (var child in entity.Children)
				GatherShotReceivers(child, ref found);
	}

	internal virtual string ResolveDeathScript(NoitaEntity entity, string file) => file;
	internal virtual void ValidateScriptState(NoitaComponent component) { }

	internal virtual void RequestLuaRemoval(NoitaEntity entity) => Kill(entity);

	/// <summary>Immediate recursive teardown. Death callbacks run once even if they request another removal.</summary>
	public void Kill(NoitaEntity entity) => Retire(entity, recursive: true);

	/// <summary>Unload one marked entity and detach its children. The entity manager retires marked children separately.</summary>
	protected void RetireMarkedEntity(NoitaEntity entity) => Retire(entity, recursive: false);

	private void Retire(NoitaEntity entity, bool recursive)
	{
		CheckRegistry(entity?.World);
		if (entity == null || !entity.Alive || entity.Dying)
			return;
		if (!IsPrivateCast) Killing?.Invoke(entity);
		entity.Dying = true;
		OnDying(entity);
		entity.Alive = false;
		if (entity.HasChildren) {
			if (recursive) {
				foreach (NoitaEntity child in entity.Children.ToArray())
					Kill(child);
			}
			else {
				foreach (NoitaEntity child in entity.Children)
					child.Parent = null;
				entity.Children.Clear();
			}
		}
		NoitaEntity formerParent = entity.Parent;
		NoitaEntity formerRoot = formerParent?.Root;
		if (formerParent is { HasChildren: true })
			formerParent.Children.Remove(entity);
		if (formerParent is { Alive: true, Dying: false })
			formerParent.NotifyHitboxDirty();
		if (formerRoot != null && formerRoot != formerParent && formerRoot is { Alive: true, Dying: false })
			formerRoot.NotifyHitboxDirty();
		UnregisterEntity(entity);
		using (var components = entity.ReadComponents()) {
			foreach (var component in components)
				if (_components.Remove(component.Id)) {
					component.IsRegisteredInWorld = false;
					OnComponentRemoved(component);
				}
		}
		OnKilled(entity);
	}

	/// <summary>
	/// Takes an entity and its children out of the world without killing them: no death callbacks, only
	/// <see cref="NoitaComponent.OnUnloaded"/> (the host stashes it, to load it again later).
	/// </summary>
	public void Unload(NoitaEntity entity)
	{
		CheckRegistry(entity?.World);
		if (entity == null || !entity.Alive || entity.Dying)
			return;
		using (var components = entity.ReadComponents()) {
			foreach (var component in components) component.OnUnloaded();
		}
		entity.Alive = false;
		if (entity.HasChildren)
			foreach (NoitaEntity child in entity.Children.ToArray())
				Unload(child);
		NoitaEntity formerParent = entity.Parent;
		NoitaEntity formerRoot = formerParent?.Root;
		if (formerParent is { HasChildren: true })
			formerParent.Children.Remove(entity);
		if (formerParent is { Alive: true, Dying: false })
			formerParent.NotifyHitboxDirty();
		if (formerRoot != null && formerRoot != formerParent && formerRoot is { Alive: true, Dying: false })
			formerRoot.NotifyHitboxDirty();
		UnregisterEntity(entity);
		using (var components = entity.ReadComponents()) {
			foreach (var component in components)
				if (_components.Remove(component.Id)) {
					component.IsRegisteredInWorld = false;
					OnComponentRemoved(component);
				}
		}
		OnKilled(entity);
	}

	/// <summary>Runs component death callbacks; the entity is still registered and readable.</summary>
	protected virtual void OnDying(NoitaEntity entity)
	{
		using var components = entity.ReadComponents();
		foreach (var component in components) component.OnEntityDeath();
	}

	protected virtual void OnKilled(NoitaEntity entity)
	{
	}

	public readonly struct TaggedEntityView : IReadOnlyCollection<NoitaEntity>
	{
		private readonly EntityWorld _world;
		private readonly string _tag;

		internal TaggedEntityView(EntityWorld world, string tag)
		{
			_world = world;
			_tag = tag;
		}

		public int Count
		{
			get {
				if (_world == null) return 0;
				int count = 0;
				if (_tag == null) {
					foreach (NoitaEntity entity in _world._entities.Values)
						if (entity.Alive && entity.Tags.Contains(null)) count++;
				}
				else if (_world._tagged.TryGetValue(_tag, out var vector)) {
					List<NoitaEntity> members = vector.Members;
					for (int i = 0; i < members.Count; i++)
						if (members[i].Alive) count++;
				}
				return count;
			}
		}

		public bool Any()
		{
			var e = GetEnumerator();
			return e.MoveNext();
		}

		public Enumerator GetEnumerator() => _world == null ? default : new(_world, _tag);
		IEnumerator<NoitaEntity> IEnumerable<NoitaEntity>.GetEnumerator() => GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

		public struct Enumerator : IEnumerator<NoitaEntity>
		{
			private readonly EntityWorld _world;
			private readonly string _tag;
			private byte _mode;
			private List<NoitaEntity>.Enumerator _list;
			private Dictionary<int, NoitaEntity>.ValueCollection.Enumerator _dict;
			private NoitaEntity _current;

			internal Enumerator(EntityWorld world, string tag)
			{
				_world = world;
				_tag = tag;
				_current = null;
				if (tag == null) {
					_mode = 2;
					_list = default;
					_dict = world._entities.Values.GetEnumerator();
				}
				else if (world._tagged.TryGetValue(tag, out var vector)) {
					_mode = 1;
					_list = vector.Members.GetEnumerator();
					_dict = default;
				}
				else {
					_mode = 0;
					_list = default;
					_dict = default;
				}
			}

			public readonly NoitaEntity Current => _current;
			readonly object IEnumerator.Current => _current;

			public bool MoveNext()
			{
				if (_mode == 1) {
					while (_list.MoveNext()) {
						NoitaEntity entity = _list.Current;
						if (entity.Alive) {
							_current = entity;
							return true;
						}
					}
				}
				else if (_mode == 2) {
					while (_dict.MoveNext()) {
						NoitaEntity entity = _dict.Current;
						if (entity.Alive && entity.Tags.Contains(null)) {
							_current = entity;
							return true;
						}
					}
				}
				_current = null;
				return false;
			}

			public void Reset()
			{
				_current = null;
				if (_world == null) {
					_mode = 0;
					_list = default;
					_dict = default;
					return;
				}
				if (_tag == null) {
					_mode = 2;
					_list = default;
					_dict = _world._entities.Values.GetEnumerator();
				}
				else if (_world._tagged.TryGetValue(_tag, out var vector)) {
					_mode = 1;
					_list = vector.Members.GetEnumerator();
					_dict = default;
				}
				else {
					_mode = 0;
					_list = default;
					_dict = default;
				}
			}

			public readonly void Dispose() { }
		}
	}

	public readonly struct RadiusTaggedEntityView : IEnumerable<NoitaEntity>
	{
		private readonly TaggedEntityView _view;
		private readonly float _x, _y, _radius2;

		internal RadiusTaggedEntityView(TaggedEntityView view, float x, float y, float radius2)
		{
			_view = view;
			_x = x;
			_y = y;
			_radius2 = radius2;
		}

		public Enumerator GetEnumerator() => new(_view, _x, _y, _radius2);
		IEnumerator<NoitaEntity> IEnumerable<NoitaEntity>.GetEnumerator() => GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

		public struct Enumerator : IEnumerator<NoitaEntity>
		{
			private TaggedEntityView.Enumerator _inner;
			private readonly float _x, _y, _radius2;
			private NoitaEntity _current;

			internal Enumerator(TaggedEntityView view, float x, float y, float radius2)
			{
				_inner = view.GetEnumerator();
				_x = x;
				_y = y;
				_radius2 = radius2;
				_current = null;
			}

			public readonly NoitaEntity Current => _current;
			readonly object IEnumerator.Current => _current;

			public bool MoveNext()
			{
				while (_inner.MoveNext()) {
					NoitaEntity e = _inner.Current;
					float dx = e.X - _x, dy = e.Y - _y;
					if (dx * dx + dy * dy <= _radius2) {
						_current = e;
						return true;
					}
				}
				_current = null;
				return false;
			}

			public void Reset()
			{
				_inner.Reset();
				_current = null;
			}

			public readonly void Dispose() { }
		}
	}

	internal bool IsDefaultTagQuery => GetType() == typeof(EntityWorld);

	public TaggedEntityView RawWithTag(string tag) => new(this, tag);

	public RadiusTaggedEntityView RawInRadiusWithTag(float x, float y, float radius, string tag) =>
		new(RawWithTag(tag), x, y, radius * radius);

	public virtual IEnumerable<NoitaEntity> WithTag(string tag) => RawWithTag(tag);

	public virtual IEnumerable<NoitaEntity> InRadiusWithTag(float x, float y, float radius, string tag)
	{
		float r2 = radius * radius;
		return IsDefaultTagQuery
			? new RadiusTaggedEntityView(RawWithTag(tag), x, y, r2)
			: InRadiusViaWithTag(x, y, r2, WithTag(tag));
	}

	private static IEnumerable<NoitaEntity> InRadiusViaWithTag(float x, float y, float r2, IEnumerable<NoitaEntity> candidates)
	{
		foreach (NoitaEntity e in candidates) {
			float dx = e.X - x, dy = e.Y - y;
			if (dx * dx + dy * dy <= r2) yield return e;
		}
	}

	internal virtual void EntityLoadedByLua(NoitaEntity source, string file, NoitaEntity child) { }

	internal virtual bool HasDirectTransformOverride => false;

	internal virtual (float X, float Y, float Rotation, float ScaleX, float ScaleY) ReadLuaTransform(NoitaEntity entity)
		=> (entity.X, entity.Y, entity.Rotation, entity.ScaleX, entity.ScaleY);

	internal virtual void SetLuaTransform(NoitaEntity entity, float x, float? y, float? rotation, float? scaleX, float? scaleY, bool apply)
	{
		if (y.HasValue) entity.SetTransformPosition(x, y.Value);
		else entity.X = x;
		if (rotation.HasValue) entity.Rotation = rotation.Value;
		if (scaleX.HasValue) entity.ScaleX = scaleX.Value;
		if (scaleY.HasValue) entity.ScaleY = scaleY.Value;
	}

	public EntityFactory Factory { get; set; }

	/// <summary>StatsGetValue / StatsGlobalGetValue ("global." prefix) / StatsBiomeGetValue ("biome.").</summary>
	public Dictionary<string, string> Stats { get; } = new(StringComparer.Ordinal);
	public virtual string ReadStat(string name) => Stats.GetValueOrDefault(name, "0");
	public Lua.EntityScripts Scripts { get; set; }
	/// <summary>Source variants keep mode-specific item callbacks separate without restarting unrelated live scripts.</summary>
	public virtual string LuaSourceVariant(string file) => "";
	public virtual string AdaptLuaSource(string file, string source) => source;
	public virtual string MagicNumberOverride(string key) => null;
	public Wand.ActionCatalog Actions { get; set; }
	public Data.Materials Materials { get; set; }
	public Data.HerdRelations HerdRelations { get; set; }

	// ---- host hooks -------------------------------------------------------------------------------------------

	/// <summary>Called when a component is added to an already-live entity (EntityAddComponent, EntityLoadToEntity).</summary>
	public virtual void OnComponentAddedLive(NoitaComponent component)
	{
	}

	/// <summary>
	/// Raytrace in Noita units, as Noita's Lua functions (their documentation): 0 RaytraceSurfaces, any cell not fluid,
	/// gas or fire; 1 RaytraceSurfacesAndLiquiform, any not gas or fire; 2 RaytracePlatforms, any a character can stand
	/// on; 3 Raytrace, any cell.
	/// </summary>
	public virtual (bool hit, float x, float y) Raytrace(float x1, float y1, float x2, float y2, int mode) => (false, x2, y2);

	public virtual (bool found, float nx, float ny, float distance) SurfaceNormal(float x, float y, float rayLength, int rayCount) => (false, 0, -1, 0);

	public virtual float SkyVisibility(float x, float y) => 1f;

	/// <summary>BiomeMapGetName: the name key ($biome_…) of the biome at a Noita point, "" for none.</summary>
	public virtual string BiomeNameAt(float x, float y) => "";

	public virtual (int width, int height) BiomeMapSize => (70, 48);

	/// <summary>The worm attractors and detractors this frame (<see cref="WormLures"/>).</summary>
	public virtual IReadOnlyList<WormLure> WormAttractors => Array.Empty<WormLure>();

	public virtual IReadOnlyList<WormLure> WormDetractors => Array.Empty<WormLure>();

	public virtual (int x, int y) ParallelPosition(double x, double y) =>
		WorldGen.SubworldArea.ParallelPosition(x, y, BiomeMapSize.width);

	/// <summary>Orbs of knowledge taken (GameGetOrbCount*); the host keeps the count.</summary>
	public virtual int OrbsTaken => 0;

	/// <summary>Orbs taken in this world (Noita's "this run"); <see cref="OrbsTaken"/> is all time (the player's).</summary>
	public virtual int OrbsTakenHere => OrbsTaken;

	/// <summary>Whether orb <paramref name="id"/> was ever taken (all time: by this player) or in this world.</summary>
	public virtual bool OrbTaken(int id, bool thisWorld) => false;

	/// <summary>
	/// Noita's item system for an item lying in the world: its components tagged enabled_in_world on, those
	/// only for the hand or the inventory off, children included (an orb's sprites are all off in its file). An orb shows
	/// one of its three sprites, as orb_base.xml describes: orb_picked when found in this run (this world), else
	/// orb_discovered when found in a previous one (all time), else orb_undiscovered.
	/// Initial loading passes activateWorldTags=false to retain XML disabled states; dropping an existing item
	/// activates its world tags. Orb appearance selection applies in both cases.
	/// </summary>
	public void PutItemInWorld(NoitaEntity e, bool activateWorldTags = true)
	{
		string orbLook = null;
		if (e.First("OrbComponent", includeDisabled: true) is { } orb) {
			int id = orb.I("orb_id");
			orbLook = OrbTaken(id, true) ? "orb_picked" : OrbTaken(id, false) ? "orb_discovered" : "orb_undiscovered";
		}
		ItemInWorld(e, orbLook, activateWorldTags);
	}

	private static readonly string[] OrbLooks = { "orb_picked", "orb_discovered", "orb_undiscovered" };

	private static void ItemInWorld(NoitaEntity e, string orbLook, bool activateWorldTags)
	{
		foreach (NoitaComponent c in e.Components) {
			if (c.Tags.Contains("enabled_in_world")) {
				if (orbLook != null && OrbLooks.Any(c.Tags.Contains))
					c.Enabled = c.Tags.Contains(orbLook);
				else if (activateWorldTags)
					c.Enabled = true;
			}
			else if (c.Tags.Contains("enabled_in_hand") || c.Tags.Contains("enabled_in_inventory"))
				c.Enabled = false;
		}
		if (e.HasChildren)
			foreach (NoitaEntity child in e.Children)
				ItemInWorld(child, orbLook, activateWorldTags);
	}

	/// <summary>GameScreenshake: Noita strength from (x, y) in Noita px; NaN for at the camera.</summary>
	public virtual void CutThroughWorldVertical(float x, float fromY, float toY, int durability, float halfWidth) { }

	/// <summary>Lua LooseChunk(world_pos_x, world_pos_y, image_filename, max_durability): detaches terrain into a falling body.</summary>
	public virtual void LooseChunk(float x, float y, string imageFile, int maxDurability = int.MaxValue) { }

	public virtual void Screenshake(float strength, float x, float y)
	{
	}

	public virtual void CreateSpriteForFrames(string file, float x, float y, bool centered, float offsetX, float offsetY, int frames, bool emissive)
	{
	}

	/// <summary>Play an audio event at a Noita position. A null bank lets the host resolve an internally generated event.</summary>
	public virtual void PlaySound(string bankFile, string eventPath, float x, float y)
	{
	}

	/// <summary>Submit a track to the host's native music scheduler.</summary>
	public virtual void TriggerMusicEvent(string path, bool canBeFaded)
	{
	}

	/// <summary>Fade the active track and remove its pending successors.</summary>
	public virtual void FadeOutAndDequeueMusic(float relativeSpeed)
	{
	}

	/// <summary>Resolve the cue separately through each enabled AudioComponent on this entity.</summary>
	public virtual void PlayEntitySound(NoitaEntity entity, string cue)
	{
		foreach (var (component, bank, path) in EntitySoundLayers(entity, cue))
			PlayComponentSound(component, bank, path);
	}

	internal static IEnumerable<(NoitaComponent Component, string Bank, string Path)> EntitySoundLayers(NoitaEntity entity, string cue)
	{
		if (entity == null || string.IsNullOrEmpty(cue))
			yield break;
		foreach (NoitaComponent component in entity.ComponentsOf("AudioComponent")) {
			string bank = component.S("file");
			string root = component.S("event_root");
			if (bank.Length > 0 && root.Length > 0)
				yield return (component, bank, root + "/" + cue);
		}
	}

	protected virtual void PlayComponentSound(NoitaComponent component, string bank, string eventPath) =>
		PlaySound(bank, eventPath, component.Entity.X, component.Entity.Y);

	internal void NotifyAudioEventDead(NoitaComponent source, string bank, string root)
	{
		if (!Core.Multiplayer.Authority.IsOwner || GetComponent(source.Id) != source)
			return;
		// Native dispatch includes disabled Lua listeners on this owner.
		foreach (LuaScriptComponent script in source.Entity.Components.OfType<LuaScriptComponent>().ToArray()) {
			if (GetComponent(script.Id) == script)
				script.AudioEventDead(bank, root);
		}
	}

	public void PlayEntitySoundLoop(NoitaEntity entity, string tag, float intensity, float intensity2)
	{
		if (!string.IsNullOrEmpty(tag) && entity?.First("AudioLoopComponent", tag: tag) is AudioLoopComponent loop)
			loop.Drive(intensity, intensity2);
	}

	internal virtual void StartAudioLoop(AudioLoopComponent component) { }
	internal virtual void PresentAudioLoop(AudioLoopComponent component) { }
	internal virtual void StopAudioLoop(AudioLoopComponent component, long frame) { }

	public virtual void RefreshPlayerSpells(NoitaEntity owner)
	{
	}

	public virtual void CreateParticles(string material, float x, float y, int count, float vx, float vy, bool visual, bool drawLong, bool randomVelocity)
	{
	}

	public virtual void AddRandomStains(NoitaEntity entity, string material, int count) { }

	/// <summary>GameShootProjectile: aim an already-loaded projectile entity from (x,y) towards (tx,ty).</summary>
	public virtual void ShootProjectile(NoitaEntity shooter, float x, float y, float tx, float ty, NoitaEntity projectile, bool sendMessage = true, NoitaEntity verletParent = null)
	{
	}

	public virtual void ApplyForce(NoitaEntity entity, float fx, float fy)
	{
	}

	public virtual void ApplyTorque(NoitaEntity entity, float torque) { }

	public virtual IReadOnlyList<int> PhysicsBodyIds(NoitaEntity entity, int componentId = 0) => Array.Empty<int>();
	public virtual IReadOnlyList<int> PhysicsBodyIds(int entityId, int componentId) => PhysicsBodyIds(Get(entityId), componentId);
	public virtual PhysicsBodyTransform? PhysicsBodyTransform(int id) => null;
	public virtual void SetPhysicsBodyTransform(int id, float x, float y, float? angle, float? vx, float? vy, float? angular) { }

	/// <summary>
	/// What Lua's PhysicsApplyForceOnArea asks of each body: given an entity (Noita passes 0), its Noita mass, origin
	/// (world px) and velocity (Noita's units a second, rad a second), where the force acts (world px), the force (Noita's
	/// units) and an angular impulse.
	/// </summary>
	public delegate (float x, float y, float fx, float fy, float angular) AreaForce(int entity, float mass, float x, float y, float vx, float vy, float va);

	/// <summary>
	/// Lua's PhysicsApplyForceOnArea: every body that is not static with a fixture in the box (world px), once, except
	/// <paramref name="ignore"/>'s, is asked <paramref name="force"/>; the dynamic ones then take what it gives.
	/// </summary>
	public virtual void ApplyForceOnArea(NoitaEntity ignore, float minX, float minY, float maxX, float maxY, AreaForce force) { }

	public virtual void SetPhysicsStatic(NoitaEntity entity, bool isStatic)
	{
		if (entity == null)
			return;
		foreach (NoitaComponent c in entity.Components)
			if (c.TypeName is "PhysicsBodyComponent" or "PhysicsBody2Component")
				c.Set("is_static", isStatic);
	}

	public virtual (float x, float y, float w, float h) CameraBounds() => (0, 0, WorldScale.VirtualWidth, WorldScale.VirtualHeight);

	/// <summary>Individual observers for distance gates; a union rectangle's centre is not an observer in multiplayer.</summary>
	public virtual IEnumerable<(float x, float y)> CameraCenters()
	{
		var (x, y, width, height) = CameraBounds();
		yield return (x + width * .5f, y + height * .5f);
	}

	/// <summary>Entity holding a WorldStateComponent (GameGetWorldStateEntity).</summary>
	public virtual NoitaEntity WorldState() => null;

	public virtual bool IsPlayer(NoitaEntity e) => e != null && e.HasTag("player_unit");

	/// <summary>CreateItemActionEntity: a spell card item in the world. The base world makes a plain entity.</summary>
	public virtual NoitaEntity CreateActionItem(string actionId, float x, float y)
	{
		var e = new NoitaEntity { Name = "$item_" + actionId.ToLowerInvariant(), X = x, Y = y };
		e.Tags.Add("card_action");
		e.Components.Add(new NoitaComponent("ItemActionComponent") { Fields = { ["action_id"] = actionId } });
		e.Components.Add(new NoitaComponent("ItemComponent") { Fields = { ["uses_remaining"] = Actions?[actionId]?.MaxUses ?? -1 } });
		return Register(e);
	}

	/// <summary>GetRandomAction(WithType): weighted by spawn_probability at the given spawn level (see ActionCatalog.Random).</summary>
	public string RandomAction(double x, double y, int level, int offset, Wand.ActionType? type = null) =>
		Actions?.Random(x, y, level, offset, unchecked((uint)Random.WorldSeed), type, HasFlagPersistent) ?? "LIGHT_BULLET";

	/// <summary>EntityLoad: instantiate an entity file at a position. The base world has no entity factory.</summary>
	public virtual NoitaEntity Load(string file, float x, float y) => null;
	/// <summary>EntityLoadCameraBound has no return value; a runtime may defer the file to its camera pool.</summary>
	public virtual void LoadCameraBound(string file,float x,float y) => Load(file,x,y);

	/// <summary>Persistent records; spell and perk unlock families remain available in this port.</summary>
	public HashSet<string> Flags { get; } = new(StringComparer.Ordinal);

	public virtual bool HasFlagPersistent(string flag) => PersistentFlagRules.AlwaysUnlocked(flag) || Flags.Contains(flag);

	/// <summary>PhysicsAddBodyImage: an image body (offsets = the image's top-left); its legacy uid for joints, distinct from PhysicsBodyID, or 0 if none.</summary>
	public virtual int PhysicsAddBodyImage(NoitaEntity e, string image, string material, float ox, float oy, bool centered,
		bool isCircle = false, string materialImage = "", bool useImageColours = true) => 0;

	/// <summary>PhysicsAddBodyCreateBox: a box body of a material (a bridge's plank); its body id, 0 if none.</summary>
	public virtual int PhysicsAddBodyBox(NoitaEntity e, string material, float ox, float oy, float w, float h, bool centered) => 0;

	/// <summary>PhysicsBody2InitFromComponents: build the entity's bodies and joints now (manual_init bodies wait for it).</summary>
	public virtual void PhysicsInitFromComponents(NoitaEntity e)
	{
	}

	/// <summary>
	/// PhysicsAddJoint between two of an entity's bodies (1 = the world), at an offset from the entity when given; its
	/// seventh argument (default true) says whether the joint can break.
	/// </summary>
	public virtual void PhysicsAddJoint(NoitaEntity e, int body0, int body1, float ox, float oy, bool hasAt, string type, bool breakable = true)
	{
	}

	/// <summary>AddFlagPersistent: the host may keep them per player.</summary>
	public virtual void AddFlagPersistent(string flag) => Flags.Add(flag);

	/// <summary>Noita text lookup ($key → current language), set by the host.</summary>
	public Func<string, string> Translate { get; set; } = k => k;

	/// <summary>EntityInflictDamage: <paramref name="impulseX"/>, <paramref name="impulseY"/> and the hit point (Noita px; null
	/// for the target's position) go into the damage message as Noita's do (the blood flies along the impulse).</summary>
	public virtual void InflictDamage(NoitaEntity target, float amount, string damageType, string description, NoitaEntity responsible,
		float impulseX = 0, float impulseY = 0, float? x = null, float? y = null)
	{
	}
	public virtual void InflictDamageWithFx(NoitaEntity target, float amount, string damageType, string description, string ragdollFx,
		NoitaEntity responsible, float impulseX = 0, float impulseY = 0, float? x = null, float? y = null) =>
		InflictDamage(target, amount, damageType, description, responsible, impulseX, impulseY, x, y);

	public virtual void Print(string text, bool important = false)
	{
	}

	public virtual void PrintImportant(string title, string description, string decoration) => Print(title, important: true);
}
