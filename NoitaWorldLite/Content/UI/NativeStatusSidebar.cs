using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.UI;

/// <summary>Owner-only status and accessory presentation, laid out after Terraria has drawn its minimap.</summary>
internal static class NativeStatusSidebar
{
	private const int Icon = 24, Pitch = 22, Top = 138, Right = 80, Margin = 12;
	private const int PerkSize = 32, PerkPitch = 30, PerkSlots = 7, PerkGap = 8;
	private const string IngestionBackground = "data/ui_gfx/status_indicators/bg_ingestion.png";
	private const string MoreIcon = "data/ui_gfx/perk_icons/perks_hover_for_more.png";
	private const string Frame = "data/ui_gfx/decorations/9piece0_gray.png";
	private const string Text = ModIdentity.LocalizationPrefix + "PerkState.";
	private static readonly string[] StainIds = [
		"WET", "OILED", "BLOODY", "SLIMY", "RADIOACTIVE", "ALCOHOLIC", "POISONED", "TELEPORTATION",
		"UNSTABLE_TELEPORTATION", "HP_REGENERATION", "BERSERK", "CHARM", "INVISIBILITY", "CONFUSION",
		"MOVEMENT_FASTER_2X", "FASTER_LEVITATION", "WORM_ATTRACTOR", "PROTECTION_ALL", "MANA_REGENERATION",
		"JARATE", "TRIP", "NIGHTVISION", "FOOD_POISONING", "WEAKNESS",
	];

	private readonly record struct Row(string Id, Texture2D Icon, string TitleKey = null, string DescriptionKey = null,
		Texture2D Background = null, float? Fill = null, int Seconds = -1, int Food = -1, bool Warning = false,
		IngestionCause Cause = default, bool Direct = false, bool Perk = false);

	private static readonly List<Row> Rows = new();
	private static readonly List<Row> Perks = new();
	private static readonly HashSet<string> Shown = new(StringComparer.Ordinal);
	private static Player _owner;
	private static uint _drawTick;
	private static StatusRailOpacity _opacity;
	private static StatusList _cachedStatuses;
	private static string[] _allStatusIds = Array.Empty<string>();
	private static bool[] _isIngestibleStatus = Array.Empty<bool>();
	private static string[] _ingestibleStatusIds = Array.Empty<string>();

	private static void EnsureSidebarStatuses(StatusList statuses)
	{
		if (ReferenceEquals(_cachedStatuses, statuses))
			return;
		var all = new List<string>(statuses.All.Count);
		var isIngestible = new List<bool>(statuses.All.Count);
		var ingestible = new List<string>();
		foreach (StatusInfo s in statuses.All) {
			string id = s.Id;
			bool ing = MaterialIngestionHud.KindOf(id) >= 0;
			all.Add(id);
			isIngestible.Add(ing);
			if (ing) ingestible.Add(id);
		}
		_allStatusIds = all.ToArray();
		_isIngestibleStatus = isIngestible.ToArray();
		_ingestibleStatusIds = ingestible.ToArray();
		_cachedStatuses = statuses;
	}

	internal static bool CanDraw(Player player) => !Main.dedServ && player == Main.LocalPlayer &&
		ModContent.GetInstance<NoitaWorldClientConfig>().NativeStatusSidebar && StainToolbar.CanDraw(player);

	internal static bool Shows(Player player, string id) => _owner == player &&
		unchecked(Main.GameUpdateCount - _drawTick) <= 1 && CanDraw(player) && Shown.Contains(id);

	internal static void Clear()
	{
		ClearRows();
		_opacity = default;
	}

	internal static void PreloadDirect()
	{
		_ = NoitaGui.Tex(Frame);
		for (int i = (int)DirectStatusKind.EnemyTeleport; i <= (int)DirectStatusKind.HungryGhost; i++)
			if (DirectStatusProjection.IconOf((DirectStatusKind)i) is { } icon)
				_ = NoitaRuntime.Texture2x(icon.Attr("icon_sprite_file", ""));
	}

	private static void ClearRows()
	{
		Rows.Clear();
		Perks.Clear();
		Shown.Clear();
		_owner = null;
	}

	internal static bool Draw(SpriteBatch batch, Player player)
	{
		ClearRows();
		if (!CanDraw(player)) {
			if (!Main.hideUI && !Main.gameMenu) _opacity = default;
			return false;
		}
		int width = Main.screenWidth, height = Main.screenHeight;
		int top = StartY(height);
		int x = width - Right;
		int available = height - (Main.invasionProgressAlpha > 0 ? 100 : Margin) - top;
		if (x < 280 || available < Icon) {
			_opacity = default;
			return false;
		}

		var diet = player.GetModPlayer<LitePerkDiet>();
		var polymorph = diet.HudPolymorphCues;
		bool showStomach = !diet.ColdPolymorphStomachWaiting && (polymorph != null || player.GetModPlayer<PlayerShape>().Shape == null);
		if (showStomach && StainToolbar.TryFoodClockRow(diet, true, out var background, out var foreground, out float fill, out bool warning, out int tier))
			Rows.Add(new("SATIETY", foreground, "$status_satiated0" + tier, "$statusdesc_satiated0" + tier,
				background, fill, Food: diet.SatietyPercent, Warning: warning));
		var hints = diet.OverfullWarnings;
		foreach (string id in StainToolbar.OverfullStatuses)
			if (StainToolbar.OverfullGlyph(hints, id, out var hint) is { } icon)
				Rows.Add(new(id, icon, hint.UiName, hint.UiDescription));

		var statuses = NoitaRuntime.Statuses;
		bool ingestedPoison = AddIngestion(statuses, IngestionDose.Poison, diet.HudPoisonDose(), diet.HudPoisonCause());
		uint tick = Main.GameUpdateCount;
		bool hasPolymorphCue = false;
		if (statuses != null) {
			EnsureSidebarStatuses(statuses);
			if (polymorph != null) {
				for (int i = 0; i < _allStatusIds.Length; i++) {
					string id = _allStatusIds[i];
					foreach (var cue in polymorph)
						if (cue.Polymorph.Status() == id)
							hasPolymorphCue |= AddIngestion(statuses, id, cue.Dose.Frames / 60.0, cue.Dose.Cause);
					if (_isIngestibleStatus[i]) {
						IngestionDose dose = diet.HudMaterialIngestion(id);
						AddIngestion(statuses, id, dose.At(tick), dose.CauseAt(tick));
					}
				}
			}
			else {
				for (int i = 0; i < _ingestibleStatusIds.Length; i++) {
					string id = _ingestibleStatusIds[i];
					IngestionDose dose = diet.HudMaterialIngestion(id);
					AddIngestion(statuses, id, dose.At(tick), dose.CauseAt(tick));
				}
			}
		}
		AddIngestion(statuses, IngestionDose.Drunk, diet.HudDrunkDose(), diet.HudDrunkCause());
		AddIngestion(statuses, IngestionDose.Trip, diet.HudTripDose(), diet.HudTripCause());
		AddIngestion(statuses, IngestionDose.NightVision, diet.HudNightVisionDose(), diet.HudNightVisionCause());
		AddIngestion(statuses, IngestionDose.FoodPoison, diet.HudFoodPoisonDose(), diet.HudFoodPoisonCause());
		AddIngestion(statuses, IngestionDose.Cold, diet.HudColdDose(), diet.HudColdCause());
		AddIngestion(statuses, IngestionDose.Heat, diet.HudHeatDose(), diet.HudHeatCause());
		if (diet.HudMammi is > 0 and var mammi && statuses?[IngestionDose.Mammi] is { } nickname &&
			StainToolbar.StatusTexture(nickname.UiIcon) is { } mammiIcon)
			Rows.Add(new(IngestionDose.Mammi, mammiIcon, nickname.UiName, nickname.UiDescription, Cause: new(mammi, false)));

		var effects = player.GetModPlayer<NoitaEffectsPlayer>();
		foreach (string id in StainIds) {
			var values = id is "POISONED" or "RADIOACTIVE" ? Stains.HudValues(player, id) : Stains.DelayedHudValues(player, id);
			float? amount = Stains.HudFill(values);
			if (amount.HasValue || (id == IngestionDose.Poison && !ingestedPoison && effects.Has("POISON")) ||
				(id == "RADIOACTIVE" && effects.Has(id)))
				AddStatus(statuses, id, values?.Raw ?? 0, amount);
		}
		if (effects.Has("ON_FIRE")) AddStatus(statuses, "ON_FIRE", 0, effects.FireHudAmount());
		if (diet.HudKillRecharge() is > 0 and var killSeconds &&
			statuses?["MANA_REGENERATION"] is { } mana && StainToolbar.StatusTexture(mana.UiIcon) is { } killIcon)
			Rows.Add(new(MaterialIngestionHud.KillRechargeId, killIcon, "$perk_mana_from_kills", mana.UiDescription, Seconds: (int)killSeconds));
		if (effects.Blindness is { Active: true } blind &&
			StainToolbar.StatusTexture("data/ui_gfx/status_indicators/blindness.png") is { } blindIcon)
			Rows.Add(new(BlindnessVisualState.Effect, blindIcon, "$status_blindness", "$statusdesc_blindness",
				Seconds: blind.Frames / 60));
		Span<DirectStatusHud> direct = stackalloc DirectStatusHud[DirectStatusHud.MaxRows];
		foreach (var row in direct[..effects.CopyDirectStatuses(direct)])
			if (DirectStatusProjection.IconOf(row.Kind) is { } iconDef &&
				StainToolbar.StatusTexture(iconDef.Attr("icon_sprite_file", "")) is { } icon)
				Rows.Add(new(DirectStatusProjection.EffectOf(row.Kind), icon, iconDef.Attr("name", ""),
					iconDef.Attr("description", ""), Fill: 1f, Seconds: row.DisplayFrames / 60, Direct: true));

		var shift = FungalShiftRuntime.IconFor(player);
		if (PerkTexture(shift.Texture) is { } shiftIcon)
			Perks.Add(new("REALITY_MUTATION", shiftIcon, shift.Name, shift.Description, Perk: true));
		var vitality = player.GetModPlayer<LitePerkVitality>();
		if (vitality.SpentLives > 0 && PerkTexture("data/ui_gfx/perk_icons/respawn_spent.png") is { } spentIcon)
			for (int i = 0; i < vitality.SpentLives; i++)
				Perks.Add(new("RESPAWN", spentIcon, "$perk_respawn_spent", "$perkdesc_respawn_spent", Perk: true));
		bool lifeReady = vitality.Charge != Guid.Empty;
		if (lifeReady && LitePerks.Definition("RESPAWN") is { } life && PerkTexture(life.UiIcon) is { } lifeIcon)
			Perks.Add(new(life.Id, lifeIcon, life.NameKey, life.DescriptionKey, Perk: true));
		foreach (PerkInfo perk in player.GetModPlayer<LitePerkPlayer>().ActivePerks)
			if (PerkTexture(perk.UiIcon) is { } icon)
				Perks.Add(new(perk.Id, icon, perk.NameKey, perk.DescriptionKey, Perk: true));

		Texture2D more = Perks.Count > PerkSlots ? PerkTexture(MoreIcon) : null;
		int hiddenPerks = more != null ? Perks.Count - (PerkSlots - 1) : 0;
		int visiblePerks = more != null ? PerkSlots : Perks.Count;
		bool generated = GeneratedUiFonts.ForRole() != null;
		int pitch = generated ? 21 : Pitch;
		int perkPitch = generated ? 28 : PerkPitch;
		int statusHeight = Rows.Count * pitch;
		int perkHeight = visiblePerks > 0 ? PerkGap + (visiblePerks - 1) * perkPitch + PerkSize : 0;
		if (perkHeight == 0 && statusHeight != 0) statusHeight += Icon - pitch;
		if (statusHeight + perkHeight > available || Rows.Count == 0 && perkHeight == 0) {
			_opacity = default;
			return statusHeight + perkHeight <= available;
		}

		_owner = player;
		_drawTick = Main.GameUpdateCount;
		Row hovered = default;
		Rectangle hoverAt = default;
		byte hoverLuma = 0;
		var pointer = new Point(Main.mouseX, Main.mouseY);
		bool canHover = !PlayerInput.IgnoreMouseInterface;
		NoitaGui.Begin(batch, 24f);
		foreach (Row row in Rows) {
			var rectangle = new Rectangle(x, top, Icon, Icon);
			DrawRow(batch, player, row, rectangle);
			Shown.Add(row.Id);
			byte luma = _opacity.DrawRow();
			if (canHover && rectangle.Contains(pointer)) {
				(hovered, hoverAt, hoverLuma) = (row, rectangle, luma);
			}
			else if (AmountText(row) is { } amount) {
				NoitaGui.TextAt(batch, amount, LabelX(rectangle, amount, generated, row.Direct),
					LabelY(rectangle, generated, row.Direct), new(luma, luma, luma, luma));
			}
			top += pitch;
		}
		top += PerkGap;
		bool hoveringMore = false;
		if (more != null) {
			var button = new Rectangle(x - 4, top, PerkSize, PerkSize);
			DrawRow(batch, player, new("MORE", more), button);
			byte luma = _opacity.DrawRow();
			hoveringMore = canHover && button.Contains(pointer);
			if (hoveringMore) DrawOverflow(batch, player, button, hiddenPerks, luma);
			top += perkPitch;
		}
		for (int i = hiddenPerks; i < Perks.Count; i++) {
			var rectangle = new Rectangle(x - 4, top, PerkSize, PerkSize);
			Row row = Perks[i];
			DrawRow(batch, player, row, rectangle);
			byte luma = _opacity.DrawRow();
			if (canHover && !hoveringMore && rectangle.Contains(pointer)) (hovered, hoverAt, hoverLuma) = (row, rectangle, luma);
			top += perkPitch;
		}
		if (hovered.Icon != null) {
			player.mouseInterface = true;
			DrawTooltip(batch, hovered, hoverAt, generated, hoverLuma);
		}
		NoitaGui.End(batch);
		if (hasPolymorphCue) diet.DrawnPolymorphCue();
		return true;
	}

	private static int StartY(int height)
	{
		bool map = Main.mapEnabled && Main.mapStyle == 1;
		int top = map ? Math.Max(Top, (int)MathF.Ceiling((Main.miniMapY + Main.miniMapHeight) * Main.MapScale) + 36) : Top;
		int info = Main.CanShowInfoAccs ? InfoDisplayLoader.ActiveDisplays() : 0;
		if (info > 0) top = Math.Max(top, (map ? 351 : 90) + (height < 650 ? 20 : 22) * info + Margin);
		return top;
	}

	private static void AddStatus(StatusList statuses, string id, float raw, float? fill)
	{
		if (statuses?.AtStainAmount(id, raw) is { } status &&
			StainToolbar.StatusTexture(status.UiIcon) is { } icon)
			Rows.Add(new(id, icon, status.UiName, status.UiDescription, Fill: fill));
	}

	private static bool AddIngestion(StatusList statuses, string id, double dose, IngestionCause cause)
	{
		if (dose <= 0 || (statuses?.AtAmount(id, (float)(dose / WorldScale.TicksPerSecond)) ?? (id == IngestionDose.FoodPoison ? statuses?[id] : null)) is not { } status ||
			StainToolbar.StatusTexture(IngestionBackground) is not { } background ||
			StainToolbar.StatusTexture(status.UiIcon) is not { } icon) return false;
		// The food status rail uses the preceding dosage sample, including the short expiry tail.
		double remaining = Math.Max(0, dose + (id == IngestionDose.FoodPoison ? 1.0 / WorldScale.TicksPerSecond : 0) - status.UiTimerOffset * WorldScale.TicksPerSecond);
		Rows.Add(new(id, icon, status.UiName, status.UiDescription, background, (float)Math.Min(2, remaining),
			Seconds: (int)Math.Min(int.MaxValue, remaining), Cause: cause));
		return true;
	}

	private static Texture2D PerkTexture(string path) =>
		!string.IsNullOrEmpty(path) && NoitaRuntime.Texture2x(path) is { IsLoaded: true, Value: { IsDisposed: false, Width: PerkSize, Height: PerkSize } icon }
			? icon : null;

	private static void DrawRow(SpriteBatch batch, Player player, Row row, Rectangle rectangle)
	{
		var at = new Vector2(rectangle.X, rectangle.Y);
		if (row.Background != null) batch.Draw(row.Background, at, Color.White);
		if (row.Fill is { } fill)
			NoitaGift.DrawHudFill(batch, row.Icon, row.Icon.Bounds, at, Color.White, fill, 2);
		else batch.Draw(row.Icon, at, Color.White);
		if (row.Warning) player.GetModPlayer<LitePerkDiet>().DrawnFoodClockWarning();
	}

	private static float LabelX(Rectangle row, string text, bool generated, bool direct) =>
		row.X - NoitaGui.TextWidth(text) + (generated ? 0.2f : direct ? 0f : -4f);

	private static float LabelY(Rectangle row, bool generated = false, bool direct = false) =>
		generated ? row.Top + 4.2f : row.Center.Y - WandUiLayout.Line / 2 + (direct ? 0 : 2);

	private static string AmountText(Row row)
	{
		if (row.Seconds >= 0) return row.Seconds.ToString(CultureInfo.InvariantCulture) + " s";
		if (row.Food >= 0) return row.Food + "%";
		return row.Fill is { } fill ? MathF.Round(100 * fill) + "%" : null;
	}

	private static void DrawOverflow(SpriteBatch batch, Player player, Rectangle button, int count, byte luma)
	{
		const int pitch = 28, padding = 8;
		player.mouseInterface = true;
		string label = Language.GetTextValue(Text + "MorePerks", count);
		int labelX = button.X - NoitaGui.TextWidth(label);
		NoitaGui.TextAt(batch, label, labelX + 4, LabelY(button) - 4, Color.White * (0.8f * luma / 102));
		int firstX = Math.Max(Margin + padding, labelX - 4 - padding - PerkSize);
		int columns = Math.Min(Math.Min(count, PerkSlots), 1 + (firstX - Margin - padding) / pitch);
		int lines = (count + columns - 1) / columns;
		int width = (columns - 1) * pitch + PerkSize + padding * 2;
		int height = (lines - 1) * pitch + PerkSize + padding * 2;
		int top = Math.Clamp(button.Y - 2, Margin + padding, Math.Max(Margin + padding, Main.screenHeight - height - Margin + padding));
		var panel = new UiRect(firstX - (columns - 1) * pitch - padding, top - padding, width, height);
		Panel(batch, panel);
		for (int i = 0; i < count; i++) {
			var rectangle = new Rectangle(firstX - i % columns * pitch, top + i / columns * pitch, PerkSize, PerkSize);
			DrawRow(batch, player, Perks[i], rectangle);
		}
	}

	private static void DrawTooltip(SpriteBatch batch, Row row, Rectangle anchor, bool generated, byte luma)
	{
		bool overeating = StainToolbar.IsOverfull(row.Id);
		bool drink = row.Seconds >= 0 && row.Background != null || overeating || row.Id == IngestionDose.Mammi;
		int pad = row.Perk ? 16 : row.Direct ? 14 : drink ? 16 : 10;
		int verticalPad = row.Perk ? 20 : row.Direct ? 18 : drink ? 12 : pad;
		int line = row.Perk || drink ? 26 : WandUiLayout.Line;
		int gap = row.Perk ? 4 : row.Direct ? 6 : drink ? (generated ? 3 : 0) : 8;
		string title = NoitaRuntime.T(row.TitleKey);
		if (AmountText(row) is { } amount) title += " " + amount;
		float fade = luma / 102f;
		float labelX = Math.Max(Margin, LabelX(anchor, title, generated, row.Direct));
		float labelY = LabelY(anchor, generated, row.Direct);
		var perkFont = row.Perk && GeneratedUiFonts.ForRole() is { } font && font.Font.CanDraw(title) ? font : null;
		if (row.Perk) {
			labelX = perkFont != null ? Math.Max(Margin, anchor.X - (int)MathF.Ceiling(perkFont.InkWidth(title)) + 4.2f) : labelX + 8f;
			labelY += generated ? 2f : -4f;
		}
		NoitaGui.TextAt(batch, title, labelX, labelY, Color.White * (fade * (generated || row.Direct || row.Perk ? 0.8f : 1f)));
		int availableWidth = (int)labelX - Margin - 2 * pad - gap;
		int limit = row.Perk ? availableWidth : Math.Min(row.Direct ? 512 : 300, availableWidth);
		if (limit < 40) return;
		string body = NoitaRuntime.T(row.DescriptionKey);
		List<string> description = NoitaGui.Wrap(row.Perk ? body.TrimEnd('\r', '\n') : body, limit);
		int maxLines = (Main.screenHeight - 2 * Margin - 2 * verticalPad) / line;
		if ((overeating ? NoitaRuntime.T("$ingestion_status_caused_by_overingestion") : DrinkCauseText(row.Cause)) is { } cause) {
			List<string> causeLines = NoitaGui.Wrap(cause, limit);
			if (description.Count + causeLines.Count <= maxLines) description.AddRange(causeLines);
		}
		if (description.Count == 0) return;
		float DescriptionWidth(string text) => perkFont?.Font.CanDraw(text) == true ? perkFont.Measure(text).X : NoitaGui.TextWidth(text);
		float width = 0;
		foreach (string text in description) width = Math.Max(width, DescriptionWidth(text));
		int height = 2 * verticalPad + (row.Perk ? 14 + (description.Count - 1) * line : description.Count * line);
		if (height > Main.screenHeight - 2 * Margin) return;
		float x = Math.Max(Margin, labelX - width - 2 * pad - gap);
		// The stock drink panel grows down from the same glyph-relative top as lines are added.
		int y = Math.Clamp(anchor.Center.Y - (row.Perk ? 26 : drink ? 22 : height / 2) + (row.Direct ? 2 : 0), Margin, Main.screenHeight - height - Margin);
		int boxLeft = row.Perk ? (int)MathF.Round(x) : (int)x;
		int boxRight = row.Perk ? (int)MathF.Round(x + width + 2 * pad) : (int)x + (int)width + 2 * pad;
		var box = new UiRect(boxLeft, y, boxRight - boxLeft, height);
		if (row.Direct) NoitaGui.NinePiece(batch, Frame, box, Color.White * 0.65f);
		else Panel(batch, box);
		float textY = generated && drink ? Math.Clamp(labelY, y, y + height - line) : y + (row.Direct ? 16 : pad) + (perkFont != null ? .2f : 0f);
		foreach (string text in description) {
			float textX = row.Perk ? x + pad + width - DescriptionWidth(text)
				: drink ? x + pad + width - NoitaGui.TextWidth(text) : x + pad;
			if (perkFont?.Font.CanDraw(text) == true) textX = MathF.Round(textX) + .2f;
			NoitaGui.TextAt(batch, text, textX, textY, row.Direct ? Color.White * 0.5f : NoitaGui.Value);
			textY += line;
		}
	}

	private static string DrinkCauseText(IngestionCause cause)
	{
		var rules = MatterSystem.Rules;
		if (cause.Material == 0 || rules == null || cause.Material >= rules.Defs.Count || cause.Material >= rules.Table.Count ||
			rules.Table.Name(cause.Material) is not { Length: > 0 } material)
			return null;
		string template = NoitaRuntime.T(cause.Mixed ? "$ingestion_status_caused_by_many" : "$ingestion_status_caused_by");
		return template.Contains("$0", StringComparison.Ordinal)
			? template.Replace("$0", NoitaRuntime.MaterialName(material), StringComparison.Ordinal) : null;
	}

	private static void Panel(SpriteBatch batch, UiRect box)
	{
		NoitaGui.NinePiece(batch, Frame, box);
	}
}
