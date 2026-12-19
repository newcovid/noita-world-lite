using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>The actual inventory graph, before activation can generate another wand. Normal save/load retains the
/// items but resets the Gun deck (native inventory_save/133142); an in-memory stash retains its live deck.</summary>
internal static class InventoryKeep
{
	private sealed record LiveGun(int Gun, int Item, WandState State);
	private static ConditionalWeakTable<TagCompound, LiveGun[]> _live = new();
	private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);
	internal static void ClearRuntime() => _live = new();

	internal static TagCompound Capture(NoitaEntity owner)
	{
		if (owner.First("Inventory2Component", true) == null && !owner.Children.Any(InventoryStatePolicy.IsContainer)) return null;
		LiteAcquisition.TrackInventory(owner);
		var tag = new TagCompound {
			["version"] = 1, ["owner"] = owner.Id, ["tags"] = owner.Tags.ToList(),
			["components"] = owner.Components.Where(InventoryStatePolicy.IsOwnerComponent).Select(SaveComponent).ToList(),
			["children"] = owner.Children.Where(e => e.Alive && InventoryStatePolicy.IsContainer(e)).Select(e => SaveEntity(e, owner)).ToList(),
		};
		if (owner.World is TWorld w) {
			var guns = w.InventoryGunStates(owner);
			tag["guns"] = guns.Select(g => new TagCompound { ["gun"] = g.Gun, ["item"] = g.Item }).ToList();
			_live.Add(tag, guns.Select(g => new LiveGun(g.Gun, g.Item, g.State)).ToArray());
		}
		return tag;
	}

	private static TagCompound SaveEntity(NoitaEntity e, NoitaEntity owner)
	{
		var tag = new TagCompound {
			["id"] = e.Id, ["identity"] = e.PersistentId.ToString(), ["name"] = e.Name, ["file"] = e.FilePath, ["tags"] = e.Tags.ToList(),
			["x"] = e.X - owner.X, ["y"] = e.Y - owner.Y, ["angle"] = e.Rotation,
			["sx"] = e.ScaleX, ["sy"] = e.ScaleY,
			["components"] = e.Components.Select(SaveComponent).ToList(),
			["children"] = e.Children.Where(c => c.Alive).Select(c => SaveEntity(c, owner)).ToList(),
		};
		if (e != owner && GroundWandInventory.CaptureHeld(e) is { } wand) tag["hostWand"] = wand;
		return tag;
	}

	internal static byte[] PackLooseWand(NoitaEntity item)
	{
		TagCompound root = SaveEntity(item, item);
		root["frame"] = item.World.Frame;
		using var stream = new MemoryStream();
		TagIO.ToStream(root, stream);
		return stream.ToArray();
	}

	internal static NoitaEntity RestoreLooseWand(TWorld world, byte[] data, float x, float y)
	{
		using var stream = new MemoryStream(data, writable: false);
		TagCompound tag = TagIO.FromStream(stream);
		Rebase(tag, world.Frame - tag.GetLong("frame"));
		return RestoreGraph(world, null, tag, x, y, null);
	}

	internal static TagCompound SaveComponent(NoitaComponent c)
	{
		var schema = (c.World as TWorld)?.Factory.Schema[c.TypeName];
		var objects = new List<TagCompound>(c.ObjectCount);
		foreach (var o in c.PeekObjects())
			objects.Add(new TagCompound { ["name"] = o.Key, ["fields"] = SaveFields(c.TypeName + "." + o.Key, o.Value,
				(c.World as TWorld)?.Factory.Schema[schema?.Objects.GetValueOrDefault(o.Key) ?? ""]) });
		var tag = new TagCompound { ["id"] = c.Id, ["type"] = c.TypeName, ["enabled"] = c.Enabled,
			["initialized"] = c.LifecycleAdded, ["tags"] = c.Tags.ToList(), ["fields"] = SaveFields(c.TypeName, c.EnumerateFields(), schema),
			["objects"] = objects };
		if (c is LuaScriptComponent lua) {
			var p = lua.Progress;
			tag["luaFrame"] = p.Frame; tag["luaTimes"] = p.Times; tag["luaDone"] = p.Done;
			if (c.B("enable_coroutines")) Note("LuaComponent.coroutines");
		}
		return tag;
	}

	private static List<TagCompound> SaveFields(string type, NoitaComponent.ReadOnlyFieldsEnumerable fields, ComponentTypeSchema schema)
	{
		var result = new List<TagCompound>();
		foreach (var field in InventoryStatePolicy.CaptureComponentFields(type, fields, schema, Note)) {
			var saved = new TagCompound { ["name"] = field.Name, ["kind"] = field.Kind };
			if (field.Value is Vec2 v) { saved["x"] = v.X; saved["y"] = v.Y; }
			else saved["value"] = field.Value;
			result.Add(saved);
		}
		return result;
	}

	private static List<TagCompound> SaveFields(string type, Dictionary<string, object> fields, ComponentTypeSchema schema)
	{
		var result = new List<TagCompound>();
		foreach (var field in InventoryStatePolicy.CaptureFields(type, fields, schema, Note)) {
			var saved = new TagCompound { ["name"] = field.Name, ["kind"] = field.Kind };
			if (field.Value is Vec2 v) { saved["x"] = v.X; saved["y"] = v.Y; }
			else saved["value"] = field.Value;
			result.Add(saved);
		}
		return result;
	}

	internal static object Value(TagCompound f) => f.GetString("kind") switch {
		"bool" => f.GetBool("value"), "int" => f.GetInt("value"), "uint" => (uint)f.GetLong("value"),
		"long" => f.GetLong("value"), "float" => f.GetFloat("value"), "double" => f.GetDouble("value"),
		"string" => f.GetString("value"), "vec2" => new Vec2(f.GetFloat("x"), f.GetFloat("y")), _ => null,
	};

	internal static void Restore(NoitaEntity owner, TagCompound tag)
	{
		if (tag == null || owner?.World is not TWorld w) return;
		if (tag.GetInt("version") != 1) { Note("version"); return; }
		// Remove prefab inventory without death/drop callbacks; it has not been activated yet.
		foreach (var child in owner.Children.Where(InventoryStatePolicy.IsContainer).ToArray()) w.Unload(child);
		foreach (var c in owner.Components.Where(InventoryStatePolicy.IsOwnerComponent).ToArray()) w.RemoveComponent(c);
		owner.Tags.Clear(); owner.Tags.UnionWith(tag.GetList<string>("tags"));
		_live.TryGetValue(tag, out var live);
		RestoreGraph(w, owner, tag, owner.X, owner.Y, live);
		LiteAcquisition.PreserveNative(owner);
	}

	private static NoitaEntity RestoreGraph(TWorld w, NoitaEntity owner, TagCompound tag, float x, float y, LiveGun[] live)
	{
		var references = new InventoryReferences(w, live != null ? InventoryRestoreMode.SameWorldStash : InventoryRestoreMode.DiskLoad);
		var pending = new List<(NoitaComponent Component, TagCompound Tag)>();
		if (owner == null) owner = AddEntity(null, tag);
		else {
			references.Add(tag.GetInt("owner"), owner);
			AddComponents(owner, tag);
			foreach (var child in tag.GetList<TagCompound>("children")) AddEntity(owner, child);
		}
		// Resolve references only after every entity/component has received its new world identity.
		foreach (var (c, saved) in pending) {
			ReadFields(c.Fields, saved.GetList<TagCompound>("fields"), w.Factory.Schema[c.TypeName]);
			foreach (var obj in saved.GetList<TagCompound>("objects")) {
				string name = obj.GetString("name");
				var schemaName = w.Factory.Schema[c.TypeName]?.Objects.GetValueOrDefault(name);
				var bag = new Dictionary<string, object>(StringComparer.Ordinal);
				ReadFields(bag, obj.GetList<TagCompound>("fields"), schemaName == null ? null : w.Factory.Schema[schemaName]);
				c.Objects[name] = bag;
			}
			if (c is AbilityActions or LuaScriptComponent) c.LifecycleAdded = saved.GetBool("initialized");
			if (c is LuaScriptComponent lua) lua.RestoreProgress(saved.GetInt("luaFrame"), saved.GetInt("luaTimes"), saved.GetBool("luaDone"));
		}
		foreach (var g in tag.GetList<TagCompound>("guns")) {
			int oldGun = g.GetInt("gun"), oldItem = g.GetInt("item");
			if (references.Component(oldGun) is { } gun && references.Entity(oldItem) is { } item)
				w.RestoreInventoryGun(gun, item, live?.FirstOrDefault(v => v.Gun == oldGun && v.Item == oldItem)?.State);
		}
		return owner;

		void AddComponents(NoitaEntity e, TagCompound saved)
		{
			foreach (var s in saved.GetList<TagCompound>("components")) {
				var c = w.AddComponent(e, w.Factory.CreateComponent(s.GetString("type"), null));
				c.Enabled = s.GetBool("enabled"); c.Tags.UnionWith(s.GetList<string>("tags"));
				references.Add(s.GetInt("id"), c); pending.Add((c, s));
			}
		}
		NoitaEntity AddEntity(NoitaEntity parent, TagCompound s)
		{
			if (!Guid.TryParse(s.GetString("identity"), out var identity) || identity == Guid.Empty)
				throw new InvalidDataException("inventory entity identity");
			var e = w.Register(new NoitaEntity { Name = s.GetString("name"), FilePath = s.GetString("file"),
				X = x + s.GetFloat("x"), Y = y + s.GetFloat("y"), Rotation = s.GetFloat("angle"),
				ScaleX = s.GetFloat("sx"), ScaleY = s.GetFloat("sy") });
			parent?.AddChild(e); e.Tags.UnionWith(s.GetList<string>("tags")); references.Add(s.GetInt("id"), e);
			e.PersistentId = identity;
			AddComponents(e, s);
			if (s.TryGet("hostWand", out TagCompound hostWand)) GroundWandInventory.RestoreHeld(e, hostWand);
			foreach (var child in s.GetList<TagCompound>("children")) AddEntity(e, child);
			return e;
		}
		void ReadFields(Dictionary<string, object> bag, IList<TagCompound> fields, ComponentTypeSchema schema)
		{
			foreach (var f in fields) {
				string name = f.GetString("name"), type = schema?.Fields.GetValueOrDefault(name)?.Type;
				if (InventoryStatePolicy.IsPointer(type)) continue;
				object value = references.Restore(type, Value(f));
				if (value != null) bag[name] = value;
			}
		}
	}

	/// <summary>Terraria's session clock restarts on load; absolute inventory frame gates keep their saved remaining time.
	/// In-memory stashes use the continuing world clock and are not rebased.</summary>
	internal static void Rebase(TagCompound tag, long delta)
	{
		if (tag == null || delta == 0) return;
		foreach (var c in tag.GetList<TagCompound>("components")) {
			string type = c.GetString("type");
			foreach (var f in c.GetList<TagCompound>("fields")) {
				string name = f.GetString("name");
				if (InventoryStatePolicy.IsAbsoluteFrame(type, name) && InventoryStatePolicy.TryRebase(type, name, Value(f), delta, out long rebased)) {
					f["kind"] = "long"; f["value"] = rebased;
				}
			}
		}
		foreach (var child in tag.GetList<TagCompound>("children")) Rebase(child, delta);
	}

	private static void Note(string field)
	{
		if (Noted.Add(field)) NoitaWorldMod.Instance?.Logger.Warn($"InventoryKeep [{field}]: state requires a persistence adapter.");
	}
}
