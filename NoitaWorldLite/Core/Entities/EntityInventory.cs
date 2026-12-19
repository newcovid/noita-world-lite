using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Entities;

public partial class EntityWorld
{
	/// <summary>Native: quick inventory first, then full inventory, in child order; disabled items count.</summary>
	public virtual IReadOnlyList<NoitaEntity> InventoryItems(NoitaEntity owner)
	{
		if (owner is not { Alive: true }) return Array.Empty<NoitaEntity>();
		return new[] { "inventory_quick", "inventory_full" }
			.SelectMany(name => owner.Children.Where(c => c.Alive && c.Name == name).SelectMany(c => c.Children))
			.Where(c => c.Alive).ToArray();
	}

	protected NoitaComponent EnsureInventoryComponent(NoitaEntity owner, string type)
	{
		if (owner.First(type, includeDisabled: true) is { } existing) return existing;
		var component = AddComponent(owner, Factory?.CreateComponent(type, new Dictionary<string, string>()) ?? new NoitaComponent(type));
		OnComponentAddedLive(component);
		return component;
	}

	/// <summary>GamePickUpInventoryItem moves the original item; its effects flag does not suppress pickup callbacks.</summary>
	public virtual bool PickUpInventoryItem(NoitaEntity owner, NoitaEntity item, bool effects = true)
	{
		if (owner is not { Alive: true } || item is not { Alive: true, Parent: null } || owner == item ||
			owner.First("ItemPickUpperComponent") is not { } pickup || item.First("ItemComponent", true) is not { } data)
			return false;
		// The native pass moves the item to its owner and clears the ordinary pickup-frame gate before calling the picker.
		data.Set("next_frame_pickable", -1);
		item.X = owner.X; item.Y = owner.Y;
		int only = pickup.I("only_pick_this_entity");
		if (!data.B("is_pickable", true) || only != 0 && only != item.Id ||
			pickup.B("is_in_npc") && only == 0 && !pickup.B("pick_up_any_item_buggy") &&
			item.First("AbilityComponent", true)?.B("use_gun_script") != true) return false;
		return StoreInventoryItem(owner, item, data);
	}

	protected static bool HasInventorySpace(NoitaEntity owner, bool full, out NoitaEntity container)
	{
		var inventory = owner.First("Inventory2Component", true);
		string name = full ? "inventory_full" : "inventory_quick";
		int capacity = full ? (inventory?.I("full_inventory_slots_x", 8) ?? 8) * (inventory?.I("full_inventory_slots_y", 8) ?? 8)
			: inventory?.I("quick_inventory_slots", 10) ?? 10;
		container = owner.Children.FirstOrDefault(c => c.Alive && c.Name == name);
		return (container?.Children.Count(c => c.Alive) ?? 0) < capacity;
	}

	protected bool StoreInventoryItem(NoitaEntity owner, NoitaEntity item, NoitaComponent data)
	{
		var inventory = EnsureInventoryComponent(owner, "Inventory2Component");
		EnsureInventoryComponent(owner, "GunComponent");
		bool full = data.I("preferred_inventory") == 1 || data.S("preferred_inventory") == "FULL";
		if (!HasInventorySpace(owner, full, out var container)) return false;
		if (container == null) {
			container = Register(new NoitaEntity { Name = full ? "inventory_full" : "inventory_quick", X = owner.X, Y = owner.Y });
			owner.AddChild(container);
		}
		// Pickup callbacks see the original item before its world components are disabled.
		foreach (var script in item.Components.OfType<LuaScriptComponent>().ToArray())
			if (item.Alive) script.ItemPickedUp(owner.Id, data.S("item_name"));
		if (!item.Alive) return true;
		container.AddChild(item);
		data.Set("mFramePickedUp", Frame);
		SetInventoryTags(item);
		return true;
	}

	private static void SetInventoryTags(NoitaEntity item)
	{
		foreach (var component in item.Components)
			component.Enabled = component.Tags.Contains("enabled_in_inventory") || component.Tags.Contains("enabled_in_hand");
		foreach (var child in item.Children) SetInventoryTags(child);
	}

	/// <summary>detach each original item immediately; EntityKill itself does not invoke this.</summary>
	public virtual void DropInventoryItems(NoitaEntity owner)
	{
		if (owner == null) return;
		foreach (var item in InventoryItems(owner).ToArray()) DropInventoryItem(owner, item);
		if (owner.First("Inventory2Component", true) is { } inventory) {
			inventory.Set("mActiveItem", 0); inventory.Set("mActualActiveItem", 0);
		}
	}

	private void DropInventoryItem(NoitaEntity owner, NoitaEntity item)
	{
		item.Parent?.Children.Remove(item); item.Parent = null;
		item.X = owner.X; item.Y = owner.Y;
		PutItemInWorld(item);
		OnInventoryItemDropped(item);
	}

	protected virtual void OnInventoryItemDropped(NoitaEntity item) { }

	/// <summary>item pass's ThrowItem receiver; message coordinates retain the requested throw direction.</summary>
	public virtual bool ThrowInventoryItem(NoitaEntity owner, NoitaEntity item, Vector2 origin, Vector2 target)
	{
		if (owner is not { Alive: true } || item is not { Alive: true } || item.Root != owner ||
			item.First("ItemComponent", true) is not { } data) return false;
		data.Set("preferred_inventory", item.Parent?.Name == "inventory_quick" ? 0 : 1);
		if (owner.First("Inventory2Component") is { } inventory) {
			if (inventory.I("mActiveItem") == item.Id) { inventory.Set("mActiveItem", 0); inventory.Set("mItemHolstered", true); }
			inventory.Set("mForceRefresh", true);
		}
		Vector2 at = item.First("PhysicsBodyComponent", true) != null ? AnimalAimPoints.Centre(owner) : origin;
		item.Parent?.Children.Remove(item); item.Parent = null; item.X = at.X; item.Y = at.Y;
		PutItemInWorld(item);
		Vector2 delta = target - origin;
		Vector2 velocity = delta.LengthSquared() > 0 ? Vector2.Normalize(delta) * 160 : Vector2.Zero;
		item.First("VelocityComponent")?.Set("mVelocity", new Vec2(velocity.X, velocity.Y));
		if (item.First("SimplePhysicsComponent") != null) { item.Rotation = 0; item.ScaleX = item.ScaleY = 1; }
		item.ScaleX = item.ScaleX < 0 ? -1 : 1; item.ScaleY = item.ScaleY < 0 ? -1 : 1;
		data.Set("next_frame_pickable", Frame + 30);
		foreach (var script in item.Components.OfType<LuaScriptComponent>().ToArray())
			if (item.Alive) script.Thrown(origin.X, origin.Y, target.X, target.Y);
		if (item.Alive) OnInventoryItemDropped(item);
		return true;
	}

	private void DropInventoryOnDeath(NoitaEntity owner)
	{
		if (owner.First("ItemPickUpperComponent")?.B("drop_items_on_death", true) != true) return;
		foreach (var item in InventoryItems(owner).ToArray()) {
			var data = item.First("ItemComponent", true);
			if (data?.B("remove_on_death") == true || data?.B("remove_on_death_if_empty") == true && item.Children.Count == 0)
				Kill(item);
			else DropInventoryItem(owner, item);
		}
	}
}
