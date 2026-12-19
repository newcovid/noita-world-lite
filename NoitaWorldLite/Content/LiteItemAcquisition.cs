using System;
using System.Linq;
using System.Text;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content;

/// <summary>The shared item acquisition table's registered native items and ordinary Terraria recipes.</summary>
public sealed class LiteItemAcquisition : ModSystem
{
	public const string GoldOrPlatinumBarGroup = "GoldOrPlatinumBar";
	private static LiteItemAcquisitionCatalog _rules;
	public static LiteItemAcquisitionCatalog Rules => _rules ??= LiteItemAcquisitionCatalog.Load(
		Encoding.UTF8.GetString(NoitaWorldMod.Instance.GetFileBytes("Data/LiteItemAcquisition.json")));
	public static bool IsTablet(string file) => Rules.Items.Values.Any(e => e.Category == "tablet" && e.EntityFile == file);

	public override void AddRecipeGroups()
	{
		if (RecipeGroup.recipeGroupIDs.ContainsKey(GoldOrPlatinumBarGroup))
			return;
		var group = new RecipeGroup(
			() => $"{Language.GetTextValue("LegacyMisc.37")} {Lang.GetItemNameValue(ItemID.GoldBar)}/{Lang.GetItemNameValue(ItemID.PlatinumBar)}",
			ItemID.GoldBar, ItemID.PlatinumBar);
		RecipeGroup.RegisterGroup(GoldOrPlatinumBarGroup, group);
	}

	public override void AddRecipes()
	{
		foreach (var entry in Rules.Items.Values) {
			int type = entry.EntityFile.Length > 0 ? NoitaThing.TypeFor(entry.EntityFile) : ModContent.Find<ModItem>(Mod.Name + "/" + entry.ModItem).Type;
			if (type <= 0) throw new InvalidOperationException("Lite item is not registered: " + entry.Id);
			if (entry.Recipe is not { } source) continue;
			string[] stations = source.Stations is { Length: > 0 } ? source.Stations : source.Station.Length > 0 ? [source.Station] : [""];
			foreach (string station in stations) {
				Recipe recipe = Recipe.Create(type);
				foreach (var input in source.Ingredients) {
					if (input.Alternatives is { Length: > 1 } alts) {
						if (alts.Length == 2 && alts.Contains("GoldBar", StringComparer.Ordinal) && alts.Contains("PlatinumBar", StringComparer.Ordinal))
							recipe.AddRecipeGroup(GoldOrPlatinumBarGroup, input.Stack);
						else
							throw new InvalidOperationException($"Unsupported recipe ingredient alternatives in '{entry.Id}': {string.Join(", ", alts)}");
					}
					else {
						recipe.AddIngredient(ItemID.Search.GetId(input.Item), input.Stack);
					}
				}
				if (station.Length > 0) recipe.AddTile(TileID.Search.GetId(station));
				if (entry.Category is "tablet" or "special" or "accessory") recipe.DisableDecraft();
				if (entry.Category == "boss_summon") {
					recipe.DisableDecraft();
					if (entry.MinTier > 0)
						recipe.AddCondition(new Condition(Language.GetText($"Mods.NoitaWorldLite.Acquisition.Stage{entry.MinTier}"),
							() => Progression.Tier() >= entry.MinTier));
				}
				recipe.Register();
			}
		}
	}
	public override void Unload() => _rules = null;
}
