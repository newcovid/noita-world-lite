using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent.ItemDropRules;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>Append to native container loot; inventory opening remains Terraria's local-player operation.</summary>
public sealed class LiteContainerLoot : GlobalItem
{
	private sealed class BagDrop(ulong frame) { public ulong Frame { get; } = frame; }
	private static readonly ConditionalWeakTable<NPC, BagDrop> BagDrops = new();

	public override void OnSpawn(Item item, IEntitySource source)
	{
		// Native NPC loot is emitted before OnKill. Observe the actual bag instead of assuming a mod boss has one.
		if (Main.netMode == NetmodeID.MultiplayerClient || !ItemID.Sets.BossBag[item.type]
			|| source is not EntitySource_Loot { Entity: NPC npc }) return;
		BagDrops.Remove(npc);
		BagDrops.Add(npc, new BagDrop(Main.GameUpdateCount));
	}

	internal static bool TakeBagDrop(NPC npc)
	{
		bool dropped = BagDrops.TryGetValue(npc, out BagDrop stamp) && stamp.Frame == Main.GameUpdateCount;
		BagDrops.Remove(npc);
		return dropped;
	}
	public override void Unload() => BagDrops.Clear();

	public override void ModifyItemLoot(Item item, ItemLoot itemLoot)
	{
		if (ItemID.Sets.BossBag[item.type] || ItemID.Sets.IsFishingCrate[item.type])
			itemLoot.Add(new LiteSpellLootRule(item.type));
	}
}

internal sealed class LiteSpellLootRule(int itemType) : IItemDropRule
{
	public List<IItemDropRuleChainAttempt> ChainedRules { get; } = new();
	private int ContainerItemType(DropAttemptInfo info) => info.item > 0 && info.item < ItemLoader.ItemCount ? info.item : itemType;
	internal static LiteAcquisitionSource ResolveContainerSource(int itemType, int tier, Player player = null) => LiteAcquisition.Match(
		ItemID.Sets.BossBag[itemType] ? "boss" : "crate", player?.Center ?? Vector2.Zero, itemType: itemType, player: player, tier: tier);
	public bool CanDrop(DropAttemptInfo info) => NoitaRuntime.Available && info.player != null &&
		(info.IsInSimulation || Main.netMode != NetmodeID.Server && info.player.whoAmI == Main.myPlayer) &&
		ResolveContainerSource(ContainerItemType(info), Progression.Tier(), info.player) != null;
	public ItemDropAttemptResult TryDroppingItem(DropAttemptInfo info)
	{
		int tier = Progression.Tier();
		int containerType = ContainerItemType(info);
		if (!NoitaRuntime.Available || info.player == null ||
			ResolveContainerSource(containerType, tier, info.player) is not { } source)
			return new() { State = ItemDropAttemptResultState.DoesntFillConditions };
		if (!info.IsInSimulation && (Main.netMode == NetmodeID.Server || info.player.whoAmI != Main.myPlayer))
			return new() { State = ItemDropAttemptResultState.DoesntFillConditions };
		info.item = containerType;
		bool any = false;
		foreach (Item reward in LiteAcquisition.Rewards(source, info.player.Center, info.rng, wand: true, tier: tier, clientProcedural: true)) {
			if (!info.IsInSimulation) Ledger.ContainerDrop(source.Id, info, reward);
			any = true;
		}
		return new() { State = any ? ItemDropAttemptResultState.Success : ItemDropAttemptResultState.FailedRandomRoll };
	}
	public void ReportDroprates(List<DropRateInfo> drops, DropRateInfoChainFeed ratesInfo)
	{
		if (NoitaRuntime.Catalog == null) return;
		var wandGroups = new Dictionary<double, List<int>>();
		var groups = new Dictionary<(string Id, double Chance, int MaxCount), List<int>>();
		for (int tier = 0; tier <= 8; tier++) {
			if (ResolveContainerSource(itemType, tier) is not { } source) continue;
			if (source.WandChance > 0) {
				double wandChance = Math.Round(source.WandChance, 6);
				if (!wandGroups.TryGetValue(wandChance, out var wandStages)) wandGroups.Add(wandChance, wandStages = new());
				wandStages.Add(tier);
			}
			var pool = LiteAcquisition.Rules.GetPool(source.Id, tier);
			var weights = pool.Select(entry => (entry.Id, entry.Routes.Single(route => route.Source == source.Id).Weight)).ToArray();
			double total = weights.Sum(entry => (double)entry.Weight);
			foreach (var entry in weights) {
				double weight = entry.Weight / total;
				double chance = Enumerable.Range(source.MinCount, source.MaxCount - source.MinCount + 1)
					.Average(count => 1 - Math.Pow(1 - weight, count)) * source.Chance;
				var key = (entry.Id, Math.Round(chance, 6), source.MaxCount);
				if (!groups.TryGetValue(key, out var stages)) groups.Add(key, stages = new());
				stages.Add(tier);
			}
		}
		int wandType = ModContent.ItemType<NoitaWand>();
		if (wandType > 0) {
			foreach (var (wandChance, stages) in wandGroups) {
				var conditions = ratesInfo.conditions;
				if (stages.Count != 9) {
					conditions = conditions == null ? new() : new(conditions);
					conditions.Add(new LiteStageDropCondition(stages.ToArray()));
				}
				drops.Add(new(wandType, 1, 1, (float)wandChance * ratesInfo.parentDroprateChance, conditions));
			}
		}
		foreach (var (reward, stages) in groups) {
			if (!ModContent.TryFind(NoitaWorldMod.Instance.Name, "Spell_" + reward.Id, out ModItem item)) continue;
			var conditions = ratesInfo.conditions;
			if (stages.Count != 9) {
				conditions = conditions == null ? new() : new(conditions);
				conditions.Add(new LiteStageDropCondition(stages.ToArray()));
			}
			drops.Add(new(item.Type, 1, reward.MaxCount, (float)reward.Chance * ratesInfo.parentDroprateChance, conditions));
		}
		if (ResolveContainerSource(itemType, Progression.Tier()) is { } current)
			Chains.ReportDroprates(ChainedRules, (float)Math.Max(current.Chance, current.WandChance), drops, ratesInfo);
	}
}

internal sealed class LiteStageDropCondition(int[] tiers) : IItemDropRuleCondition
{
	public bool CanDrop(DropAttemptInfo info) => tiers.Contains(Progression.Tier());
	public bool CanShowItemDropInUI() => true;
	public string GetConditionDescription()
	{
		var ranges = new List<string>();
		for (int i = 0; i < tiers.Length; i++) {
			int first = tiers[i];
			while (i + 1 < tiers.Length && tiers[i + 1] == tiers[i] + 1) i++;
			ranges.Add(first == tiers[i] ? $"T{first}" : $"T{first}–T{tiers[i]}");
		}
		return (NoitaRuntime.Language == "zh-cn" ? "世界阶段 " : "World stage ") + string.Join(", ", ranges);
	}
}
