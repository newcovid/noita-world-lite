using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

internal sealed class LitePerkTooltips : GlobalItem
{
	public override void ModifyTooltips(Item item, List<TooltipLine> tooltips)
	{
		if (item.ModItem is not LitePerkItem perk || Main.gameMenu)
			return;
		var player = Main.LocalPlayer.GetModPlayer<LitePerkPlayer>();
		bool? active = perk.Name switch {
			"Perk_STAINLESS_ARMOUR" when player.Has("STAINLESS_ARMOUR") => player.CleanDefense,
			"Perk_RISKY_CRITICAL" when player.Has("RISKY_CRITICAL") => player.NearEnemy,
			"Perk_LOW_HP_DAMAGE_BOOST" when player.Has("LOW_HP_DAMAGE_BOOST") => player.LowLifeBoost,
			_ => null,
		};
		if (active is bool on)
			tooltips.Add(new TooltipLine(Mod, "PerkActive", Language.GetTextValue($"{ModIdentity.LocalizationPrefix}PerkState.{(on ? "Active" : "Inactive")}")) {
				OverrideColor = on ? Color.LightGreen : Color.Silver,
			});
		if (perk.Name == "Perk_FOOD_CLOCK" && player.Has("FOOD_CLOCK"))
			tooltips.Add(new TooltipLine(Mod, "Satiety", Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkState.Satiety",
				Main.LocalPlayer.GetModPlayer<LitePerkDiet>().SatietyPercent)));
	}
}
