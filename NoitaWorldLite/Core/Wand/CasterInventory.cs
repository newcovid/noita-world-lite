using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Wand;

/// <summary>
/// A cast-scoped view of host-carried wands for native actions (ZETA and CESSATION).
/// Cards are references for action lookup, not pickups or another owner of the saved inventory.
/// </summary>
public sealed class CasterInventory : IDisposable
{
	private readonly EntityWorld _world;
	private readonly NoitaEntity _quick;
	private readonly NoitaComponent _inventory;
	private readonly long _wandFrame, _worldFrame;
	public NoitaComponent ActiveAbility { get; }

	public CasterInventory(EntityWorld world, NoitaEntity caster, WandState active, IEnumerable<WandState> carried, long? wandFrame = null, WandManaPool backupMana = default)
	{
		_world = world;
		_worldFrame = world.Frame;
		_wandFrame = wandFrame ?? _worldFrame;
		_quick = world.Register(new NoitaEntity { Name = "inventory_quick", X = caster.X, Y = caster.Y });
		caster.AddChild(_quick);
		_inventory = world.AddComponent(caster, new NoitaComponent("Inventory2Component"));
		foreach (WandState wand in carried.Append(active).Where(w => w != null).Distinct()) {
			var item = world.Register(new NoitaEntity { X = caster.X, Y = caster.Y });
			item.Tags.Add("wand");
			_quick.AddChild(item);
			bool isActive = ReferenceEquals(wand, active);
			var ability = world.AddComponent(item, new NoitaComponent("AbilityComponent") {
				Fields = {
					["use_gun_script"] = true,
					["mana"] = isActive ? backupMana.EffectiveMana(wand.Mana) : wand.Mana,
					["mana_max"] = isActive ? backupMana.EffectiveManaMax(wand.Stats.ManaMax) : wand.Stats.ManaMax,
					["mana_charge_speed"] = wand.Stats.ManaChargeSpeed,
					["mNextFrameUsable"] = _worldFrame + wand.NextCastFrame - _wandFrame,
					["mReloadNextFrameUsable"] = _worldFrame + wand.ReloadEndFrame - _wandFrame,
					["mCastDelayStartFrame"] = world.Frame,
				}
			});
			world.BindInventoryClock(ability);
			if (isActive) {
				_inventory.Set("mActiveItem", item.Id);
				ActiveAbility = ability;
			}
			// Native ZETA enumerates all cards, including permanent and exhausted cards, without consuming them.
			foreach (string id in wand.Stats.AlwaysCasts.Concat(wand.Slots.Where(s => s != null).Select(s => s.ActionId))) {
				var card = world.Register(new NoitaEntity());
				world.AddComponent(card, new NoitaComponent("ItemActionComponent") { Fields = { ["action_id"] = id } });
				item.AddChild(card);
			}
		}
	}

	/// <summary>Native actions may extend the active ability beyond the ordinary shot/reload clock.</summary>
	public void ApplyAbilityTiming(WandState active) =>
		active.NextCastFrame = Math.Max(active.NextCastFrame, _wandFrame + (long)(ActiveAbility?.D("mNextFrameUsable") ?? _worldFrame) - _worldFrame);

	public void Dispose()
	{
		_world.RemoveComponent(_inventory);
		_world.Unload(_quick);
	}
}
