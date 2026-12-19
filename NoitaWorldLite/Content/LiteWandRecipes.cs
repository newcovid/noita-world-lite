using System;
using System.Text;
using NoitaWorld.Content.Items;
using NoitaWorld.Core;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// Registers tiered craftable Noita wands and deterministic moon-phase NPC shop wand offers from
/// <c>Data/LiteWandRecipes.json</c>. Every recipe disables Shimmer decrafting and records through <see cref="Ledger"/>.
/// </summary>
public sealed class LiteWandRecipes : ModSystem
{
	private static LiteWandRecipeCatalog _rules;

	public static LiteWandRecipeCatalog Rules => _rules ??= LiteWandRecipeCatalog.Load(
		Encoding.UTF8.GetString(NoitaWorldMod.Instance.GetFileBytes("Data/LiteWandRecipes.json")));

	public override void PostSetupContent()
	{
		if (!NoitaRuntime.Available)
			return;
		Rules.Validate(LiteAcquisition.Rules, NoitaRuntime.Catalog);
		foreach (var entry in Rules.Recipes)
			ValidateRecipe(entry.Id, entry.Recipe);
		foreach (var shop in Rules.Shops.Values) {
			if (!NPCID.Search.ContainsName(shop.ShopNpc))
				throw new InvalidOperationException("Lite wand shop NPC is unknown: " + shop.ShopNpc);
		}
	}

	public override void AddRecipes()
	{
		if (!NoitaRuntime.Available)
			return;
		int wandType = ModContent.ItemType<NoitaWand>();
		if (wandType <= 0)
			throw new InvalidOperationException("NoitaWand item type is not registered.");

		foreach (var entry in Rules.Recipes) {
			Item configured = CreateRecipeWandItem(entry);
			Recipe recipe = Recipe.Create(wandType);
			if (recipe.createItem.ModItem is NoitaWand target && configured?.ModItem is NoitaWand source) {
				target.CopyTemplateFrom(source);
				recipe.createItem.value = configured.value;
				recipe.createItem.rare = configured.rare;
			}
			foreach (var input in entry.Recipe.Ingredients) {
				if (input.Item == "Wood")
					recipe.AddRecipeGroup(RecipeGroupID.Wood, input.Stack);
				else
					recipe.AddIngredient(ItemID.Search.GetId(input.Item), input.Stack);
			}
			if (entry.Recipe.Station.Length > 0)
				recipe.AddTile(TileID.Search.GetId(entry.Recipe.Station));
			recipe.DisableDecraft();
			if (entry.MinTier > 0) {
				int required = entry.MinTier;
				recipe.AddCondition(new Condition(Language.GetText($"Mods.NoitaWorldLite.Acquisition.Stage{required}"),
					() => Progression.Tier() >= required));
			}
			recipe.Register();
		}
	}

	internal static Item CreateRecipeWandItem(LiteWandRecipeEntry entry)
	{
		if (!NoitaRuntime.Available || entry == null)
			return null;
		GeneratedWand generated = ProceduralWandBuilder.Authored(
			WandSpriteScript.Specs(NoitaRuntime.Vfs), entry.ToStats(), entry.Level, entry.Spells);
		Item item = NoitaWand.Create(generated, entry.MinTier, allowed: null);
		if (item.ModItem is NoitaWand wand)
			wand.LiteSource = entry.Id;
		item.value = entry.ValueCopper;
		return item;
	}

	internal static Item CreateShopWand(string npcName, int tier, int moonPhase)
	{
		if (!NoitaRuntime.Available || NoitaRuntime.Catalog == null || !Rules.TryGetShopOffer(npcName, tier, out var offer))
			return null;
		int phase = ((moonPhase % LiteAcquisitionCatalog.ShopPhaseCount) + LiteAcquisitionCatalog.ShopPhaseCount)
			% LiteAcquisitionCatalog.ShopPhaseCount;
		ulong hash = NoitaHashing.Fnv64OffsetBasis;
		hash = NoitaHashing.Fnv1a64Step(hash, unchecked((uint)Main.worldID));
		hash = NoitaHashing.Fnv1a64Step(hash, (uint)tier);
		hash = NoitaHashing.Fnv1a64Step(hash, (uint)phase);
		foreach (char ch in offer.ShopNpc)
			hash = NoitaHashing.Fnv1a64Step(hash, ch);
		int sx = (int)(hash % 90_000UL) + 1_000;
		int sy = (int)((hash >> 32) % 90_000UL) + 1_000;

		int ngPlus = Difficulty.Mode == Core.Entities.NoitaDifficultyMode.NewGamePlus ? 1 : 0;
		GeneratedWand generated = ProceduralWandBuilder.Generate(
			WandSpriteScript.Specs(NoitaRuntime.Vfs), NoitaRuntime.Catalog,
			unchecked((uint)Main.worldID), offer.Level, offer.Better, sx, sy, ngPlus, populateCards: false);
		if (generated == null)
			return null;
		for (int i = 0; i < offer.Spells.Length && i < generated.Stats.Capacity; i++)
			generated.Spells.Add(offer.Spells[i]);

		Item item = NoitaWand.Create(generated, tier, allowed: null);
		if (item?.ModItem is not NoitaWand wand)
			return null;
		wand.LiteSource = offer.SourceId;
		item.value = Math.Min(item.value, offer.PriceCopper);
		item.shopCustomPrice = offer.PriceCopper;
		wand.LimitedShopStock = true;
		return item;
	}

	public override void Unload() => _rules = null;

	private static void ValidateRecipe(string id, LiteItemRecipe source)
	{
		foreach (var input in source.Ingredients)
			if (!ItemID.Search.ContainsName(input.Item))
				throw new InvalidOperationException($"Unknown Terraria ingredient '{input.Item}' in wand recipe '{id}'.");
		if (source.Station.Length > 0 && !TileID.Search.ContainsName(source.Station))
			throw new InvalidOperationException($"Unknown Terraria station '{source.Station}' in wand recipe '{id}'.");
	}
}
