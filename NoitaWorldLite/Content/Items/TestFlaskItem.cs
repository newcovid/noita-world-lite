using System;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lite;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Items;

/// <summary>
/// Standalone test item registered for cheat-mod item browsers (e.g. HERO's Mod / Cheat Sheet) to grant a full
/// 1000-unit <see cref="NoitaThing"/> potion flask for a specific Noita material without polluting normal acquisition.
/// </summary>
[Autoload(false)]
public sealed class TestFlaskItem(string material) : ModItem
{
	private bool _skipNextConsume;

	public string Material { get; } = material;

	public override string Name => "TestFlask_" + Material;
	public override string Texture => $"{Mod.Name}/Content/Items/SpellItem";
	protected override bool CloneNewInstances => true;

	public override LocalizedText DisplayName => NoitaRuntime.LiveText(
		$"NoitaWorldLiteLive.TestItems.Flask_{Material}.DisplayName",
		() => {
			string materialName = NoitaRuntime.MaterialName(Material) is { Length: > 0 } m ? m : Material;
			string format = Language.GetTextValue("Mods.NoitaWorldLite.Items.TestFlask.DisplayNameFormat");
			return format.Contains("{0}", StringComparison.Ordinal)
				? string.Format(format, materialName)
				: materialName;
		},
		Material);

	public override LocalizedText Tooltip => Language.GetText("Mods.NoitaWorldLite.Items.TestFlask.Tooltip");

	public override void SetStaticDefaults()
	{
		Item.ResearchUnlockCount = 0;
		if (Main.dedServ || !NoitaRuntime.Available)
			return;
		Asset<Texture2D> tex = NoitaRuntime.Texture("test-flask:" + Material, () => BuildPotionIcon(Material))
			?? NoitaRuntime.Texture2x("data/ui_gfx/items/potion.png")
			?? NoitaRuntime.Texture2x("data/items_gfx/potion.png");
		if (tex != null)
			TextureAssets.Item[Type] = tex;
	}

	private static PngImage BuildPotionIcon(string material)
	{
		PngImage icon = (NoitaRuntime.Image("data/ui_gfx/items/potion.png") ?? NoitaRuntime.Image("data/items_gfx/potion.png"))?.Upscale(2);
		if (icon == null)
			return null;
		var ink = NoitaRuntime.Materials?[material];
		byte tr = ink?.R ?? byte.MaxValue;
		byte tg = ink?.G ?? byte.MaxValue;
		byte tb = ink?.B ?? byte.MaxValue;
		int upper = Math.Clamp((int)MathF.Ceiling((0.85f - 0.67f) * icon.Height - 0.5f), 0, icon.Height);
		const float shade = 0.85f / 255f;
		for (int y = 0; y < icon.Height; y++) {
			byte mr = y < upper ? byte.MaxValue : tr;
			byte mg = y < upper ? byte.MaxValue : tg;
			byte mb = y < upper ? byte.MaxValue : tb;
			for (int x = 0; x < icon.Width; x++) {
				int o = (y * icon.Width + x) * 4;
				if (icon.Rgba[o + 3] == 0)
					continue;
				icon.Rgba[o] = (byte)Math.Clamp((int)MathF.Round(icon.Rgba[o] * mr * shade), 0, 255);
				icon.Rgba[o + 1] = (byte)Math.Clamp((int)MathF.Round(icon.Rgba[o + 1] * mg * shade), 0, 255);
				icon.Rgba[o + 2] = (byte)Math.Clamp((int)MathF.Round(icon.Rgba[o + 2] * mb * shade), 0, 255);
			}
		}
		return icon;
	}

	public override void SetDefaults()
	{
		Item.width = 20;
		Item.height = 20;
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
		if (!NoitaRuntime.Available || NoitaRuntime.Materials?[Material] == null)
			return false;
		generated = LiteFlaskRecipes.CreateFlaskItem(Material, LiteFlaskRecipeCatalog.MaxFlaskCapacity);
		return generated != null && !generated.IsAir;
	}
}
