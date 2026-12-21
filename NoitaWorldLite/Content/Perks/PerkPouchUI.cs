using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.UI;
using NoitaWorld.Core.Perks;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.Perks;

/// <summary>
/// Draggable 8-slot Holy Mountain Perk Pouch UI built on <see cref="NoitaWindow"/> (<c>windowId: "PerkPouch"</c>),
/// supporting direct mouse insert/take/swap, RMB/Shift+LMB withdrawal, per-slot suspend toggle, and over-cap greyed visuals.
/// </summary>
public sealed class PerkPouchUI : ModSystem
{
	private static readonly NoitaWindow Window = new("PerkPouch");

	internal static bool IsOpen => PerkPouchSystem.OpenPouchId != Guid.Empty;
	internal static UiRect? CurrentBounds { get; private set; }
	internal static UiRect? LastWindowBounds { get; private set; }
	internal static UiRect[] LastSlotRects { get; } = new UiRect[PerkPouchRules.MaxSlots];
	internal static UiRect[] LastToggleRects { get; } = new UiRect[PerkPouchRules.MaxSlots];

	private static Point UiMousePosition()
	{
		float scale = Main.UIScale > 0f ? Main.UIScale : 1f;
		if (PlayerInput.MouseX != 0 || PlayerInput.MouseY != 0)
			return new Point((int)(PlayerInput.MouseX / scale), (int)(PlayerInput.MouseY / scale));
		if (PlayerInput.MouseInfo.X != 0 || PlayerInput.MouseInfo.Y != 0)
			return new Point((int)(PlayerInput.MouseInfo.X / scale), (int)(PlayerInput.MouseInfo.Y / scale));
		return new Point(Main.mouseX, Main.mouseY);
	}

	internal static bool ContainsMouse()
	{
		if (!IsOpen || CurrentBounds is not { } b)
			return false;
		Point uiMouse = UiMousePosition();
		return b.Contains(uiMouse.X, uiMouse.Y);
	}

	internal static void ResetDrag() => Window.ResetDrag();

	internal static void ResetState()
	{
		Window.ResetDrag();
		CurrentBounds = null;
		LastWindowBounds = null;
		Array.Clear(LastSlotRects);
		Array.Clear(LastToggleRects);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int tooltipIdx = layers.FindIndex(l => l.Name == "Vanilla: Mouse Text");
		int insertAt = tooltipIdx >= 0 ? tooltipIdx : layers.Count;
		int wandIdx = layers.FindIndex(l => l.Name == "NoitaWorld: Wand Editor");
		if (wandIdx >= 0 && (tooltipIdx < 0 || wandIdx < tooltipIdx))
			insertAt = wandIdx + 1;
		layers.Insert(insertAt, new LegacyGameInterfaceLayer("NoitaWorld: Perk Pouch", () => {
			Array.Clear(LastSlotRects);
			Array.Clear(LastToggleRects);
			if (!Hidden && IsOpen) {
				Draw(Main.spriteBatch);
			}
			else {
				CurrentBounds = null;
				LastWindowBounds = null;
				Window.ResetDrag();
			}
			return true;
		}, InterfaceScaleType.UI));
	}

	private static bool Hidden => Main.dedServ || Main.gameMenu || !Main.playerInventory ||
		Main.LocalPlayer is not { active: true, dead: false, ghost: false } ||
		Main.hideUI || Main.ingameOptionsWindow || Main.inFancyUI || Main.mapFullscreen ||
		!NoitaRuntime.Available;

	private static void Draw(SpriteBatch sb)
	{
		PerkPouchSystem.ValidateOpenBinding();
		if (PerkPouchSystem.OpenPouchId == Guid.Empty) {
			CurrentBounds = null;
			LastWindowBounds = null;
			return;
		}
		Player player = Main.LocalPlayer;
		if (!PerkPouchSystem.TryLocateOwnedPouch(player, PerkPouchSystem.OpenPouchId, out _, out _, out PerkPouchItem pouch, includeCursor: false)) {
			PerkPouchSystem.Close();
			CurrentBounds = null;
			LastWindowBounds = null;
			return;
		}

		const int cols = 4;
		const int rows = 2;
		const int slotSize = WandUiLayout.Box;
		const int toggleGap = 4;
		const int toggleHeight = 16;
		const int cellGapX = 10;
		const int cellGapY = 10;
		const int pad = WandUiLayout.Pad;
		const int headerHeight = 26;
		const int subheaderHeight = 20;

		string title = Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.Title");
		int tier = Progression.Tier();
		int cap = PerkPouchRules.ActiveCapacity(tier);
		int activeCount = pouch.ActiveCount(tier);
		string capText = Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.CapacityLine", activeCount, cap, PerkPouchRules.MaxSlots);

		int gridW = cols * slotSize + (cols - 1) * cellGapX;
		int gridH = rows * (slotSize + toggleGap + toggleHeight) + (rows - 1) * cellGapY;
		int titleW = NoitaGui.TextWidth(title, NoitaGui.CompactFontSize, NoitaGui.Px);
		int capW = NoitaGui.TextWidth(capText, NoitaGui.CompactFontSize, NoitaGui.Px);
		int width = Math.Max(pad * 2 + gridW, Math.Max(titleW + 52, capW + pad * 2));
		int height = headerHeight + subheaderHeight + pad / 2 + gridH + pad;
		int defaultX = Math.Clamp(Main.screenWidth - width - 340, pad, Math.Max(pad, Main.screenWidth - width - pad));
		int defaultY = 140;

		NoitaWindow.Layout layout = Window.UpdateAndLayout(width, height, defaultX, defaultY, headerHeight: headerHeight);
		CurrentBounds = layout.Bounds;
		LastWindowBounds = layout.Bounds;
		if (layout.ActionClicked) {
			PerkPouchSystem.Close();
			CurrentBounds = null;
			LastWindowBounds = null;
			return;
		}

		var mouse = new Point(Main.mouseX, Main.mouseY);
		if (layout.ActionHovered)
			NoitaTooltip.ShowStatus(Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.CloseHint"));
		else if (layout.Header.Contains(mouse.X, mouse.Y))
			NoitaTooltip.ShowStatus(title, Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.HeaderDragHint"));

		NoitaGui.Begin(sb);
		try {
			Window.DrawChrome(sb, layout, title);
			NoitaGui.Text(sb, capText, layout.Bounds.X + pad, layout.Header.Bottom + 2, NoitaGui.Label);

			int gridX = layout.Bounds.X + (width - gridW) / 2;
			int gridY = layout.Header.Bottom + subheaderHeight;
			Texture2D pixel = TextureAssets.MagicPixel.Value;
			bool canInteract = !layout.Dragging && !NetworkPerkPouch.Busy;

			for (int i = 0; i < PerkPouchRules.MaxSlots; i++) {
				int col = i % cols;
				int row = i / cols;
				int cellX = gridX + col * (slotSize + cellGapX);
				int cellY = gridY + row * (slotSize + toggleGap + toggleHeight + cellGapY);
				var slotRect = new UiRect(cellX, cellY, slotSize, slotSize);
				var toggleRect = new UiRect(cellX, slotRect.Bottom + toggleGap, slotSize, toggleHeight);
				LastSlotRects[i] = slotRect;
				LastToggleRects[i] = toggleRect;

				PerkPouchSlot slot = pouch.Slots[i];
				bool overCap = PerkPouchRules.IsOverCapacity(i, tier);
				bool slotHovered = slotRect.Contains(mouse.X, mouse.Y);

				NoitaGui.BoxSprite(sb, slotHovered && slot.IsEmpty && !overCap ? WandUiFiles.FullBoxHighlight : WandUiFiles.FullBox, slotRect);

				if (overCap && pixel != null)
					sb.Draw(pixel, new Rectangle(slotRect.X + 2, slotRect.Y + 2, slotRect.W - 4, slotRect.H - 4), new Color(22, 22, 30, 145));

				if (!slot.IsEmpty) {
					DrawPerkIcon(sb, slot.PerkId, slotRect, overCap || slot.Suspended ? new Color(145, 145, 155, 185) : Color.White);
					if (slot.Suspended && !overCap && pixel != null) {
						sb.Draw(pixel, new Rectangle(slotRect.Right - 11, slotRect.Y + 4, 3, 9), new Color(230, 175, 110));
						sb.Draw(pixel, new Rectangle(slotRect.Right - 6, slotRect.Y + 4, 3, 9), new Color(230, 175, 110));
					}
					if (slotHovered)
						NoitaGui.Highlight(sb, slotRect);
				}

				if (slotHovered) {
					player.mouseInterface = true;
					ShowSlotTooltip(slot, overCap);
					if (canInteract) {
						if (Main.mouseLeft && Main.mouseLeftRelease) {
							Main.mouseLeftRelease = false;
							if (ItemSlot.ShiftInUse)
								PerkPouchSystem.TryWithdrawSlot(player, pouch, i);
							else
								PerkPouchSystem.TryCursorClickSlot(player, pouch, i);
						}
						else if (Main.mouseRight && Main.mouseRightRelease) {
							Main.mouseRightRelease = false;
							PerkPouchSystem.TryWithdrawSlot(player, pouch, i);
						}
					}
				}

				bool canToggle = !overCap && !slot.IsEmpty;
				bool toggleHovered = toggleRect.Contains(mouse.X, mouse.Y);
				Color tint = overCap
					? new Color(95, 95, 105, 160)
					: slot.IsEmpty
						? new Color(130, 130, 140, 160)
						: slot.Suspended
							? new Color(205, 145, 135, 235)
							: new Color(145, 215, 165, 235);
				NoitaGui.NinePiece(sb, toggleHovered && canToggle ? WandUiFiles.FrameSelected : WandUiFiles.Frame, toggleRect, tint);

				string toggleLabel = overCap
					? "--"
					: slot.IsEmpty
						? ""
						: Language.GetTextValue(slot.Suspended ? ModIdentity.LocalizationPrefix + "PerkPouch.ToggleOff" : ModIdentity.LocalizationPrefix + "PerkPouch.ToggleOn");
				if (!string.IsNullOrEmpty(toggleLabel)) {
					int lw = NoitaGui.TextWidth(toggleLabel, NoitaGui.CompactFontSize, NoitaGui.Px);
					int tx = toggleRect.X + Math.Max(2, (toggleRect.W - lw) / 2);
					int ty = toggleRect.Y + (toggleRect.H - WandUiLayout.Line) / 2;
					NoitaGui.Text(sb, toggleLabel, tx, ty, overCap ? Color.Gray : NoitaGui.Value);
				}

				if (toggleHovered && canToggle) {
					player.mouseInterface = true;
					NoitaTooltip.ShowStatus(
						Language.GetTextValue(slot.Suspended ? ModIdentity.LocalizationPrefix + "PerkPouch.ResumeTitle" : ModIdentity.LocalizationPrefix + "PerkPouch.SuspendTitle"),
						Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SuspendHint"));
					if (canInteract && Main.mouseLeft && Main.mouseLeftRelease) {
						Main.mouseLeftRelease = false;
						PerkPouchSystem.TryToggleSuspendSlot(player, pouch, i);
					}
				}
			}
		}
		finally {
			NoitaGui.End(sb);
		}
	}

	private static void DrawPerkIcon(SpriteBatch sb, string perkId, UiRect box, Color color)
	{
		if (!ModContent.TryFind(NoitaWorldMod.Instance.Name, "Perk_" + perkId, out ModItem modItem))
			return;
		Main.instance.LoadItem(modItem.Type);
		if (TextureAssets.Item[modItem.Type] is not { IsLoaded: true, Value: { } tex })
			return;
		int maxSize = box.W - 8;
		float scale = Math.Min((float)maxSize / tex.Width, (float)maxSize / tex.Height);
		int drawW = Math.Max(1, (int)MathF.Round(tex.Width * scale));
		int drawH = Math.Max(1, (int)MathF.Round(tex.Height * scale));
		var dest = new Rectangle(box.X + (box.W - drawW) / 2, box.Y + (box.H - drawH) / 2, drawW, drawH);
		sb.Draw(tex, dest, color);
	}

	private static void ShowSlotTooltip(PerkPouchSlot slot, bool overCap)
	{
		if (slot.IsEmpty) {
			NoitaTooltip.ShowStatus(
				Language.GetTextValue(overCap ? ModIdentity.LocalizationPrefix + "PerkPouch.OverCapSlotTitle" : ModIdentity.LocalizationPrefix + "PerkPouch.EmptySlotTitle"),
				Language.GetTextValue(overCap ? ModIdentity.LocalizationPrefix + "PerkPouch.OverCapSlotDesc" : ModIdentity.LocalizationPrefix + "PerkPouch.EmptySlotDesc"));
			return;
		}
		var def = LitePerks.Definition(slot.PerkId);
		string perkName = def != null ? NoitaRuntime.T(def.NameKey) : slot.PerkId;
		string perkDesc = def != null ? NoitaRuntime.T(def.DescriptionKey) : "";
		string prefixName = slot.Prefix > 0 && slot.Prefix < Lang.prefix.Length ? Lang.prefix[slot.Prefix].Value : "";
		string fullName = string.IsNullOrWhiteSpace(prefixName) ? perkName : $"{prefixName} {perkName}";
		string state = overCap
			? Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotOverCapDesc")
			: slot.Suspended
				? Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotSuspendedDesc")
				: Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkPouch.SlotActiveDesc");
		string desc = string.IsNullOrWhiteSpace(perkDesc) ? state : $"{state}\n{perkDesc}";
		NoitaTooltip.ShowStatus(fullName, desc);
	}
}
