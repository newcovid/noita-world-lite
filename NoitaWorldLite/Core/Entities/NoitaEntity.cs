using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Entities;

/// <summary>A Noita entity as seen by Lua scripts: id, name, tags, transform, components, parent/children.</summary>
public class NoitaEntity
{
	public NoitaEntity() { _components = new(); }
	internal NoitaEntity(int componentCapacity) { _components = componentCapacity > 0 ? new List<NoitaComponent>(componentCapacity) : new(); }

	private sealed class RareEntityState
	{
		internal Guid PersistentId;
		internal bool HasPersistentId;
		internal List<NoitaEntity> Children;
		internal CastRegistration CastBirth;
	}
	private RareEntityState _rare;

	/// <summary>Persistent identity used by complete entity snapshots; runtime Id remains local to the registry.</summary>
	public Guid PersistentId
	{
		get {
			var r = _rare ??= new RareEntityState();
			if (!r.HasPersistentId) {
				r.PersistentId = Guid.NewGuid();
				r.HasPersistentId = true;
			}
			return r.PersistentId;
		}
		internal set {
			var r = _rare ??= new RareEntityState();
			r.PersistentId = value;
			r.HasPersistentId = true;
		}
	}
	public int Id { get; internal set; }
	internal short DpsOwnerSlot { get; set; } = -1;
	internal long LiveSerial { get; set; }
	internal bool RegisteredInWorld { get; set; }
	public EntityWorld World { get; internal set; }
	public string Name { get; set; } = "";
	public string FilePath { get; set; } = "";
	public EntityTags Tags => new(this);
	private string[] _authoredTags;
	private string _tag0, _tag1, _tag2;
	private byte _inlineTagCount;
	private HashSet<string> _extraTags;

	internal int TagCount => _extraTags != null ? _extraTags.Count : (_authoredTags != null ? _authoredTags.Length : 0) + _inlineTagCount;

	internal void SeedAuthoredTags(string[] tags)
	{
		if (tags == null || tags.Length == 0)
			return;
		if (World == null && _extraTags == null && _inlineTagCount == 0 && _authoredTags == null) {
			_authoredTags = tags;
			return;
		}
		for (int i = 0; i < tags.Length; i++)
			AddEntityTag(tags[i]);
	}

	internal bool ContainsEntityTag(string tag)
	{
		if (tag == null) return false;
		if (_extraTags != null) return _extraTags.Contains(tag);
		if (_authoredTags is { } authored) {
			for (int i = 0; i < authored.Length; i++)
				if (string.Equals(authored[i], tag, StringComparison.Ordinal))
					return true;
		}
		byte n = _inlineTagCount;
		if (n > 0) {
			if (string.Equals(_tag0, tag, StringComparison.Ordinal)) return true;
			if (n > 1) {
				if (string.Equals(_tag1, tag, StringComparison.Ordinal)) return true;
				if (n > 2 && string.Equals(_tag2, tag, StringComparison.Ordinal)) return true;
			}
		}
		return false;
	}

	private HashSet<string> MaterializeTags()
	{
		if (_extraTags != null)
			return _extraTags;
		int authoredLen = _authoredTags?.Length ?? 0;
		var set = new HashSet<string>(authoredLen + _inlineTagCount + 2, StringComparer.Ordinal);
		if (_authoredTags is { } authored) {
			for (int i = 0; i < authored.Length; i++)
				set.Add(authored[i]);
			_authoredTags = null;
		}
		byte n = _inlineTagCount;
		if (n > 0) {
			set.Add(_tag0);
			if (n > 1) set.Add(_tag1);
			if (n > 2) set.Add(_tag2);
			_tag0 = _tag1 = _tag2 = null;
			_inlineTagCount = 0;
		}
		return _extraTags = set;
	}

	internal bool AddEntityTag(string tag)
	{
		if (_extraTags != null) {
			if (!_extraTags.Add(tag)) return false;
			World?.ChangeTag(this, tag, added: true);
			return true;
		}
		if (ContainsEntityTag(tag)) return false;
		byte n = _inlineTagCount;
		if (n < 3) {
			switch (n) {
				case 0: _tag0 = tag; break;
				case 1: _tag1 = tag; break;
				default: _tag2 = tag; break;
			}
			_inlineTagCount = (byte)(n + 1);
			World?.ChangeTag(this, tag, added: true);
			return true;
		}
		var set = MaterializeTags();
		set.Add(tag);
		World?.ChangeTag(this, tag, added: true);
		return true;
	}

	internal bool RemoveEntityTag(string tag)
	{
		if (_extraTags != null) {
			if (!_extraTags.Remove(tag)) return false;
			World?.ChangeTag(this, tag, added: false);
			return true;
		}
		if (tag == null) return false;
		if (_authoredTags != null) {
			if (!ContainsEntityTag(tag)) return false;
			if (!MaterializeTags().Remove(tag)) return false;
			World?.ChangeTag(this, tag, added: false);
			return true;
		}
		if (_inlineTagCount == 0) return false;
		int idx = -1;
		if (string.Equals(_tag0, tag, StringComparison.Ordinal)) idx = 0;
		else if (_inlineTagCount > 1 && string.Equals(_tag1, tag, StringComparison.Ordinal)) idx = 1;
		else if (_inlineTagCount > 2 && string.Equals(_tag2, tag, StringComparison.Ordinal)) idx = 2;
		if (idx < 0) return false;
		if (idx == 0) { _tag0 = _tag1; _tag1 = _tag2; }
		else if (idx == 1) { _tag1 = _tag2; }
		_tag2 = null;
		_inlineTagCount--;
		World?.ChangeTag(this, tag, added: false);
		return true;
	}

	internal void ClearEntityTags()
	{
		if (_extraTags != null) {
			if (_extraTags.Count == 0) return;
			if (World is { } world)
				foreach (string tag in _extraTags)
					world.ChangeTag(this, tag, added: false);
			_extraTags.Clear();
			return;
		}
		if (_authoredTags is { } authored) {
			if (World is { } world)
				for (int i = 0; i < authored.Length; i++)
					world.ChangeTag(this, authored[i], added: false);
			_authoredTags = null;
		}
		byte n = _inlineTagCount;
		if (n == 0) return;
		if (World is { } world2) {
			world2.ChangeTag(this, _tag0, added: false);
			if (n > 1) world2.ChangeTag(this, _tag1, added: false);
			if (n > 2) world2.ChangeTag(this, _tag2, added: false);
		}
		_tag0 = _tag1 = _tag2 = null;
		_inlineTagCount = 0;
	}

	internal EntityTags.Enumerator EnumerateEntityTags() => new(_authoredTags, _tag0, _tag1, _tag2, _inlineTagCount, _extraTags);
	public ComponentCollection Components => new(this);
	private List<NoitaComponent> _components;
	internal void EnsureComponentCapacity(int capacity) => _components.EnsureCapacity(capacity);
	internal List<NoitaComponent> BeginAuthoredComponents(int capacity)
	{
		var list = WritableComponents();
		list.EnsureCapacity(list.Count + capacity);
		return list;
	}
	internal List<NoitaComponent> EnsureWritableComponents(List<NoitaComponent> current, int extraCapacity)
	{
		if (!ReferenceEquals(_components, current) || _componentReaders != 0)
			return BeginAuthoredComponents(extraCapacity);
		return current;
	}
	internal void MarkComponentTopologyDirty()
	{
		ComponentOrderDirty = true;
		ComponentCacheDirty = true;
		_frameUpdateDirty = true;
		ComponentStateVersion++;
		RenderMask = 0;
	}
	internal void MarkRegisterComponentStateDirty()
	{
		ComponentCacheDirty = true;
		_frameUpdateDirty = true;
	}
	private int _componentReaders;
	private List<NoitaComponent> _frameUpdateComponents;
	private int _frameUpdateReaders;
	private static readonly List<NoitaComponent> EmptyFrameUpdateList = new(0);
	internal bool ComponentOrderDirty = true;
	internal bool ComponentCacheDirty = true;
	private bool _frameUpdateDirty = true;
	internal uint ComponentStateVersion;
	internal uint CommonTagMask;
	internal bool CommonTagMaskSynced;
	private const byte BitVel = 1 << 0;
	private const byte BitProj = 1 << 1;
	private const byte BitDmg = 1 << 2;
	private const byte BitGenome = 1 << 3;
	private const byte BitBody1 = 1 << 4;
	private const byte BitBody2 = 1 << 5;
	private const byte BitHitbox = 1 << 6;
	private byte _commonEnabledMask;
	private byte _commonFallbackMask;
	private NoitaComponent _vel, _proj, _dmg, _genome, _body1, _body2, _hitbox;
	public NoitaEntity Parent { get; internal set; }
	public bool HasChildren => _rare?.Children is { Count: > 0 };
	public List<NoitaEntity> Children => (_rare ??= new RareEntityState()).Children ??= new();
	internal int HitboxCount;
	internal bool HasHitbox => HitboxCount > 0;
	private bool _alive = true;
	public bool Alive
	{
		get => _alive;
		set {
			if (_alive == value) return;
			_alive = value;
			World?.NotifyTagChanged();
			NotifyHitboxDirty();
		}
	}
	internal bool HasAnimalReference { get; set; }

	internal sealed class CastRegistration(CastEventKey key, object session)
	{
		internal readonly CastEventKey Key = key;
		internal readonly object Session = session;
		internal bool TracksComponents = false;
		internal bool WandProjectileRoot = false;
		internal uint NextComponent = 0;
	}
	internal CastRegistration CastBirth
	{
		get => _rare?.CastBirth;
		set {
			if (value == null) {
				if (_rare != null) _rare.CastBirth = null;
			}
			else {
				(_rare ??= new RareEntityState()).CastBirth = value;
			}
		}
	}
	internal byte RenderMask;
	public void InvalidateRenderMask() => RenderMask = 0;

	// A phase keeps the component membership it began with. Only a write to the list
	// being visited needs a copy, and new readers always see the current membership.
	internal ComponentPhase ReadComponents()
	{
		_componentReaders++;
		return new(this, _components);
	}

	internal List<NoitaComponent> BeginComponentSort() => WritableComponents();

	private List<NoitaComponent> WritableComponents()
	{
		ComponentOrderDirty = true;
		ComponentCacheDirty = true;
		_frameUpdateDirty = true;
		ComponentStateVersion++;
		RenderMask = 0;
		if (_componentReaders != 0) {
			_components = new(_components);
			_componentReaders = 0;
		}
		return _components;
	}

	private List<NoitaComponent> EnsureFrameUpdateComponents()
	{
		if (!_frameUpdateDirty)
			return _frameUpdateComponents;
		if (_frameUpdateReaders != 0) {
			_frameUpdateComponents = null;
			_frameUpdateReaders = 0;
		}
		List<NoitaComponent> list = _components;
		List<NoitaComponent> frameList = _frameUpdateComponents;
		if (frameList != null) {
			frameList.Clear();
			for (int i = 0; i < list.Count; i++) {
				NoitaComponent c = list[i];
				if (c.RunsInEntityBatch)
					frameList.Add(c);
			}
		}
		else {
			for (int i = 0; i < list.Count; i++) {
				NoitaComponent c = list[i];
				if (c.RunsInEntityBatch) {
					frameList ??= new List<NoitaComponent>(4);
					frameList.Add(c);
				}
			}
			_frameUpdateComponents = frameList;
		}
		_frameUpdateDirty = false;
		return frameList;
	}

	public bool HasFrameUpdateComponents
	{
		get {
			List<NoitaComponent> list = EnsureFrameUpdateComponents();
			return list != null && list.Count > 0;
		}
	}

	public IReadOnlyList<NoitaComponent> FrameUpdateComponents =>
		(IReadOnlyList<NoitaComponent>)EnsureFrameUpdateComponents() ?? Array.Empty<NoitaComponent>();

	public FrameUpdatePhase ReadFrameUpdateComponents()
	{
		List<NoitaComponent> list = EnsureFrameUpdateComponents();
		if (list == null || list.Count == 0)
			return new FrameUpdatePhase(this, EmptyFrameUpdateList);
		_frameUpdateReaders++;
		return new FrameUpdatePhase(this, list);
	}

	public readonly ref struct FrameUpdatePhase(NoitaEntity entity, List<NoitaComponent> members)
	{
		public List<NoitaComponent>.Enumerator GetEnumerator() => (members ?? EmptyFrameUpdateList).GetEnumerator();

		public void Dispose()
		{
			if (entity != null && ReferenceEquals(entity._frameUpdateComponents, members))
				entity._frameUpdateReaders--;
		}
	}

	internal readonly ref struct ComponentPhase(NoitaEntity entity, List<NoitaComponent> members)
	{
		public List<NoitaComponent>.Enumerator GetEnumerator() => members.GetEnumerator();

		public void Dispose()
		{
			if (ReferenceEquals(entity._components, members)) entity._componentReaders--;
		}
	}

	public readonly struct ComponentCollection : IReadOnlyList<NoitaComponent>, IList
	{
		private readonly NoitaEntity _entity;
		internal ComponentCollection(NoitaEntity entity) => _entity = entity;
		public int Count => _entity._components.Count;
		public NoitaComponent this[int index] {
			get => _entity._components[index];
			set => _entity.WritableComponents()[index] = value;
		}
		public bool Contains(NoitaComponent component) => _entity._components.Contains(component);
		public int IndexOf(NoitaComponent component) => _entity._components.IndexOf(component);
		public NoitaComponent Find(Predicate<NoitaComponent> match) => _entity._components.Find(match);
		public NoitaComponent[] ToArray() => _entity._components.ToArray();
		public void Add(NoitaComponent component) => _entity.WritableComponents().Add(component);
		public void AddRange(IEnumerable<NoitaComponent> components) => _entity.WritableComponents().AddRange(components);
		public void Insert(int index, NoitaComponent component) => _entity.WritableComponents().Insert(index, component);
		public bool Remove(NoitaComponent component) => _entity.WritableComponents().Remove(component);
		public int RemoveAll(Predicate<NoitaComponent> match) => _entity.WritableComponents().RemoveAll(match);
		public void Clear() => _entity.WritableComponents().Clear();
		public List<NoitaComponent>.Enumerator GetEnumerator() => _entity._components.GetEnumerator();
		IEnumerator<NoitaComponent> IEnumerable<NoitaComponent>.GetEnumerator() => GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

		bool IList.IsReadOnly => false;
		bool IList.IsFixedSize => false;
		bool ICollection.IsSynchronized => false;
		object ICollection.SyncRoot => _entity;
		object IList.this[int index] {
			get => this[index];
			set => ((IList)_entity.WritableComponents())[index] = value;
		}
		int IList.Add(object value) => ((IList)_entity.WritableComponents()).Add(value);
		bool IList.Contains(object value) => ((IList)_entity._components).Contains(value);
		int IList.IndexOf(object value) => ((IList)_entity._components).IndexOf(value);
		void IList.Insert(int index, object value) => ((IList)_entity.WritableComponents()).Insert(index, value);
		void IList.Remove(object value) => ((IList)_entity.WritableComponents()).Remove(value);
		void IList.RemoveAt(int index) => _entity.WritableComponents().RemoveAt(index);
		void ICollection.CopyTo(Array array, int index) => ((ICollection)_entity._components).CopyTo(array, index);
	}

	/// <summary>EntityKill was called and death callbacks are running; further kills are no-ops (Noita defers removal).</summary>
	private bool _dying;
	public bool Dying
	{
		get => _dying;
		set {
			if (_dying == value) return;
			_dying = value;
			NotifyHitboxDirty();
		}
	}

	/// <summary>It died in Noita's sense and its components had the death message (<see cref="EntityWorld.SendDeath"/>).</summary>
	public bool DeathSent { get; set; }

	/// <summary>
	/// Died leaving its bodies in the world (the host keeps it for them): dead to Noita's scripts, which no longer find it.
	/// </summary>
	public bool Wreck { get; set; }

	/// <summary>Transform in Noita world units (1 unit = 1 Noita pixel). Hosts may override to proxy a live object.</summary>
	private float _x, _y, _scaleX = 1f, _scaleY = 1f;
	public float PrevX { get; private set; }
	public float PrevY { get; private set; }
	public float PrevRotation { get; private set; }
	public bool HasPrevPose { get; private set; }
	public float PreLuaOriginX;
	public float PreLuaOriginY;
	public long PreLuaOriginFrame = -1;

	public void SnapshotPose()
	{
		PrevX = X;
		PrevY = Y;
		PrevRotation = Rotation;
		HasPrevPose = true;
	}

	public void ResetPrevPose()
	{
		PrevX = 0f;
		PrevY = 0f;
		PrevRotation = 0f;
		HasPrevPose = false;
		PreLuaOriginX = 0f;
		PreLuaOriginY = 0f;
		PreLuaOriginFrame = -1;
	}

	internal void NotifyHitboxDirty()
	{
		if (HitboxCount > 0 && World is { } world) {
			world.HitboxVersion++;
			world.NotifyHitboxDirtied(this);
		}
	}

	public virtual float X
	{
		get => _x;
		set {
			if (_x == value) return;
			_x = value;
			NotifyHitboxDirty();
		}
	}
	public virtual float Y
	{
		get => _y;
		set {
			if (_y == value) return;
			_y = value;
			NotifyHitboxDirty();
		}
	}
	public virtual void SetTransformPosition(float x, float y)
	{
		X = x;
		Y = y;
	}
	public virtual float Rotation { get; set; }
	public float ScaleX
	{
		get => _scaleX;
		set {
			if (_scaleX == value) return;
			_scaleX = value;
			NotifyHitboxDirty();
		}
	}
	public float ScaleY
	{
		get => _scaleY;
		set {
			if (_scaleY == value) return;
			_scaleY = value;
			NotifyHitboxDirty();
		}
	}

	/// <summary>The host-side object (a Terraria projectile, player or NPC), opaque to Core.</summary>
	public object Host { get; set; }

	internal static uint CommonTagBit(string tag) => tag switch {
		"hittable" => 1u << 0,
		"mortal" => 1u << 1,
		"homing_target" => 1u << 2,
		"projectile" => 1u << 3,
		"projectile_player" => 1u << 4,
		"player_unit" => 1u << 5,
		"lite_enemy_terrain_source" => 1u << 6,
		"lite_environment_terrain_source" => 1u << 7,
		"personal_laser" => 1u << 8,
		_ => 0u,
	};

	public bool HasTag(string tag)
	{
		if (CommonTagMaskSynced) {
			uint bit = CommonTagBit(tag);
			if (bit != 0u) return (CommonTagMask & bit) != 0u;
		}
		return Tags.Contains(tag);
	}

	public readonly struct TypedComponentFilterEnumerable<T>(List<NoitaComponent> list, bool includeDisabled) where T : NoitaComponent
	{
		public struct Enumerator(List<NoitaComponent> list, bool includeDisabled)
		{
			private int _index = -1;
			private T _current;
			public readonly T Current => _current;
			public bool MoveNext()
			{
				if (list == null) return false;
				while (++_index < list.Count) {
					if (list[_index] is T typed && (includeDisabled || typed.Enabled)) {
						_current = typed;
						return true;
					}
				}
				_current = null;
				return false;
			}
		}

		public Enumerator GetEnumerator() => new(list, includeDisabled);
	}

	public TypedComponentFilterEnumerable<T> ComponentsOf<T>(bool includeDisabled = true) where T : NoitaComponent =>
		new(_components, includeDisabled);

	public readonly struct ComponentFilterEnumerable(List<NoitaComponent> list, string type, bool includeDisabled, string tag) : IEnumerable<NoitaComponent>
	{
		public struct Enumerator(List<NoitaComponent> list, string type, bool includeDisabled, string tag) : IEnumerator<NoitaComponent>
		{
			private int _index = -1;
			private NoitaComponent _current;
			public readonly NoitaComponent Current => _current;
			readonly object IEnumerator.Current => _current;
			public bool MoveNext()
			{
				if (list == null) return false;
				while (++_index < list.Count) {
					NoitaComponent c = list[_index];
					if (c.TypeName == type && (includeDisabled || c.Enabled) && (tag == null || c.Tags.Contains(tag))) {
						_current = c;
						return true;
					}
				}
				_current = null;
				return false;
			}
			public void Reset() { _index = -1; _current = null; }
			public readonly void Dispose() { }
		}

		public Enumerator GetEnumerator() => new(list, type, includeDisabled, tag);
		IEnumerator<NoitaComponent> IEnumerable<NoitaComponent>.GetEnumerator() => GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

		public bool Any()
		{
			var e = GetEnumerator();
			return e.MoveNext();
		}

		public NoitaComponent[] ToArray()
		{
			if (list == null || list.Count == 0)
				return Array.Empty<NoitaComponent>();
			List<NoitaComponent> acc = null;
			foreach (NoitaComponent c in this)
				(acc ??= new()).Add(c);
			return acc == null ? Array.Empty<NoitaComponent>() : acc.ToArray();
		}
	}

	public ComponentFilterEnumerable ComponentsOf(string type, bool includeDisabled = false, string tag = null) =>
		new(_components, type, includeDisabled, tag);

	internal void EnsureComponentCache()
	{
		if (!ComponentCacheDirty) return;
		_vel = _proj = _dmg = _genome = _body1 = _body2 = _hitbox = null;
		_commonEnabledMask = 0;
		_commonFallbackMask = 0;
		List<NoitaComponent> list = _components;
		for (int i = 0; i < list.Count; i++) {
			NoitaComponent c = list[i];
			bool enabled = c.Enabled;
			switch (c.TypeName) {
				case "VelocityComponent":
					if (_vel == null) { _vel = c; if (enabled) _commonEnabledMask |= BitVel; }
					else if (enabled && (_commonEnabledMask & BitVel) == 0) _commonFallbackMask |= BitVel;
					break;
				case "ProjectileComponent":
					if (_proj == null) { _proj = c; if (enabled) _commonEnabledMask |= BitProj; }
					else if (enabled && (_commonEnabledMask & BitProj) == 0) _commonFallbackMask |= BitProj;
					break;
				case "DamageModelComponent":
					if (_dmg == null) { _dmg = c; if (enabled) _commonEnabledMask |= BitDmg; }
					else if (enabled && (_commonEnabledMask & BitDmg) == 0) _commonFallbackMask |= BitDmg;
					break;
				case "GenomeDataComponent":
					if (_genome == null) { _genome = c; if (enabled) _commonEnabledMask |= BitGenome; }
					else if (enabled && (_commonEnabledMask & BitGenome) == 0) _commonFallbackMask |= BitGenome;
					break;
				case "PhysicsBodyComponent":
					if (_body1 == null) { _body1 = c; if (enabled) _commonEnabledMask |= BitBody1; }
					else if (enabled && (_commonEnabledMask & BitBody1) == 0) _commonFallbackMask |= BitBody1;
					break;
				case "PhysicsBody2Component":
					if (_body2 == null) { _body2 = c; if (enabled) _commonEnabledMask |= BitBody2; }
					else if (enabled && (_commonEnabledMask & BitBody2) == 0) _commonFallbackMask |= BitBody2;
					break;
				case "HitboxComponent":
					if (_hitbox == null) { _hitbox = c; if (enabled) _commonEnabledMask |= BitHitbox; }
					else if (enabled && (_commonEnabledMask & BitHitbox) == 0) _commonFallbackMask |= BitHitbox;
					break;
			}
		}
		ComponentCacheDirty = false;
	}

	internal bool HasDamageModel { get { EnsureComponentCache(); return ((_commonEnabledMask | _commonFallbackMask) & BitDmg) != 0; } }
	internal bool HasGenomeData { get { EnsureComponentCache(); return ((_commonEnabledMask | _commonFallbackMask) & BitGenome) != 0; } }
	internal NoitaComponent CachedVelocity { get { EnsureComponentCache(); return (_commonEnabledMask & BitVel) != 0 ? _vel : ((_commonFallbackMask & BitVel) != 0 ? FirstSlow("VelocityComponent", false, null) : null); } }
	public NoitaComponent FastVelocityComponent { get { EnsureComponentCache(); return (_commonEnabledMask & BitVel) != 0 ? _vel : ((_commonFallbackMask & BitVel) != 0 ? FirstSlow("VelocityComponent", false, null) : null); } }
	public NoitaComponent FastProjectileComponent { get { EnsureComponentCache(); return (_commonEnabledMask & BitProj) != 0 ? _proj : ((_commonFallbackMask & BitProj) != 0 ? FirstSlow("ProjectileComponent", false, null) : null); } }
	public NoitaComponent FastHitboxComponent { get { EnsureComponentCache(); return (_commonEnabledMask & BitHitbox) != 0 ? _hitbox : ((_commonFallbackMask & BitHitbox) != 0 ? FirstSlow("HitboxComponent", false, null) : null); } }
	public NoitaComponent FastDamageModelComponent { get { EnsureComponentCache(); return (_commonEnabledMask & BitDmg) != 0 ? _dmg : ((_commonFallbackMask & BitDmg) != 0 ? FirstSlow("DamageModelComponent", false, null) : null); } }
	public NoitaComponent FastGenomeDataComponent { get { EnsureComponentCache(); return (_commonEnabledMask & BitGenome) != 0 ? _genome : ((_commonFallbackMask & BitGenome) != 0 ? FirstSlow("GenomeDataComponent", false, null) : null); } }

	public bool TryGetFastVelocity(out float x, out float y)
	{
		NoitaComponent velocity = FastVelocityComponent;
		if (velocity == null) {
			x = 0f;
			y = 0f;
			return false;
		}
		if (velocity.TryGetFastVelocity(out x, out y))
			return true;
		if (velocity.Get("mVelocity") is Vec2 v) {
			x = v.X;
			y = v.Y;
			return true;
		}
		x = 0f;
		y = 0f;
		return true;
	}

	public bool TrySetFastVelocity(float x, float y)
	{
		NoitaComponent velocity = FastVelocityComponent;
		if (velocity == null)
			return false;
		if (velocity.TrySetFastVelocity(x, y))
			return true;
		velocity.Set("mVelocity", new Vec2(x, y));
		return true;
	}

	public NoitaComponent First(string type, bool includeDisabled = false, string tag = null)
	{
		if (tag == null) {
			switch (type) {
				case "VelocityComponent":
					EnsureComponentCache();
					if (includeDisabled) return _vel;
					if ((_commonEnabledMask & BitVel) != 0) return _vel;
					if ((_commonFallbackMask & BitVel) == 0) return null;
					break;
				case "ProjectileComponent":
					EnsureComponentCache();
					if (includeDisabled) return _proj;
					if ((_commonEnabledMask & BitProj) != 0) return _proj;
					if ((_commonFallbackMask & BitProj) == 0) return null;
					break;
				case "DamageModelComponent":
					EnsureComponentCache();
					if (includeDisabled) return _dmg;
					if ((_commonEnabledMask & BitDmg) != 0) return _dmg;
					if ((_commonFallbackMask & BitDmg) == 0) return null;
					break;
				case "GenomeDataComponent":
					EnsureComponentCache();
					if (includeDisabled) return _genome;
					if ((_commonEnabledMask & BitGenome) != 0) return _genome;
					if ((_commonFallbackMask & BitGenome) == 0) return null;
					break;
				case "PhysicsBodyComponent":
					EnsureComponentCache();
					if (includeDisabled) return _body1;
					if ((_commonEnabledMask & BitBody1) != 0) return _body1;
					if ((_commonFallbackMask & BitBody1) == 0) return null;
					break;
				case "PhysicsBody2Component":
					EnsureComponentCache();
					if (includeDisabled) return _body2;
					if ((_commonEnabledMask & BitBody2) != 0) return _body2;
					if ((_commonFallbackMask & BitBody2) == 0) return null;
					break;
				case "HitboxComponent":
					EnsureComponentCache();
					if (includeDisabled) return _hitbox;
					if ((_commonEnabledMask & BitHitbox) != 0) return _hitbox;
					if ((_commonFallbackMask & BitHitbox) == 0) return null;
					break;
			}
		}
		return FirstSlow(type, includeDisabled, tag);
	}

	private NoitaComponent FirstSlow(string type, bool includeDisabled, string tag)
	{
		List<NoitaComponent> list = _components;
		for (int i = 0; i < list.Count; i++) {
			NoitaComponent c = list[i];
			if (c.TypeName == type && (includeDisabled || c.Enabled) && (tag == null || c.Tags.Contains(tag))) return c;
		}
		return null;
	}

	public T First<T>() where T : NoitaComponent => First<T>(false);

	/// <summary>Engine-side lookup: the shooting code sets up a projectile's components even while they are disabled.</summary>
	public T First<T>(bool includeDisabled) where T : NoitaComponent
	{
		List<NoitaComponent> list = _components;
		for (int i = 0; i < list.Count; i++) {
			NoitaComponent c = list[i];
			if (c is T found && (includeDisabled || c.Enabled)) return found;
		}
		return null;
	}

	public NoitaEntity Root
	{
		get {
			NoitaEntity e = this;
			while (e.Parent != null)
				e = e.Parent;
			return e;
		}
	}

	public void AddChild(NoitaEntity child)
	{
		World?.CheckRegistry(child.World);
		NoitaEntity oldParent = child.Parent;
		NoitaEntity oldRoot = oldParent?.Root;
		if (oldParent is { HasChildren: true }) {
			oldParent.Children.Remove(child);
			if (oldParent != this) {
				oldParent.NotifyHitboxDirty();
				if (oldRoot != null && oldRoot != oldParent)
					oldRoot.NotifyHitboxDirty();
			}
		}
		child.Parent = this;
		Children.Add(child);
		child.NotifyHitboxDirty();
		NotifyHitboxDirty();
		NoitaEntity newRoot = Root;
		if (newRoot != this)
			newRoot.NotifyHitboxDirty();
	}

	public override string ToString() => $"Entity#{Id}({(Name.Length > 0 ? Name : FilePath)})";
}
