using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Items;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameInput;

namespace NoitaWorld.Content.UI;

/// <summary>
/// Noita's tooltips for what the mouse is over in the wand interface, drawn in their own layer above Terraria's
/// inventory. Wand: its name in capitals, the eight stats with Noita's icons, the wand standing upright on the right
/// and its spells as small icons underneath. Spell: name in capitals with the spell's icon, description, then type,
/// mana drain, uses and the modifier stats.
/// </summary>
public static class NoitaTooltip
{
	private const int Px = WandUiLayout.Px, Line = WandUiLayout.Line, Pad = 5 * Px, Gap = WandUiLayout.Gap, Icon = WandUiLayout.Icon;
	private const int SmallIcon = 16, TextMax = 150 * Px, TitleGap = 5 * Px, Margin = 4;

	private static NoitaWand _wand;
	private static ActionInfo _spell;
	private static int _uses = -1, _stack = 1;
	private static string _statusTitle, _statusDescription;

	/// <summary>Set while drawing the interface; drawn and cleared by the tooltip layer.</summary>
	public static void ShowWand(NoitaWand wand) =>
		(_wand, _spell, _statusTitle, _statusDescription) = (wand, null, null, null);

	public static void ShowSpell(ActionInfo action, int uses, int stack = 1) =>
		(_wand, _spell, _uses, _stack, _statusTitle, _statusDescription) = (null, action, uses, stack, null, null);

	internal static void ShowStatus(string title, string description = null) =>
		(_wand, _spell, _statusTitle, _statusDescription) = (null, null, title, description);

	public static bool Pending => _wand != null || _spell != null || _statusTitle != null;

	/// <summary>What the last frame's tooltip showed (tests).</summary>
	public static string LastShown { get; private set; } = "";

	public static void Draw(SpriteBatch sb)
	{
		if (!Pending)
			return;
		try {
			if (_statusTitle != null) {
				NoitaGui.Begin(sb);
				try { DrawStatus(sb); }
				finally { NoitaGui.End(sb); }
				return;
			}
			for (int i = 0; i < NoitaGui.WandTextSizes.Length; i++) {
				var (size, pixels) = NoitaGui.WandTextSizes[i];
				int line = Line * pixels / Px;
				bool compact = i == NoitaGui.WandTextSizes.Length - 1;
				NoitaGui.Begin(sb, size, pixels);
				try {
					if (_wand != null ? DrawWand(sb, _wand, line, compact) : DrawSpell(sb, _spell, line, compact))
						break;
				}
				finally { NoitaGui.End(sb); }
			}
		}
		finally {
			_wand = null;
			_spell = null;
			_statusTitle = _statusDescription = null;
		}
	}

	/// <summary>The box near the mouse, kept on screen (left of / above the cursor when it would run off).</summary>
	private static UiRect Place(int w, int h, int screenWidth, int screenHeight)
	{
		int x = Main.mouseX + 14, y = Main.mouseY + 14;
		if (x + w > screenWidth - Margin)
			x = Math.Clamp(Main.mouseX - 8 - w, Margin, Math.Max(Margin, screenWidth - Margin - w));
		if (y + h > screenHeight - Margin)
			y = Math.Max(Margin, screenHeight - Margin - h);
		return new UiRect(x, y, w, h);
	}

	private static int AvailableWidth => Math.Max(1, Main.screenWidth - 2 * (Pad + Margin));

	private static bool Fits(int innerW, int h) => innerW <= AvailableWidth && h <= Main.screenHeight - 2 * Margin;

	private static void Rows(SpriteBatch sb, List<WandStatText.Row> rows, int x, int y, int labelW, int line)
	{
		foreach (WandStatText.Row row in rows) {
			NoitaGui.Sprite(sb, row.Icon, x, y + (line - Line) / 2 + Px);
			NoitaGui.Text(sb, row.Label, x + Icon, y, NoitaGui.Label);
			NoitaGui.Text(sb, row.Value, x + Icon + labelW + 2 * Gap, y, NoitaGui.Value);
			y += line;
		}
	}

	private static bool DrawWand(SpriteBatch sb, NoitaWand wand, int line, bool compact)
	{
		WandStats s = wand.State.Stats;
		string title = wand.NoitaTitle.ToUpperInvariant();
		List<string> titleLines = NoitaGui.Wrap(title, AvailableWidth);
		int backupManaMax = Math.Max(0, Main.LocalPlayer?.statManaMax2 ?? 0);
		List<WandStatText.Row> rows = WandStatText.Rows(s, NoitaRuntime.T, backupManaMax);
		if (s.AlwaysCasts.Count > 0)
			rows.Add(new(WandUiFiles.AlwaysCastsIcon, NoitaRuntime.T("$inventory_alwayscasts"), ""));
		int labelW = rows.Max(r => NoitaGui.TextWidth(r.Label));
		WandLook look = WandLook.For(wand);
		Vector2 size = look.Size;
		// standing, the wand is as tall as it is long: at most eight lines
		float scale = Math.Min(WandLook.ItemScale, 8 * line / Math.Max(1f, size.X));
		int standW = (int)Math.Ceiling(size.Y * scale);
		var spells = wand.State.Slots.Where(sl => sl != null).Select(sl => NoitaRuntime.Catalog?[sl.ActionId]).Where(a => a != null).ToList();
		var always = s.AlwaysCasts.Select(id => NoitaRuntime.Catalog?[id]).Where(a => a != null).ToList();
		int valuesW = Math.Max(rows.Max(r => NoitaGui.TextWidth(r.Value)), always.Count * (SmallIcon + Px));
		int textW = Icon + labelW + 2 * Gap + valuesW;
		int innerW = Math.Max(titleLines.Max(NoitaGui.TextWidth), textW + 6 * Gap + standW);
		int perRow = Math.Max(1, innerW / (SmallIcon + Px));
		int spellRows = (spells.Count + perRow - 1) / perRow;
		int h = Pad + titleLines.Count * line + TitleGap + rows.Count * line + (spellRows > 0 ? Gap + spellRows * (SmallIcon + Px) : 0) + Pad;
		if (!compact && !Fits(innerW, h))
			return false;
		UiRect box = Place(innerW + 2 * Pad, h, Main.screenWidth, Main.screenHeight);
		NoitaGui.NinePiece(sb, WandUiFiles.Frame, box);
		int x = box.X + Pad, y = box.Y + Pad;
		foreach (string text in titleLines) {
			NoitaGui.Text(sb, text, x, y, NoitaGui.Value);
			y += line;
		}
		y += TitleGap;
		Rows(sb, rows, x, y, labelW, line);
		if (always.Count > 0) {
			int ax = x + Icon + labelW + 2 * Gap;
			foreach (ActionInfo a in always) {
				SmallSpell(sb, a, ax, y + (rows.Count - 1) * line);
				ax += SmallIcon + Px;
			}
		}
		if (look.Ready) {
			// upright, tip up, centered beside the stats
			var center = new Vector2(box.Right - Pad - standW / 2f, y + rows.Count * line / 2f);
			look.DrawSprite(sb, center, Color.White, -MathHelper.PiOver2, size / 2, scale);
		}
		y += rows.Count * line + Gap;
		for (int i = 0; i < spells.Count; i++)
			SmallSpell(sb, spells[i], x + i % perRow * (SmallIcon + Px), y + i / perRow * (SmallIcon + Px));
		LastShown = "wand:" + title;
		return true;
	}

	private static void SmallSpell(SpriteBatch sb, ActionInfo a, int x, int y)
	{
		if (NoitaGui.Tex(SpellItem.IconPath(a)) is { } tex)
			sb.Draw(tex, new Rectangle(x, y, SmallIcon, SmallIcon), Color.White);
	}

	private static bool DrawSpell(SpriteBatch sb, ActionInfo a, int line, bool compact)
	{
		string title = NoitaRuntime.T(a.NameKey).ToUpperInvariant() + (_stack > 1 ? $" ({_stack})" : "");
		string description = NoitaRuntime.T(a.DescriptionKey);
		const int IconBox = 16 * Px, IconSpace = IconBox + 2 * Gap;
		int maxText = Math.Max(1, AvailableWidth - IconSpace);
		List<string> titleLines = NoitaGui.Wrap(title, maxText);
		int wrap = Math.Min(maxText, TextMax * line / Line);
		List<string> desc = string.IsNullOrWhiteSpace(description) ? new() : NoitaGui.Wrap(description, wrap);
		var header = titleLines.Concat(desc).ToArray();
		List<WandStatText.Row> rows = WandStatText.SpellRows(a, _uses, NoitaRuntime.T);
		rows.AddRange(SpellStats.Rows(a));
		int labelW = rows.Max(r => NoitaGui.TextWidth(r.Label));
		int rowsW = Icon + labelW + 2 * Gap + rows.Max(r => NoitaGui.TextWidth(r.Value));
		// the spell's icon sits right of the title and of the description lines beside it
		int innerW = rowsW;
		for (int i = 0; i < header.Length; i++)
			innerW = Math.Max(innerW, NoitaGui.TextWidth(header[i]) + (i * line < IconBox ? IconSpace : 0));
		int headH = Math.Max(header.Length * line, IconBox);
		int h = Pad + headH + 2 * Gap + rows.Count * line + Pad;
		if (!compact && !Fits(innerW, h))
			return false;
		UiRect box = Place(innerW + 2 * Pad, h, Main.screenWidth, Main.screenHeight);
		NoitaGui.NinePiece(sb, WandUiFiles.Frame, box);
		int x = box.X + Pad, y = box.Y + Pad;
		NoitaGui.Sprite(sb, SpellItem.IconPath(a), box.Right - Pad - IconBox, y);
		for (int i = 0; i < header.Length; i++)
			NoitaGui.Text(sb, header[i], x, y + i * line, i < titleLines.Count ? NoitaGui.Value : NoitaGui.Label);
		Rows(sb, rows, x, y + headH + 2 * Gap, labelW, line);
		LastShown = "spell:" + a.Id;
		return true;
	}

	private static void DrawStatus(SpriteBatch sb)
	{
		int screenWidth = (int)(PlayerInput.RealScreenWidth / Main.UIScale);
		int screenHeight = (int)(PlayerInput.RealScreenHeight / Main.UIScale);
		int limit = Math.Max(1, Math.Min(TextMax, screenWidth - 2 * Pad - 8));
		List<string> title = NoitaGui.Wrap(_statusTitle, limit);
		List<string> description = string.IsNullOrWhiteSpace(_statusDescription) ? new() : NoitaGui.Wrap(_statusDescription, limit);
		int width = Math.Max(24, title.Concat(description).Select(NoitaGui.TextWidth).DefaultIfEmpty(0).Max()) + 2 * Pad;
		int height = 2 * Pad + (title.Count + description.Count) * Line + (description.Count > 0 ? Gap : 0);
		UiRect box = Place(width, height, screenWidth, screenHeight);
		NoitaGui.NinePiece(sb, WandUiFiles.Frame, box);
		int x = box.X, y = box.Y + Pad;
		foreach (string text in title) { NoitaGui.Text(sb, text, x + Pad, y, NoitaGui.Value); y += Line; }
		if (description.Count > 0) y += Gap;
		foreach (string text in description) { NoitaGui.Text(sb, text, x + Pad, y, NoitaGui.Value); y += Line; }
		LastShown = "status:" + _statusTitle;
	}
}
