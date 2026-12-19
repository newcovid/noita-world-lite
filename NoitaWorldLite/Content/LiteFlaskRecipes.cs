using System;
using System.Text;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>
/// Registers empty container crafts (flask &amp; powder pouch) and tiered Noita liquid flask alchemy recipes from
/// <c>Data/LiteFlaskRecipes.json</c>. Every recipe disables Shimmer decrafting and runs through <see cref="Ledger"/>.
/// </summary>
public sealed class LiteFlaskRecipes : ModSystem
{
	private static LiteFlaskRecipeCatalog _rules;

	public static LiteFlaskRecipeCatalog Rules => _rules ??= LiteFlaskRecipeCatalog.Load(
		Encoding.UTF8.GetString(NoitaWorldMod.Instance.GetFileBytes("Data/LiteFlaskRecipes.json")));

	public override void PostSetupContent()
	{
		if (!NoitaRuntime.Available)
			return;
		foreach (var container in Rules.Containers) {
			if (NoitaThing.TypeFor(container.EntityFile) <= 0)
				throw new InvalidOperationException("Lite flask container is not registered: " + container.EntityFile);
			ValidateRecipe(container.Id, container.Recipe);
		}
		foreach (var flask in Rules.Flasks) {
			if (NoitaRuntime.Materials?[flask.Material] == null)
				throw new InvalidOperationException("Lite flask material does not exist in installed Noita data: " + flask.Material);
			ValidateRecipe(flask.Id, flask.Recipe);
		}
		foreach (var shop in Rules.Shops.Values) {
			if (!NPCID.Search.ContainsName(shop.ShopNpc))
				throw new InvalidOperationException("Lite flask shop NPC is unknown: " + shop.ShopNpc);
			foreach (var entry in shop.Entries)
				if (!string.IsNullOrEmpty(entry.Material) && NoitaRuntime.Materials?[entry.Material] == null)
					throw new InvalidOperationException("Lite shop flask material does not exist in installed Noita data: " + entry.Material);
		}
	}

	public override void AddRecipes()
	{
		if (!NoitaRuntime.Available)
			return;

		foreach (var container in Rules.Containers) {
			int type = NoitaThing.TypeFor(container.EntityFile);
			if (type <= 0)
				throw new InvalidOperationException("Lite flask container is not registered: " + container.EntityFile);
			Recipe recipe = Recipe.Create(type);
			if (recipe.createItem.ModItem is NoitaThing created)
				created.RefreshContainerName();
			ApplyRecipe(recipe, container.Recipe, container.MinTier, outsideNightmare: false, material: null);
			recipe.Register();
		}

		int potionType = NoitaThing.TypeFor(NoitaThing.PotionFile);
		if (potionType <= 0)
			throw new InvalidOperationException("Lite potion flask is not registered.");

		foreach (var entry in Rules.Flasks) {
			Recipe recipe = Recipe.Create(potionType);
			if (recipe.createItem.ModItem is NoitaThing flask) {
				flask.Contents[entry.Material] = entry.Amount;
				flask.RefreshContainerName();
			}
			ApplyRecipe(recipe, entry.Recipe, entry.MinTier, entry.OutsideNightmare, entry.Material);
			recipe.Register();
		}
	}

	internal static Item CreateFlaskItem(string material, int amount)
	{
		int potionType = NoitaThing.TypeFor(NoitaThing.PotionFile);
		if (potionType <= 0)
			return null;
		var item = new Item(potionType);
		if (item.ModItem is NoitaThing flask) {
			if (!string.IsNullOrEmpty(material) && amount > 0)
				flask.Contents[material] = Math.Min(amount, flask.Info.PotionCapacity > 0 ? flask.Info.PotionCapacity : LiteFlaskRecipeCatalog.MaxFlaskCapacity);
			flask.RefreshContainerName();
		}
		return item;
	}

	public override void Unload() => _rules = null;

	private static void ValidateRecipe(string id, LiteItemRecipe source)
	{
		foreach (var input in source.Ingredients)
			if (!ItemID.Search.ContainsName(input.Item))
				throw new InvalidOperationException($"Unknown Terraria ingredient '{input.Item}' in flask recipe '{id}'.");
		if (source.Station.Length > 0 && !TileID.Search.ContainsName(source.Station))
			throw new InvalidOperationException($"Unknown Terraria station '{source.Station}' in flask recipe '{id}'.");
	}

	private static void ApplyRecipe(Recipe recipe, LiteItemRecipe source, int minTier, bool outsideNightmare, string material)
	{
		foreach (var input in source.Ingredients) {
			if (input.Item == "Wood")
				recipe.AddRecipeGroup(RecipeGroupID.Wood, input.Stack);
			else
				recipe.AddIngredient(ItemID.Search.GetId(input.Item), input.Stack);
		}
		if (source.Station.Length > 0)
			recipe.AddTile(TileID.Search.GetId(source.Station));
		recipe.DisableDecraft();
		if (minTier > 0) {
			int required = minTier;
			recipe.AddCondition(new Condition(Language.GetText($"Mods.NoitaWorldLite.Acquisition.Stage{required}"),
				() => Progression.Tier() >= required));
		}
		if (outsideNightmare) {
			string mat = material;
			recipe.AddCondition(new Condition(Language.GetText("Mods.NoitaWorldLite.Acquisition.OutsideNightmare"),
				() => DifficultyAcquisitionScripts.CanAcquireFlaskMaterial(mat, Difficulty.Mode == NoitaDifficultyMode.Nightmare)));
		}
	}
}
