using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Turns entity files into live <see cref="NoitaEntity"/> instances: schema defaults → XML attributes, behaviour
/// classes for implemented component types (registered by the host), generic field bags for the rest.
/// </summary>
public sealed class EntityFactory
{
	public ComponentSchema Schema { get; }
	public EntityXml Xml { get; }

	private readonly Dictionary<string, Func<NoitaComponent>> _types = new(StringComparer.Ordinal);
	private int _typeRegistrationVersion;
	private sealed record AuthoredSeed(
		Dictionary<string, object> Fields,
		Dictionary<string, Dictionary<string, object>> Objects,
		string[] Tags,
		bool? Enabled,
		string[] Unknown,
		Func<NoitaComponent> Ctor,
		int TypeVersion);
	private readonly ConditionalWeakTable<ComponentDef, AuthoredSeed> _authored = new();
	private readonly ConditionalWeakTable<ComponentDef, AuthoredSeed>.CreateValueCallback _parseAuthored;
	private readonly ConcurrentDictionary<string, EntityDef> _fastXmlDefs = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, Dictionary<string, object>> _defaultFields = new(StringComparer.Ordinal);
	private readonly Func<string, Dictionary<string, object>> _buildDefaultFields;
	[ThreadStatic] private static EntityDef[] t_batchDefs;

	/// <summary>Component types instantiated without a behaviour class (coverage report), with counts.</summary>
	public static ConcurrentDictionary<string, int> GenericComponents { get; } = new();
	/// <summary>"Component.field" attributes not in the schema.</summary>
	public static ConcurrentDictionary<string, int> UnknownFields { get; } = new();
	public static ConcurrentDictionary<string, int> MissingFiles { get; } = new();

	public EntityFactory(ComponentSchema schema, EntityXml xml)
	{
		Schema = schema;
		Xml = xml;
		_parseAuthored = ParseAuthored;
		_buildDefaultFields = BuildDefaultFields;
		Register("AbilityComponent", () => new AbilityActions());
		Register("ManaReloaderComponent", () => new ManaReloader());
	}

	public void Register(string componentType, Func<NoitaComponent> ctor)
	{
		_types[componentType] = ctor;
		_typeRegistrationVersion++;
	}
	public bool IsImplemented(string componentType) => _types.ContainsKey(componentType);
	public IEnumerable<string> ImplementedTypes => _types.Keys;

	public string ResolveVariant(EntityWorld world, string file)
	{
		int at = file.IndexOf("$[", StringComparison.Ordinal);
		if (at < 0)
			return file;

		var sb = new System.Text.StringBuilder(file.Length);
		int cursor = 0;
		while (at >= 0) {
			sb.Append(file, cursor, at - cursor);
			int minStart = at + 2, dash = minStart;
			while (dash < file.Length && char.IsAsciiDigit(file[dash]))
				dash++;
			if (dash > minStart && dash < file.Length && file[dash] == '-') {
				int maxStart = dash + 1, close = maxStart;
				while (close < file.Length && char.IsAsciiDigit(file[close]))
					close++;
				if (close > maxStart && close < file.Length && file[close] == ']') {
					int min = int.Parse(file.AsSpan(minStart, dash - minStart));
					int max = int.Parse(file.AsSpan(maxStart, close - maxStart));
					sb.Append(world.Random.Next(min, max));
					cursor = close + 1;
					at = file.IndexOf("$[", cursor, StringComparison.Ordinal);
					continue;
				}
			}
			sb.Append("$[");
			cursor = at + 2;
			at = file.IndexOf("$[", cursor, StringComparison.Ordinal);
		}
		sb.Append(file, cursor, file.Length - cursor);
		return sb.ToString();
	}

	private EntityDef LoadDefFast(EntityWorld world, string file)
	{
		if (string.IsNullOrEmpty(file))
			return null;
		string resolved = file.Contains("$[", StringComparison.Ordinal) ? ResolveVariant(world, file) : file;
		if (_fastXmlDefs.TryGetValue(resolved, out EntityDef cached))
			return cached;
		EntityDef def = Xml.Load(resolved);
		if (def == null) {
			MissingFiles.AddOrUpdate(resolved, 1, (_, n) => n + 1);
			return null;
		}
		_fastXmlDefs.TryAdd(resolved, def);
		return def;
	}

	/// <summary>EntityLoad: instantiate a file (with children) and register it in the world. Null when the file is missing.</summary>
	public NoitaEntity Create(EntityWorld world, string file, float x, float y, Func<NoitaEntity> allocate = null)
	{
		EntityDef def = LoadDefFast(world, file);
		if (def == null)
			return null;
		return Instantiate(world, def, x, y, allocate, cachedDefinition: true);
	}

	public NoitaEntity Instantiate(EntityWorld world, EntityDef def, float x, float y, Func<NoitaEntity> allocate = null) =>
		Instantiate(world, def, x, y, allocate, cachedDefinition: false);

	public NoitaEntity CreateWithBatch(EntityWorld world, string file, IReadOnlyList<string> extraFiles, float x, float y, Func<NoitaEntity> allocate = null)
	{
		if (extraFiles == null || extraFiles.Count == 0)
			return Create(world, file, x, y, allocate);
		EntityDef baseDef = LoadDefFast(world, file);
		if (baseDef == null)
			return null;
		int extraCount = extraFiles.Count;
		EntityDef[] defs = t_batchDefs;
		t_batchDefs = null;
		bool pooled = extraCount <= 64;
		if (pooled) {
			if (defs == null || defs.Length < extraCount)
				defs = new EntityDef[Math.Max(32, extraCount)];
		}
		else {
			defs = new EntityDef[extraCount];
		}
		try {
			int totalComponents = baseDef.Components.Count;
			bool hasExtraChildren = false;
			for (int i = 0; i < extraCount; i++) {
				EntityDef xd = LoadDefFast(world, extraFiles[i]);
				defs[i] = xd;
				if (xd != null) {
					totalComponents += xd.Components.Count;
					if (xd.Children.Count > 0) hasExtraChildren = true;
				}
			}
			NoitaEntity e = allocate?.Invoke() ?? new NoitaEntity(totalComponents);
			e.Name = baseDef.Name;
			e.FilePath = baseDef.File;
			e.X = x;
			e.Y = y;
			if (baseDef.Tags.Count > 0)
				e.SeedAuthoredTags(baseDef.AuthoredTagsArray);
			for (int i = 0; i < extraCount; i++) {
				EntityDef xd = defs[i];
				if (xd != null && xd.Tags.Count > 0) {
					List<string> tags = xd.Tags;
					for (int t = 0; t < tags.Count; t++)
						e.Tags.Add(tags[t]);
				}
			}
			if (totalComponents > 0) {
				List<NoitaComponent> list = e.BeginAuthoredComponents(totalComponents);
				List<ComponentDef> baseComps = baseDef.Components;
				for (int i = 0; i < baseComps.Count; i++)
					list.Add(CreateAt(baseComps[i], x, y, cachedDefinition: true));
				for (int i = 0; i < extraCount; i++) {
					EntityDef xd = defs[i];
					if (xd == null) continue;
					List<ComponentDef> xComps = xd.Components;
					for (int j = 0; j < xComps.Count; j++)
						list.Add(CreateAt(xComps[j], x, y, cachedDefinition: true));
				}
			}
			world.RegisterAuthored(e);
			if (baseDef.Children.Count > 0) {
				List<EntityDef> children = baseDef.Children;
				for (int i = 0; i < children.Count; i++)
					e.AddChild(Instantiate(world, children[i], x, y, null, cachedDefinition: true));
			}
			if (hasExtraChildren) {
				for (int i = 0; i < extraCount; i++) {
					EntityDef xd = defs[i];
					if (xd == null || xd.Children.Count == 0) continue;
					List<EntityDef> children = xd.Children;
					for (int j = 0; j < children.Count; j++)
						e.AddChild(Instantiate(world, children[j], x, y, null, cachedDefinition: true));
				}
			}
			return e;
		}
		finally {
			if (pooled) {
				Array.Clear(defs, 0, extraCount);
				t_batchDefs ??= defs;
			}
		}
	}

	private NoitaEntity Instantiate(EntityWorld world, EntityDef def, float x, float y, Func<NoitaEntity> allocate, bool cachedDefinition)
	{
		List<ComponentDef> comps = def.Components;
		NoitaEntity e = allocate?.Invoke() ?? new NoitaEntity(comps.Count);
		e.Name = def.Name;
		e.FilePath = def.File;
		e.X = x;
		e.Y = y;
		if (def.Tags.Count > 0) {
			if (cachedDefinition) {
				e.SeedAuthoredTags(def.AuthoredTagsArray);
			}
			else {
				List<string> tags = def.Tags;
				for (int i = 0; i < tags.Count; i++)
					e.Tags.Add(tags[i]);
			}
		}
		if (comps.Count > 0) {
			List<NoitaComponent> list = e.BeginAuthoredComponents(comps.Count);
			for (int i = 0; i < comps.Count; i++)
				list.Add(CreateAt(comps[i], x, y, cachedDefinition));
		}
		world.RegisterAuthored(e);
		if (def.Children.Count > 0) {
			List<EntityDef> children = def.Children;
			for (int i = 0; i < children.Count; i++) {
				NoitaEntity child = Instantiate(world, children[i], x, y, null, cachedDefinition);
				e.AddChild(child);
			}
		}
		return e;
	}

	/// <summary>EntityLoadToEntity: merge a file's tags, components and children into an existing entity.</summary>
	public bool LoadInto(EntityWorld world, string file, NoitaEntity target, List<NoitaComponent> added = null)
	{
		EntityDef def = LoadDefFast(world, file);
		if (def == null)
			return false;
		if (def.Tags.Count > 0)
			foreach (string t in def.Tags)
				target.Tags.Add(t);
		List<ComponentDef> comps = def.Components;
		if (comps.Count > 0) {
			target.EnsureComponentCapacity(target.Components.Count + comps.Count);
			for (int i = 0; i < comps.Count; i++) {
				NoitaComponent c = CreateAt(comps[i], target.X, target.Y, cachedDefinition: true);
				c = world.AddAuthoredComponent(target, c);
				added?.Add(c);
			}
		}
		if (def.Children.Count > 0) {
			List<EntityDef> children = def.Children;
			for (int i = 0; i < children.Count; i++)
				target.AddChild(Instantiate(world, children[i], target.X, target.Y, null, cachedDefinition: true));
		}
		return true;
	}

	public bool LoadIntoBatch(EntityWorld world, IReadOnlyList<string> files, NoitaEntity target, List<NoitaComponent> added = null)
	{
		if (files == null || files.Count == 0)
			return true;
		int count = files.Count;
		EntityDef[] defs = t_batchDefs;
		t_batchDefs = null;
		bool pooled = count <= 64;
		if (pooled) {
			if (defs == null || defs.Length < count)
				defs = new EntityDef[Math.Max(32, count)];
		}
		else {
			defs = new EntityDef[count];
		}
		bool allLoaded = true;
		int totalComponents = 0;
		try {
			for (int i = 0; i < count; i++) {
				EntityDef def = LoadDefFast(world, files[i]);
				defs[i] = def;
				if (def == null) {
					allLoaded = false;
					continue;
				}
				totalComponents += def.Components.Count;
			}
			List<NoitaComponent> writableList = null;
			bool authoredOwner = false;
			if (totalComponents > 0) {
				world.CheckRegistry(target.World);
				writableList = target.BeginAuthoredComponents(totalComponents);
				authoredOwner = world.AuthoredOwner(target);
				added?.EnsureCapacity(added.Count + totalComponents);
			}
			for (int i = 0; i < count; i++) {
				EntityDef def = defs[i];
				if (def == null)
					continue;
				if (def.Tags.Count > 0) {
					List<string> tags = def.Tags;
					for (int t = 0; t < tags.Count; t++)
						target.Tags.Add(tags[t]);
				}
				List<ComponentDef> comps = def.Components;
				for (int j = 0; j < comps.Count; j++) {
					NoitaComponent c = CreateAt(comps[j], target.X, target.Y, cachedDefinition: true);
					c = world.AddAuthoredBatchMember(target, c, ref writableList, authoredOwner);
					added?.Add(c);
				}
				if (def.Children.Count > 0) {
					List<EntityDef> children = def.Children;
					for (int j = 0; j < children.Count; j++)
						target.AddChild(Instantiate(world, children[j], target.X, target.Y, null, cachedDefinition: true));
				}
			}
			if (totalComponents > 0)
				target.MarkComponentTopologyDirty();
			return allLoaded;
		}
		finally {
			if (pooled) {
				Array.Clear(defs, 0, count);
				t_batchDefs ??= defs;
			}
		}
	}

	private NoitaComponent CreateAt(ComponentDef def, float x, float y, bool cachedDefinition)
	{
		NoitaComponent component = cachedDefinition ? CreateAuthored(def) : CreateComponent(def);
		// Treasure scripts use the load position even when physics has since moved the item.
		if (component.TypeName == "PositionSeedComponent") {
			component.Set("pos_x", x);
			component.Set("pos_y", y);
		}
		return component;
	}

	// EntityXml.Load supplies shared definitions. Explicit ComponentDef arguments still
	// use the ordinary path so later edits to their attribute dictionaries take effect.
	private NoitaComponent CreateAuthored(ComponentDef def)
	{
		AuthoredSeed seed = ReferenceEquals(Volatile.Read(ref def.CachedSeedOwner), this)
			? (AuthoredSeed)def.CachedSeed
			: CacheAuthoredSeed(def);
		NoitaComponent c;
		if (seed.TypeVersion == _typeRegistrationVersion) {
			if (seed.Ctor != null) {
				c = seed.Ctor();
			}
			else {
				GenericComponents.AddOrUpdate(def.Type, 1, static (_, n) => n + 1);
				c = new NoitaComponent(def.Type);
			}
		}
		else {
			c = NewComponent(def.Type, dataOnly: false);
		}
		c.SeedAuthored(seed.Fields, seed.Objects, seed.Tags, seed.Enabled);
		if (seed.Unknown.Length > 0)
			foreach (string key in seed.Unknown) RecordUnknown(key);
		return c;
	}

	private AuthoredSeed CacheAuthoredSeed(ComponentDef def)
	{
		AuthoredSeed seed = _authored.GetValue(def, _parseAuthored);
		if (Volatile.Read(ref def.CachedSeedOwner) == null) {
			def.CachedSeed = seed;
			Volatile.Write(ref def.CachedSeedOwner, this);
		}
		return seed;
	}

	private AuthoredSeed ParseAuthored(ComponentDef def)
	{
		var component = new NoitaComponent(def.Type);
		var unknown = new List<string>();
		InitializeFields(component, def.Type, def.Attrs, authoredXml: true, unknown: unknown.Add);
		CopyObjects(component, def.Objects);
		var objects = component.ObjectCount > 0 ? component.Objects : null;
		_types.TryGetValue(def.Type, out var ctor);
		return new(component.Fields, objects, component.Tags.ToArray(), def.Attrs.ContainsKey("_enabled") ? component.Enabled : null, unknown.ToArray(), ctor, _typeRegistrationVersion);
	}

	public NoitaComponent CreateComponent(ComponentDef def, bool dataOnly = false) =>
		CreateComponent(def.Type, def.Attrs, def.Objects, dataOnly, authoredXml: true);

	/// <param name="dataOnly">A plain component holding the fields, without the registered behaviour (a host drives it).</param>
	public NoitaComponent CreateComponent(string type, IReadOnlyDictionary<string, string> attrs,
		IReadOnlyDictionary<string, Dictionary<string, string>> objects = null, bool dataOnly = false) =>
		CreateComponent(type, attrs, objects, dataOnly, authoredXml: false);

	private NoitaComponent CreateComponent(string type, IReadOnlyDictionary<string, string> attrs,
		IReadOnlyDictionary<string, Dictionary<string, string>> objects, bool dataOnly, bool authoredXml)
	{
		var c = NewComponent(type, dataOnly);
		InitializeFields(c, type, attrs, authoredXml, RecordUnknown);
		CopyObjects(c, objects);
		return c;
	}

	private NoitaComponent NewComponent(string type, bool dataOnly)
	{
		if (dataOnly) return new(type);
		if (_types.TryGetValue(type, out var ctor)) return ctor();
		GenericComponents.AddOrUpdate(type, 1, static (_, n) => n + 1);
		return new(type);
	}

	private static void RecordUnknown(string key) => UnknownFields.AddOrUpdate(key, 1, static (_, n) => n + 1);

	private Dictionary<string, object> BuildDefaultFields(string type)
	{
		ComponentTypeSchema schema = Schema[type];
		var bag = new Dictionary<string, object>(schema != null ? schema.Fields.Count + 4 : 4, StringComparer.Ordinal);
		if (schema != null) {
			foreach (FieldSchema f in schema.Fields.Values)
				bag[f.Name] = f.DefaultValue;
		}
		// The native pass initializes these LensValues; the documentation's '-' omits their constructor values.
		if (type == "CharacterPlatformingComponent") {
			bag["velocity_min_x"] = -50f; bag["velocity_max_x"] = 50f;
			bag["velocity_min_y"] = -200f; bag["velocity_max_y"] = 200f;
			bag["run_velocity"] = 40f; bag["fly_velocity_x"] = 30f;
		}
		// The native passes initialize the PathFinding LensValue to 1.
		if (type == "PathFindingComponent") bag["jump_velocity_multiplier"] = 1f;
		// WormComponent holds the constructor's base ground deceleration; the schema omits it.
		if (type == "WormComponent") bag["ground_decceleration"] = 3f;
		// omitted ParticleEmitterComponent gravity starts at (0, 200).
		if (type == "ParticleEmitterComponent") bag["gravity"] = new Vec2(0f, 200f);
		if (type == "SpriteParticleEmitterComponent") bag["scale"] = new Vec2(1, 1);
		// CollisionTriggerComponent defaults, before the XML fields are read.
		if (type == "CollisionTriggerComponent") {
			bag["width"] = bag["height"] = bag["radius"] = 32f;
			bag["required_tag"] = "mortal";
			bag["destroy_this_entity_when_triggered"] = true;
			bag["remove_component_when_triggered"] = bag["self_trigger"] = false;
			bag["timer_for_destruction"] = bag["mTimer"] = 0;
			bag["skip_self_frames"] = 60;
		}
		return bag;
	}

	private void InitializeFields(NoitaComponent c, string type, IReadOnlyDictionary<string, string> attrs, bool authoredXml, Action<string> unknown)
	{
		Dictionary<string, object> defaults = _defaultFields.GetOrAdd(type, _buildDefaultFields);
		if (defaults.Count > 0)
			c.SeedAuthoredFields(defaults);

		if (attrs != null) {
			ComponentTypeSchema schema = Schema[type];
			foreach (var kv in attrs) {
				string key = kv.Key;
				switch (key) {
					case "_tags":
						foreach (string t in kv.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
							c.Tags.Add(t);
						continue;
					case "_enabled":
						c.Enabled = kv.Value != "0";
						continue;
				}
				int dot = key.LastIndexOf('.');
				if (dot > 0) {
					string field = key[..dot], part = key[(dot + 1)..];
					FieldSchema fs = schema?.Fields.GetValueOrDefault(field);
					if (fs != null && (ComponentSchema.IsVec2(fs.Type) || ComponentSchema.IsRange(fs.Type))) {
						Vec2 v = c.Get(field) is Vec2 old ? old : default;
						float n = NoitaComponent.ToFloat(kv.Value);
						v = part is "x" or "min" ? v with { X = n } : v with { Y = n };
						c.SetSeedField(field, v);
						continue;
					}
					if (fs != null) {
						// composite types (aabb, fcolor, ...) are kept as dotted keys: "color.r", "randomize_velocity.min_x"
						c.SetSeedField(key, NoitaComponent.ToFloat(kv.Value));
						continue;
					}
				}
				if (schema != null && schema.Fields.TryGetValue(key, out FieldSchema f2)) {
					c.SetSeedField(key, authoredXml ? ComponentSchema.ConvertXmlAttribute(f2.Type, kv.Value) : ComponentSchema.Convert(f2.Type, kv.Value));
				}
				else {
					c.SetSeedField(key, kv.Value);
					if (schema != null)
						unknown(type + "." + key);
				}
			}
		}
	}

	private static void CopyObjects(NoitaComponent c, IReadOnlyDictionary<string, Dictionary<string, string>> objects)
	{
		if (objects != null)
			foreach (var obj in objects)
				foreach (var kv in obj.Value)
					c.SetObjectField(obj.Key, kv.Key, ConfigObjectDefaults.IsLaserAudioSwitch(c.TypeName, obj.Key, kv.Key)
						? ComponentSchema.ConvertXmlAttribute("bool", kv.Value) : kv.Value);
	}
}
