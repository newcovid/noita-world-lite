using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

/// <summary>The Terraria projection and the native inventory share one physical wand.</summary>
internal static class GroundWandInventory
{
	internal const int MaxTemplateBytes = 12_000;
	private static readonly ConditionalWeakTable<NoitaEntity, NoitaWand> Held = new();

	internal static void Project(NoitaEntity entity, NoitaWand wand)
	{
		if (entity.First("ItemComponent", true) is not { } item || !item.B("is_pickable", true) ||
			item.F("item_pickup_radius") <= 0 || entity.First("AbilityComponent", true)?.B("use_gun_script") != true ||
			!WorldLoot.IsWandFile(entity.FilePath)) return;
		byte[] template = InventoryKeep.PackLooseWand(entity);
		wand.GroundWandFile = entity.FilePath;
		wand.NativeWandId = entity.PersistentId;
		wand.GroundWandTemplate = template.Length <= MaxTemplateBytes ? template : null;
		wand.NpcPickupRadius = item.F("item_pickup_radius");
		wand.NpcPickupToFull = item.I("preferred_inventory") == 1 || item.S("preferred_inventory") == "FULL";
		wand.NpcPickupWaitFrames = (int)Math.Clamp(item.I("npc_next_frame_pickable", -1) - entity.World.Frame + 1, 0, int.MaxValue);
	}

	internal static void Attach(NoitaEntity entity, NoitaWand wand)
	{
		Held.Add(entity, wand);
		if (entity.First("AbilityComponent", true) is { } ability) {
			ability.Set("mana", wand.State.Mana);
			ability.Set("mana_max", wand.State.Stats.ManaMax);
			ability.Set("mana_charge_speed", wand.State.Stats.ManaChargeSpeed);
		}
		LiteAcquisition.PreserveNative(entity);
	}

	internal static WandState State(NoitaEntity entity) => Held.TryGetValue(entity, out var wand) ? wand.State : null;

	internal static NoitaEntity RestoreGround(TWorld world, NoitaWand wand, float x, float y)
	{
		if (wand.GroundWandTemplate is { } template) return InventoryKeep.RestoreLooseWand(world, template, x, y);
		// A role carries a deck and prefab reference. The installed prefab supplies the components and scripts.
		if (wand.GroundWandFile == null || world.Factory.Create(world, wand.GroundWandFile, x, y) is not { } item) return null;
		item.PersistentId = wand.NativeWandId;
		var ability = item.First("AbilityComponent", true);
		if (ability != null && wand.SpritePath.Length != 0) ability.Set("sprite_file", wand.SpritePath);
		foreach (NoitaComponent component in item.Components)
			if (component is AbilityActions or LuaScriptComponent) component.LifecycleAdded = true;
		if (item.First("SpriteComponent", true) is { } sprite && wand.SpritePath.Length != 0) {
			sprite.Set("image_file", wand.SpritePath);
			sprite.Set("offset_x", wand.GripX);
			sprite.Set("offset_y", wand.GripY);
		}
		if (item.ComponentsOf("HotspotComponent", includeDisabled: true, tag: "shoot_pos").FirstOrDefault() is { } tip)
			tip.Set("offset", new Vec2(wand.TipX - wand.GripX, wand.TipY - wand.GripY));
		return item;
	}

	internal static Item Return(NoitaEntity entity)
	{
		if (!Held.TryGetValue(entity, out var wand)) return null;
		ReadMana(entity, wand);
		Project(entity, wand);
		wand.GroundDropId = Guid.Empty;
		Held.Remove(entity);
		return wand.Item;
	}

	internal static TagCompound CaptureHeld(NoitaEntity entity)
	{
		if (!Held.TryGetValue(entity, out var wand)) return null;
		ReadMana(entity, wand);
		var tag = ItemIO.Save(wand.Item);
		// The enclosing InventoryKeep graph already contains the native item.
		tag.GetCompound("data").Remove("groundWandTemplate");
		return tag;
	}

	private static void ReadMana(NoitaEntity entity, NoitaWand wand)
	{
		if (entity.First("AbilityComponent", true) is { } ability)
			wand.State.Mana = Math.Clamp(ability.F("mana"), 0, wand.State.Stats.ManaMax);
	}

	internal static void RestoreHeld(NoitaEntity entity, TagCompound tag)
	{
		if (ItemIO.Load(tag).ModItem is not NoitaWand wand)
			throw new System.IO.InvalidDataException("held ground wand");
		Held.Add(entity, wand);
	}

	/// <summary>Use the physical deck on the host item if someone edited it while it was held by a player.</summary>
	internal static void PrepareCards(TWorld world, NoitaEntity entity, WandState state)
	{
		var old = entity.Children.Where(c => c.First("ItemActionComponent", true) != null).ToList();
		foreach (var card in state.Slots)
			if (card != null) MoveCard(card.ActionId, permanent: false, card.UsesRemaining, card.CardId);
		foreach (string id in state.Stats.AlwaysCasts) MoveCard(id, permanent: true, -1, Guid.Empty);
		foreach (var card in old) world.Unload(card);

		void MoveCard(string action, bool permanent, int uses, Guid id)
		{
			var card = old.Find(e => e.First("ItemActionComponent", true).S("action_id") == action &&
				e.First("ItemComponent", true)?.B("permanently_attached") == permanent);
			if (card == null) card = world.CreateActionItem(action, entity.X, entity.Y);
			else {
				old.Remove(card);
				entity.Children.Remove(card);
				card.Parent = null;
			}
			entity.AddChild(card);
			var item = card.First("ItemComponent", true);
			item.Set("permanently_attached", permanent);
			if (!permanent) { item.Set("uses_remaining", uses); card.PersistentId = id; }
		}
	}
}
