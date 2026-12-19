using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Physics;

/// <summary>The item knowledge and inventory selection used by JobDefault.</summary>
public static class AnimalItemUse
{
	private static readonly string[] Flags = {
		"is_ranged_weapon", "is_throwable_weapon", "is_melee_weapon", "is_self_healing", "is_other_healing",
		"is_self_buffing", "is_other_buffing", "is_weapon", "is_known", "is_safe", "is_consumed", "never_use",
	};

	/// <summary>Missing knowledge is computed immediately; an existing component is recomputed only on the native refresh pulse.</summary>
	public static NoitaComponent Knowledge(EntityWorld world, NoitaEntity item, bool refresh)
	{
		var knowledge = item.First("ItemAIKnowledgeComponent", includeDisabled: true);
		if (knowledge != null && !refresh) return knowledge;
		if (knowledge == null) {
			knowledge = world.AddComponent(item, world.Factory?.CreateComponent("ItemAIKnowledgeComponent", new Dictionary<string, string>())
				?? new NoitaComponent("ItemAIKnowledgeComponent"));
			world.OnComponentAddedLive(knowledge);
		}
		// The native pass copies default knowledge before the action loop. An explicit safe flag is the sole true default.
		foreach (string flag in Flags) knowledge.Set(flag, flag == "is_safe");
		knowledge.Set("ranged_min_distance", 0);
		int usable = 0;
		foreach (var child in item.Children) {
			if (!child.Alive || child.First("ItemActionComponent", true) is not { } card ||
				world.Actions?[card.S("action_id")] is not { } action) continue;
			if (action.Type == ActionType.Projectile) knowledge.Set("is_ranged_weapon", true);
			// The native loop assigns this for every card; a later card can replace a previous true value.
			knowledge.Set("never_use", action.AiNeverUses);
			if (action.MaxUses < 1 || child.First("ItemComponent", true) is { } itemData && itemData.I("uses_remaining") != 0) usable++;
		}
		bool weapon = knowledge.B("is_ranged_weapon") || knowledge.B("is_throwable_weapon") || knowledge.B("is_melee_weapon");
		knowledge.Set("is_weapon", weapon);
		if (weapon) knowledge.Set("is_self_healing", false);
		if (usable == 0) knowledge.Set("is_consumed", true);
		return knowledge;
	}

	public readonly record struct Selection(NoitaEntity Item, NoitaComponent Knowledge, Vector2 Target);

	/// <summary>Quick/full child order, disabled knowledge included; a live ranged prey stops the native enumeration.</summary>
	public static Selection? Select(EntityWorld world, NoitaEntity owner, NoitaEntity prey, bool refresh)
	{
		if (owner.First("Inventory2Component") == null || owner.First("ControlsComponent") == null) return null;
		foreach (var item in world.InventoryItems(owner)) {
			var knowledge = Knowledge(world, item, refresh);
			if (!knowledge.B("never_use") && knowledge.B("is_ranged_weapon") && prey is { Alive: true, Dying: false })
				return new(item, knowledge, AnimalAimPoints.Centre(prey));
		}
		return null;
	}

	/// <summary>the message starts two pixels towards the prey and one pixel up, retaining the full aim delta.</summary>
	public static (Vector2 Origin, Vector2 Target, Vector2 Direction) Aim(NoitaEntity item, Vector2 target)
	{
		var at = new Vector2(item.X, item.Y);
		Vector2 delta = target - at;
		Vector2 direction = delta.LengthSquared() > 0 ? Vector2.Normalize(delta) : Vector2.Zero;
		Vector2 origin = at + direction * 2 - Vector2.UnitY;
		return (origin, origin + delta, direction);
	}
}
