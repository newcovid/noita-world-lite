using System;
using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

public sealed class ItemPickUpperBehaviour() : NoitaComponent("ItemPickUpperComponent"), IOrdered
{
	public int Order => 35;
	public override void Update()
	{
		if (World is TWorld world) world.TakeNearbyGroundWand(Entity, this);
	}
}

public sealed class Inventory2Behaviour() : NoitaComponent("Inventory2Component"), IOrdered
{
	public int Order => 34;
	public override void Update() => ((SpellWorld)World).UpdateInventory(Entity, this);
}

public abstract partial class SpellWorld
{
	private static bool _inventoryArmNoted;
	internal void UpdateInventory(NoitaEntity owner, NoitaComponent inventory)
	{
		var items = InventoryItems(owner);
		if (!inventory.B("mInitialized")) {
			var item = items.ElementAtOrDefault(inventory.I("mSavedActiveItemIndex"));
			if (item != null) EquipInventoryItem(owner, item);
			inventory.Set("mInitialized", true);
		}
		else if (inventory.I("mActiveItem") == 0 && !inventory.B("mItemHolstered")) {
			// The native pass also selects from quick inventory after an initialized owner receives another item.
			var item = items.FirstOrDefault(e => e.Parent?.Name == "inventory_quick");
			if (item != null) EquipInventoryItem(owner, item);
		}
		var active = Get(inventory.I("mActiveItem"));
		if (active != null && active.Root == owner) {
			if (inventory.I("mActualActiveItem") != active.Id) EquipInventoryItem(owner, active);
			if (active.First("AbilityComponent", true) is { } ability && ability.I("mReloadFramesLeft") > 0)
				ability.Set("mReloadFramesLeft", ability.I("mReloadFramesLeft") - 1);
			PlaceInventoryItem(owner, active, inventory);
		}
		else inventory.Set("mActualActiveItem", 0);
		foreach (var item in items)
			if (item != active) { item.X = owner.X; item.Y = owner.Y; }
		inventory.Set("mSavedActiveItemIndex", active == null ? 0 : items.ToList().IndexOf(active));
	}

	internal void EquipInventoryItem(NoitaEntity owner, NoitaEntity item)
	{
		if (owner.First("Inventory2Component") is not { } inventory || item.Root != owner) return;
		if (inventory.I("mActiveItem") != 0 && inventory.I("mActiveItem") != item.Id)
			inventory.Set("mLastItemSwitchFrame", Frame);
		inventory.Set("mActiveItem", item.Id); inventory.Set("mItemHolstered", false);
		if (inventory.I("mActualActiveItem") != item.Id) {
			foreach (var entry in InventoryItems(owner)) EnableInventoryTags(entry, entry == item);
			item.X = owner.X; item.Y = owner.Y;
			BindInventoryGun(item);
			inventory.Set("mSmoothedItemXOffset", 0);
			inventory.Set("mActualActiveItem", item.Id);
		}
		inventory.Set("mInitialized", true);
		PlaceInventoryItem(owner, item, inventory);
	}

	private static void EnableInventoryTags(NoitaEntity item, bool held)
	{
		foreach (var component in item.Components)
			component.Enabled = component.Tags.Contains("enabled_in_inventory") || held && component.Tags.Contains("enabled_in_hand");
		foreach (var child in item.Children) EnableInventoryTags(child, held);
	}

	private static NVector HeldItemHand(NoitaEntity owner, NoitaComponent ability)
	{
		var hotspot = owner.ComponentsOf("HotspotComponent", includeDisabled: true, tag: "hand").FirstOrDefault();
		if (hotspot == null) return AnimalAimPoints.Centre(owner);
		if (owner is not CreatureProxy || !ability.B("use_gun_script") || !hotspot.Enabled ||
			hotspot.S("sprite_hotspot_name") is not { Length: > 0 } name ||
			owner.First<SpriteBehaviour>() is not { } sprite || !sprite.TryAnimatedHotspot(name, out Vec2 offset)) {
			var authored = hotspot.V("offset");
			return new(owner.X + authored.X * owner.ScaleX, owner.Y + authored.Y * owner.ScaleY);
		}
		if (hotspot.B("transform_with_scale", true)) {
			float x = offset.X * owner.ScaleX, y = offset.Y * owner.ScaleY;
			float cosine = MathF.Cos(owner.Rotation), sine = MathF.Sin(owner.Rotation);
			offset = new Vec2(cosine * x - sine * y, sine * x + cosine * y);
		}
		return new(owner.X + offset.X, owner.Y + offset.Y);
	}

	private void PlaceInventoryItem(NoitaEntity owner, NoitaEntity item, NoitaComponent inventory)
	{
		if (owner.First("ControlsComponent") is not { } controls || item.First("AbilityComponent", true) is not { } ability) return;
		if (!_inventoryArmNoted && owner.Children.Any(c => c.Alive && c.Name == "arm_r")) {
			_inventoryArmNoted = true;
			NoitaWorldMod.Instance?.Logger.Warn("ItemAI [arm_hotspot]: held-item arm animation and sprite hand hotspots still require native parity validation.");
		}
		float angle = AnimalHeldItem.AimAngle(owner, inventory, controls, owner.First("AnimalAIComponent"));
		NVector hand = HeldItemHand(owner, ability);
		float rotation = AnimalHeldItem.RotateForFacing(angle, ability.F("rotate_in_hand_amount", 1), owner.ScaleX < 0);
		float recoil = ability.F("item_recoil_rotation_coeff", 5) * ability.F("mItemRecoil") * (MathF.PI / 180);
		rotation = owner.ScaleX < 0 ? Math.Min(1.5f * MathF.PI, rotation + recoil) : Math.Max(-.5f * MathF.PI, rotation - recoil);
		NVector start = hand + new NVector(owner.ScaleX * .5f, owner.ScaleY * .5f);
		Vec2 tip = item.ComponentsOf("HotspotComponent", true).FirstOrDefault(c => c.Tags.Contains("shoot_pos"))?.V("offset") ?? default;
		float cosine = (float)Math.Cos(rotation), sine = (float)Math.Sin(rotation);
		NVector end = start + new NVector(cosine * tip.X - sine * tip.Y * (owner.ScaleX < 0 ? -1 : 1),
			sine * tip.X + cosine * tip.Y * (owner.ScaleX < 0 ? -1 : 1));
		float desired = RaytraceTerrain(start.X, start.Y, end.X, end.Y, 0) is { hit: true } wall ?
			-Math.Max(0, NVector.Distance(new(wall.x, wall.y), end) - 2) : 0;
		float current = inventory.F("mSmoothedItemXOffset");
		current = desired > current ? Math.Min(desired, current + 20 * NoitaScale.Dt) :
			Math.Max(desired, current + (desired - current) * NoitaScale.Dt * 40);
		inventory.Set("mSmoothedItemXOffset", current);
		AnimalHeldItem.Place(owner, item, inventory, ability, angle, hand, current, NoitaScale.Dt);
	}
}
