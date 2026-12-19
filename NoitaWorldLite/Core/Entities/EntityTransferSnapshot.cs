using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Entities;

/// <summary>Versioned, bounded entity graph. Positions are relative to the carrier in native pixels; velocity stays
/// in its native units. Host adapters own private component and physical state (vertical-links.md).</summary>
public sealed class EntityTransferSnapshot
{
	public const int Version = 1, MaxBytes = 4 * 1024 * 1024, MaxRoots = 4, MaxEntities = 64, MaxComponents = 256;
	public Guid Owner;
	public long Frame;
	public float OriginX, OriginY;
	public readonly List<Node> Nodes = new();
	public sealed class Node
	{
		public Guid Id, Parent, Relation;
		public string Name = "", File = "";
		public float X, Y, Angle, ScaleX, ScaleY;
		public bool DeathSent, Wreck, ParentCarrier;
		public string[] Tags = Array.Empty<string>();
		public readonly List<Component> Components = new();
		public Dictionary<string, object> State = new(StringComparer.Ordinal);
	}
	public sealed class Component
	{
		public Guid Id;
		public string Type = "";
		public bool Enabled, Initialized;
		public string[] Tags = Array.Empty<string>();
		public Dictionary<string, object> Fields = new(StringComparer.Ordinal), State = new(StringComparer.Ordinal);
		public Dictionary<string, Dictionary<string, object>> Objects = new(StringComparer.Ordinal);
	}
	public readonly record struct Reference(Guid Id, bool Component);
	public readonly record struct Binding(NoitaEntity Root, Guid Relation);
	public readonly record struct RestoreContext(long FrameDelta, float OffsetX, float OffsetY);

	public interface IAdapter
	{
		void Validate(EntityTransferSnapshot graph) { }
		// Must throw before any source entity is removed if its complete state cannot be restored.
		Dictionary<string, object> Capture(NoitaComponent component);
		Dictionary<string, object> Capture(NoitaEntity entity);
		void Restore(NoitaComponent component, Dictionary<string, object> state, RestoreContext context);
		void Restore(NoitaEntity entity, Dictionary<string, object> state, RestoreContext context);
	}

	public static EntityTransferSnapshot Capture(Guid owner, NoitaEntity carrier, IReadOnlyList<Binding> roots, IAdapter adapter)
	{
		if (owner == Guid.Empty || carrier?.World == null || roots.Count > MaxRoots)
			throw new InvalidDataException("transfer owner/root count");
		var graph = new List<NoitaEntity>(); var seen = new HashSet<NoitaEntity>();
		foreach (var binding in roots) {
			if (binding.Relation == Guid.Empty || binding.Root == carrier || binding.Root.Parent != null && binding.Root.Parent != carrier)
				throw new InvalidDataException("transfer root has an external parent");
			Visit(binding.Root);
		}
		var snapshot = new EntityTransferSnapshot { Owner = owner, Frame = carrier.World.Frame, OriginX = carrier.X, OriginY = carrier.Y };
		var components = graph.SelectMany(e => e.Components).ToHashSet();
		foreach (var e in graph) {
			var binding = roots.FirstOrDefault(b => b.Root == e);
			var node = new Node { Id = e.PersistentId, Parent = binding.Root != null ? Guid.Empty : e.Parent.PersistentId,
				ParentCarrier = binding.Root != null && e.Parent == carrier,
				Relation = binding.Relation, Name = e.Name, File = e.FilePath, X = e.X - carrier.X, Y = e.Y - carrier.Y,
				Angle = e.Rotation, ScaleX = e.ScaleX, ScaleY = e.ScaleY, DeathSent = e.DeathSent, Wreck = e.Wreck,
				Tags = e.Tags.ToArray(), State = adapter.Capture(e) };
			foreach (var c in e.Components) {
				var schema = e.World.Factory?.Schema[c.TypeName];
				var saved = new Component { Id = c.PersistentId, Type = c.TypeName, Enabled = c.Enabled, Initialized = c.LifecycleAdded,
					Tags = c.Tags.ToArray(), Fields = ComponentFields(c.EnumerateFields(), schema), State = adapter.Capture(c) };
				foreach (var (name, bag) in c.PeekObjects())
					saved.Objects.Add(name, Fields(bag, e.World.Factory?.Schema[schema?.Objects.GetValueOrDefault(name) ?? ""]));
				node.Components.Add(saved);
			}
			snapshot.Nodes.Add(node);
		}
		snapshot.Validate();
		adapter.Validate(snapshot);
		// Encoding here enforces the aggregate byte budget before freeze/unload.
		_ = EntityTransferCodec.Encode(snapshot);
		return snapshot;

		void Visit(NoitaEntity e) {
			if (e == null || !e.Alive || e.Dying || e.World != carrier.World || e.Host != null || !seen.Add(e))
				throw new InvalidDataException("transfer graph is dead, duplicated, cyclic or host-owned");
			if (graph.Count == MaxEntities || e.Components.Count > MaxComponents) throw new InvalidDataException("transfer graph budget");
			graph.Add(e);
			foreach (var child in e.Children) Visit(child);
		}
		Dictionary<string, object> ComponentFields(NoitaComponent.ReadOnlyFieldsEnumerable fields, ComponentTypeSchema schema) {
			var result = new Dictionary<string, object>(StringComparer.Ordinal);
			foreach (var (name, value) in fields)
				AddTransferredField(result, name, value, schema);
			return result;
		}
		Dictionary<string, object> Fields(Dictionary<string, object> fields, ComponentTypeSchema schema) {
			var result = new Dictionary<string, object>(StringComparer.Ordinal);
			foreach (var (name, value) in fields)
				AddTransferredField(result, name, value, schema);
			return result;
		}
		void AddTransferredField(Dictionary<string, object> result, string name, object value, ComponentTypeSchema schema) {
				string type = schema?.Fields.GetValueOrDefault(name)?.Type;
				if (InventoryStatePolicy.IsPointer(type)) {
					if (value != null && Convert.ToString(value) is not ("" or "0" or "-"))
						throw new InvalidDataException($"transfer pointer {schema.Name}.{name}");
					return;
				}
				object saved = value;
				if (type is "EntityID" or "ComponentID" && value != null && Convert.ToInt64(value) > 0) {
					int id = Convert.ToInt32(value);
					if (type == "EntityID") {
						var referenced = carrier.World.Get(id);
						if (referenced != carrier && (referenced == null || !seen.Contains(referenced)))
							throw new InvalidDataException($"transfer external entity reference {name}");
						saved = new Reference(referenced == carrier ? Guid.Empty : referenced.PersistentId, false);
					}
					else {
						var referenced = carrier.World.GetComponent(id);
						if (referenced == null || !components.Contains(referenced)) throw new InvalidDataException($"transfer external component reference {name}");
						saved = new Reference(referenced.PersistentId, true);
					}
				}
				result.Add(name, saved);
		}
	}

	/// <summary>Creates every identity before binding any references. No prefab or gameplay initialization runs here.
	/// The caller publishes the returned roots only after its durable ownership commit.</summary>
	public IReadOnlyList<Binding> Restore(EntityWorld world, NoitaEntity carrier, IAdapter adapter)
	{
		Validate();
		adapter.Validate(this);
		if (world.Entities.Any(e => Nodes.Any(n => n.Id == e.PersistentId))) throw new InvalidDataException("transfer identity already live");
		var entities = new Dictionary<Guid, NoitaEntity>(); var components = new Dictionary<Guid, NoitaComponent>();
		var context = new RestoreContext(world.Frame - Frame, carrier.X - OriginX, carrier.Y - OriginY);
		try {
			foreach (var n in Nodes) {
				var e = world.Register(new NoitaEntity { PersistentId = n.Id, Name = n.Name, FilePath = n.File,
					X = carrier.X + n.X, Y = carrier.Y + n.Y, Rotation = n.Angle, ScaleX = n.ScaleX, ScaleY = n.ScaleY,
					DeathSent = n.DeathSent, Wreck = n.Wreck });
				entities.Add(n.Id, e); e.Tags.UnionWith(n.Tags);
				foreach (var c in n.Components) {
					var made = world.AddComponent(e, world.Factory.CreateComponent(c.Type, null));
					made.PersistentId = c.Id; made.Enabled = c.Enabled;
					made.LifecycleAdded = c.Initialized && made is not AudioLoopComponent;
					made.Tags.UnionWith(c.Tags);
					components.Add(c.Id, made);
				}
			}
			foreach (var n in Nodes) {
				var e = entities[n.Id];
				if (n.Parent != Guid.Empty) entities[n.Parent].AddChild(e);
				else if (n.ParentCarrier) carrier.AddChild(e);
				foreach (var c in n.Components) {
					var made = components[c.Id]; made.Fields.Clear(); made.Objects.Clear();
					ReadFields(made.Fields, c.Fields, c.Type);
					foreach (var (name, bag) in c.Objects) { var target = new Dictionary<string, object>(StringComparer.Ordinal); ReadFields(target, bag, c.Type + "." + name); made.Objects.Add(name, target); }
					adapter.Restore(made, c.State, context);
				}
				adapter.Restore(e, n.State, context);
			}
			return Nodes.Where(n => n.Parent == Guid.Empty).Select(n => new Binding(entities[n.Id], n.Relation)).ToArray();
		}
		catch {
			foreach (var e in entities.Values.Where(e => e.Parent == null || e.Parent == carrier).ToArray()) world.Unload(e);
			throw;
		}
		void ReadFields(Dictionary<string, object> target, Dictionary<string, object> source, string type) {
			foreach (var (name, value) in source) {
				object restored = value;
				if (value is Reference r) restored = r.Component ? components[r.Id].Id : r.Id == Guid.Empty ? carrier.Id : entities[r.Id].Id;
				else if (IsDamageFrame(type, name) && value != null)
					// Native damage clocks use signed 32-bit differences; zero is a real timestamp, not a disabled gate.
					restored = unchecked((int)(Convert.ToInt64(value) + context.FrameDelta));
				else if (IsFrame(type, name) && value != null && (type == "LifetimeComponent" && name == "creation_frame" || Convert.ToInt64(value) > 0))
					restored = checked(Convert.ToInt64(value) + context.FrameDelta);
				target.Add(name, restored);
			}
		}
	}

	private static bool IsDamageFrame(string type, string name) => type == "DamageModelComponent" &&
		name is "mPhysicsDamageLastFrame" or "mLastCheckTime" or "mLastMaterialDamageFrame";
	public static bool IsFrame(string type, string name) => IsDamageFrame(type, name) || InventoryStatePolicy.IsAbsoluteFrame(type, name) ||
		type == "LifetimeComponent" && name is "creation_frame" or "kill_frame";

	public void Validate()
	{
		if (Owner == Guid.Empty || Nodes.Count > MaxEntities || !float.IsFinite(OriginX) || !float.IsFinite(OriginY)) throw new InvalidDataException("transfer header");
		var ids = new HashSet<Guid>(); var componentIds = new HashSet<Guid>(); var relations = new HashSet<Guid>();
		foreach (var n in Nodes) {
			if (n.Id == Guid.Empty || !ids.Add(n.Id) || n.Components.Count > MaxComponents ||
				!new[] { n.X, n.Y, n.Angle, n.ScaleX, n.ScaleY }.All(float.IsFinite) || Math.Abs(n.X) > 4096 || Math.Abs(n.Y) > 4096)
				throw new InvalidDataException("transfer node/bounds");
			if (n.Parent == Guid.Empty && (n.Relation == Guid.Empty || !relations.Add(n.Relation))) throw new InvalidDataException("transfer relation");
			if (n.Parent != Guid.Empty && n.ParentCarrier) throw new InvalidDataException("transfer carrier parent on child");
			foreach (var c in n.Components) if (c.Id == Guid.Empty || !componentIds.Add(c.Id) || string.IsNullOrEmpty(c.Type)) throw new InvalidDataException("transfer component identity");
		}
		if (relations.Count > MaxRoots || Nodes.Count > 0 && (Nodes.Max(n => n.X) - Nodes.Min(n => n.X) > 4096 || Nodes.Max(n => n.Y) - Nodes.Min(n => n.Y) > 4096))
			throw new InvalidDataException("transfer roots/bounds");
		var byId = Nodes.ToDictionary(n => n.Id);
		foreach (var n in Nodes) {
			var chain = new HashSet<Guid>(); var p = n;
			while (p.Parent != Guid.Empty) {
				if (!chain.Add(p.Id) || !byId.TryGetValue(p.Parent, out p)) throw new InvalidDataException("transfer parent graph");
			}
			foreach (var value in n.Components.SelectMany(c => c.Fields.Values.Concat(c.Objects.Values.SelectMany(b => b.Values))))
				if (value is Reference r && (r.Component ? !componentIds.Contains(r.Id) : r.Id != Guid.Empty && !ids.Contains(r.Id))) throw new InvalidDataException("transfer dangling reference");
		}
	}
}
