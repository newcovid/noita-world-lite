using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Entities;

/// <summary>The existing inventory persistence policy, independent of the host's tag format. This is a selected
/// inventory graph, not a complete entity or Lua-VM snapshot.</summary>
public static class InventoryStatePolicy
{
	public static bool IsContainer(NoitaEntity entity) => entity.Name is "inventory_quick" or "inventory_full";
	public static bool IsOwnerComponent(NoitaComponent component) => component.TypeName is
		"Inventory2Component" or "ItemPickUpperComponent" or "GunComponent" or "LuaComponent";
	public static bool IsPointer(string type) => type?.EndsWith('*') == true;

	/// <summary>Kind names and scalar representations are the version-1 persistence contract; uint uses a long.
	/// The adapter writes Vec2 as x/y, and all other values as value.</summary>
	public readonly record struct Field(string Name, string Kind, object Value);

	public static IEnumerable<Field> CaptureFields(string type, Dictionary<string, object> fields,
		ComponentTypeSchema schema, Action<string> unsupported)
	{
		foreach (var (name, value) in fields) {
			if (TryCaptureField(type, name, value, schema, unsupported, out var captured))
				yield return captured;
		}
	}

	internal static IEnumerable<Field> CaptureComponentFields(string type, NoitaComponent.ReadOnlyFieldsEnumerable fields,
		ComponentTypeSchema schema, Action<string> unsupported)
	{
		foreach (var (name, value) in fields) {
			if (TryCaptureField(type, name, value, schema, unsupported, out var captured))
				yield return captured;
		}
	}

	private static bool TryCaptureField(string type, string name, object value,
		ComponentTypeSchema schema, Action<string> unsupported, out Field captured)
	{
		captured = default;
		if (IsPointer(schema?.Fields.GetValueOrDefault(name)?.Type)) return false;
		string kind = value switch {
			bool => "bool", int => "int", uint => "uint", long => "long", float => "float",
			double => "double", string => "string", Vec2 => "vec2", _ => null,
		};
		if (kind == null) { if (value != null) unsupported?.Invoke(type + "." + name); return false; }
		captured = new(name, kind, value is uint u ? (long)u : value);
		return true;
	}

	/// <summary>Only absolute frame gates are shifted. Durations and nonpositive sentinels retain their values.</summary>
	public static bool IsAbsoluteFrame(string component, string field) => component switch {
			"AbilityComponent" => field is "mNextFrameUsable" or "mReloadNextFrameUsable" or "mCastDelayStartFrame",
			"ItemComponent" => field is "mFramePickedUp" or "next_frame_pickable" or "npc_next_frame_pickable",
			"Inventory2Component" => field == "mLastItemSwitchFrame",
			"LuaComponent" => field is "mLastExecutionFrame" or "mNextExecutionTime",
			"LoadEntitiesComponent" => field == "mTimerTriggerFrame",
			"SpriteParticleEmitterComponent" => field == "mNextEmitFrame", _ => false,
		};

	public static bool TryRebase(string component, string field, object value, long delta, out long rebased)
	{
		rebased = 0;
		if (!IsAbsoluteFrame(component, field) || value == null || delta == 0 || Convert.ToInt64(value) <= 0) return false;
		rebased = Convert.ToInt64(value) + delta;
		return true;
	}
}

public enum InventoryRestoreMode { SameWorldStash, DiskLoad }

/// <summary>One restore's identity map. Register the entire graph before resolving fields. A same-world stash can
/// retain live external references; a disk snapshot cannot trust positive IDs from the previous world.</summary>
public sealed class InventoryReferences(EntityWorld world, InventoryRestoreMode mode)
{
	private readonly Dictionary<int, NoitaEntity> _entities = new();
	private readonly Dictionary<int, NoitaComponent> _components = new();
	public void Add(int oldId, NoitaEntity entity) => _entities[oldId] = entity;
	public void Add(int oldId, NoitaComponent component) => _components[oldId] = component;
	public NoitaEntity Entity(int oldId) => _entities.GetValueOrDefault(oldId);
	public NoitaComponent Component(int oldId) => _components.GetValueOrDefault(oldId);

	public object Restore(string schemaType, object value)
	{
		if (InventoryStatePolicy.IsPointer(schemaType)) return null;
		if (schemaType is not ("EntityID" or "ComponentID")) return value;
		int id = Convert.ToInt32(value);
		if (id <= 0) return id;
		return schemaType == "EntityID"
			? Entity(id)?.Id ?? (mode == InventoryRestoreMode.SameWorldStash ? world.Get(id)?.Id : null) ?? -1
			: Component(id)?.Id ?? (mode == InventoryRestoreMode.SameWorldStash ? world.GetComponent(id)?.Id : null) ?? -1;
	}
}
