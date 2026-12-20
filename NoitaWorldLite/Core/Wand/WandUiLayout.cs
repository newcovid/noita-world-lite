using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.Wand;

/// <summary>A rectangle in Terraria's interface space (UI pixels: screen pixels divided by the UI scale).</summary>
public readonly record struct UiRect(int X, int Y, int W, int H)
{
	public int Right => X + W;
	public int Bottom => Y + H;
	public bool Intersects(UiRect o) => X < o.Right && o.X < Right && Y < o.Bottom && o.Y < Bottom;
	public bool Contains(int px, int py) => px >= X && px < Right && py >= Y && py < Bottom;
}

public enum WandPanelMode
{
	All,
	HeldOnly,
	Collapsed,
}

/// <summary>What the wand interface shows this frame, measured in UI pixels by the renderer's fonts.</summary>
public sealed class WandUiInput
{
	public int ScreenW { get; init; }
	public int ScreenH { get; init; }
	public bool InventoryOpen { get; init; }
	public int TextLine { get; init; } = WandUiLayout.Line;
	public int WandsTitleWidth { get; init; }
	public int StorageTitleWidth { get; init; }
	/// <summary>Capacity of each wand in the hotbar, in hotbar order.</summary>
	public IReadOnlyList<int> Capacities { get; init; } = Array.Empty<int>();
	/// <summary>Per wand: it has always-cast spells (an extra line on its card).</summary>
	public IReadOnlyList<bool> AlwaysCasts { get; init; } = Array.Empty<bool>();
	/// <summary>Space for the permanent spells' label and icons alongside the wand sprite.</summary>
	public int AlwaysCastsWidth { get; init; }
	/// <summary>Boxes in the spell storage (0: none).</summary>
	public int StorageBoxes { get; init; }
	/// <summary>Widest label and value of each of the eight stats (<see cref="WandStatText.Rows"/> order) over all wands.</summary>
	public int[] LabelWidths { get; init; } = new int[8];
	public int[] ValueWidths { get; init; } = new int[8];
	/// <summary>Terraria shows a view that needs the middle of the screen (its big crafting grid, journey's menu).</summary>
	public bool HidePanels { get; init; }
	/// <summary>The wand in hand (index into <see cref="Capacities"/>, −1: none); the one card kept when not all fit.</summary>
	public int Held { get; init; } = -1;
	/// <summary>A chest or shop is open: its slots and buttons fill the space under the inventory down to y 470.</summary>
	public bool ChestOpen { get; init; }
	/// <summary>Terraria's chat lines on screen that the cards must leave readable (null: none).</summary>
	public UiRect? Chat { get; init; }
	/// <summary>Lines the note saying no card fits takes when wrapped at a width (null: no note).</summary>
	public Func<int, int> NoteLines { get; init; }
	/// <summary>User-dragged anchor in UI pixels (null: automatic placement).</summary>
	public (int X, int Y)? CustomAnchor { get; init; }
	/// <summary>Additional obstacle rectangles in UI pixels to avoid under automatic placement.</summary>
	public IReadOnlyList<UiRect> ExtraObstacles { get; init; }
	/// <summary>True when an external modal overlay covers the screen and the wand interface should yield.</summary>
	public bool ExternalModalOpen { get; init; }
	/// <summary>Requested open-inventory panel mode.</summary>
	public WandPanelMode PanelMode { get; init; } = WandPanelMode.All;
}

/// <summary>One wand's card: frame, picture, stat columns, the always-casts line and the spell slots.</summary>
public sealed class WandPanelLayout
{
	/// <summary>Which wand (index into <see cref="WandUiInput.Capacities"/>).</summary>
	public int Wand { get; init; }
	public UiRect Frame { get; init; }
	public UiRect Sprite { get; init; }
	/// <summary>Per stat shown: where its icon, label and value go (label/value share the icon's line).</summary>
	public List<(int Stat, int IconX, int LabelX, int ValueX, int Y)> Stats { get; } = new();
	public UiRect? AlwaysCasts { get; init; }
	public List<UiRect> Slots { get; } = new();
}

public sealed class WandUiLayoutResult
{
	public UiRect QuickBar { get; set; }
	public List<UiRect> QuickBoxes { get; } = new();
	public (int X, int Y) WandsTitle { get; set; }
	public UiRect? Storage { get; set; }
	public List<UiRect> StorageBoxes { get; } = new();
	public (int X, int Y) SpellsTitle { get; set; }
	public List<WandPanelLayout> Panels { get; } = new();
	/// <summary>Stat columns on the cards: 4, 2 or 1 for all eight stats, 0 for Noita's own two lines (shuffle, spells/cast).</summary>
	public int StatColumns { get; set; }
	/// <summary>Only the card of the wand in hand fits (narrow or low screens).</summary>
	public bool HeldOnly { get; set; }
	/// <summary>The inventory is open and not even the held wand's card fits: where the note saying so goes, its text wrapped to the width (null: none).</summary>
	public UiRect? Note { get; set; }
	/// <summary>Interactive header/title bar rect for open-inventory dragging and RMB reset.</summary>
	public UiRect? HeaderRect { get; set; }
	/// <summary>Mode-cycle / collapse button rect on the header or collapsed badge.</summary>
	public UiRect? CollapseButtonRect { get; set; }
	/// <summary>Compact "WANDS" mini-badge rect when <see cref="PanelMode"/> is <see cref="WandPanelMode.Collapsed"/>.</summary>
	public UiRect? CollapsedBadgeRect { get; set; }
	/// <summary>Active panel mode resolved for this frame.</summary>
	public WandPanelMode PanelMode { get; set; }

	/// <summary>Everything the interface covers (titles excluded): what must stay clear of Terraria's own interface.</summary>
	public IEnumerable<UiRect> Covered()
	{
		if (QuickBoxes.Count > 0)
			yield return QuickBar;
		if (Storage is { } s)
			yield return s;
		foreach (WandPanelLayout p in Panels)
			yield return p.Frame;
		if (Note is { } n)
			yield return n;
		if (CollapsedBadgeRect is { } b)
			yield return b;
	}
}

/// <summary>
/// Places Noita's wand interface in Terraria's interface (1.0-U). Noita keeps its quick inventory in the top-left corner;
/// there Terraria has its hotbar and inventory, so the Noita column starts right of the inventory's coin and ammo slots
/// (and the chest buttons under them) and ends left of the map buttons, life, minimap, equipment and housing on the right.
/// Closed inventory: the wands of the hotbar as Noita's quick bar. Open: the "WANDS" bar and the "SPELLS" storage on
/// top, below them one card per wand with its stats and spell slots, listed downwards as in Noita. Where that column is
/// too narrow or too low (high interface scales, small screens), the bars move under the top band and the cards into
/// the space under Terraria's chest slots, right of its crafting list; when not all cards fit anywhere, only the held
/// wand's card is shown. Every placement is checked against Terraria's interface and its chat lines; the first one that
/// is clear wins. All sizes are in UI pixels; one Noita interface pixel is <see cref="Px"/> of them, the item scale of
/// the mod's spell cards.
/// </summary>
public static class WandUiLayout
{
	public const int Px = 2;
	/// <summary>Pitch of Noita's 20 px inventory boxes.</summary>
	public const int Box = 20 * Px;
	/// <summary>Quick bar and storage panels (data/ui_gfx/inventory/background.png): 3 px around the boxes.</summary>
	public const int BarPad = 3 * Px;
	/// <summary>A text line: Noita's pixel font is 7 px high, its inventory lines 8 px apart.</summary>
	public const int Line = 8 * Px;
	public const int Pad = 4 * Px;
	/// <summary>From a stat's 7 px icon to its label, as in Noita's wand tooltip.</summary>
	public const int Icon = 12 * Px;
	public const int SpriteColumn = 32 * Px;
	public const int Gap = 3 * Px;

	/// <summary>
	/// Terraria's inventory reaches x 496 (20 + 560 × 0.85), coins, ammo and the achievement advisor 570; the chest
	/// buttons start at 506 and grow when hovered (an English "Deposit All" to about 610).
	/// </summary>
	public const int Left = 630;
	public const int Top = 20;
	/// <summary>Above this line the map buttons start at screen width − 440 and life/mana at about − 320.</summary>
	public const int TopBand = 92;
	public const int TopRightReserve = 450;
	/// <summary>Minimap, equipment, info and housing icons: from screen width − 300 down the right side.</summary>
	public const int RightReserve = 300;
	/// <summary>Terraria's chat input line along the bottom of the screen.</summary>
	public const int BottomMargin = 40;
	/// <summary>With the inventory closed the hotbar ends at x 480: the quick bar's second place, when 630 has no room.</summary>
	public const int ClosedLeft = 490;
	/// <summary>
	/// The lower column: right of the crafting list (x 310), under the trash slot, emote and bestiary buttons (y 310), or
	/// under the chest or shop slots with the trash slot moved below them (y 465).
	/// </summary>
	public const int LowLeft = 320;
	public static int LowTop(bool chestOpen) => chestOpen ? 472 : 316;
	public const int StorageRow = 16;

	/// <summary>Keep the inventory slot behind each box while the editor is open, including a slot just picked up.</summary>
	internal static void UpdateStorageSlots(List<int> shown, List<int> spells, List<int> empty)
	{
		int boxes = Math.Max(shown.Count, Math.Max(StorageRow, (spells.Count / 8 + 1) * 8));
		shown.RemoveAll(slot => !spells.Contains(slot) && !empty.Contains(slot));
		foreach (int slot in spells) {
			if (shown.Contains(slot)) continue;
			if (shown.Count < boxes) shown.Add(slot);
			else shown[shown.FindLastIndex(empty.Contains)] = slot;
		}
		shown.AddRange(empty.Where(slot => !shown.Contains(slot)).Take(boxes - shown.Count).ToArray());
	}

	public static int RightLimit(int screenW, int y) => screenW - (y < TopBand ? TopRightReserve : RightReserve);

	/// <summary>
	/// Terraria's own interface while the inventory is open, as drawn by Main.DrawInventory, ChestUI and the resource
	/// bars (UI pixels). Used to check the Noita interface never covers any of it.
	/// </summary>
	public static IEnumerable<(string What, UiRect Rect)> TerrariaOpen(int w, int h, bool chestOpen = false)
	{
		yield return ("inventory, coins, ammo, achievement advisor", new UiRect(20, 20, 550, 240));
		// Main.DrawTrashItemSlot, DrawBestiaryIcon, DrawEmoteBubblesButton: x 448-492 and 498-564 from y 258 (to 308);
		// with a chest or shop the slots fill x 20-620 and the trash slot moves 168 down (to y 465)
		yield return chestOpen ? ("chest or shop slots, their buttons and the trash", new UiRect(20, 258, 600, 212))
			: ("trash, bestiary and emote buttons", new UiRect(448, 258, 120, 52));
		yield return ("crafting", new UiRect(0, 258, 310, h - 258));
		yield return ("map buttons", new UiRect(w - 440, 40, 128, 32));
		yield return ("life and mana", new UiRect(w - 320, 0, 320, TopBand));
		yield return ("minimap, equipment, info and housing icons", new UiRect(w - RightReserve, TopBand, RightReserve, h - TopBand));
		yield return ("chat input", new UiRect(78, h - 36, w - 378, 32));
	}

	/// <summary>Terraria's interface while the inventory is closed: hotbar with the item name, buffs, life/mana, minimap.</summary>
	public static IEnumerable<(string What, UiRect Rect)> TerrariaClosed(int w, int h)
	{
		yield return ("hotbar and item name", new UiRect(0, 0, 480, 76));
		yield return ("buffs", new UiRect(32, 76, 11 * 38, 4 * 50));
		yield return ("life and mana", new UiRect(w - 320, 0, 320, TopBand));
		yield return ("minimap and info", new UiRect(w - RightReserve, TopBand, RightReserve, 260));
		yield return ("chat input", new UiRect(78, h - 36, w - 378, 32));
	}

	private static List<UiRect> Boxes(int x, int y, int count, int perRow)
	{
		var boxes = new List<UiRect>(count);
		for (int i = 0; i < count; i++)
			boxes.Add(new UiRect(x + BarPad + i % perRow * Box, y + BarPad + i / perRow * Box, Box, Box));
		return boxes;
	}

	private static UiRect BarFor(int x, int y, int count, int perRow) =>
		new(x, y, Math.Min(count, perRow) * Box + 2 * BarPad, (count + perRow - 1) / perRow * Box + 2 * BarPad);

	/// <summary>A column the interface is laid out in: from (X, Y) down, as far right as <see cref="Right"/> allows at a height.</summary>
	private readonly record struct Column(int X, int Y, Func<int, int> Right);

	/// <summary>
	/// The interface for this frame. Placements are tried in order and the first that is clear of Terraria's interface
	/// and of itself wins. Inventory closed: the quick bar right of the inventory's coins (x 630), or right of the hotbar,
	/// whichever needs fewer rows. Open: all cards, then only the held wand's; for each, the bars at the top (or under the
	/// top band when it has no room) with the cards under them or in the lower column, the storage shown if it fits, and
	/// the cards' eight stats in as many columns as fit (4, 2, 1) or Noita's own two lines. The chat lines are kept clear
	/// by another of these placements with the same cards, never by showing fewer. When nothing fits, the quick bar alone
	/// with a note by it saying the cards need a lower interface scale; when not even that, nothing.
	/// </summary>
	public static WandUiLayoutResult Compute(WandUiInput input)
	{
		if (input.ExternalModalOpen || input.Capacities.Count == 0)
			return new WandUiLayoutResult();
		if (!input.InventoryOpen)
			return ComputeClosed(input);
		if (input.PanelMode == WandPanelMode.Collapsed)
			return ComputeCollapsed(input);
		if (input.CustomAnchor is { } customOpen)
			return ComputeCustomOpen(input, customOpen);
		return ComputeAutoOpen(input);
	}

	private static List<UiRect> BuildObstacles(WandUiInput input, bool open, bool includeExtraObstacles = true)
	{
		var clear = (open ? TerrariaOpen(input.ScreenW, input.ScreenH, input.ChestOpen) : TerrariaClosed(input.ScreenW, input.ScreenH))
			.Select(t => t.Rect).ToList();
		if (includeExtraObstacles && input.ExtraObstacles != null) {
			for (int i = 0; i < input.ExtraObstacles.Count; i++)
				clear.Add(input.ExtraObstacles[i]);
		}
		return clear;
	}

	private static WandUiLayoutResult ComputeClosed(WandUiInput input)
	{
		if (input.PanelMode == WandPanelMode.Collapsed)
			return new WandUiLayoutResult { PanelMode = WandPanelMode.Collapsed };
		if (input.CustomAnchor is { } custom) {
			int wands = input.Capacities.Count;
			int minW = Box + 2 * BarPad;
			int minH = Box + 2 * BarPad;
			if (input.ScreenW < minW + 2 * Pad || input.ScreenH < minH + 2 * Pad)
				return new WandUiLayoutResult();
			int ax = Math.Clamp(custom.X, Pad, Math.Max(Pad, input.ScreenW - minW - Pad));
			int availW = Math.Max(minW, input.ScreenW - Pad - ax);
			int perRow = Math.Clamp((availW - 2 * BarPad) / Box, 1, wands);
			int barH = (wands + perRow - 1) / perRow * Box + 2 * BarPad;
			int ay = Math.Clamp(custom.Y, Pad, Math.Max(Pad, input.ScreenH - barH - Pad));
			var r = new WandUiLayoutResult {
				QuickBar = BarFor(ax, ay, wands, perRow),
			};
			r.QuickBoxes.AddRange(Boxes(ax, ay, wands, perRow));
			return Clear(input, r, null, allowBottomMargin: false) ? r : new WandUiLayoutResult();
		}

		WandUiLayoutResult SolveClosed(bool includeExtra)
		{
			List<UiRect> clear = BuildObstacles(input, open: false, includeExtraObstacles: includeExtra);
			foreach (int rowY in new[] { Top, TopBand + Pad }) {
				WandUiLayoutResult best = null;
				foreach (int x in new[] { Left, ClosedLeft }) {
					WandUiLayoutResult r = TopRows(input, false, new Column(x, rowY, y => input.ScreenW - (y < TopBand ? 330 : RightReserve)));
					if (r != null && Clear(input, r, clear) && (best == null || r.QuickBar.H < best.QuickBar.H))
						best = r;
				}
				if (best != null)
					return best;
			}
			return null;
		}

		bool hasExtra = input.ExtraObstacles is { Count: > 0 };
		return SolveClosed(includeExtra: true)
			?? (hasExtra ? SolveClosed(includeExtra: false) : null)
			?? new WandUiLayoutResult();
	}

	private static WandUiLayoutResult ComputeCollapsed(WandUiInput input)
	{
		int btnSize = Math.Clamp(input.TextLine, Line, Box);
		int titleW = input.WandsTitleWidth > 0 ? input.WandsTitleWidth : 48;
		int badgeW = BarPad + titleW + Gap + btnSize + BarPad;
		int badgeH = Math.Max(btnSize, input.TextLine) + 2 * BarPad;
		if (input.ScreenW < badgeW + 2 * Pad || input.ScreenH < badgeH + 2 * Pad)
			return new WandUiLayoutResult { PanelMode = WandPanelMode.Collapsed };

		WandUiLayoutResult MakeBadge(int bx, int by)
		{
			var badge = new UiRect(bx, by, badgeW, badgeH);
			var btn = new UiRect(badge.Right - BarPad - btnSize, badge.Y + (badgeH - btnSize) / 2, btnSize, btnSize);
			return new WandUiLayoutResult {
				PanelMode = WandPanelMode.Collapsed,
				WandsTitle = (badge.X + BarPad, badge.Y + (badgeH - input.TextLine) / 2),
				HeaderRect = badge,
				CollapseButtonRect = btn,
				CollapsedBadgeRect = badge,
			};
		}

		if (input.CustomAnchor is { } custom) {
			int ax = Math.Clamp(custom.X, Pad, Math.Max(Pad, input.ScreenW - badgeW - Pad));
			int ay = Math.Clamp(custom.Y, Pad, Math.Max(Pad, input.ScreenH - badgeH - Pad));
			WandUiLayoutResult r = MakeBadge(ax, ay);
			return Clear(input, r, null, allowBottomMargin: false) ? r : new WandUiLayoutResult { PanelMode = WandPanelMode.Collapsed };
		}

		int low = LowTop(input.ChestOpen);
		(int X, int Y)[] candidates = [(Left, Top), (Left, TopBand + Pad), (LowLeft, low), (ClosedLeft, Top)];
		List<UiRect> clear = BuildObstacles(input, open: true, includeExtraObstacles: true);
		foreach (var (cx, cy) in candidates) {
			WandUiLayoutResult r = MakeBadge(cx, cy);
			if (Clear(input, r, clear))
				return r;
		}
		if (input.ExtraObstacles is { Count: > 0 }) {
			List<UiRect> vanillaClear = BuildObstacles(input, open: true, includeExtraObstacles: false);
			foreach (var (cx, cy) in candidates) {
				WandUiLayoutResult r = MakeBadge(cx, cy);
				if (Clear(input, r, vanillaClear))
					return r;
			}
		}
		int fx = Math.Clamp(Left, Pad, Math.Max(Pad, input.ScreenW - badgeW - Pad));
		int fy = Math.Clamp(Top, Pad, Math.Max(Pad, input.ScreenH - badgeH - Pad));
		WandUiLayoutResult fallback = MakeBadge(fx, fy);
		return Clear(input, fallback, null, allowBottomMargin: false)
			? fallback
			: new WandUiLayoutResult { PanelMode = WandPanelMode.Collapsed };
	}

	private static int MinCardWidth(WandUiInput input)
	{
		var (_, cols) = StatGrid(0);
		int labelW = cols[0].Max(k => input.LabelWidths[k]);
		int valueW = cols[0].Max(k => input.ValueWidths[k]);
		int statsW = Icon + labelW + 2 * Gap + valueW;
		int head = Pad + SpriteColumn + Gap;
		return Math.Max(2 * Pad + Box, head + statsW + Pad);
	}

	private static WandUiLayoutResult ComputeCustomOpen(WandUiInput input, (int X, int Y) custom)
	{
		int minBarW = Box + 2 * BarPad;
		int minPanelW = input.HidePanels ? minBarW : Math.Max(minBarW, MinCardWidth(input));
		if (input.ScreenW < minBarW + 2 * Pad || input.ScreenH < minBarW + 2 * Pad)
			return new WandUiLayoutResult { PanelMode = input.PanelMode };

		int anchorX = Math.Clamp(custom.X, Pad, Math.Max(Pad, input.ScreenW - minPanelW - Pad));
		int rightBound = Math.Max(anchorX + minBarW, input.ScreenW - Pad);
		int availW = Math.Max(minBarW, rightBound - anchorX);
		int wands = input.Capacities.Count;
		int perRow = Math.Clamp((availW - 2 * BarPad) / Box, 1, wands);
		int quickH = (wands + perRow - 1) / perRow * Box + 2 * BarPad;
		int minY = Math.Max(Pad, input.TextLine);
		int minCardH = input.HidePanels ? 0 : 2 * Gap + 2 * Pad + 2 * input.TextLine + Box;
		int minHeight = quickH + minCardH;
		int anchorY = Math.Clamp(custom.Y, minY, Math.Max(minY, input.ScreenH - minHeight - Pad));

		var top = new Column(anchorX, anchorY, _ => rightBound);
		bool[] storageOptions = input.StorageBoxes > 0 ? [true, false] : [false];
		if (input.HidePanels) {
			foreach (bool withStorage in storageOptions) {
				WandUiLayoutResult bars = TopRows(input, withStorage, top, allowTallStorage: true);
				if (bars != null && Clear(input, bars, null, allowBottomMargin: false)) {
					bars.PanelMode = input.PanelMode;
					return bars;
				}
			}
			return new WandUiLayoutResult { PanelMode = input.PanelMode };
		}

		bool[] heldOptions = input.PanelMode == WandPanelMode.HeldOnly ? [true] : [false, true];
		foreach (bool heldOnly in heldOptions) {
			foreach (bool withStorage in storageOptions) {
				WandUiLayoutResult bars = TopRows(input, withStorage, top, allowTallStorage: true);
				if (bars == null || !Clear(input, bars, null, allowBottomMargin: false))
					continue;
				int below = bars.Covered().Max(r => r.Bottom) + 2 * Gap;
				var cardCol = new Column(anchorX, below, _ => rightBound);
				foreach (int columns in new[] { 4, 2, 1, 0 }) {
					WandUiLayoutResult result = TopRows(input, withStorage, top, allowTallStorage: true);
					List<WandPanelLayout> panels = Panels(input, columns, cardCol, heldOnly, customAnchor: true);
					if (panels == null)
						continue;
					result.Panels.AddRange(panels);
					result.StatColumns = columns;
					result.HeldOnly = heldOnly;
					result.PanelMode = input.PanelMode;
					if (Clear(input, result, null, allowBottomMargin: false))
						return result;
				}
			}
		}

		WandUiLayoutResult fallback = TopRows(input, false, top, allowTallStorage: true);
		if (fallback != null && Clear(input, fallback, null, allowBottomMargin: false)) {
			fallback.PanelMode = input.PanelMode;
			return fallback;
		}
		return new WandUiLayoutResult { PanelMode = input.PanelMode };
	}

	private static WandUiLayoutResult ComputeAutoOpen(WandUiInput input)
	{
		WandUiLayoutResult primary = ComputeAutoOpenCore(input, includeExtraObstacles: true);
		if (input.ExtraObstacles is { Count: > 0 } &&
			(primary.QuickBoxes.Count == 0 || (!input.HidePanels && primary.Panels.Count == 0))) {
			WandUiLayoutResult fallback = ComputeAutoOpenCore(input, includeExtraObstacles: false);
			if (fallback.Panels.Count > primary.Panels.Count ||
				(fallback.Panels.Count == primary.Panels.Count && fallback.QuickBoxes.Count > primary.QuickBoxes.Count))
				return fallback;
		}
		return primary;
	}

	private static WandUiLayoutResult ComputeAutoOpenCore(WandUiInput input, bool includeExtraObstacles)
	{
		List<UiRect> clear = BuildObstacles(input, open: true, includeExtraObstacles: includeExtraObstacles);
		var tops = new List<Column>();
		int full = input.ScreenW - RightReserve;
		tops.Add(new Column(Left, Math.Max(Top, input.TextLine), y => RightLimit(input.ScreenW, y)));
		tops.Add(new Column(Left, TopBand + input.TextLine, _ => full));
		int low = LowTop(input.ChestOpen);
		tops.Add(new Column(LowLeft, low + input.TextLine, _ => full));
		WandUiLayoutResult barsOnly = null;
		var withChat = new List<UiRect>(clear);
		if (input.Chat is { } chat)
			withChat.Add(chat);
		bool[] heldModes = input.PanelMode == WandPanelMode.HeldOnly ? [true] : [false, true];
		foreach (bool heldOnly in heldModes)
			foreach (bool chatClear in input.Chat != null ? new[] { true, false } : new[] { false })
				if (Cards(heldOnly, chatClear ? withChat : clear) is { } found) {
					found.PanelMode = input.PanelMode;
					return found;
				}
		WandUiLayoutResult shown = barsOnly ?? new WandUiLayoutResult();
		shown.PanelMode = input.PanelMode;
		if (!input.HidePanels && input.NoteLines != null && shown.QuickBoxes.Count > 0) {
			// under what is shown, over the quick bar, or right of it, wrapped to the width up to Terraria's right side
			UiRect bar = shown.QuickBar;
			int under = shown.Covered().Max(r => r.Bottom) + Gap;
			foreach (var (x, above, y) in new[] { (bar.X, false, under), (bar.X, true, bar.Y - Gap), (bar.Right + Gap, false, bar.Y) }) {
				int w = full - x, h = w > 0 ? input.NoteLines(w) * input.TextLine : 0;
				if (h <= 0)
					continue;
				shown.Note = new UiRect(x, above ? y - h : y, w, h);
				if (Clear(input, shown, clear))
					break;
				shown.Note = null;
			}
		}
		return shown;

		WandUiLayoutResult Cards(bool heldOnly, List<UiRect> avoid)
		{
			bool Clears(WandUiLayoutResult r) => r != null && Clear(input, r, avoid);
			foreach (Column top in tops) {
				foreach (bool storage in input.StorageBoxes > 0 ? new[] { true, false } : new[] { false }) {
					WandUiLayoutResult bars = TopRows(input, storage, top);
					if (!Clears(bars))
						continue;
					barsOnly ??= bars;
					if (input.HidePanels)
						return bars;
					int below = bars.Covered().Max(r => r.Bottom) + 2 * Gap;
					var cardColumns = new List<Column> { new(top.X, Math.Max(TopBand, below), _ => full) };
					if (top.X != LowLeft)
						cardColumns.Add(new Column(LowLeft, Math.Max(low, below), _ => full));
					foreach (Column cards in cardColumns) {
						foreach (int columns in new[] { 4, 2, 1, 0 }) {
							WandUiLayoutResult result = TopRows(input, storage, top);
							List<WandPanelLayout> panels = Panels(input, columns, cards, heldOnly);
							if (panels == null)
								continue;
							result.Panels.AddRange(panels);
							result.StatColumns = columns;
							result.HeldOnly = heldOnly;
							if (Clears(result))
								return result;
						}
					}
				}
			}
			return null;
		}
	}

	/// <summary>On screen, the cards above the chat input line (or Pad when custom-anchored), clear of obstacles and not over each other.</summary>
	private static bool Clear(WandUiInput input, WandUiLayoutResult r, List<UiRect> terraria, bool allowBottomMargin = true)
	{
		var covered = r.Covered().ToList();
		if (input.InventoryOpen && r.QuickBoxes.Count > 0 && input.WandsTitleWidth > 0) {
			if (r.HeaderRect is { } hdr)
				covered.Add(hdr);
			else
				covered.Add(new UiRect(r.WandsTitle.X, r.WandsTitle.Y, input.WandsTitleWidth, input.TextLine));
		}
		if (r.Storage != null && input.StorageTitleWidth > 0)
			covered.Add(new UiRect(r.SpellsTitle.X, r.SpellsTitle.Y, input.StorageTitleWidth, input.TextLine));
		int bottomLimit = input.ScreenH - (allowBottomMargin ? BottomMargin : Pad);
		foreach (UiRect c in covered)
			if (c.X < 0 || c.Y < 0 || c.Right > input.ScreenW || c.Bottom > bottomLimit || (terraria != null && terraria.Any(c.Intersects)))
				return false;
		for (int i = 0; i < covered.Count; i++)
			for (int j = i + 1; j < covered.Count; j++)
				if (covered[i].Intersects(covered[j]))
					return false;
		return true;
	}

	/// <summary>The quick bar and, with the inventory open, the spell storage beside it or in a row under it.</summary>
	private static WandUiLayoutResult TopRows(WandUiInput input, bool withStorage, Column at, bool allowTallStorage = false)
	{
		var result = new WandUiLayoutResult();
		int wands = input.Capacities.Count;
		int perRow = Math.Min(wands, (at.Right(at.Y) - at.X - 2 * BarPad) / Box);
		if (perRow < 1)
			return null;
		result.QuickBar = BarFor(at.X, at.Y, wands, perRow);
		result.QuickBoxes.AddRange(Boxes(at.X, at.Y, wands, perRow));
		result.WandsTitle = (at.X + BarPad, at.Y - input.TextLine);
		if (input.InventoryOpen) {
			int btnSize = Math.Clamp(input.TextLine, Line, Box);
			int titleW = input.WandsTitleWidth;
			int headerW = Math.Max(result.QuickBar.W, BarPad + (titleW > 0 ? titleW + Gap : 0) + btnSize + BarPad);
			var header = new UiRect(at.X, result.WandsTitle.Y, headerW, Math.Max(Line, input.TextLine));
			result.HeaderRect = header;
			result.CollapseButtonRect = new UiRect(header.Right - BarPad - btnSize, header.Y + (header.H - btnSize) / 2, btnSize, btnSize);
		}
		if (!input.InventoryOpen || !withStorage)
			return result;
		int n = input.StorageBoxes;
		int headerRight = result.HeaderRect is { } h ? Math.Max(result.QuickBar.Right, h.Right) : Math.Max(result.QuickBar.Right, result.WandsTitle.X + input.WandsTitleWidth);
		int x = headerRight + 4 * Px;
		int beside = Math.Min(StorageRow, (at.Right(at.Y) - x - 2 * BarPad) / Box);
		int y = at.Y;
		if (beside < Math.Min(n, StorageRow) || at.Right(y) - x - BarPad < input.StorageTitleWidth) {
			// not enough room beside the wands: its own row under them, with its title between
			x = at.X;
			y = result.QuickBar.Bottom + Gap + input.TextLine;
			beside = Math.Min(StorageRow, (at.Right(y) - x - 2 * BarPad) / Box);
			// a storage taller than two rows of the full width leaves the cards no room: left out instead (unless custom-anchored)
			if (beside < 1 || (!allowTallStorage && (n + beside - 1) / beside > Math.Max(2, (n + StorageRow - 1) / StorageRow)))
				return null;
		}
		result.Storage = BarFor(x, y, n, beside);
		result.StorageBoxes.AddRange(Boxes(x, y, n, beside));
		result.SpellsTitle = (x + BarPad, y - input.TextLine);
		return result;
	}

	/// <summary>Stats shown with <paramref name="columns"/> columns (0: Noita's two lines), and their column widths.</summary>
	private static (int Rows, List<int[]> Columns) StatGrid(int columns)
	{
		if (columns == 0)
			return (2, new List<int[]> { new[] { 0, 1 } });
		int rows = 8 / columns;
		var cols = new List<int[]>();
		for (int c = 0; c < columns; c++)
			cols.Add(Enumerable.Range(c * rows, rows).ToArray());
		return (rows, cols);
	}

	private static List<WandPanelLayout> Panels(WandUiInput input, int columns, Column at, bool heldOnly, bool customAnchor = false)
	{
		var (rows, cols) = StatGrid(columns);
		var colLabel = cols.Select(c => c.Max(k => input.LabelWidths[k])).ToArray();
		var colValue = cols.Select(c => c.Max(k => input.ValueWidths[k])).ToArray();
		int statsW = 0;
		for (int c = 0; c < cols.Count; c++)
			statsW += (c > 0 ? 4 * Gap : 0) + Icon + colLabel[c] + 2 * Gap + colValue[c];
		int head = Pad + SpriteColumn + Gap;
		int maxW = at.Right(at.Y) - at.X;
		if (head + statsW + Pad > maxW || 2 * Pad + Box > maxW)
			return null;

		var panels = new List<WandPanelLayout>();
		int x0 = at.X, y = at.Y;
		IEnumerable<int> shown = heldOnly ? new[] { Math.Clamp(input.Held, 0, input.Capacities.Count - 1) } : Enumerable.Range(0, input.Capacities.Count);
		foreach (int i in shown) {
			int cap = Math.Max(1, input.Capacities[i]);
			int perRow = Math.Max(1, Math.Min(cap, (maxW - 2 * Pad) / Box));
			bool always = i < input.AlwaysCasts.Count && input.AlwaysCasts[i];
			int panelStatsW = always ? Math.Max(statsW, input.AlwaysCastsWidth) : statsW;
			if (head + panelStatsW + Pad > maxW) {
				if (!customAnchor)
					return null;
				panelStatsW = Math.Max(statsW, maxW - head - Pad);
			}
			int statsH = rows * input.TextLine;
			int slotsY = y + Pad + statsH + (always ? input.TextLine : 0) + Gap;
			int slotRows = (cap + perRow - 1) / perRow;
			int w = Math.Min(maxW, Math.Max(head + panelStatsW + Pad, 2 * Pad + perRow * Box));
			var frame = new UiRect(x0, y, w, slotsY + slotRows * Box + Pad - y);
			var panel = new WandPanelLayout {
				Wand = i,
				Frame = frame,
				Sprite = new UiRect(x0 + Pad, y + Pad, SpriteColumn, Math.Max(statsH, Box)),
				AlwaysCasts = always ? new UiRect(x0 + head, y + Pad + statsH, w - head - Pad, input.TextLine) : null,
			};
			int x = x0 + head;
			for (int c = 0; c < cols.Count; c++) {
				for (int r = 0; r < cols[c].Length; r++)
					panel.Stats.Add((cols[c][r], x, x + Icon, x + Icon + colLabel[c] + 2 * Gap, y + Pad + r * input.TextLine));
				x += Icon + colLabel[c] + 2 * Gap + colValue[c] + 4 * Gap;
			}
			for (int k = 0; k < cap; k++)
				panel.Slots.Add(new UiRect(x0 + Pad + k % perRow * Box, slotsY + k / perRow * Box, Box, Box));
			panels.Add(panel);
			y = frame.Bottom + Gap;
		}
		return panels;
	}
}

/// <summary>Noita's own interface files the wand interface draws, read at runtime from the player's install.</summary>
public static class WandUiFiles
{
	public const string Inventory = "data/ui_gfx/inventory/";
	/// <summary>The screen-sized sheet with the panels behind Noita's quick bar and spell storage.</summary>
	public const string Background = Inventory + "background.png";
	public const string QuickBox = Inventory + "quick_inventory_box.png";
	public const string QuickBoxHovered = Inventory + "quick_inventory_box_hovered.png";
	public const string QuickBoxSelected = Inventory + "quick_inventory_box_selected.png";
	public const string FullBox = Inventory + "full_inventory_box.png";
	public const string FullBoxHighlight = Inventory + "full_inventory_box_highlight.png";
	public const string Highlight = Inventory + "highlight.png";
	public const string AlwaysCastsIcon = Inventory + "icon_gun_permanent_actions.png";
	/// <summary>9×9 frames: grey for cards and tooltips, orange for the wand in hand.</summary>
	public const string Frame = "data/ui_gfx/decorations/9piece0_gray.png";
	public const string FrameSelected = "data/ui_gfx/decorations/9piece0.png";
	private const string Hud = "data/ui_gfx/hud/";
	public const string HudBarBack = Hud + "colors_bar_bg.png";
	public const string HudFlight = Hud + "colors_flying_bar.png";
	public const string HudMana = Hud + "colors_mana_bar.png";
	public const string HudReload = Hud + "colors_reload_bar.png";
	public const string HudFlash = Hud + "colors_reload_bar_bg_flash.png";
	public const string HudFlightIcon = Hud + "jetpack.png";
	public const string HudManaIcon = Hud + "mana.png";
	public const string HudPotionIcon = Hud + "potion.png";
	public const string HudReloadIcon = Hud + "reload.png";
	public const string HudDelayIcon = Hud + "fire_rate_wait.png";

	public static readonly string[] All = {
		Background, QuickBox, QuickBoxHovered, QuickBoxSelected, FullBox, FullBoxHighlight, Highlight, AlwaysCastsIcon,
		Frame, FrameSelected, HudBarBack, HudFlight, HudMana, HudReload, HudFlash, HudFlightIcon, HudManaIcon, HudReloadIcon, HudDelayIcon, HudPotionIcon,
	};
}
