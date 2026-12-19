using System;
using System.Collections.Generic;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using Terraria;

namespace NoitaWorld.Content.Perks;

/// <summary>A prepared personal action. The owner saves the portable changes before the host commits them.</summary>
internal static class LitePerkUse
{
	private sealed record PersonalEffect(Func<Player, bool> CanApply, Func<Player, Guid, Action> Apply);
	private static readonly Dictionary<string, PersonalEffect> Personal = new(StringComparer.Ordinal);

	internal static void RegisterPersonal(string id, Func<Player, bool> canUse, Func<Player, Guid, Action> apply) =>
		Personal.Add(id, new(canUse, apply));

	internal static void UnregisterPersonal(string id) => Personal.Remove(id);

	internal static bool CanUse(Player player, LitePerkItem token) =>
		!player.dead && token.Item.stack == 1 && token.Identity != Guid.Empty && Progression.Tier() >= token.Route.Tier &&
		(token.Route.Id == "GAMBLE" || Personal.TryGetValue(token.Route.Id, out var effect) && effect.CanApply(player));

	internal static bool TryPlan(Player player, byte tokenSlot, byte wandSlot, out Dictionary<byte, Item> changes)
	{
		changes = null;
		if (player.dead || player.inventory[tokenSlot].ModItem is not LitePerkItem token || token.Item.stack != 1 ||
			token.Identity == Guid.Empty || Progression.Tier() < token.Route.Tier)
			return false;
		Dictionary<byte, Item> plan = new() { [tokenSlot] = new Item() };
		switch (token.Route.Carrier) {
			case "consumable":
				if (wandSlot != byte.MaxValue || !CanUse(player, token)) return false;
				if (token.Route.Id == "GAMBLE" && !AddGamble(player, tokenSlot, plan)) return false;
				break;
			case "wand-craft":
				if (wandSlot >= 50 || !PerkWandCraft.TryPlan(player, tokenSlot, wandSlot, token, plan, out _)) return false;
				break;
			default:
				return false;
		}
		changes = plan;
		return true;
	}

	private static bool AddGamble(Player player, byte tokenSlot, Dictionary<byte, Item> changes)
	{
		var pool = LitePerks.AccessoryPool(Progression.Tier());
		int free = Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);
		if (free < 0 || pool.Length == 0) return false;
		Item first = LitePerks.Create(pool[Main.rand.Next(pool.Length)].Id);
		Item second = LitePerks.Create(pool[Main.rand.Next(pool.Length)].Id);
		if (first == null || second == null) return false;
		changes[tokenSlot] = first;
		changes[(byte)free] = second;
		return true;
	}

	internal static Action ApplyPersonal(Player player, string perk, Guid token) =>
		Personal.TryGetValue(perk, out var effect) ? effect.Apply(player, token) : null;

	internal static void Complete(Player player, string perk, int consumedType, byte wandSlot, Dictionary<byte, Item> changes)
	{
		Ledger.Retire("used perk " + perk, consumedType);
		foreach (var (slot, item) in changes)
			if (slot != wandSlot && !item.IsAir)
				Ledger.Note(perk == "GAMBLE" ? "perk gamble reward" : "wand craft return", item);
		// A consumed token takes the place of the original accepted perk pickup at the actor's location.
		var at = InheritTransformBehaviour.NativePlayerPosition(player);
		NativeAudioSystem.TryPlay("data/audio/Desktop/event_cues.bank", "event_cues/perk/create", at.X, at.Y, null);
	}
}
