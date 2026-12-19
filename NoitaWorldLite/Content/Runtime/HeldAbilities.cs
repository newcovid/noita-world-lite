using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;
using NVector = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

public abstract partial class SpellWorld
{
	private sealed record BoundGun(NoitaEntity Item, WandState Wand);
	private readonly Dictionary<int, BoundGun> _boundGuns = new();
	private static bool _abilityBranchNoted;
	internal (int Gun, int Item, WandState State)[] InventoryGunStates(NoitaEntity owner) =>
		_boundGuns.Where(p => p.Value.Item.Root == owner).Select(p => (p.Key, p.Value.Item.Id, p.Value.Wand)).ToArray();
	internal void RestoreInventoryGun(NoitaComponent gun, NoitaEntity item, WandState state)
	{
		state = GroundWandInventory.State(item) ?? state ?? WandGenerator.Read(item, live: true)?.ToState(Actions);
		if (state != null) _boundGuns[gun.Id] = new(item, state);
	}

	private static NoitaComponent GunFor(NoitaEntity item)
	{
		for (var entity = item; entity != null; entity = entity.Parent)
			if (entity.First("GunComponent") is { } gun) return gun;
		return null;
	}

	internal void BindInventoryGun(NoitaEntity item)
	{
		if (GunFor(item) is { } gun) RestoreInventoryGun(gun, item, null);
	}

	/// <summary>Ability receivers include disabled inventory components; the item supplies its own muzzle.</summary>
	internal void UseItemMessage(NoitaEntity item, NVector origin, NVector target,
		bool resetReload = false, bool use = true, bool rechargingFeedback = false)
	{
		if (item is not { Alive: true }) return;
		foreach (var ability in item.ComponentsOf("AbilityComponent", true).ToArray()) {
			if (resetReload) { ability.Set("mReloadFramesLeft", 0); ability.Set("mReloadNextFrameUsable", 0); }
			var offset = item.ComponentsOf("HotspotComponent", true).FirstOrDefault(c => c.Tags.Contains("shoot_pos"))?.V("offset") ?? default;
			float cosine = MathF.Cos(item.Rotation), sine = MathF.Sin(item.Rotation);
			float x = offset.X * item.ScaleX, y = offset.Y * item.ScaleY;
			NVector muzzle = new(item.X + cosine * x - sine * y, item.Y + sine * x + cosine * y);
			UseAbility(item, ability, muzzle, muzzle + target - origin, use, rechargingFeedback);
		}
	}

	private void UseAbility(NoitaEntity item, NoitaComponent ability, NVector origin, NVector target, bool use, bool rechargingFeedback)
	{
		if (Frame < ability.I("mNextFrameUsable") ||
			!ability.B("never_reload") && Frame < ability.I("mReloadNextFrameUsable") || GunFor(item) is not { } gun) return;
		if (!ability.B("use_gun_script") || ability.I("max_charged_actions") > 0) {
			if (!_abilityBranchNoted) {
				_abilityBranchNoted = true;
				NoitaWorldMod.Instance?.Logger.Warn("ItemAI [ability_usage]: non-Gun abilities and charged release still require native parity validation.");
			}
			return;
		}
		if (!use) return;
		// Equipping initializes the native Gun's deck; later messages keep that deck until the next equip.
		if (!_boundGuns.TryGetValue(gun.Id, out var bound) || bound.Item != item) {
			// The stock direct-Ability drone has an unconfigured Gun context.
			ability.Set("mana", 0); ability.Set("mNextFrameUsable", Frame); ability.Set("mCastDelayStartFrame", Frame);
			return;
		}
		var wand = bound.Wand;
		wand.Mana = ability.F("mana");
		NoitaEntity previous = UpdatedEntity;
		CastResult result;
		try { result = (this is OwnerSpellWorld local ? local.Gun : NoitaRuntime.Engine).Cast(wand, item.Root, EnemyPerkEffects.ShotModifiers(item.Root)); }
		finally { UpdatedEntity = previous; }
		ability.Set("mana", wand.Mana);
		ability.Set("mNextFrameUsable", Frame + (long)Math.Ceiling(result.CastDelay));
		ability.Set("mCastDelayStartFrame", Frame);
		ability.Set("mItemRecoil", Math.Clamp(ability.F("item_recoil_max", 1), 0, 2));
		if (result.Reloaded && result.ReloadTime > 0) {
			int duration = (int)Math.Ceiling(result.ReloadTime);
			ability.Set("reload_time_frames", duration);
			ability.Set("mReloadFramesLeft", duration);
			ability.Set("mReloadNextFrameUsable", Frame + duration);
		}
		var cards = item.Children.Where(c => c.Alive && c.First("ItemActionComponent", true) != null &&
			c.First("ItemComponent", true)?.B("permanently_attached") != true).ToArray();
		foreach (var (slot, remaining) in result.UsesChanged) {
			if ((uint)slot >= (uint)wand.Slots.Length) continue;
			var card = GroundWandInventory.State(item) == null ? cards.ElementAtOrDefault(slot) :
				cards.FirstOrDefault(c => c.PersistentId == wand.Slots[slot]?.CardId);
			card?.First("ItemComponent", true)?.Set("uses_remaining", remaining);
		}
		NVector delta = target - origin;
		float angle = delta == NVector.Zero ? 0 : MathF.Atan2(delta.Y, delta.X);
		ShotSpawner.SpawnShot(result.Root, item.Root, origin.X, origin.Y, angle, 1, 0, rigidAim: new(delta.X, delta.Y));
		if (result.Root?.Projectiles.Count > 0) EnemyPerkEffects.WandFired(item.Root, item);
	}
}
