using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public sealed partial class TWorld
{
	private readonly Dictionary<NoitaEntity, bool> _newWands = new();
	private readonly Dictionary<NoitaEntity, Microsoft.Xna.Framework.Vector2> _thrownWands = new();
	private readonly List<(GroundWandKey Key, Item Item)> _groundWands = new();
	private long _groundWandsFrame = -1;

	public override bool PickUpInventoryItem(NoitaEntity owner, NoitaEntity item, bool effects = true)
	{
		if (!Authority.Write() || owner is not { Alive: true } || item is not { Alive: true }) return false;
		if (owner is PlayerProxy player) {
			Pickups.Pickup(item, player.Player);
			return item is { Alive: false };
		}
		return base.PickUpInventoryItem(owner, item, effects);
	}

	public override void RefreshPlayerSpells(NoitaEntity owner)
	{
		if (!Authority.Write() || owner is not PlayerProxy { Player: { active: true, dead: false } player }) return;
		if (Main.netMode != NetmodeID.Server)
			SpellRefresh.Refresh(player, announce: false);
		else if (NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer))
			NetworkWands.RequestRefresh(peer, pickup: true);
	}

	public override void DropInventoryItems(NoitaEntity owner)
	{
		if (Authority.Write()) { LiteAcquisition.TrackInventory(owner); base.DropInventoryItems(owner); }
	}

	public override bool ThrowInventoryItem(NoitaEntity owner, NoitaEntity item, System.Numerics.Vector2 origin, System.Numerics.Vector2 target)
	{
		if (!Authority.Write() || !base.ThrowInventoryItem(owner, item, origin, target)) return false;
		if (item.First<VelocityBehaviour>() is { } thrown) thrown.ThrownFrame = Frame;
		if (item.Alive && Pickups.IsWand(item) && item.First("VelocityComponent") is { } velocity) {
			var v = velocity.V("mVelocity");
			_thrownWands[item] = NoitaScale.VelToWorld(new(v.X, v.Y));
		}
		return true;
	}

	protected override void OnInventoryItemDropped(NoitaEntity item)
	{
		if (Pickups.IsWand(item)) {
			_newWands.TryAdd(item, false);
		}
		else if (item.First("ItemActionComponent", true) != null && !_newCards.Contains(item)) _newCards.Add(item);
	}

	internal void TakeNearbyGroundWand(NoitaEntity owner, NoitaComponent picker)
	{
		if (!Authority.Write() || owner.DeathSent || !picker.B("is_in_npc") || picker.I("only_pick_this_entity") != 0) return;
		if (_groundWandsFrame != Frame) {
			_groundWandsFrame = Frame;
			_groundWands.Clear();
			foreach (Item ground in Main.ActiveItems)
				if (GroundWandSlots.Managed(ground) && (uint)ground.whoAmI < Main.maxItems)
					_groundWands.Add((GroundWandSlots.Key(ground.whoAmI, (NoitaWand)ground.ModItem), ground));
		}
		foreach (var (key, ground) in _groundWands) {
			if (!GroundWandSlots.Locate(key, out Item live) || !ReferenceEquals(ground, live) ||
				ground.ModItem is not NoitaWand { PickupWaitFrames: 0, NpcPickupWaitFrames: 0 } wand ||
				ground.shimmerTime != 0 || ground.timeLeftInWhichTheItemCannotBeTakenByEnemies != 0) continue;
			var at = NoitaScale.FromWorld(ground.Center);
			float dx = at.X - owner.X, dy = at.Y - owner.Y;
			if (Math.Abs(dx) > 15 || Math.Abs(dy) > 15 || !WithinGroundWandRadius(dx, dy, wand.NpcPickupRadius) ||
				!HasInventorySpace(owner, wand.NpcPickupToFull, out _)) continue;
			NoitaEntity item = GroundWandInventory.RestoreGround(this, wand, at.X, at.Y);
			if (item == null) continue;
			if (item.First("ItemComponent", true) is not { } data || !data.B("is_pickable", true) ||
				item.First("AbilityComponent", true)?.B("use_gun_script") != true ||
				!WithinGroundWandRadius(dx, dy, data.F("item_pickup_radius")) ||
				!HasInventorySpace(owner, data.I("preferred_inventory") == 1 || data.S("preferred_inventory") == "FULL", out _)) {
				Unload(item);
				continue;
			}
			// No script-forced move or deadline write happens before ordinary qualification.
			GroundWandInventory.PrepareCards(this, item, wand.State);
			if (!StoreInventoryItem(owner, item, data)) { Unload(item); continue; }
			GroundWandSlots.Remove(key);
			wand.GroundDropId = Guid.Empty;
			if (item.Alive) {
				GroundWandInventory.Attach(item, wand);
				Activate(item);
				if (data.B("play_pick_sound", true))
					NativeAudioSystem.TryPlay("data/audio/Desktop/event_cues.bank", "event_cues/pick_item_generic/create",
						owner.X, owner.Y, fallback: null);
			}
			Diagnostics.RuntimeDiagnostics.Observer?.Event("ground_wand_npc", new { owner = owner.Id, item = item.Id, key.Wand, key.Drop, key.Slot });
			return;
		}
	}

	private static bool WithinGroundWandRadius(float dx, float dy, float radius) => radius > 0 && dx * dx + dy * dy <= radius * radius;

	/// <summary>A script may put a newly loaded wand in an NPC's inventory before the next tick converts loose loot.</summary>
	private void DropLooseWands()
	{
		if (_newWands.Count == 0) return;
		var pending = _newWands.ToArray();
		_newWands.Clear();
		foreach (var (entity, still) in pending) {
			bool thrown = _thrownWands.Remove(entity, out var velocity);
			if (entity.Alive && entity.Parent == null && WandGenerator.Read(entity, live: true) is { } wand) {
				if (thrown && entity.First("VelocityComponent") is { } moving) {
					var v = moving.V("mVelocity"); velocity = NoitaScale.VelToWorld(new(v.X, v.Y));
				}
				var returned = GroundWandInventory.Return(entity);
				var loot = returned ?? LiteAcquisition.NativeWand(wand, entity);
				if (loot == null) { Kill(entity); continue; }
				var item = entity.First("ItemComponent", true);
				var projectedWand = (Items.NoitaWand)loot.ModItem;
				if (returned == null) {
					projectedWand.GroundPickupNoticePending = item != null && !item.B("has_been_picked_by_player") &&
						entity.Components.Any(c => c.Enabled && c.S("script_item_picked_up") == "data/scripts/particles/wand_pickup.lua");
					GroundWandInventory.Project(entity, projectedWand);
				}
				// The native pass permits ordinary pickup only after next_frame_pickable, including its last blocked frame.
				projectedWand.PickupWaitFrames = (int)System.Math.Clamp((item?.I("next_frame_pickable", -1) ?? -1) - Frame + 1, 0, int.MaxValue);
				Item placed;
				if (returned == null) {
					placed = WorldLoot.DropLoot(loot, entity.X, entity.Y, still);
					LiteAcquisition.RecordNativeBossDelivery(entity, wand: true);
				}
				else if (Ledger.HasRoomForDrops(1))
					placed = Ledger.ReturnToGround(new EntitySource_WorldGen(), NoitaScale.ToWorld(entity.X, entity.Y), NoitaPersistence.MarkLoot(loot), still);
				else {
					GroundWandSlots.Place(loot);
					NoitaPersistence.GroundItems.Add((NoitaScale.ToWorld(entity.X, entity.Y), ItemIO.Save(loot)));
					Kill(entity);
					continue;
				}
				if (thrown && placed != null) {
					placed.velocity = velocity;
					if (Terraria.Main.netMode == Terraria.ID.NetmodeID.Server)
						Terraria.NetMessage.SendData(Terraria.ID.MessageID.SyncItem, -1, -1, null, placed.whoAmI);
				}
				World.WorldLoot.Wands++;
				Kill(entity);
			}
		}
	}
}
