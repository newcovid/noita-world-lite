using System;

namespace NoitaWorld.Core.Entities;

/// <summary>Ability's initial action children; casting is handled by the host's Gun context.</summary>
public sealed class AbilityActions() : NoitaComponent("AbilityComponent"), IOrdered
{
	public int Order => 5;
	public override void OnAdded()
	{
		foreach (string id in S("add_these_child_actions").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			var card = World.CreateActionItem(id, Entity.X, Entity.Y);
			if (card == null) continue;
			Entity.AddChild(card);
			DisableWorldTags(card);
		}
	}

	private static void DisableWorldTags(NoitaEntity entity)
	{
		foreach (var component in entity.Components)
			if (component.Tags.Contains("enabled_in_world")) component.Enabled = false;
		foreach (var child in entity.Children) DisableWorldTags(child);
	}
}

/// <summary>The enabled reloader continues charging an inventory wand even when its Ability component is disabled.</summary>
public sealed class ManaReloader() : NoitaComponent("ManaReloaderComponent")
{
	public override void Update()
	{
		if (Entity.First("AbilityComponent", true) is not { } ability) return;
		float current = ability.F("mana"), maximum = ability.F("mana_max", 100);
		// The native pass only applies the signed rate while mana is below maximum.
		ability.Set("mana", current < maximum ? Math.Min(maximum, current + ability.F("mana_charge_speed", 10) / WorldScale.TicksPerSecondF) : maximum);
	}
}
