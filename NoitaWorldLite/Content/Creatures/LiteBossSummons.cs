using System;
using System.Collections.Generic;
using System.Linq;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

[Autoload(false)]
internal sealed class LiteBossSummonItem(LiteItemEntry entry, LiteEnemyRegistry.Enemy boss) : ModItem
{
	internal LiteItemEntry Entry => entry;
	public override string Name => entry.ModItem;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;
	public override LocalizedText DisplayName => this.GetLocalization(nameof(DisplayName), () => entry.NameEn);
	public override LocalizedText Tooltip => this.GetLocalization(nameof(Tooltip), () => entry.NoteEn);

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = 3;
		if (NoitaRuntime.Texture("boss-summon:" + entry.Id, () => boss.Icon()?.Upscale(2)) is { } texture)
			TextureAssets.Item[Type] = texture;
	}

	public override void SetDefaults()
	{
		Item.width = Item.height = 24;
		Item.maxStack = 20;
		Item.consumable = false;
		Item.useStyle = ItemUseStyleID.HoldUp;
		Item.useTime = Item.useAnimation = 30;
		Item.noMelee = true;
		Item.rare = entry.MinTier switch {
			<= 3 => ItemRarityID.Orange,
			4 => ItemRarityID.LightRed,
			5 => ItemRarityID.Pink,
			6 => ItemRarityID.Lime,
			7 => ItemRarityID.Yellow,
			_ => ItemRarityID.Red,
		};
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is RecipeItemCreationContext) Ledger.Note("crafted boss summon", Item);
	}

	public override bool CanUseItem(Player player) =>
		Main.netMode != NetmodeID.MultiplayerClient || !NetworkBossSummon.Busy;

	public override bool? UseItem(Player player)
	{
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (LiteNaturalSpawns.TrySummonBossEncounter(player, entry.BossEncounter, out string failKey))
				LiteBossSummons.Consume(player.inventory[player.selectedItem]);
			else LiteBossSummons.ShowFailure(failKey);
			return true;
		}
		if (Main.netMode == NetmodeID.MultiplayerClient && player.whoAmI == Main.myPlayer) {
			NetworkBossSummon.Request(player, (byte)player.selectedItem, Type);
			return true;
		}
		return null;
	}
}

internal static class LiteBossSummons
{
	internal const string TextPrefix = "Mods.NoitaWorldLite.BossSummon.";
	private static readonly Dictionary<string, int> ItemTypeByLeaderId = new(StringComparer.Ordinal);
	private static readonly Dictionary<string, int> ItemTypeByBossId = new(StringComparer.Ordinal);

	internal static void Register(Mod mod)
	{
		foreach (var entry in LiteItemAcquisition.Rules.Items.Values.Where(e => e.Category == "boss_summon")) {
			var boss = LiteEnemyRegistry.All.Single(enemy => enemy.Entry.Id == entry.BossEncounter && enemy.Entry.Boss &&
				enemy.Entry.Routes.Length > 0 && enemy.Entry.EarliestTier == entry.MinTier);
			var item = new LiteBossSummonItem(entry, boss);
			mod.AddContent(item);
			ItemTypeByLeaderId.Add(entry.BossEncounter, item.Type);
			ItemTypeByBossId.Add(entry.BossEncounter, item.Type);
			if (LiteNaturalSpawns.Rules.GroupByLeader.TryGetValue(entry.BossEncounter, out var group))
				foreach (string member in group.Members) ItemTypeByBossId.Add(member, item.Type);
		}
	}

	internal static int ItemTypeForBoss(string id) => ItemTypeByBossId.GetValueOrDefault(id);

	internal static void Clear()
	{
		ItemTypeByLeaderId.Clear();
		ItemTypeByBossId.Clear();
	}

	internal static void Consume(Item item)
	{
		if (--item.stack <= 0) item.TurnToAir();
	}

	internal static void ShowFailure(string key) => Main.NewText(Language.GetTextValue(TextPrefix + key), 255, 190, 120);
}
