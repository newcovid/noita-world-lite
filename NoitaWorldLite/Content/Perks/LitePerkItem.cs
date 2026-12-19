using System;
using System.IO;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lite;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

[Autoload(false)]
internal sealed class LitePerkItem(PerkInfo perk, PerkRoute route) : ModItem
{
	private LocalizedText _name, _description;
	internal PerkRoute Route => route;
	internal PerkInfo Definition => perk;
	internal Guid Identity { get; private set; }
	public override string Name => "Perk_" + perk.Id;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;

	public override LocalizedText DisplayName => _name ??=
		NoitaRuntime.LiveText($"NoitaWorldLiteLive.Perks.{perk.Id}.DisplayName", () => NoitaRuntime.T(perk.NameKey), perk.Id);
	public override LocalizedText Tooltip => _description ??=
		NoitaRuntime.LiveText($"NoitaWorldLiteLive.Perks.{perk.Id}.Tooltip", () => NoitaRuntime.T(perk.DescriptionKey), perk.Id);

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = route.Carrier is "accessory" or "summon" ? 1 : 0;
		string icon = route.Id == PerkArtifact.Id ? "data/ui_gfx/items/beamstone.png" : perk.Icon;
		var texture = NoitaRuntime.Texture("perk:" + perk.Id, () => (NoitaRuntime.Image(icon) ?? NoitaRuntime.Image(perk.Icon))?.Upscale(2));
		if (texture != null) TextureAssets.Item[Type] = texture;
	}

	public override void SetDefaults()
	{
		Item.accessory = route.Carrier == "accessory";
		if (!Item.accessory) {
			Identity = Guid.NewGuid();
			Item.maxStack = 1;
			Item.useStyle = ItemUseStyleID.HoldUp;
			Item.useTime = Item.useAnimation = 18;
			Item.noMelee = true;
		}
		if (route.Carrier == "wand-craft")
			Item.useStyle = ItemUseStyleID.None;
		Item.width = Item.height = 30;
		if (route.Id == PerkArtifact.Id)
			Item.useStyle = ItemUseStyleID.Swing;
		if (route.Carrier == "summon") {
			Item.DamageType = DamageClass.Summon;
			Item.damage = 12;
			Item.mana = 10;
			Item.useTime = Item.useAnimation = 30;
			Item.shoot = ModContent.ProjectileType<LiteLukkiMinion>();
			Item.buffType = ModContent.BuffType<LiteLukkiMinionBuff>();
			Item.UseSound = SoundID.Item44;
		}
		Item.rare = route.Tier switch {
			>= 6 => ItemRarityID.Lime,
			>= 4 => ItemRarityID.LightRed,
			>= 2 => ItemRarityID.Orange,
			_ => ItemRarityID.Blue,
		};
	}

	public override bool CanResearch() => LitePerks.CanAcquire(perk.Id);

	public override void UpdateAccessory(Player player, bool hideVisual) => player.GetModPlayer<LitePerkPlayer>().Equip(perk);

	public override bool CanUseItem(Player player) => route.Carrier switch {
		"consumable" => LitePerkUse.CanUse(player, this),
		"summon" => true,
		"world-use" => route.Id == PerkArtifact.Id && !NetworkPerkActions.Busy && !NetworkSpellMoves.Busy &&
			Pickups.CanThrow(player),
		_ => false,
	};

	public override bool? UseItem(Player player)
	{
		if (route.Carrier == "summon") {
			player.AddBuff(Item.buffType, 120);
			return null;
		}
		if (Main.netMode == NetmodeID.Server || player.whoAmI != Main.myPlayer)
			return null;
		return route.Carrier switch {
			"consumable" => Multiplayer.NetworkPerkActions.Begin(player, player.selectedItem),
			"world-use" when route.Id == PerkArtifact.Id => PerkArtifact.Use(player, this),
			_ => false,
		};
	}

	public override void SaveData(TagCompound tag)
	{
		if (Identity != Guid.Empty) tag["identity"] = Identity.ToString("N");
	}

	public override void LoadData(TagCompound tag)
	{
		if (Guid.TryParse(tag.GetString("identity"), out Guid identity) && identity != Guid.Empty) Identity = identity;
	}

	internal void RestoreIdentity(Guid id) => Identity = id;

	public override void NetSend(BinaryWriter writer)
	{
		if (route.Carrier != "accessory") writer.Write(Identity.ToByteArray());
	}

	public override void NetReceive(BinaryReader reader)
	{
		if (route.Carrier != "accessory") Identity = Core.Multiplayer.Protocol.Guid(reader);
	}

	public override void ModifyTooltips(List<TooltipLine> tooltips)
	{
		string hint = route.Id switch {
			"EXTRA_SHOP_ITEM" => "PersonalOffer",
			PerkArtifact.Id => "GroundArtifact",
			"PERSONAL_LASER" => "PersonalLaser",
			_ when route.Carrier == "wand-craft" => "Craft",
			_ => null,
		};
		if (!LitePerks.CanAcquire(perk.Id))
			tooltips.Add(new TooltipLine(Mod, "NightmareAcquisition", Language.GetTextValue("Mods.NoitaWorldLite.Acquisition.NightmarePerkRestriction")));
		if (hint != null)
			tooltips.Add(new TooltipLine(Mod, "LitePerkHint", Language.GetTextValue("Mods.NoitaWorldLite.PerkCraftHints." + hint)));
	}

	public override void AddRecipes()
	{
		if (route.Enemy != null) return;
		var recipe = CreateRecipe()
			.AddIngredient(ItemID.Search.GetId(route.Ingredient), route.Count)
			.AddTile(TileID.Search.GetId(route.Station))
			.DisableDecraft();
		if (route.Tier > 0)
			recipe.AddCondition(new Condition(Language.GetOrRegister($"Mods.NoitaWorldLite.Acquisition.Stage{route.Tier}"),
				() => Progression.Tier() >= route.Tier));
		if (!DifficultyAcquisitionScripts.CanAcquirePerk(perk.Id, nightmare: true))
			recipe.AddCondition(new Condition(Language.GetOrRegister("Mods.NoitaWorldLite.Acquisition.OutsideNightmare"),
				() => LitePerks.CanAcquire(perk.Id)));
		recipe.Register();
	}

	public override void OnCreated(ItemCreationContext context)
	{
		if (context is JourneyDuplicationItemCreationContext && !LitePerks.CanAcquire(perk.Id)) {
			// This is a fresh menu copy; saved inventory and research progress remain intact.
			Item.TurnToAir();
			return;
		}
		if (context is RecipeItemCreationContext)
			Ledger.Note("crafted perk", Item);
	}
}
