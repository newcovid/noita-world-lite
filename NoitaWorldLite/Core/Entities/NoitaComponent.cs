using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace NoitaWorld.Core.Entities;

/// <summary>Two floats, used for vec2 / ivec2 / ValueRange style fields.</summary>
public readonly record struct Vec2(float X, float Y)
{
	public override string ToString() => $"{X.ToString(CultureInfo.InvariantCulture)},{Y.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>
/// A component instance: a type name plus a bag of named field values (seeded from the schema defaults and the XML).
/// Nested config objects (config_explosion, damage_by_type, ...) are stored as child field bags in <see cref="Objects"/>.
/// Subclasses implement behaviour and may proxy fields to live host state by overriding Get/Set.
/// </summary>
public class NoitaComponent
{
	private static readonly Dictionary<string, object> EmptyFields = new(0, StringComparer.Ordinal);
	private static readonly Dictionary<string, Dictionary<string, object>> EmptyObjects = new(0, StringComparer.Ordinal);

	private sealed class RareState
	{
		internal Guid PersistentId;
		internal bool HasPersistentId;
		internal Dictionary<string, Dictionary<string, object>> Objects;
		internal Dictionary<string, Dictionary<string, object>> ObjectOverrides;
		internal Dictionary<string, Dictionary<string, object>> AuthoredObjects;
		internal string OoGroup, OoKey0, OoKey1;
		internal object OoVal0, OoVal1;
		internal byte OoCount;
		internal NoitaWorld.Core.Physics.DamageModelCellScan.Sample DamageScanSample;
		internal NoitaWorld.Core.Physics.MaterialDamageScan MaterialScanState;
		internal HitboxCache HitboxCache;
		internal CastCallback CastInvocation;
		internal Action EnsureAddedCallback;
		internal Action UpdateCallback;
	}
	private RareState _rare;

	public Guid PersistentId
	{
		get {
			var r = _rare ??= new RareState();
			if (!r.HasPersistentId) {
				r.PersistentId = Guid.NewGuid();
				r.HasPersistentId = true;
			}
			return r.PersistentId;
		}
		internal set {
			var r = _rare ??= new RareState();
			r.PersistentId = value;
			r.HasPersistentId = true;
		}
	}
	public int Id { get; internal set; }
	public string TypeName { get; }
	public NoitaEntity Entity { get; internal set; }
	internal int ProfileSlot = -1;
	internal bool IsRegisteredInWorld { get; set; }
	private bool _enabled = true;
	public bool Enabled
	{
		get => _enabled;
		set {
			if (_enabled == value)
				return;
			_enabled = value;
			if (Entity != null) {
				Entity.ComponentCacheDirty = true;
				Entity.ComponentStateVersion++;
			}
			NotifyHitboxDirty();
			if (_added)
				OnEnabledChanged(value);
		}
	}
	private void NotifyHitboxDirty()
	{
		if (Entity?.World is not { } w)
			return;
		if (TypeName == "HitboxComponent") {
			w.HitboxVersion++;
			w.NotifyHitboxDirtied(Entity);
			return;
		}
		if (TypeName is "GenomeDataComponent" or "GameEffectComponent") {
			if (Entity.HitboxCount > 0) {
				w.HitboxVersion++;
				w.NotifyHitboxDirtied(Entity);
			}
			if (TypeName == "GameEffectComponent" && Entity.Root is { HitboxCount: > 0 } root && root != Entity && root.World is { } rw) {
				rw.HitboxVersion++;
				rw.NotifyHitboxDirtied(root);
			}
		}
	}
	private HashSet<string> _tags;
	private string[] _authoredTags;
	public ComponentTags Tags => new(this);

	internal int TagCount => _tags != null ? _tags.Count : (_authoredTags != null ? _authoredTags.Length : 0);

	internal bool HasComponentTag(string tag)
	{
		if (tag == null) return false;
		if (_tags != null) return _tags.Contains(tag);
		if (_authoredTags is { } authored) {
			for (int i = 0; i < authored.Length; i++)
				if (string.Equals(authored[i], tag, StringComparison.Ordinal))
					return true;
		}
		return false;
	}

	internal HashSet<string> MaterializeTags()
	{
		if (_tags != null)
			return _tags;
		var set = _authoredTags != null
			? new HashSet<string>(_authoredTags, StringComparer.Ordinal)
			: new HashSet<string>(StringComparer.Ordinal);
		_authoredTags = null;
		_tags = set;
		return set;
	}

	internal bool AddComponentTag(string tag) => MaterializeTags().Add(tag);

	internal bool RemoveComponentTag(string tag)
	{
		if (_tags == null) {
			if (!HasComponentTag(tag))
				return false;
		}
		return MaterializeTags().Remove(tag);
	}

	internal void ClearComponentTags()
	{
		_tags?.Clear();
		_authoredTags = null;
	}

	internal void UnionComponentTags(IEnumerable<string> tags)
	{
		if (tags == null) return;
		if (_tags == null && tags is ICollection<string> col && col.Count == 0)
			return;
		if (_tags == null && tags is IReadOnlyCollection<string> rcol && rcol.Count == 0)
			return;
		foreach (string t in tags)
			MaterializeTags().Add(t);
	}

	internal bool OverlapsComponentTags(IEnumerable<string> other)
	{
		if (other == null || TagCount == 0)
			return false;
		if (_tags != null)
			return _tags.Overlaps(other);
		foreach (string t in other)
			if (HasComponentTag(t))
				return true;
		return false;
	}

	internal bool SetEqualsComponentTags(IEnumerable<string> other)
	{
		if (other == null)
			return false;
		if (_tags != null)
			return _tags.SetEquals(other);
		if (_authoredTags == null)
			return !other.Any();
		return new HashSet<string>(_authoredTags, StringComparer.Ordinal).SetEquals(other);
	}

	internal void CopyComponentTagsTo(string[] array, int arrayIndex)
	{
		if (_tags != null) {
			_tags.CopyTo(array, arrayIndex);
			return;
		}
		if (_authoredTags != null)
			Array.Copy(_authoredTags, 0, array, arrayIndex, _authoredTags.Length);
	}

	internal ComponentTags.Enumerator EnumerateComponentTags() => new(_authoredTags, _tags);

	internal void SeedAuthoredTags(string[] tags)
	{
		if (tags == null || tags.Length == 0)
			return;
		if (_tags == null && _authoredTags == null) {
			_authoredTags = tags;
			return;
		}
		var set = MaterializeTags();
		for (int i = 0; i < tags.Length; i++)
			set.Add(tags[i]);
	}
	internal uint FieldVersion { get; private set; }
	internal bool HasDirectFieldBagAccess { get; private set; }
	private sealed class HitboxCache
	{
		internal uint Version = uint.MaxValue;
		internal Vec2 Offset;
		internal float MinX, MinY, MaxX, MaxY;
	}
	internal NoitaWorld.Core.Physics.DamageModelCellScan.Sample DamageScanSample
	{
		get => _rare?.DamageScanSample;
		set {
			if (value == null) {
				if (_rare != null) _rare.DamageScanSample = null;
			}
			else {
				(_rare ??= new RareState()).DamageScanSample = value;
			}
		}
	}
	internal NoitaWorld.Core.Physics.MaterialDamageScan MaterialScanState
	{
		get => _rare?.MaterialScanState;
		set {
			if (value == null) {
				if (_rare != null) _rare.MaterialScanState = null;
			}
			else {
				(_rare ??= new RareState()).MaterialScanState = value;
			}
		}
	}

	internal void GetLocalHitboxBounds(out Vec2 offset, out float minX, out float minY, out float maxX, out float maxY)
	{
		var cache = _rare?.HitboxCache;
		if (!HasDirectFieldBagAccess && cache != null && cache.Version == FieldVersion) {
			offset = cache.Offset;
			minX = cache.MinX;
			minY = cache.MinY;
			maxX = cache.MaxX;
			maxY = cache.MaxY;
			return;
		}
		offset = V("offset");
		minX = F("aabb_min_x", -5);
		minY = F("aabb_min_y", -5);
		maxX = F("aabb_max_x", 5);
		maxY = F("aabb_max_y", 5);
		if (!HasDirectFieldBagAccess) {
			var r = _rare ??= new RareState();
			cache = r.HitboxCache ??= new HitboxCache();
			cache.Offset = offset;
			cache.MinX = minX;
			cache.MinY = minY;
			cache.MaxX = maxX;
			cache.MaxY = maxY;
			cache.Version = FieldVersion;
		}
	}
	private Dictionary<string, object> _fields;
	private Dictionary<string, object> _authoredFields;
	private string _ovKey0, _ovKey1;
	private object _ovVal0, _ovVal1;
	private byte _ovCount;

	private bool TryGetInlineField(string field, out object value)
	{
		byte n = _ovCount;
		if (n > 0) {
			if (string.Equals(_ovKey0, field, StringComparison.Ordinal)) { value = _ovVal0; return true; }
			if (n > 1 && string.Equals(_ovKey1, field, StringComparison.Ordinal)) { value = _ovVal1; return true; }
		}
		value = null;
		return false;
	}

	private void FlushInlineFields(Dictionary<string, object> target)
	{
		byte n = _ovCount;
		if (n == 0) return;
		target[_ovKey0] = _ovVal0;
		if (n > 1) target[_ovKey1] = _ovVal1;
		_ovCount = 0;
		_ovKey0 = _ovKey1 = null;
		_ovVal0 = _ovVal1 = null;
	}

	private (string Key, object Value) GetInlineSlot(int index) => index == 0 ? (_ovKey0, _ovVal0) : (_ovKey1, _ovVal1);

	public Dictionary<string, object> Fields
	{
		get {
			DamageScanSample?.Flush(this);
			OnBeforeFieldBagRead();
			HasDirectFieldBagAccess = true;
			FieldVersion++;
			if (Entity != null) {
				Entity.RenderMask = 0;
				NotifyHitboxDirty();
			}
			return MaterializeFields();
		}
	}

	private Dictionary<string, object> MaterializeFields()
	{
		if (_authoredFields == null) {
			if (_fields == null) {
				_fields = new(4, StringComparer.Ordinal);
				FlushInlineFields(_fields);
			}
			return _fields;
		}
		// The public bag can be changed directly. Materialize this instance's complete
		// field order and overlays before exposing it.
		var fields = new Dictionary<string, object>(_authoredFields, StringComparer.Ordinal);
		if (_ovCount > 0)
			FlushInlineFields(fields);
		else if (_fields != null)
			foreach (var (key, value) in _fields) fields[key] = value;
		_authoredFields = null;
		return _fields = fields;
	}

	/// <summary>Zero-allocation read-only view over authored or instance fields without cloning <see cref="_authoredFields"/>.</summary>
	internal Dictionary<string, object> PeekFields()
	{
		DamageScanSample?.Flush(this);
		OnBeforeFieldBagRead();
		if (_fields == null && _ovCount == 0) return _authoredFields ?? EmptyFields;
		if (_authoredFields == null && _ovCount == 0) return _fields;
		return MaterializeFields();
	}

	internal Dictionary<string, object> TryPeekSingleFieldDictionary()
	{
		DamageScanSample?.Flush(this);
		OnBeforeFieldBagRead();
		if (_ovCount > 0) return null;
		return _fields == null ? (_authoredFields ?? EmptyFields) :
			_authoredFields == null ? _fields : null;
	}

	internal object PeekRawField(string field)
	{
		DamageScanSample?.Flush(this);
		OnBeforeFieldBagRead();
		if (_fields != null) {
			if (_fields.TryGetValue(field, out var value)) return value;
		}
		else if (_ovCount > 0 && TryGetInlineField(field, out var ov)) {
			return ov;
		}
		return _authoredFields != null && _authoredFields.TryGetValue(field, out var authoredValue) ? authoredValue : null;
	}

	internal int FieldCount
	{
		get {
			DamageScanSample?.Flush(this);
			OnBeforeFieldBagRead();
			if (_authoredFields == null) return _fields != null ? _fields.Count : _ovCount;
			if (_fields == null) {
				int inlineExtra = _authoredFields.Count;
				if (_ovCount > 0) {
					if (!_authoredFields.ContainsKey(_ovKey0)) inlineExtra++;
					if (_ovCount > 1 && !_authoredFields.ContainsKey(_ovKey1)) inlineExtra++;
				}
				return inlineExtra;
			}
			int count = _authoredFields.Count;
			foreach (string key in _fields.Keys)
				if (!_authoredFields.ContainsKey(key))
					count++;
			return count;
		}
	}

	internal ReadOnlyFieldsEnumerable EnumerateFields()
	{
		DamageScanSample?.Flush(this);
		OnBeforeFieldBagRead();
		return new(this, _authoredFields, _fields, _ovCount);
	}

	internal readonly struct ReadOnlyFieldsEnumerable(
		NoitaComponent owner,
		Dictionary<string, object> authored,
		Dictionary<string, object> owned,
		byte ovCount)
	{
		public Enumerator GetEnumerator() => new(owner, authored, owned, ovCount);

		internal struct Enumerator
		{
			private readonly NoitaComponent _owner;
			private readonly Dictionary<string, object> _authored;
			private readonly Dictionary<string, object> _owned;
			private Dictionary<string, object>.Enumerator _enum;
			private readonly byte _ovCount;
			private byte _ovIndex;
			private byte _phase;
			private KeyValuePair<string, object> _current;

			internal Enumerator(NoitaComponent owner, Dictionary<string, object> authored, Dictionary<string, object> owned, byte ovCount)
			{
				_owner = owner;
				_authored = authored;
				_owned = owned;
				_ovCount = ovCount;
				_ovIndex = 0;
				_current = default;
				if (authored != null) {
					_enum = authored.GetEnumerator();
					_phase = 0;
				}
				else if (owned != null) {
					_enum = owned.GetEnumerator();
					_phase = 1;
				}
				else if (ovCount > 0) {
					_enum = EmptyFields.GetEnumerator();
					_phase = 2;
				}
				else {
					_enum = EmptyFields.GetEnumerator();
					_phase = 3;
				}
			}

			public readonly KeyValuePair<string, object> Current => _current;

			public bool MoveNext()
			{
				while (true) {
					if (_phase == 0) {
						if (_enum.MoveNext()) {
							var cur = _enum.Current;
							if (_owned != null && _owned.TryGetValue(cur.Key, out var overrideValue))
								_current = new(cur.Key, overrideValue);
							else if (_ovCount > 0 && _owner.TryGetInlineField(cur.Key, out var inlineValue))
								_current = new(cur.Key, inlineValue);
							else
								_current = cur;
							return true;
						}
						if (_owned != null) {
							_enum = _owned.GetEnumerator();
							_phase = 1;
							continue;
						}
						if (_ovCount > 0) {
							_phase = 2;
							continue;
						}
						_phase = 3;
						return false;
					}
					if (_phase == 1) {
						while (_enum.MoveNext()) {
							var cur = _enum.Current;
							if (_authored != null && _authored.ContainsKey(cur.Key))
								continue;
							_current = cur;
							return true;
						}
						_phase = 3;
						return false;
					}
					if (_phase == 2) {
						while (_ovIndex < _ovCount) {
							var pair = _owner.GetInlineSlot(_ovIndex++);
							if (_authored != null && _authored.ContainsKey(pair.Key))
								continue;
							_current = new(pair.Key, pair.Value);
							return true;
						}
						_phase = 3;
						return false;
					}
					return false;
				}
			}
		}
	}

	public Dictionary<string, Dictionary<string, object>> Objects
	{
		get {
			HasDirectFieldBagAccess = true;
			FieldVersion++;
			return MaterializeObjects(_rare ??= new RareState());
		}
	}

	private static Dictionary<string, Dictionary<string, object>> MaterializeObjects(RareState r)
	{
		if (r.AuthoredObjects == null && r.ObjectOverrides == null && r.OoCount == 0)
			return r.Objects ??= new(4, StringComparer.Ordinal);
		int est = (r.AuthoredObjects?.Count ?? 0) + (r.ObjectOverrides?.Count ?? 0) + (r.Objects?.Count ?? 0) + (r.OoCount > 0 ? 1 : 0);
		var merged = r.Objects ?? new Dictionary<string, Dictionary<string, object>>(est, StringComparer.Ordinal);
		if (r.AuthoredObjects != null) {
			foreach (var (name, authoredBag) in r.AuthoredObjects) {
				if (!merged.ContainsKey(name))
					merged[name] = new Dictionary<string, object>(authoredBag, StringComparer.Ordinal);
			}
			r.AuthoredObjects = null;
		}
		if (r.OoCount > 0) {
			if (!merged.TryGetValue(r.OoGroup, out var target))
				merged[r.OoGroup] = target = new Dictionary<string, object>(r.OoCount, StringComparer.Ordinal);
			target[r.OoKey0] = r.OoVal0;
			if (r.OoCount > 1) target[r.OoKey1] = r.OoVal1;
			r.OoCount = 0;
			r.OoGroup = r.OoKey0 = r.OoKey1 = null;
			r.OoVal0 = r.OoVal1 = null;
		}
		if (r.ObjectOverrides != null) {
			foreach (var (name, ovBag) in r.ObjectOverrides) {
				if (!merged.TryGetValue(name, out var target))
					merged[name] = target = new Dictionary<string, object>(ovBag.Count, StringComparer.Ordinal);
				foreach (var (k, v) in ovBag)
					target[k] = v;
			}
			r.ObjectOverrides = null;
		}
		return r.Objects = merged;
	}

	internal bool HasObject(string obj)
	{
		RareState r = _rare;
		if (r == null) return false;
		return (r.Objects != null && r.Objects.ContainsKey(obj)) ||
			(r.OoCount > 0 && string.Equals(r.OoGroup, obj, StringComparison.Ordinal)) ||
			(r.ObjectOverrides != null && r.ObjectOverrides.ContainsKey(obj)) ||
			(r.AuthoredObjects != null && r.AuthoredObjects.ContainsKey(obj));
	}

	internal bool TryPeekObject(string obj, out Dictionary<string, object> bag) =>
		TryPeekObject(obj, out bag, out _);

	internal bool TryPeekObject(string obj, out Dictionary<string, object> bag, out bool isImmutableAuthored)
	{
		RareState r = _rare;
		if (r == null) {
			bag = null;
			isImmutableAuthored = false;
			return false;
		}
		if (r.Objects != null && r.Objects.TryGetValue(obj, out bag)) {
			isImmutableAuthored = false;
			return true;
		}
		if (r.OoCount > 0 && string.Equals(r.OoGroup, obj, StringComparison.Ordinal)) {
			var target = r.AuthoredObjects != null && r.AuthoredObjects.TryGetValue(obj, out var authBag)
				? new Dictionary<string, object>(authBag, StringComparer.Ordinal)
				: new Dictionary<string, object>(r.OoCount, StringComparer.Ordinal);
			target[r.OoKey0] = r.OoVal0;
			if (r.OoCount > 1) target[r.OoKey1] = r.OoVal1;
			r.OoCount = 0;
			r.OoGroup = r.OoKey0 = r.OoKey1 = null;
			r.OoVal0 = r.OoVal1 = null;
			(r.Objects ??= new(4, StringComparer.Ordinal))[obj] = target;
			bag = target;
			isImmutableAuthored = false;
			return true;
		}
		if (r.ObjectOverrides != null && r.ObjectOverrides.TryGetValue(obj, out var ovBag)) {
			var target = r.AuthoredObjects != null && r.AuthoredObjects.TryGetValue(obj, out var authBag)
				? new Dictionary<string, object>(authBag, StringComparer.Ordinal)
				: new Dictionary<string, object>(ovBag.Count, StringComparer.Ordinal);
			foreach (var (k, v) in ovBag)
				target[k] = v;
			r.ObjectOverrides.Remove(obj);
			if (r.ObjectOverrides.Count == 0) r.ObjectOverrides = null;
			(r.Objects ??= new(4, StringComparer.Ordinal))[obj] = target;
			bag = target;
			isImmutableAuthored = false;
			return true;
		}
		if (r.AuthoredObjects != null && r.AuthoredObjects.TryGetValue(obj, out bag)) {
			isImmutableAuthored = true;
			return true;
		}
		bag = null;
		isImmutableAuthored = false;
		return false;
	}

	internal Dictionary<string, Dictionary<string, object>> TryGetSingleAuthoredObjectMap(string obj)
	{
		RareState r = _rare;
		return r != null && r.Objects == null && r.OoCount == 0 && r.ObjectOverrides == null &&
			r.AuthoredObjects is { Count: 1 } && r.AuthoredObjects.ContainsKey(obj) ? r.AuthoredObjects : null;
	}

	internal int ObjectCount
	{
		get {
			RareState r = _rare;
			if (r == null) return 0;
			if (r.ObjectOverrides != null)
				return MaterializeObjects(r).Count;
			if (r.OoCount > 0) {
				if (r.AuthoredObjects == null) return 1;
				return r.AuthoredObjects.ContainsKey(r.OoGroup) ? r.AuthoredObjects.Count : r.AuthoredObjects.Count + 1;
			}
			if (r.AuthoredObjects == null) return r.Objects?.Count ?? 0;
			if (r.Objects == null) return r.AuthoredObjects.Count;
			int count = r.AuthoredObjects.Count;
			foreach (string key in r.Objects.Keys)
				if (!r.AuthoredObjects.ContainsKey(key))
					count++;
			return count;
		}
	}

	internal ReadOnlyObjectsEnumerable PeekObjects()
	{
		RareState r = _rare;
		if (r == null) return new(null, null);
		if (r.OoCount > 0 || r.ObjectOverrides != null)
			MaterializeObjects(r);
		return new(r.AuthoredObjects, r.Objects);
	}

	internal readonly struct ReadOnlyObjectsEnumerable(
		Dictionary<string, Dictionary<string, object>> authored,
		Dictionary<string, Dictionary<string, object>> owned)
	{
		public Enumerator GetEnumerator() => new(authored, owned);

		internal struct Enumerator
		{
			private readonly Dictionary<string, Dictionary<string, object>> _authored;
			private readonly Dictionary<string, Dictionary<string, object>> _owned;
			private Dictionary<string, Dictionary<string, object>>.Enumerator _enum;
			private byte _phase;

			internal Enumerator(Dictionary<string, Dictionary<string, object>> authored, Dictionary<string, Dictionary<string, object>> owned)
			{
				_authored = authored;
				_owned = owned;
				_Current = default;
				if (authored != null) {
					_enum = authored.GetEnumerator();
					_phase = 0;
				}
				else if (owned != null) {
					_enum = owned.GetEnumerator();
					_phase = 1;
				}
				else {
					_enum = EmptyObjects.GetEnumerator();
					_phase = 2;
				}
			}

			private KeyValuePair<string, Dictionary<string, object>> _Current;
			public readonly KeyValuePair<string, Dictionary<string, object>> Current => _Current;

			public bool MoveNext()
			{
				while (true) {
					if (_phase == 0) {
						if (_enum.MoveNext()) {
							var cur = _enum.Current;
							if (_owned != null && _owned.TryGetValue(cur.Key, out var overrideBag))
								_Current = new(cur.Key, overrideBag);
							else
								_Current = cur;
							return true;
						}
						if (_owned != null) {
							_enum = _owned.GetEnumerator();
							_phase = 1;
							continue;
						}
						_phase = 2;
						return false;
					}
					if (_phase == 1) {
						while (_enum.MoveNext()) {
							var cur = _enum.Current;
							if (_authored != null && _authored.ContainsKey(cur.Key))
								continue;
							_Current = cur;
							return true;
						}
						_phase = 2;
						return false;
					}
					return false;
				}
			}
		}
	}

	public NoitaComponent(string typeName) => TypeName = typeName;

	public EntityWorld World => Entity?.World;
	// A phase can retain a removed component until its captured callback finishes.
	internal sealed class CastCallback(CastEventKey key)
	{
		internal readonly CastEventKey Key = key;
		internal uint Added = 0, Updated = 0, Died = 0;
	}
	internal CastCallback CastInvocation
	{
		get => _rare?.CastInvocation;
		set {
			if (value == null) {
				if (_rare != null) _rare.CastInvocation = null;
			}
			else {
				(_rare ??= new RareState()).CastInvocation = value;
			}
		}
	}

	private static readonly ConcurrentDictionary<Type, bool> FrameUpdateOverrides = new();
	private static readonly Func<Type, bool> ComputeFrameUpdate = static t =>
		t.GetMethod(nameof(Update), BindingFlags.Public | BindingFlags.Instance)!.DeclaringType != typeof(NoitaComponent);
	private byte _hasFrameUpdate;

	internal bool HasFrameUpdate => (_hasFrameUpdate != 0
		? _hasFrameUpdate
		: (_hasFrameUpdate = FrameUpdateOverrides.GetOrAdd(GetType(), ComputeFrameUpdate) ? (byte)2 : (byte)1)) == 2;

	public virtual bool RunsInEntityBatch => HasFrameUpdate;

	public virtual bool UsesTerrainScope => true;

	protected virtual void OnBeforeFieldBagRead() { }

	private bool _added;
	internal Action EnsureAddedCallback => (_rare ??= new RareState()).EnsureAddedCallback ??= EnsureAdded;
	internal Action UpdateCallback => (_rare ??= new RareState()).UpdateCallback ??= Update;
	/// <summary>Persistence may restore completed one-time initialization for Lua/Ability components.</summary>
	internal bool LifecycleAdded { get => _added; set => _added = value; }

	/// <summary>Most disabled components initialize on their first enabled frame.</summary>
	protected virtual bool InitializeWhileDisabled => false;
	/// <summary>Initializes once after assembly; native registration hooks may also run while disabled.</summary>
	public void EnsureAdded()
	{
		if (_added || !Enabled && !InitializeWhileDisabled)
			return;
		_added = true;
		OnAdded();
	}

	// ---- lifecycle hooks for behaviour subclasses (driven by the host runtime) ----
	/// <summary>Called once after the owning entity is fully built (all components present).</summary>
	public virtual void OnAdded() { }
	protected virtual void OnEnabledChanged(bool enabled) { }
	/// <summary>Called every frame while the component is enabled.</summary>
	public virtual void Update() { }
	/// <summary>Called when the owning entity dies (before removal).</summary>
	public virtual void OnEntityDeath() { }
	/// <summary>The entity died in Noita's sense (<see cref="EntityWorld.SendDeath"/>), before it goes or becomes a wreck.</summary>
	public virtual void OnDeathMessage() { }

	/// <summary>The entity leaves the simulated world without dying (stashed for later): free what the host holds for
	/// it, but no death effects.</summary>
	public virtual void OnUnloaded() { }

	// The factory owns this dictionary and stops mutating it before seeding instances.
	internal void SeedAuthoredFields(Dictionary<string, object> fields)
	{
		if (_fields == null && _ovCount == 0) _authoredFields = fields;
		else {
			if (_fields == null) {
				_fields = new(Math.Max(4, (int)_ovCount), StringComparer.Ordinal);
				FlushInlineFields(_fields);
			}
			foreach (var (key, value) in fields) _fields[key] = value;
		}
		FieldVersion++;
	}

	internal void SeedAuthored(
		Dictionary<string, object> fields,
		Dictionary<string, Dictionary<string, object>> objects,
		string[] tags,
		bool? enabled)
	{
		if (_fields == null && _ovCount == 0) _authoredFields = fields;
		else {
			if (_fields == null) {
				_fields = new(Math.Max(4, (int)_ovCount), StringComparer.Ordinal);
				FlushInlineFields(_fields);
			}
			foreach (var (key, value) in fields) _fields[key] = value;
		}
		if (objects != null && objects.Count > 0) {
			var r = _rare ??= new RareState();
			if (r.Objects == null && r.OoCount == 0 && r.ObjectOverrides == null) r.AuthoredObjects = objects;
			else {
				var merged = MaterializeObjects(r);
				foreach (var (obj, bag) in objects)
					merged[obj] = new Dictionary<string, object>(bag, StringComparer.Ordinal);
			}
		}
		if (tags != null && tags.Length > 0) {
			if (_tags == null && _authoredTags == null) {
				_authoredTags = tags;
			}
			else {
				var set = MaterializeTags();
				for (int i = 0; i < tags.Length; i++)
					set.Add(tags[i]);
			}
		}
		if (enabled is bool enabledVal && _enabled != enabledVal) {
			_enabled = enabledVal;
		}
		FieldVersion++;
	}

	internal void SeedAuthoredObjects(Dictionary<string, Dictionary<string, object>> objects)
	{
		if (objects == null || objects.Count == 0) return;
		var r = _rare ??= new RareState();
		if (r.Objects == null && r.OoCount == 0 && r.ObjectOverrides == null) r.AuthoredObjects = objects;
		else {
			var merged = MaterializeObjects(r);
			foreach (var (obj, bag) in objects)
				merged[obj] = new Dictionary<string, object>(bag, StringComparer.Ordinal);
		}
		FieldVersion++;
	}

	public virtual bool TryGetFastVelocity(out float x, out float y)
	{
		x = 0f;
		y = 0f;
		return false;
	}

	public virtual bool TrySetFastVelocity(float x, float y) => false;

	public virtual object Get(string field)
	{
		if (!HasDirectFieldBagAccess && DamageScanSample is { DirtyCheck: true } ds) {
			switch (field) {
				case "mLastCheckX": return ds.LastCheckX;
				case "mLastCheckY": return ds.LastCheckY;
				case "mLastCheckTime": return ds.LastCheckTime;
			}
		}
		if (_fields != null) {
			if (_fields.TryGetValue(field, out var value)) return value;
		}
		else if (_ovCount > 0 && TryGetInlineField(field, out var ovValue)) {
			return ovValue;
		}
		return _authoredFields != null && _authoredFields.TryGetValue(field, out var authoredValue) ? authoredValue : null;
	}

	public virtual void Set(string field, object value)
	{
		if (DamageScanSample is { DirtyCheck: true } ds && field is "mLastCheckX" or "mLastCheckY" or "mLastCheckTime")
			ds.Flush(this);
		if (_fields != null) {
			_fields[field] = value;
		}
		else {
			byte n = _ovCount;
			if (n > 0 && string.Equals(_ovKey0, field, StringComparison.Ordinal)) {
				_ovVal0 = value;
			}
			else if (n > 1 && string.Equals(_ovKey1, field, StringComparison.Ordinal)) {
				_ovVal1 = value;
			}
			else if (n < 2) {
				if (n == 0) { _ovKey0 = field; _ovVal0 = value; }
				else { _ovKey1 = field; _ovVal1 = value; }
				_ovCount = (byte)(n + 1);
			}
			else {
				var fields = new Dictionary<string, object>(4, StringComparer.Ordinal);
				FlushInlineFields(fields);
				fields[field] = value;
				_fields = fields;
			}
		}
		FieldVersion++;
		NotifyHitboxDirty();
	}

	internal void SetSeedField(string field, object value)
	{
		if (_fields != null) {
			_fields[field] = value;
		}
		else {
			byte n = _ovCount;
			if (n > 0 && string.Equals(_ovKey0, field, StringComparison.Ordinal)) {
				_ovVal0 = value;
			}
			else if (n > 1 && string.Equals(_ovKey1, field, StringComparison.Ordinal)) {
				_ovVal1 = value;
			}
			else if (n < 2) {
				if (n == 0) { _ovKey0 = field; _ovVal0 = value; }
				else { _ovKey1 = field; _ovVal1 = value; }
				_ovCount = (byte)(n + 1);
			}
			else {
				var fields = new Dictionary<string, object>(4, StringComparer.Ordinal);
				FlushInlineFields(fields);
				fields[field] = value;
				_fields = fields;
			}
		}
		FieldVersion++;
	}

	public virtual object GetObjectField(string obj, string field)
	{
		RareState r = _rare;
		if (r == null) return null;
		if (r.Objects != null && r.Objects.TryGetValue(obj, out var bag))
			return bag.TryGetValue(field, out var value) ? value : null;
		if (r.OoCount > 0 && string.Equals(r.OoGroup, obj, StringComparison.Ordinal)) {
			if (string.Equals(r.OoKey0, field, StringComparison.Ordinal)) return r.OoVal0;
			if (r.OoCount > 1 && string.Equals(r.OoKey1, field, StringComparison.Ordinal)) return r.OoVal1;
		}
		else if (r.ObjectOverrides != null && r.ObjectOverrides.TryGetValue(obj, out var ov) && ov.TryGetValue(field, out var ovValue)) {
			return ovValue;
		}
		return r.AuthoredObjects != null && r.AuthoredObjects.TryGetValue(obj, out var authored) && authored.TryGetValue(field, out var authoredValue)
			? authoredValue
			: null;
	}

	public virtual void SetObjectField(string obj, string field, object value)
	{
		var r = _rare ??= new RareState();
		if (r.Objects != null) {
			if (!r.Objects.TryGetValue(obj, out var bag)) {
				bag = r.AuthoredObjects != null && r.AuthoredObjects.TryGetValue(obj, out var authored)
					? new Dictionary<string, object>(authored, StringComparer.Ordinal)
					: new Dictionary<string, object>(4, StringComparer.Ordinal);
				if (r.ObjectOverrides != null && r.ObjectOverrides.Remove(obj, out var existingOv)) {
					foreach (var (k, v) in existingOv)
						bag[k] = v;
					if (r.ObjectOverrides.Count == 0) r.ObjectOverrides = null;
				}
				r.Objects[obj] = bag;
			}
			bag[field] = value;
			FieldVersion++;
			return;
		}
		if (r.ObjectOverrides == null) {
			byte n = r.OoCount;
			if (n == 0) {
				r.OoGroup = obj;
				r.OoKey0 = field;
				r.OoVal0 = value;
				r.OoCount = 1;
				FieldVersion++;
				return;
			}
			if (string.Equals(r.OoGroup, obj, StringComparison.Ordinal)) {
				if (string.Equals(r.OoKey0, field, StringComparison.Ordinal)) {
					r.OoVal0 = value;
					FieldVersion++;
					return;
				}
				if (n == 1) {
					r.OoKey1 = field;
					r.OoVal1 = value;
					r.OoCount = 2;
					FieldVersion++;
					return;
				}
				if (string.Equals(r.OoKey1, field, StringComparison.Ordinal)) {
					r.OoVal1 = value;
					FieldVersion++;
					return;
				}
			}
			var overrides = r.ObjectOverrides = new(4, StringComparer.Ordinal);
			var firstBag = new Dictionary<string, object>(4, StringComparer.Ordinal);
			firstBag[r.OoKey0] = r.OoVal0;
			if (n > 1) firstBag[r.OoKey1] = r.OoVal1;
			overrides[r.OoGroup] = firstBag;
			r.OoCount = 0;
			r.OoGroup = r.OoKey0 = r.OoKey1 = null;
			r.OoVal0 = r.OoVal1 = null;
		}
		if (!r.ObjectOverrides.TryGetValue(obj, out var ovBag))
			r.ObjectOverrides[obj] = ovBag = new Dictionary<string, object>(4, StringComparer.Ordinal);
		ovBag[field] = value;
		FieldVersion++;
	}

	// Typed convenience accessors (tolerant of strings/numbers coming from XML or Lua).
	public float F(string field, float fallback = 0) => ToFloat(Get(field), fallback);
	public int I(string field, int fallback = 0) => Get(field) switch {
		null => fallback,
		int value => value,
		double value => (int)Math.Round(value),
		float value => (int)Math.Round(value),
		long value => unchecked((int)value),
		var value => (int)Math.Round(ToFloat(value, fallback)),
	};
	public bool B(string field, bool fallback = false) => ToBool(Get(field), fallback);
	/// <summary>A double member (Noita's doubles keep their precision here).</summary>
	public double D(string field, double fallback = 0) => ToDouble(Get(field), fallback);
	public static double ToDouble(object value, double fallback = 0) => value switch {
		null => fallback,
		double d => d,
		int i => i,
		long l => l,
		uint u => u,
		string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double r) => r,
		var v => ToFloat(v, (float)fallback),
	};
	/// <summary>A 32-bit colour or id (a script's number keeps all its bits here; a float would not).</summary>
	public uint U(string field, uint fallback = 0) => Get(field) switch {
		uint u => u,
		int i => unchecked((uint)i),
		long l => unchecked((uint)l),
		double d => unchecked((uint)(long)d),
		float f => unchecked((uint)(long)f),
		string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long r) => unchecked((uint)r),
		_ => fallback,
	};
	public string S(string field, string fallback = "") => Get(field) switch {
		null => fallback,
		string s => s,
		var v => Convert.ToString(v, CultureInfo.InvariantCulture),
	};
	public Vec2 V(string field) => Get(field) is Vec2 v ? v : default;

	public float OF(string obj, string field, float fallback = 0) => ToFloat(GetObjectField(obj, field), fallback);
	public bool OB(string obj, string field, bool fallback = false) => ToBool(GetObjectField(obj, field), fallback);
	public string OS(string obj, string field, string fallback = "") => GetObjectField(obj, field) switch {
		null => fallback,
		string s => s,
		var v => Convert.ToString(v, CultureInfo.InvariantCulture),
	};

	public static float ToFloat(object v, float fallback = 0) => v switch {
		null => fallback,
		float f => f,
		double d => (float)d,
		int i => i,
		long l => l,
		uint u => u,
		bool b => b ? 1 : 0,
		Vec2 v2 => v2.X,
		string s when float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float r) => r,
		_ => fallback,
	};

	public static bool ToBool(object v, bool fallback = false) => v switch {
		null => fallback,
		bool b => b,
		int i => i != 0,
		float f => f != 0f,
		double d => d != 0d,
		string s => s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase),
		_ => ToFloat(v) != 0,
	};

	public override string ToString() => $"{TypeName}#{Id}";
}

public readonly struct ComponentTags : IReadOnlyCollection<string>, ICollection<string>
{
	private readonly NoitaComponent _owner;
	internal ComponentTags(NoitaComponent owner) => _owner = owner;

	public int Count => _owner.TagCount;
	public bool IsReadOnly => false;
	public bool Contains(string tag) => _owner.HasComponentTag(tag);
	public bool Add(string tag) => _owner.AddComponentTag(tag);
	void ICollection<string>.Add(string item) => _owner.AddComponentTag(item);
	public bool Remove(string tag) => _owner.RemoveComponentTag(tag);
	public void Clear() => _owner.ClearComponentTags();
	public void UnionWith(IEnumerable<string> tags) => _owner.UnionComponentTags(tags);
	public bool Overlaps(IEnumerable<string> other) => _owner.OverlapsComponentTags(other);
	public bool SetEquals(IEnumerable<string> other) => _owner.SetEqualsComponentTags(other);
	public void CopyTo(string[] array, int arrayIndex) => _owner.CopyComponentTagsTo(array, arrayIndex);

	public static implicit operator HashSet<string>(ComponentTags tags) => tags._owner.MaterializeTags();

	public Enumerator GetEnumerator() => _owner.EnumerateComponentTags();
	IEnumerator<string> IEnumerable<string>.GetEnumerator() => GetEnumerator();
	IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

	public struct Enumerator : IEnumerator<string>
	{
		private readonly string[] _authored;
		private HashSet<string>.Enumerator _setEnum;
		private int _index;
		private readonly bool _useSet;
		private string _current;

		internal Enumerator(string[] authored, HashSet<string> set)
		{
			_authored = authored;
			_index = -1;
			_current = null;
			if (set != null) {
				_useSet = true;
				_setEnum = set.GetEnumerator();
			}
			else {
				_useSet = false;
				_setEnum = default;
			}
		}

		public string Current => _current;
		object IEnumerator.Current => _current;

		public bool MoveNext()
		{
			if (_useSet) {
				if (_setEnum.MoveNext()) {
					_current = _setEnum.Current;
					return true;
				}
				return false;
			}
			if (_authored != null && ++_index < _authored.Length) {
				_current = _authored[_index];
				return true;
			}
			return false;
		}

		public void Reset() => throw new NotSupportedException();

		public void Dispose()
		{
			if (_useSet)
				_setEnum.Dispose();
		}
	}
}
