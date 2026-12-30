using System;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Wand;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>
/// Standalone test item registered for cheat-mod item browsers (e.g. HERO's Mod / Cheat Sheet) to grant high-tier
/// or procedural <see cref="NoitaWand"/> instances without polluting normal recipes, shops, chests, or drops.
/// </summary>
[Autoload(false)]
public sealed class TestWandItem(TestWandPreset preset) : ModItem
{
	private static int _proceduralSalt;
	private bool _skipNextConsume;

	public TestWandPreset Preset { get; } = preset;

	public override string Name => "TestWand_" + Preset.Key;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;

	public override LocalizedText DisplayName => Language.GetText($"Mods.NoitaWorldLite.Items.TestWand_{Preset.Key}.DisplayName");
	public override LocalizedText Tooltip => Language.GetText($"Mods.NoitaWorldLite.Items.TestWand_{Preset.Key}.Tooltip");

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = 0;
		if (Main.dedServ || !NoitaRuntime.Available)
			return;
		string iconPath = !Preset.IsProcedural && NoitaRuntime.Vfs != null
			? ProceduralWandBuilder.SelectBestSprite(WandSpriteScript.Specs(NoitaRuntime.Vfs), Preset.ToStats()).File
			: "data/items_gfx/wands/wand_0000.png";
		Asset<Texture2D> tex = NoitaRuntime.Texture2x(iconPath) ?? NoitaRuntime.Texture2x("data/items_gfx/wands/wand_0000.png");
		if (tex != null)
			TextureAssets.Item[Type] = tex;
	}

	public override void SetDefaults()
	{
		Item.width = 32;
		Item.height = 16;
		Item.maxStack = Item.CommonMaxStack;
		Item.consumable = true;
		Item.useStyle = ItemUseStyleID.HoldUp;
		Item.useTime = Item.useAnimation = 12;
		Item.noMelee = true;
		Item.value = 0;
		Item.rare = ItemRarityID.Purple;
	}

	public override bool CanRightClick() => NoitaRuntime.Available;

	public override void RightClick(Player player)
	{
		_skipNextConsume = false;
		if (!TryBuildTarget(out Item generated)) {
			_skipNextConsume = true;
			return;
		}
		Ledger.Give(TestItemCatalog.SourceId, player, generated, GetItemSettings.ItemCreatedFromItemUsage);
	}

	public override bool CanUseItem(Player player) => NoitaRuntime.Available;

	public override bool? UseItem(Player player)
	{
		_skipNextConsume = false;
		if (Main.netMode == NetmodeID.Server)
			return null;
		if (player.whoAmI != Main.myPlayer)
			return true;
		if (!TryBuildTarget(out Item generated))
			return false;
		Ledger.Give(TestItemCatalog.SourceId, player, generated, GetItemSettings.ItemCreatedFromItemUsage);
		return true;
	}

	public override bool ConsumeItem(Player player)
	{
		if (!_skipNextConsume)
			return true;
		_skipNextConsume = false;
		return false;
	}

	private bool TryBuildTarget(out Item generated)
	{
		generated = null;
		if (!NoitaRuntime.Available || NoitaRuntime.Vfs == null || NoitaRuntime.Catalog == null)
			return false;

		GeneratedWand wandData;
		if (Preset.IsProcedural) {
			_proceduralSalt = unchecked(_proceduralSalt + 7919);
			double sx = 1000.0 + ((Main.GameUpdateCount + (uint)_proceduralSalt) % 100_000u);
			double sy = 1000.0 + Main.rand.Next(100_000);
			uint worldSeed = unchecked((uint)Main.worldID);
			int ngPlus = Difficulty.Mode == NoitaDifficultyMode.NewGamePlus ? 1 : 0;
			wandData = ProceduralWandBuilder.Generate(
				WandSpriteScript.Specs(NoitaRuntime.Vfs), NoitaRuntime.Catalog,
				worldSeed, Preset.Level, Preset.Better, sx, sy, ngPlus);
		}
		else {
			wandData = ProceduralWandBuilder.Authored(
				WandSpriteScript.Specs(NoitaRuntime.Vfs), Preset.ToStats(), Preset.Level, Array.Empty<string>());
		}

		generated = wandData == null ? null : NoitaWand.Create(wandData, Preset.Tier, allowed: null);
		if (generated == null || generated.IsAir)
			return false;
		if (generated.ModItem is NoitaWand wand)
			wand.LiteSource = TestItemCatalog.SourceId;
		return true;
	}
}
