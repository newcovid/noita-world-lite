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
	private static LiteItemAcquisitionCatalog _rules;
	public static LiteItemAcquisitionCatalog Rules => _rules ??= LiteItemAcquisitionCatalog.Load(
		Encoding.UTF8.GetString(NoitaWorldMod.Instance.GetFileBytes("Data/LiteItemAcquisition.json")));
	public static bool IsTablet(string file) => Rules.Items.Values.Any(e => e.Category == "tablet" && e.EntityFile == file);
	public override void AddRecipes()
	{
		foreach (var entry in Rules.Items.Values) {
			int type = entry.EntityFile.Length > 0 ? NoitaThing.TypeFor(entry.EntityFile) : ModContent.Find<ModItem>(Mod.Name + "/" + entry.ModItem).Type;
			if (type <= 0) throw new InvalidOperationException("Lite item is not registered: " + entry.Id);
			if (entry.Recipe is not { } source) continue;
			Recipe recipe = Recipe.Create(type);
			foreach (var input in source.Ingredients) recipe.AddIngredient(ItemID.Search.GetId(input.Item), input.Stack);
			if (source.Station.Length > 0) recipe.AddTile(TileID.Search.GetId(source.Station));
			if (entry.Category is "tablet" or "special") recipe.DisableDecraft();
			if (entry.Category == "boss_summon") {
				recipe.DisableDecraft();
				if (entry.MinTier > 0)
					recipe.AddCondition(new Condition(Language.GetText($"Mods.NoitaWorldLite.Acquisition.Stage{entry.MinTier}"),
						() => Progression.Tier() >= entry.MinTier));
			}
			recipe.Register();
		}
	}
	public override void Unload() => _rules = null;
}
