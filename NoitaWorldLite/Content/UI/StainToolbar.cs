using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.UI;

/// <summary>Native material-stain glyphs beside Terraria's buffs, without spending gameplay buff slots.</summary>
public sealed class StainToolbar : ModSystem
{
	// The verified stains in stock status-list order.
	private static readonly string[] StatusIds = [
		"TELEPORTATION", "UNSTABLE_TELEPORTATION", "HP_REGENERATION", "BERSERK", "CHARM", "INVISIBILITY",
		"CONFUSION", "WORM_ATTRACTOR", "PROTECTION_ALL", "MANA_REGENERATION", "TRIP", "NIGHTVISION", "FOOD_POISONING", "WEAKNESS",
	];
	internal static ReadOnlySpan<string> Statuses => StatusIds;

	private const int Left = 32, BuffTop = 76, BuffColumns = 11, BuffRowHeight = 50;
	private const int Icon = 24, Pitch = 28;
	private const string Ingestion = "data/ui_gfx/status_indicators/";
	private static readonly string[] Stomach = [
		Ingestion + "satiation_00.png", Ingestion + "satiation_01.png",
		Ingestion + "satiation_02.png", Ingestion + "satiation_03.png",
		Ingestion + "satiation_04.png", Ingestion + "satiation_05.png", Ingestion + "satiation_06.png",
	];
	private static readonly string[] OverfullIds = ["INGESTION_MOVEMENT_SLOWER", "INGESTION_DAMAGE", "INGESTION_EXPLODING"];
	internal static ReadOnlySpan<string> OverfullStatuses => OverfullIds;
	internal static bool IsOverfull(string id) => Array.IndexOf(OverfullIds, id) >= 0;
	private static GameInterfaceLayer _resourceBars;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void PostSetupContent()
	{
		NoitaGui.PreloadPixelFont();
		NativeStatusSidebar.PreloadDirect();
		// Short ingestion rows can appear together with the stomach on the first drink.
		_ = NoitaRuntime.Texture2x(Ingestion + "bg_ingestion.png");
		foreach (string path in Stomach) _ = NoitaRuntime.Texture2x(path);
		if (NoitaRuntime.Statuses is { } statuses)
			foreach (StatusInfo status in statuses.All)
				if ((PolymorphStain.FromStatus(status.Id) != PolymorphStainKind.None || EffectFumes.Handles(status.Id) ||
					status.Id is IngestionDose.CurseCloud or IngestionDose.PolymorphProtection or IngestionDose.Mammi) &&
					status.UiIcon.Length > 0)
					_ = NoitaRuntime.Texture2x(status.UiIcon);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int bars = layers.FindIndex(static layer => layer.Name == "Vanilla: Resource Bars");
		_resourceBars = bars >= 0 ? layers[bars] : null;
		if (bars < 0) return;
		layers.Insert(bars + 1, new LegacyGameInterfaceLayer("NoitaWorld: Stain Toolbar", static () => {
			Draw(Main.spriteBatch);
			return true;
		}, InterfaceScaleType.UI));
	}

	public override void Unload()
	{
		_resourceBars = null;
		NativeStatusSidebar.Clear();
	}

	public override void OnWorldUnload() => NativeStatusSidebar.Clear();

	internal static string ConfusedStatus(Player player) => Stains.DelayedHudFill(player, "ALCOHOLIC").HasValue ? "ALCOHOLIC" : "CONFUSION";

	private static int HostBuff(Player player, string status) => status switch {
		"CONFUSION" when ConfusedStatus(player) == "CONFUSION" => BuffID.Confused,
		"INVISIBILITY" => BuffID.Invisibility,
		"MANA_REGENERATION" => BuffID.ManaRegeneration,
		_ => 0,
	};

	internal static bool ShowsIndependent(Player player, string status) =>
		NativeStatusSidebar.Shows(player, status) ||
		Array.IndexOf(StatusIds, status) >= 0 && Glyph(player, status, out _, out _) != null && TryLayout(player, out _, out _);

	private static Texture2D Glyph(Player player, string id, out StatusInfo status, out float amount)
	{
		status = null;
		amount = 0;
		int buff = HostBuff(player, id);
		var values = Stains.DelayedHudValues(player, id);
		if ((buff != 0 && player.HasBuff(buff)) || Stains.HudFill(values) is not { } fill || NoitaRuntime.Statuses is not { } statuses ||
			statuses.AtStainAmount(id, values.Value.Raw) is not { UiIcon.Length: > 0 } entry ||
			NoitaRuntime.Texture2x(entry.UiIcon) is not { IsLoaded: true, Value: { IsDisposed: false, Width: Icon, Height: Icon } texture })
			return null;
		status = entry;
		amount = fill;
		return texture;
	}

	internal static bool CanDraw(Player player) =>
		_resourceBars is { Active: true } && !Main.gameMenu && !Main.hideUI && !Main.playerInventory && !Main.ingameOptionsWindow &&
		!Main.inFancyUI && !Main.mapFullscreen && player.active && !player.dead && !player.ghost;

	internal static bool TryLayout(Player player, out int y, out int columns)
	{
		y = columns = 0;
		if (!CanDraw(player)) return false;
		float scale = Main.UIScale;
		int width = (int)(PlayerInput.RealScreenWidth / scale), height = (int)(PlayerInput.RealScreenHeight / scale);
		int lastBuff = Array.FindLastIndex(player.buffType, static buff => buff > 0);
		y = BuffTop + ((lastBuff + BuffColumns) / BuffColumns) * BuffRowHeight;
		columns = Math.Min(BuffColumns, (width - Left * 2 + Pitch - Icon) / Pitch);
		// Reserve space for the entire strip so an aggregate icon only yields to a glyph we can draw.
		return columns > 0 && y + ((StatusIds.Length - 1) / columns) * Pitch + Icon <= height - Left;
	}

	internal static void Draw(SpriteBatch batch)
	{
		Player player = Main.LocalPlayer;
		if (NativeStatusSidebar.Draw(batch, player)) return;
		if (!TryLayout(player, out int top, out int columns)) return;
		StatusInfo hover = null;
		int foodHover = -1;
		int slot = 0;
		foreach (string id in StatusIds) {
			if (Glyph(player, id, out StatusInfo status, out float amount) is not { } texture) continue;
			if (slot == 0) NoitaGui.Begin(batch);
			var rectangle = new Rectangle(Left + (slot % columns) * Pitch, top + (slot / columns) * Pitch, Icon, Icon);
			NoitaGift.DrawHudFill(batch, texture, texture.Bounds, new Vector2(rectangle.X, rectangle.Y), Color.White, amount, 2);
			if (rectangle.Contains(Main.mouseX, Main.mouseY)) hover = status;
			slot++;
		}
		var diet = player.GetModPlayer<LitePerkDiet>();
		bool includeOrdinary = ModContent.GetInstance<NoitaWorldClientConfig>().NativeStatusSidebar;
		if (TryFoodClockRow(diet, includeOrdinary, out var background, out var foreground, out float fill, out bool warning, out _)) {
			var rectangle = new Rectangle(Left + (slot % columns) * Pitch, top + (slot / columns) * Pitch, Icon, Icon);
			if (rectangle.Bottom <= (int)(PlayerInput.RealScreenHeight / Main.UIScale) - Left) {
				if (slot++ == 0) NoitaGui.Begin(batch);
				Vector2 at = new(rectangle.X, rectangle.Y);
				batch.Draw(background, at, Color.White);
				NoitaGift.DrawHudFill(batch, foreground, foreground.Bounds, at, Color.White, fill, 2);
				if (warning) diet.DrawnFoodClockWarning();
				if (rectangle.Contains(Main.mouseX, Main.mouseY)) foodHover = diet.SatietyPercent;
			}
		}
		SatietyHints hints = diet.OverfullWarnings;
		foreach (string id in OverfullStatuses) {
			if (OverfullGlyph(hints, id, out StatusInfo status) is not { } texture) continue;
			var rectangle = new Rectangle(Left + (slot % columns) * Pitch, top + (slot / columns) * Pitch, Icon, Icon);
			if (rectangle.Bottom > (int)(PlayerInput.RealScreenHeight / Main.UIScale) - Left) break;
			if (slot++ == 0) NoitaGui.Begin(batch);
			batch.Draw(texture, new Vector2(rectangle.X, rectangle.Y), Color.White);
			if (rectangle.Contains(Main.mouseX, Main.mouseY)) hover = status;
		}
		if (slot == 0) return;
		NoitaGui.End(batch);
		if (foodHover >= 0) {
			player.mouseInterface = true;
			NoitaTooltip.ShowStatus(Language.GetTextValue("Mods.NoitaWorldLite.PerkState.Satiety", foodHover));
			return;
		}
		if (hover == null) return;
		player.mouseInterface = true;
		string description = NoitaRuntime.T(hover.UiDescription);
		if (IsOverfull(hover.Id)) description += "\n" + NoitaRuntime.T("$ingestion_status_caused_by_overingestion");
		NoitaTooltip.ShowStatus(NoitaRuntime.T(hover.UiName), description);
	}

	internal static Texture2D OverfullGlyph(SatietyHints hints, string id, out StatusInfo status)
	{
		status = hints.Has(id) ? NoitaRuntime.Statuses?[id] : null;
		return StatusTexture(status?.UiIcon);
	}

	internal static bool TryFoodClockRow(LitePerkDiet diet, bool includeOrdinary, out Texture2D background, out Texture2D foreground,
		out float fill, out bool warning, out int tier)
	{
		background = foreground = null;
		tier = 0;
		if (!diet.TryFoodClockHud(includeOrdinary, out int food, out fill, out warning)) return false;
		background = StatusTexture(Ingestion + "bg_ingestion.png");
		tier = PerkSatietyState.IconIndex(food);
		Texture2D warningIcon = StatusTexture(Ingestion + "satiation_damage.png");
		warning &= warningIcon != null;
		foreground = warning ? warningIcon : StatusTexture(Stomach[tier]);
		return background != null && foreground != null;
	}

	internal static Texture2D StatusTexture(string path) =>
		!string.IsNullOrEmpty(path) && NoitaRuntime.Texture2x(path) is { IsLoaded: true, Value: { IsDisposed: false, Width: Icon, Height: Icon } texture }
			? texture : null;
}
