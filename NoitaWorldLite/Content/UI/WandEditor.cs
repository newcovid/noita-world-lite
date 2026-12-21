using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI.Chat;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using Terraria.UI.Chat;

namespace NoitaWorld.Content.UI;

/// <summary>
/// Noita's wand interface (1.0-U) for the wands in Terraria's hotbar, laid out by <see cref="WandUiLayout"/> beside
/// Terraria's own interface. Inventory closed: Noita's quick bar with the hotbar's wands, the held one framed.
/// Inventory open: the "WANDS" bar and the "SPELLS" storage (the spell cards of the Terraria inventory), and under them
/// one card per wand with its stats and spell slots. Slots behave like Terraria item slots: click with a spell on the
/// cursor to put it in (swapping), click with an empty cursor to take the spell, shift-click or right-click to send it to
/// the inventory. Right-click an empty wand slot with a spell stack to place one card. Noita's tooltips (<see cref="NoitaTooltip"/>) show wands and spells under the mouse; on a gamepad
/// <see cref="WandGamepad"/> moves the cursor between the boxes.
/// </summary>
public sealed class WandEditor : ModSystem
{
	private const int Px = WandUiLayout.Px;

	/// <summary>The layout drawn last frame, with the hotbar slot of each wand and the inventory slot of each storage box (tests).</summary>
	public static WandUiLayoutResult LastLayout { get; private set; }
	public static List<int> LastWandSlots { get; } = new();
	public static List<int> LastStorageSlots { get; } = new();
	internal static ModKeybind ToggleKeybind { get; private set; }

	/// <summary>The hotbar slot of the wand last held: its card is the one kept when not all fit.</summary>
	private static int _lastHeld = -1;
	/// <summary>
	/// The chat lines seen since the inventory opened, at this interface size: the cards keep clear of all of them, so
	/// they move at most once.
	/// </summary>
	private static UiRect? _chatKept;
	private static (int W, int H) _chatScreen;
	public static UiRect? LastChat => _chatKept;

	private static WandUiLayoutResult _prevOpenLayout;
	private static WandUiLayoutResult _prevClosedLayout;
	private static bool _openDragging;
	private static Point _openDragOffset;
	private static bool _closedDragging;
	private static Point _closedDragOffset;
	private static Point _closedDragStartMouse;
	private static long _lastAltRmbMs;
	private const long DoubleAltRmbMs = 300;
	private static readonly List<UiRect> CombinedObstacles = new();

	public override void Load()
	{
		if (Main.dedServ)
			return;
		ToggleKeybind = LitePerkBindings.Register(Mod, "WandEditorToggle", "O");
	}

	public override void PostUpdateInput()
	{
		if (Main.dedServ || Hidden || Main.drawingPlayerChat || Main.editSign || Main.editChest || PlayerInput.WritingText)
			return;
		if (ToggleKeybind is { JustPressed: true })
			HandleToggleTrigger();
	}

	private static bool HasHotbarWand(Player p)
	{
		if (p?.inventory == null)
			return false;
		for (int i = 0; i < 10 && i < p.inventory.Length; i++) {
			if (p.inventory[i]?.ModItem is NoitaWand)
				return true;
		}
		return false;
	}

	private static bool HasBackpackWand(Player p)
	{
		if (Main.mouseItem?.ModItem is NoitaWand)
			return true;
		if (p?.inventory == null)
			return false;
		for (int i = 10; i < 50 && i < p.inventory.Length; i++) {
			if (p.inventory[i]?.ModItem is NoitaWand)
				return true;
		}
		return false;
	}

	internal static void HandleToggleTrigger()
	{
		Player p = Main.LocalPlayer;
		if (!HasHotbarWand(p)) {
			if (Main.playerInventory) {
				if (UiStateStorage.WandOpen.PanelMode != WandPanelMode.All)
					UiStateStorage.SetWandOpenMode(WandPanelMode.All);
				if (HasBackpackWand(p))
					Main.NewText(Language.GetTextValue(ModIdentity.LocalizationPrefix + "FirstTip"), NoitaGui.Label);
			}
			return;
		}

		if (Main.playerInventory) {
			bool singleCard = LastLayout is { PanelMode: WandPanelMode.All, Panels.Count: <= 1 };
			WandPanelMode next = UiStateStorage.WandOpen.PanelMode switch {
				WandPanelMode.All => singleCard ? WandPanelMode.Collapsed : WandPanelMode.HeldOnly,
				WandPanelMode.HeldOnly => WandPanelMode.Collapsed,
				_ => WandPanelMode.All,
			};
			UiStateStorage.SetWandOpenMode(next);
		}
		else {
			UiStateStorage.SetWandClosedCollapsed(!UiStateStorage.WandClosed.Collapsed);
		}
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int i = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
		if (i < 0)
			return;
		int r = layers.FindIndex(l => l.Name == "Vanilla: Resource Bars");
		if (r >= 0)
			layers.Insert(r + 1, new LegacyGameInterfaceLayer("NoitaWorld: Wand HUD", () => {
				if (!Hidden)
					DrawHud(Main.spriteBatch, Main.LocalPlayer);
				return true;
			}, InterfaceScaleType.Game));
		i = layers.FindIndex(l => l.Name == "Vanilla: Inventory");
		layers.Insert(i + 1, new LegacyGameInterfaceLayer("NoitaWorld: Wand Editor", () => {
			LastLayout = null;
			if (!Main.playerInventory) {
				LastStorageSlots.Clear();
				Multiplayer.NetworkSpellMoves.ClearQueuedClicks();
			}
			if (!Hidden)
				Draw(Main.spriteBatch, Main.LocalPlayer);
			else {
				_prevOpenLayout = null;
				_prevClosedLayout = null;
			}
			WandGamepad.Sync(LastLayout);
			return true;
		}, InterfaceScaleType.UI));
		int t = layers.FindIndex(l => l.Name == "Vanilla: Mouse Text");
		layers.Insert(t < 0 ? layers.Count : t, new LegacyGameInterfaceLayer("NoitaWorld: Wand Tooltip", () => {
			NoitaTooltip.Draw(Main.spriteBatch);
			return true;
		}, InterfaceScaleType.UI));
	}

	public override void Unload()
	{
		ToggleKeybind = null;
		_prevOpenLayout = null;
		_prevClosedLayout = null;
		_openDragging = false;
		_closedDragging = false;
		_lastAltRmbMs = 0;
		CombinedObstacles.Clear();
		ExternalUiObserver.Unload();
		UiStateStorage.Unload();
		NoitaGui.Unload();
	}

	public override void OnWorldUnload()
	{
		LastStorageSlots.Clear();
		_prevOpenLayout = null;
		_prevClosedLayout = null;
		_openDragging = false;
		_closedDragging = false;
		_lastAltRmbMs = 0;
	}

	private static bool Hidden => Main.gameMenu || Main.LocalPlayer.dead || Main.LocalPlayer.ghost || !NoitaRuntime.Available
		|| Main.hideUI || Main.ingameOptionsWindow || Main.inFancyUI || Main.mapFullscreen;

	/// <summary>Resources and progress for the locally held wand or bottle.</summary>
	private static void DrawHud(SpriteBatch batch, Player player)
	{
		var held = player.HeldItem?.ModItem;
		if (held is not NoitaWand && held is not NoitaThing { IsContainer: true, Info.PotionCapacity: > 0 }) return;

		const int iconSize = ResourceGauge.IconSize;
		Vector2 at = ResourceGauge.HeldItemOrigin(player);

		void Row(string icon, string fill, float fraction, long warning = 0, float secondaryFraction = 0f, Color? secondaryTint = null)
		{
			ResourceGauge.Draw(batch, at + new Vector2(0, (iconSize - ResourceGauge.Height) * .5f), icon, fill, fraction, warning,
				secondaryFraction, secondaryTint);
			at.Y += iconSize;
		}
		void Timer(long frame, long start, long end, string icon, string fill, long warning)
		{
			if (WandPlayer.TimerRunning(frame, start, end))
				Row(icon, fill, (float)(frame - start) / (end - start), warning);
		}

		ResourceGauge.Begin(batch);
		try {
			if (held is NoitaThing bottle) {
				float amount = bottle.Contents.Values.Sum();
				Row(WandUiFiles.HudPotionIcon, WandUiFiles.HudMana, amount / bottle.Info.PotionCapacity);
				return;
			}
			var wand = (NoitaWand)held;
			long frame = NoitaWand.Frame;
			WandState state = wand.DisplayState(ref frame);
			var feedback = player.GetModPlayer<WandPlayer>();
			float wandMana = state == wand.State && Main.netMode == NetmodeID.MultiplayerClient ? wand.ProjectedMana(frame).Mana : state.Mana;
			var (totalFill, backupFill, showMana) = WandManaPool.HudBarFill(wandMana, state.Stats.ManaMax, player.statMana, player.statManaMax2);
			if (showMana)
				Row(WandUiFiles.HudManaIcon, WandUiFiles.HudMana, totalFill, state.ManaFlashEndFrame - frame,
					backupFill, ResourceGauge.BackupManaTint);
			if (feedback.ShowCastDelay(wand, state, frame))
				Timer(frame, state.CastDelayStartFrame, state.CastDelayEndFrame, WandUiFiles.HudDelayIcon, WandUiFiles.HudMana,
					feedback.DelayWarning);
			Timer(frame, state.ReloadStartFrame, state.ReloadEndFrame, WandUiFiles.HudReloadIcon, WandUiFiles.HudReload,
				feedback.ReloadWarning);
		}
		finally {
			ResourceGauge.End(batch);
		}
	}

	private static void UpdateStorageSlots(Player p)
	{
		var spells = new List<int>();
		var free = new List<int>();
		for (int i = 0; i < 50; i++) {
			Item item = p.inventory[i];
			if (item.ModItem is SpellItem) spells.Add(i);
			else if (item.IsAir && (i >= 10 || LastStorageSlots.Contains(i))) free.Add(i);
		}
		WandUiLayout.UpdateStorageSlots(LastStorageSlots, spells, free);
	}

	private static readonly List<NoitaWand> DrawWands = new(10);
	private static readonly List<int> DrawCapacities = new(10);
	private static readonly List<bool> DrawAlwaysCasts = new(10);
	private static readonly List<List<WandStatText.Row>> DrawStatRows = new(10);
	private static readonly int[] DrawLabelWidths = new int[8], DrawValueWidths = new int[8];

	private static void Draw(SpriteBatch sb, Player p)
	{
		var wands = DrawWands;
		wands.Clear();
		LastWandSlots.Clear();
		for (int i = 0; i < 10; i++)
			if (p.inventory[i].ModItem is NoitaWand w) {
				wands.Add(w);
				LastWandSlots.Add(i);
			}
		if (wands.Count == 0) {
			_prevOpenLayout = null;
			_prevClosedLayout = null;
			return;
		}
		bool open = Main.playerInventory;
		var mouse = new Point(Main.mouseX, Main.mouseY);

		if (open) {
			if (_closedDragging) {
				_closedDragging = false;
				UiStateStorage.Save();
			}
			_prevClosedLayout = null;
			UpdateStorageSlots(p);
		}
		else {
			if (_openDragging) {
				_openDragging = false;
				UiStateStorage.Save();
			}
			_prevOpenLayout = null;

			bool holdingWand = p.HeldItem?.ModItem is NoitaWand;
			bool effectiveVisible = NoitaWorldConfig.ClosedQuickBarMode switch {
				QuickBarVisibilityMode.Hidden => false,
				QuickBarVisibilityMode.Auto => !UiStateStorage.WandClosed.Collapsed,
				QuickBarVisibilityMode.HeldOnly => holdingWand && !UiStateStorage.WandClosed.Collapsed,
				_ => true,
			};
			if (!effectiveVisible) {
				_closedDragging = false;
				_prevClosedLayout = null;
				return;
			}
		}

		if (p.HeldItem?.ModItem is NoitaWand)
			_lastHeld = p.selectedItem;
		if (!open || _chatScreen != (Main.screenWidth, Main.screenHeight))
			_chatKept = null;
		_chatScreen = (Main.screenWidth, Main.screenHeight);
		if (open && ChatLines() is { } chat)
			_chatKept = _chatKept is { } kept ? Union(kept, chat) : chat;

		bool pouchContainsMouse = PerkPouchUI.ContainsMouse();
		if (open)
			HandleOpenInteraction(p, mouse, pouchContainsMouse);
		else
			HandleClosedInteraction(p, mouse, pouchContainsMouse);

		bool hidePanels = Main.InReforgeMenu || Main.hairWindow || Main.clothesWindow || WandCraftInput.PreviewOpen || Main.recBigList || (Main.CreativeMenu.Enabled && !Main.CreativeMenu.Blocked);
		WandPanelMode panelMode = open ? UiStateStorage.WandOpen.PanelMode : WandPanelMode.All;
		bool needStats = open && !hidePanels && panelMode != WandPanelMode.Collapsed;
		var rows = DrawStatRows;
		rows.Clear();
		if (needStats) {
			int backupManaMax = Math.Max(0, p.statManaMax2);
			for (int i = 0; i < wands.Count; i++)
				rows.Add(WandStatText.Rows(wands[i].State.Stats, NoitaRuntime.T, backupManaMax));
		}
		string wandsTitle = open ? NoitaRuntime.T("$hud_title_wands") : "";
		string storageTitle = open ? NoitaRuntime.T("$hud_title_actionstorage") : "";
		string noRoom = open ? Language.GetTextValue(ModIdentity.LocalizationPrefix + "WandCardsNoRoom") : "";
		var capacities = DrawCapacities;
		var alwaysCasts = DrawAlwaysCasts;
		capacities.Clear();
		alwaysCasts.Clear();
		bool anyAlwaysCast = false;
		int maxAlwaysCasts = 0;
		for (int i = 0; i < wands.Count; i++) {
			var state = wands[i].State;
			capacities.Add(state.Slots.Length);
			int ac = state.Stats.AlwaysCasts.Count;
			bool hasAc = ac > 0;
			alwaysCasts.Add(hasAc);
			if (hasAc) {
				anyAlwaysCast = true;
				if (ac > maxAlwaysCasts) maxAlwaysCasts = ac;
			}
		}

		(int X, int Y)? customAnchor = null;
		if (open && UiStateStorage.WandOpen.HasAnchor)
			customAnchor = NoitaGui.FromNormalizedAnchor(UiStateStorage.WandOpen.AnchorX, UiStateStorage.WandOpen.AnchorY, Main.screenWidth, Main.screenHeight);
		else if (!open && UiStateStorage.WandClosed.HasAnchor)
			customAnchor = NoitaGui.FromNormalizedAnchor(UiStateStorage.WandClosed.AnchorX, UiStateStorage.WandClosed.AnchorY, Main.screenWidth, Main.screenHeight);

		ExternalUiObserver.Observation external = ExternalUiObserver.Observe();
		IReadOnlyList<UiRect> extraObstacles = external.Obstacles;
		if (PerkPouchUI.IsOpen && PerkPouchUI.CurrentBounds is { } pouchBounds) {
			CombinedObstacles.Clear();
			if (external.Obstacles != null) {
				for (int i = 0; i < external.Obstacles.Count; i++)
					CombinedObstacles.Add(external.Obstacles[i]);
			}
			CombinedObstacles.Add(pouchBounds);
			extraObstacles = CombinedObstacles;
		}

		int[] labelW = DrawLabelWidths, valueW = DrawValueWidths;
		Array.Clear(labelW);
		Array.Clear(valueW);
		var (fontSize, pixelScale) = NoitaGui.WandTextSizes[0];
		WandUiLayoutResult layout = Layout(fontSize, pixelScale);
		if (needStats) {
			for (int i = 1; i < NoitaGui.WandTextSizes.Length && layout.Panels.Count < wands.Count; i++) {
				var (smaller, pixels) = NoitaGui.WandTextSizes[i];
				var candidate = Layout(smaller, pixels);
				if (candidate.Panels.Count > layout.Panels.Count ||
					candidate.Panels.Count == layout.Panels.Count && candidate.QuickBoxes.Count > layout.QuickBoxes.Count)
					(layout, fontSize, pixelScale) = (candidate, smaller, pixels);
			}
		}
		LastLayout = layout;
		if (open)
			_prevOpenLayout = layout;
		else
			_prevClosedLayout = layout;

		NoitaGui.Begin(sb, fontSize, pixelScale);
		try {
			if (open && layout.CollapsedBadgeRect is { } badge) {
				NoitaGui.NinePiece(sb, WandUiFiles.Frame, badge);
				NoitaGui.Text(sb, wandsTitle, layout.WandsTitle.X, layout.WandsTitle.Y, NoitaGui.Label);
				bool btnHover = !pouchContainsMouse && layout.CollapseButtonRect is { } cbtn && cbtn.Contains(mouse.X, mouse.Y);
				if (layout.CollapseButtonRect is { } cb)
					NoitaGui.DrawHeaderButton(sb, cb, NoitaGui.WindowButtonGlyph.ExpandPlus, btnHover);
				if (!pouchContainsMouse && badge.Contains(mouse.X, mouse.Y)) {
					p.mouseInterface = true;
					NoitaTooltip.ShowStatus(Language.GetTextValue(ModIdentity.LocalizationPrefix + "WandEditor.ModeCollapsed"));
				}
				return;
			}
			if (open && layout.QuickBoxes.Count > 0) {
				NoitaGui.Text(sb, wandsTitle, layout.WandsTitle.X, layout.WandsTitle.Y, NoitaGui.Label);
				if (layout.CollapseButtonRect is { } cbtn) {
					bool btnHover = !pouchContainsMouse && cbtn.Contains(mouse.X, mouse.Y);
					var glyph = layout.PanelMode == WandPanelMode.HeldOnly
						? NoitaGui.WindowButtonGlyph.SingleBox
						: NoitaGui.WindowButtonGlyph.CollapseMinus;
					NoitaGui.DrawHeaderButton(sb, cbtn, glyph, btnHover);
					if (btnHover) {
						p.mouseInterface = true;
						NoitaTooltip.ShowStatus(Language.GetTextValue(ModIdentity.LocalizationPrefix + "WandEditor.ToggleHint"));
					}
				}
				if (!pouchContainsMouse && layout.HeaderRect is { } hdr && hdr.Contains(mouse.X, mouse.Y))
					p.mouseInterface = true;
				if (layout.Storage != null)
					NoitaGui.Text(sb, storageTitle, layout.SpellsTitle.X, layout.SpellsTitle.Y, NoitaGui.Label);
			}
			DrawQuickBar(sb, p, layout, wands, open, mouse, pouchContainsMouse);
			if (open && layout.Storage is { } storage) {
				NoitaGui.BarPanel(sb, storage);
				if (!pouchContainsMouse && storage.Contains(mouse.X, mouse.Y))
					p.mouseInterface = true;
				for (int j = 0; j < layout.StorageBoxes.Count; j++)
					DrawStorageBox(sb, p, layout.StorageBoxes[j], LastStorageSlots[j], mouse, pouchContainsMouse);
			}
			foreach (WandPanelLayout panel in layout.Panels)
				DrawPanel(sb, p, panel, wands[panel.Wand], LastWandSlots[panel.Wand] == p.selectedItem, rows[panel.Wand], mouse, TextLine(pixelScale), pouchContainsMouse);
			if (layout.Note is { } note) {
				List<string> lines = NoitaGui.Wrap(noRoom, note.W);
				for (int i = 0; i < lines.Count; i++)
					NoitaGui.Text(sb, lines[i], note.X, note.Y + i * TextLine(pixelScale), NoitaGui.Label);
			}
		}
		finally {
			NoitaGui.End(sb);
		}

		WandUiLayoutResult Layout(float size, int pixels)
		{
			int TextWidth(string text) => NoitaGui.TextWidth(text, size, pixels);
			if (needStats)
				for (int k = 0; k < 8; k++) {
					labelW[k] = TextWidth(rows[0][k].Label);
					int maxV = 0;
					for (int r = 0; r < rows.Count; r++) {
						int w = TextWidth(rows[r][k].Value);
						if (w > maxV) maxV = w;
					}
					valueW[k] = maxV;
				}
			return WandUiLayout.Compute(new WandUiInput {
				ScreenW = Main.screenWidth,
				ScreenH = Main.screenHeight,
				InventoryOpen = open,
				TextLine = TextLine(pixels),
				WandsTitleWidth = open ? TextWidth(wandsTitle) : 0,
				StorageTitleWidth = open ? TextWidth(storageTitle) : 0,
				Capacities = capacities,
				AlwaysCasts = alwaysCasts,
				AlwaysCastsWidth = needStats && anyAlwaysCast
					? WandUiLayout.Icon + TextWidth(NoitaRuntime.T("$inventory_alwayscasts")) + 2 * WandUiLayout.Gap +
						maxAlwaysCasts * (WandUiLayout.Line + Px) - Px
					: 0,
				StorageBoxes = LastStorageSlots.Count,
				LabelWidths = labelW,
				ValueWidths = valueW,
				HidePanels = hidePanels,
				Held = LastWandSlots.IndexOf(_lastHeld),
				ChestOpen = p.chest != -1 || Main.npcShop > 0,
				Chat = _chatKept,
				NoteLines = open ? w => PixelFont.Wrap(noRoom, w, TextWidth).Count : null,
				CustomAnchor = customAnchor,
				ExtraObstacles = extraObstacles,
				ExternalModalOpen = external.ModalOpen,
				PanelMode = panelMode,
			});
		}
	}

	private static void HandleOpenInteraction(Player p, Point mouse, bool blockMouse)
	{
		if (_openDragging) {
			if (Main.mouseLeft) {
				p.mouseInterface = true;
				var (ax, ay) = NoitaGui.ToNormalizedAnchor(mouse.X - _openDragOffset.X, mouse.Y - _openDragOffset.Y, Main.screenWidth, Main.screenHeight);
				UiStateStorage.UpdateWandOpenAnchorTransient(ax, ay);
			}
			else {
				_openDragging = false;
				UiStateStorage.Save();
			}
			return;
		}
		if (blockMouse || _prevOpenLayout is not { } prev)
			return;
		if (prev.CollapseButtonRect is { } btn && btn.Contains(mouse.X, mouse.Y)) {
			p.mouseInterface = true;
			if (Main.mouseLeft && Main.mouseLeftRelease) {
				Main.mouseLeftRelease = false;
				HandleToggleTrigger();
			}
			return;
		}
		if ((prev.CollapsedBadgeRect ?? prev.HeaderRect) is { } handle && handle.Contains(mouse.X, mouse.Y)) {
			p.mouseInterface = true;
			if (Main.mouseLeft && Main.mouseLeftRelease) {
				Main.mouseLeftRelease = false;
				_openDragging = true;
				Point origin = prev.CollapsedBadgeRect is { } badge
					? new Point(badge.X, badge.Y)
					: prev.QuickBoxes.Count > 0 ? new Point(prev.QuickBar.X, prev.QuickBar.Y) : new Point(handle.X, handle.Y);
				_openDragOffset = new Point(mouse.X - origin.X, mouse.Y - origin.Y);
			}
			else if (Main.mouseRight && Main.mouseRightRelease) {
				Main.mouseRightRelease = false;
				UiStateStorage.ResetWandOpenAnchor();
			}
		}
	}

	private static void HandleClosedInteraction(Player p, Point mouse, bool blockMouse)
	{
		if (_closedDragging) {
			if (Main.mouseRight) {
				p.mouseInterface = true;
				Main.mouseRightRelease = false;
				if (Math.Abs(mouse.X - _closedDragStartMouse.X) > 4 || Math.Abs(mouse.Y - _closedDragStartMouse.Y) > 4)
					_lastAltRmbMs = 0;
				var (ax, ay) = NoitaGui.ToNormalizedAnchor(mouse.X - _closedDragOffset.X, mouse.Y - _closedDragOffset.Y, Main.screenWidth, Main.screenHeight);
				UiStateStorage.UpdateWandClosedAnchorTransient(ax, ay);
			}
			else {
				_closedDragging = false;
				UiStateStorage.Save();
			}
			return;
		}
		if (blockMouse || _prevClosedLayout is not { QuickBoxes.Count: > 0 } prev)
			return;
		bool altDown = Main.keyState.IsKeyDown(Keys.LeftAlt) || Main.keyState.IsKeyDown(Keys.RightAlt);
		if (altDown && Main.mouseRight && Main.mouseRightRelease && prev.QuickBar.Contains(mouse.X, mouse.Y)) {
			Main.mouseRightRelease = false;
			p.mouseInterface = true;
			long now = Environment.TickCount64;
			if (_lastAltRmbMs > 0 && now - _lastAltRmbMs <= DoubleAltRmbMs) {
				_lastAltRmbMs = 0;
				UiStateStorage.ResetWandClosedAnchor();
			}
			else {
				_lastAltRmbMs = now;
				_closedDragging = true;
				_closedDragStartMouse = mouse;
				_closedDragOffset = new Point(mouse.X - prev.QuickBar.X, mouse.Y - prev.QuickBar.Y);
			}
		}
	}

	private static int TextLine(int pixelScale) => WandUiLayout.Line * pixelScale / Px;

	private static readonly FieldInfo ChatMessages = typeof(RemadeChatMonitor).GetField("_messages", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly FieldInfo ChatStart = typeof(RemadeChatMonitor).GetField("_startChatLine", BindingFlags.NonPublic | BindingFlags.Instance);
	private static readonly FieldInfo ChatShown = typeof(RemadeChatMonitor).GetField("_showCount", BindingFlags.NonPublic | BindingFlags.Instance);
	private static bool _chatNoted;

	/// <summary>
	/// The chat lines Terraria draws this frame, as RemadeChatMonitor.DrawChat lays them out: from x 88, the newest at
	/// screen height − 58 and each older one 21 px higher, up to its shown count; all of them while the chat is open,
	/// otherwise those still in their 10 seconds. Another chat monitor (a mod's) is taken as ten full-width lines while
	/// the chat is open.
	/// </summary>
	private static UiRect? ChatLines()
	{
		int bottom = Main.screenHeight - 30;
		if (Main.chatMonitor is not RemadeChatMonitor chat || ChatMessages?.GetValue(chat) is not List<ChatMessageContainer> messages
			|| ChatStart?.GetValue(chat) is not int skip || ChatShown?.GetValue(chat) is not int show) {
			if (!_chatNoted) {
				_chatNoted = true;
				NoitaWorldMod.Instance?.Logger.Warn($"WandEditor [chat]: chat monitor {Main.chatMonitor?.GetType().FullName} is not Terraria's; the wand cards keep clear of ten full-width lines while the chat is open.");
			}
			return Main.drawingPlayerChat ? new UiRect(86, bottom - 10 * 21 - 7, Main.screenWidth - 320, 10 * 21 + 7) : null;
		}
		int m = 0, line = 0;
		while (skip > 0 && m < messages.Count) {
			int n = Math.Min(skip, messages[m].LineCount);
			skip -= n;
			line += n;
			if (line == messages[m].LineCount) {
				line = 0;
				m++;
			}
		}
		int lines = 0;
		float width = 0;
		while (lines < show && m < messages.Count) {
			ChatMessageContainer c = messages[m];
			if (!c.Prepared || !(Main.drawingPlayerChat || c.CanBeShownWhenChatIsClosed))
				break;
			width = Math.Max(width, ChatManager.GetStringSize(FontAssets.MouseText.Value, c.GetSnippetWithInversedIndex(line), Vector2.One).X);
			lines++;
			if (++line >= c.LineCount) {
				line = 0;
				m++;
			}
		}
		if (lines == 0)
			return null;
		int top = bottom - 28 - (lines - 1) * 21;
		return new UiRect(86, top, (int)Math.Ceiling(width) + 4, bottom - top);
	}

	private static UiRect Union(UiRect a, UiRect b)
	{
		int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
		return new UiRect(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
	}

	private static bool Clicked(UiRect r, Point mouse)
	{
		if (!r.Contains(mouse.X, mouse.Y) || !(Main.mouseLeft && Main.mouseLeftRelease))
			return false;
		Main.mouseLeftRelease = false;
		return true;
	}

	/// <summary>
	/// A wand sprite centered on a box at Noita's interface scale. <paramref name="overflow"/>: as in Noita's quick bar, a
	/// long wand reaches past its box; otherwise it is drawn at 1 px per pixel, or smaller, when the scale does not fit.
	/// </summary>
	private static void WandIcon(SpriteBatch sb, NoitaWand w, UiRect r, bool overflow = false)
	{
		WandLook look = WandLook.For(w);
		if (!look.Ready)
			return;
		Vector2 size = look.Size;
		float scale = overflow || size.X * Px <= r.W && size.Y * Px <= r.H ? Px : size.X <= r.W && size.Y <= r.H ? 1 : Math.Min(r.W / size.X, r.H / size.Y);
		var at = new Vector2((int)(r.X + (r.W - size.X * scale) / 2), (int)(r.Y + (r.H - size.Y * scale) / 2));
		look.DrawSprite(sb, at, Color.White, 0f, Vector2.Zero, scale);
	}

	private static void DrawQuickBar(SpriteBatch sb, Player p, WandUiLayoutResult layout, List<NoitaWand> wands, bool open, Point mouse, bool blockMouse)
	{
		// a screen with room for nothing (a window still being sized as a client joins) has no quick bar
		if (layout.QuickBoxes.Count == 0)
			return;
		NoitaGui.BarPanel(sb, layout.QuickBar);
		if (open && !blockMouse && layout.QuickBar.Contains(mouse.X, mouse.Y))
			p.mouseInterface = true;
		for (int i = 0; i < layout.QuickBoxes.Count; i++) {
			UiRect box = layout.QuickBoxes[i];
			bool held = LastWandSlots[i] == p.selectedItem, hover = open && !blockMouse && box.Contains(mouse.X, mouse.Y);
			if (held || hover)
				NoitaGui.BoxSprite(sb, held ? WandUiFiles.QuickBoxSelected : WandUiFiles.QuickBoxHovered, box);
			NoitaGui.BoxSprite(sb, WandUiFiles.QuickBox, box);
			WandIcon(sb, wands[i], box, overflow: true);
			if (!hover)
				continue;
			NoitaTooltip.ShowWand(wands[i]);
			// as Noita's number keys: clicking a wand takes it in hand
			if (Main.mouseItem.IsAir && Clicked(box, mouse))
				p.selectedItem = LastWandSlots[i];
		}
	}

	private static Asset<Texture2D> Card(ActionInfo a) => NoitaRuntime.Texture("card:" + a.Id, () => SpellItem.CardImage(a));

	/// <summary>A spell card in a box, with Noita's uses-left count in the corner (and Terraria's stack size, if any).</summary>
	private static void DrawCard(SpriteBatch sb, ActionInfo a, int uses, int stack, UiRect r)
	{
		if (Card(a) is { IsLoaded: true } card)
			sb.Draw(card.Value, new Rectangle(r.X, r.Y, r.W, r.H), Color.White);
		if (uses >= 0)
			NoitaGui.TextAt(sb, uses.ToString(), r.X + Px, r.Y, NoitaGui.Value, NoitaGui.CompactFontSize, Px);
		if (stack > 1) {
			string s = stack.ToString();
			int width = NoitaGui.TextWidth(s, NoitaGui.CompactFontSize, Px);
			NoitaGui.TextAt(sb, s, r.Right - Px - width, r.Bottom - WandUiLayout.Line, NoitaGui.Value, NoitaGui.CompactFontSize, Px);
		}
	}

	private static void DrawStorageBox(SpriteBatch sb, Player p, UiRect box, int slot, Point mouse, bool blockMouse)
	{
		bool hover = !blockMouse && box.Contains(mouse.X, mouse.Y);
		if (hover) {
			p.mouseInterface = true;
			// Process Terraria's own spell-card click before drawing the slot next to the updated cursor.
			if (!ItemSlot.ShiftInUse && !ItemSlot.ControlInUse && (Main.mouseItem.IsAir || Main.mouseItem.ModItem is SpellItem)) {
				bool click = Main.mouseLeft && Main.mouseLeftRelease;
				ItemSlot.LeftClick(p.inventory, ItemSlot.Context.InventoryItem, slot);
				ItemSlot.RightClick(p.inventory, ItemSlot.Context.InventoryItem, slot);
				if (click) {
					Main.mouseLeftRelease = false;
					Recipe.FindRecipes(canDelayCheck: true);
				}
			}
		}
		Item item = p.inventory[slot];
		NoitaGui.BoxSprite(sb, hover && item.IsAir ? WandUiFiles.FullBoxHighlight : WandUiFiles.FullBox, box);
		var spell = item.ModItem as SpellItem;
		int uses = spell == null ? -1 : p.GetModPlayer<LitePerkPlayer>().DisplayedSpellUses(spell.Action, spell.UsesRemaining);
		if (spell != null)
			DrawCard(sb, spell.Action, uses, item.stack, box);
		if (hover && spell != null) {
			NoitaGui.Highlight(sb, box);
			NoitaTooltip.ShowSpell(spell.Action, uses, item.stack);
		}
	}

	private static void DrawPanel(SpriteBatch sb, Player p, WandPanelLayout panel, NoitaWand w, bool held, List<WandStatText.Row> rows, Point mouse, int line, bool blockMouse)
	{
		NoitaGui.NinePiece(sb, held ? WandUiFiles.FrameSelected : WandUiFiles.Frame, panel.Frame);
		if (!blockMouse && panel.Frame.Contains(mouse.X, mouse.Y))
			p.mouseInterface = true;
		WandIcon(sb, w, panel.Sprite);
		if (!blockMouse && panel.Sprite.Contains(mouse.X, mouse.Y))
			NoitaTooltip.ShowWand(w);
		int iconInset = (line - WandUiLayout.Line) / 2 + Px;
		foreach (var (k, iconX, labelX, valueX, y) in panel.Stats) {
			NoitaGui.Sprite(sb, rows[k].Icon, iconX, y + iconInset);
			NoitaGui.Text(sb, rows[k].Label, labelX, y, NoitaGui.Label);
			NoitaGui.Text(sb, rows[k].Value, valueX, y, NoitaGui.Value);
		}
		if (panel.AlwaysCasts is { } ac) {
			NoitaGui.Sprite(sb, WandUiFiles.AlwaysCastsIcon, ac.X, ac.Y + iconInset);
			string label = NoitaRuntime.T("$inventory_alwayscasts");
			NoitaGui.Text(sb, label, ac.X + WandUiLayout.Icon, ac.Y, NoitaGui.Label);
			int x = ac.X + WandUiLayout.Icon + NoitaGui.TextWidth(label) + 2 * WandUiLayout.Gap;
			foreach (string id in w.State.Stats.AlwaysCasts) {
				if (NoitaRuntime.Catalog?[id] is not { } a)
					continue;
				var r = new UiRect(x, ac.Y + iconInset - Px, WandUiLayout.Line, WandUiLayout.Line);
				if (NoitaGui.Tex(SpellItem.IconPath(a)) is { } icon)
					sb.Draw(icon, new Rectangle(r.X, r.Y, r.W, r.H), Color.White);
				if (!blockMouse && r.Contains(mouse.X, mouse.Y))
					NoitaTooltip.ShowSpell(a, -1);
				x += r.W + Px;
			}
		}
		long frame = NoitaWand.Frame;
		WandState shown = w.DisplayState(ref frame);
		for (int k = 0; k < panel.Slots.Count && k < shown.Slots.Length; k++)
			DrawSlot(sb, p, w, k, shown.Slots[k], panel.Slots[k], mouse, blockMouse);
	}

	private static void DrawSlot(SpriteBatch sb, Player p, NoitaWand w, int k, WandSlot slot, UiRect r, Point mouse, bool blockMouse)
	{
		bool hover = !blockMouse && r.Contains(mouse.X, mouse.Y);
		NoitaGui.BoxSprite(sb, hover && slot == null ? WandUiFiles.FullBoxHighlight : WandUiFiles.FullBox, r);
		ActionInfo action = slot == null ? null : NoitaRuntime.Catalog?[slot.ActionId];
		int uses = slot == null ? -1 : p.GetModPlayer<LitePerkPlayer>().DisplayedSpellUses(action, slot.UsesRemaining);
		if (action != null)
			DrawCard(sb, action, uses, slot.Count, r);
		if (!hover)
			return;
		p.mouseInterface = true;
		if (action != null) {
			NoitaGui.Highlight(sb, r);
			NoitaTooltip.ShowSpell(action, uses, slot.Count);
		}
		if (Clicked(r, mouse))
			Click(p, w, k);
		else if (Main.mouseRight && Main.mouseRightRelease && RightClick(p, w, k))
			Main.mouseRightRelease = false;
	}

	/// <summary>
	/// Left-click or explicitly return the mounted stack to the inventory.
	/// </summary>
	public static void Click(Player p, NoitaWand w, int k, bool toInventory = false)
	{
		WandSlot slot = w.State.Slots[k];
		bool take = (toInventory || ItemSlot.ShiftInUse) && slot != null;
		Move(p, w, k, take ? SpellMoveKind.ToInventory : SpellMoveKind.Cursor);
	}

	internal static bool RightClick(Player p, NoitaWand w, int k)
	{
		bool emptySlot = w.State.Slots[k] == null;
		if (emptySlot ? Main.mouseItem.ModItem is not SpellItem : !Main.mouseItem.IsAir)
			return false;
		Move(p, w, k, emptySlot ? SpellMoveKind.PlaceOne : SpellMoveKind.ToInventory);
		return true;
	}

	private static void Move(Player p, NoitaWand w, int k, SpellMoveKind kind)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient)
			Multiplayer.NetworkSpellMoves.Request(p, w, k, kind);
		else
			Multiplayer.NetworkSpellMoves.MoveLocal(p, w, k, kind);
	}
}
