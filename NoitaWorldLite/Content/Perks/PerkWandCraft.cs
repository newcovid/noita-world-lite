using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Perks;

internal static class PerkWandCraft
{
	private const byte ManaUpgrade = 1, SpeedUpgrade = 2;
	private static readonly string[] OriginalAlwaysCast = { "DAMAGE", "CRITICAL_HIT", "HOMING", "SPEED", "ACID_TRAIL", "SINEWAVE" };
	internal static bool TryPlan(Player player, byte tokenSlot, byte wandSlot, LitePerkItem token, Dictionary<byte, Item> changes, out bool alwaysCastFull)
	{
		alwaysCastFull = false;
		if (LitePerkOath.EditingBlocked(player) || wandSlot == tokenSlot || player.inventory[wandSlot].ModItem is not NoitaWand current ||
			current.State.Slots.Length != current.State.Stats.Capacity)
			return false;
		string perk = token.Route.Id;
		alwaysCastFull = perk == "ALWAYS_CAST" && current.State.Stats.AlwaysCasts.Count >= WandProgressionRules.MaxCraftedAlwaysCasts;
		if (alwaysCastFull) return false;

		Item copy = current.Item.Clone();
		var result = (NoitaWand)copy.ModItem;
		WandState state = result.State;
		WandStats stats = state.Stats;
		// A preview and its confirmed token/wand pair use the same host-independent draws.
		var rng = new Random(token.Identity.GetHashCode() ^ current.NetworkId.GetHashCode());
		switch (perk) {
			case "ALWAYS_CAST":
				if (SelectAlwaysCast(rng) is not string id) return false;
				stats.AlwaysCasts.Add(id);
				break;
			case "EXTRA_MANA":
				if ((result.PerkUpgrades & ManaUpgrade) != 0 || stats.Capacity <= 1) return false;
				stats.ManaMax = Math.Min(20000, stats.ManaMax + rng.Next(10, 21) * rng.Next(10, 31));
				stats.ManaChargeSpeed = Math.Min(20000, Math.Min(stats.ManaChargeSpeed * rng.Next(200, 351) * 0.01f,
					stats.ManaChargeSpeed + rng.Next(100, 301)));
				int capacity = Math.Max(1, stats.Capacity / 2);
				if (!ReturnExtra(player, state, capacity, tokenSlot, changes)) return false;
				Resize(state, capacity);
				result.PerkUpgrades |= ManaUpgrade;
				break;
			case "NO_MORE_SHUFFLE":
				if (!stats.Shuffle) return false;
				stats.Shuffle = false;
				break;
			case "FASTER_WANDS":
				if ((result.PerkUpgrades & SpeedUpgrade) != 0) return false;
				stats.FireRateWait = (int)(stats.FireRateWait * 0.8f - 5);
				stats.ReloadTime = (int)(stats.ReloadTime * 0.8f - 5);
				stats.ManaChargeSpeed += 30;
				result.PerkUpgrades |= SpeedUpgrade;
				break;
			case "EXTRA_SLOTS":
				int slotCap = WandProgressionRules.StageSlotCap(Progression.Tier());
				if (WandProgressionRules.ExtraSlotsUpgradeCount(result.PerkUpgrades) >= WandProgressionRules.MaxExtraSlotsUpgradesPerWand ||
					stats.Capacity >= slotCap)
					return false;
				Resize(state, Math.Min(slotCap, stats.Capacity + WandProgressionRules.ExtraSlotsPerUpgrade));
				result.PerkUpgrades = WandProgressionRules.WithAddedExtraSlotsUpgrade(result.PerkUpgrades);
				break;
			default:
				return false;
		}
		result.Edited = true;
		result.NetworkRevision = Protocol.Next(result.NetworkRevision);
		result.State.MarkDirty();
		changes[wandSlot] = copy;
		return true;
	}

	private static void Resize(WandState state, int capacity)
	{
		WandSlot[] slots = state.Slots;
		Array.Resize(ref slots, capacity);
		state.Stats.Capacity = capacity;
		state.Slots = slots;
	}

	private static bool ReturnExtra(Player player, WandState state, int capacity, byte tokenSlot, Dictionary<byte, Item> changes)
	{
		var free = Enumerable.Range(0, 50).Where(i => i == tokenSlot || player.inventory[i].IsAir).Select(i => (byte)i).ToArray();
		WandSlot[] displaced = state.Slots.Skip(capacity).Where(s => s != null).ToArray();
		if (displaced.Length > free.Length) return false;
		for (int i = 0; i < displaced.Length; i++) {
			WandSlot slot = displaced[i];
			Item returned = Progression.SpellItemFor(slot.ActionId, slot.UsesRemaining, slot.CardId);
			if (returned == null) return false;
			returned.stack = slot.Count;
			changes[free[i]] = returned;
		}
		return true;
	}

	private static string SelectAlwaysCast(Random rng)
	{
		int tier = Progression.Tier();
		var actions = NoitaRuntime.Catalog.All.Where(a => a.MaxUses < 0 && !a.NeverUnlimited &&
			LiteAcquisition.Rules.CanAcquire(a.Id, tier)).ToArray();
		var preferred = OriginalAlwaysCast.Where(id => actions.Any(a => a.Id == id)).ToArray();
		if (preferred.Length > 0 && rng.Next(2) == 0) return preferred[rng.Next(preferred.Length)];
		var categories = new[] {
			(Type: ActionType.Modifier, Weight: 86), (Type: ActionType.StaticProjectile, Weight: 7),
			(Type: ActionType.Projectile, Weight: 6), (Type: ActionType.Utility, Weight: 1)
		}.Select(category => (category.Weight, Pool: actions.Where(a => a.Type == category.Type && a.SpawnLevels.Contains(6))
			.Select(a => (a.Id, Weight: a.SpawnProbabilities.ElementAtOrDefault(Array.IndexOf(a.SpawnLevels, 6))))
			.Where(a => a.Weight > 0).ToArray())).Where(category => category.Pool.Length > 0).ToArray();
		if (categories.Length == 0)
			return preferred.Length > 0 ? preferred[rng.Next(preferred.Length)] : null;
		int roll = rng.Next(categories.Sum(category => category.Weight));
		var pool = categories.First(category => (roll -= category.Weight) < 0).Pool;
		double point = rng.NextDouble() * pool.Sum(a => a.Weight);
		foreach (var choice in pool) {
			point -= choice.Weight;
			if (point <= 0) return choice.Id;
		}
		return pool[^1].Id;
	}
}
