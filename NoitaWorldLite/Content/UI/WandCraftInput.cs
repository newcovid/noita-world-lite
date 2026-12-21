
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.UI;

/// <summary>A crafting item on the pointer gives the native inventory's wand slot one contextual action.</summary>
public sealed partial class WandCraftInput : ModSystem
{
	private sealed record Stat(WandStatText.Row Before, WandStatText.Row After, Color Accent);
	private sealed record Preview(int Slot, int Source, Guid Token, Guid Wand, uint Revision, string Name, string Ingredient,
		Stat[] Stats, string AlwaysCast, SpellItem[] Returned, ulong Opened);
	private sealed record Confirmation(Preview Preview, Rectangle Button, ulong Started);

	private static readonly Dictionary<int, Rectangle> Slots = new();
	private static Preview _preview, _closing, _pending;
	private static Confirmation _confirmation;
	private static int _origin = -1, _completedSlot = -1;
	private static Guid _lifted;
	private static ulong _closedAt, _flightAt, _messageFrom, _messageUntil;
	private static string _message;
	private static bool _leftDown;
	private static Button _pressed;
	private enum Button { None, Cancel, Confirm }

	internal static bool PreviewOpen => _preview != null;
	internal static bool ConfirmPressed => _pressed == Button.Confirm;
	internal static bool SlotBounds(int slot, out Rectangle bounds) => Slots.TryGetValue(slot, out bounds);
	internal static Rectangle ConfirmBounds => _preview is { } preview ? Buttons(Panel(preview)).Confirm : Rectangle.Empty;
	internal static Rectangle CancelBounds => _preview is { } preview ? Buttons(Panel(preview)).Cancel : Rectangle.Empty;

	private static LitePerkItem Cursor => Main.mouseItem.ModItem is LitePerkItem { Route.Carrier: "wand-craft" } token ? token : null;
	private static bool InventoryVisible => !Main.gameMenu && Main.playerInventory && !Main.hideUI &&
		!Main.ingameOptionsWindow && !Main.inFancyUI && !Main.mapFullscreen && !Main.LocalPlayer.dead && !Main.LocalPlayer.ghost;
	private static bool IsBackpack(Item[] items, int context, int slot) => InventoryVisible &&
		context == ItemSlot.Context.InventoryItem && slot is >= 0 and < 50 && ReferenceEquals(items, Main.LocalPlayer.inventory);

	public override void Load()
	{
		if (Main.dedServ) return;
		On_ItemSlot.LeftClick_ItemArray_int_int += LeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int += RightClick;
		On_ItemSlot.Draw_SpriteBatch_ItemArray_int_int_Vector2_Color += DrawSlot;
	}

	public override void Unload()
	{
		if (Main.dedServ) return;
		On_ItemSlot.LeftClick_ItemArray_int_int -= LeftClick;
		On_ItemSlot.RightClick_ItemArray_int_int -= RightClick;
		On_ItemSlot.Draw_SpriteBatch_ItemArray_int_int_Vector2_Color -= DrawSlot;
		Clear();
	}

	internal static void Clear()
	{
		Slots.Clear();
		_preview = _closing = _pending = null;
		_confirmation = null;
		_origin = _completedSlot = -1;
		_lifted = Guid.Empty;
		_message = null;
		_leftDown = false;
		_pressed = Button.None;
		_returnedSlots = [];
		_confirmGlow = _cancelGlow = 0;
	}

	private static void LeftClick(On_ItemSlot.orig_LeftClick_ItemArray_int_int original, Item[] inventory, int context, int slot)
	{
		bool fromBackpack = IsBackpack(inventory, context, slot) && Main.mouseItem.IsAir &&
			inventory[slot].ModItem is LitePerkItem { Route.Carrier: "wand-craft" };
		original(inventory, context, slot);
		if (fromBackpack && Cursor is { } token) {
			_origin = slot;
			_lifted = token.Identity;
			_message = null;
		}
	}

	private static void RightClick(On_ItemSlot.orig_RightClick_ItemArray_int_int original, Item[] inventory, int context, int slot)
	{
		if (!IsBackpack(inventory, context, slot) || Main.blockMouse || !Main.mouseRight || !Main.mouseRightRelease ||
			Cursor is not { } token || inventory[slot].ModItem is not NoitaWand wand) {
			original(inventory, context, slot);
			return;
		}

		Main.mouseRightRelease = false;
		Player player = Main.LocalPlayer;
		player.mouseInterface = true;
		if (_pending != null || NetworkPerkActions.Busy || NetworkSpellMoves.Busy) return;
		int source = FindSource(player, token.Identity);
		if (Plan(player, source, slot, token, out bool alwaysCastFull) is not { } plan) {
			Close();
			if (alwaysCastFull)
				NetworkNotices.ShowLocal("$log_always_cast_failed", "$logdesc_always_cast_failed");
			else
				Report("Unavailable");
			return;
		}

		var result = (NoitaWand)plan[(byte)slot].ModItem;
		var before = WandStatText.Rows(wand.State.Stats, NoitaRuntime.T);
		var after = WandStatText.Rows(result.State.Stats, NoitaRuntime.T);
		var stats = Enumerable.Range(0, after.Count).Where(i => before[i].Value != after[i].Value)
			.Select(i => new Stat(before[i], after[i], i == 6 && wand.State.Stats.Capacity > result.State.Stats.Capacity ?
				new Color(229, 151, 111) : new Color(204, 225, 163))).ToArray();
		string alwaysCast = result.State.Stats.AlwaysCasts.Count > wand.State.Stats.AlwaysCasts.Count &&
			NoitaRuntime.Catalog[result.State.Stats.AlwaysCasts[^1]] is { } action ? NoitaRuntime.T(action.NameKey) : null;
		_preview = new(slot, source, token.Identity, wand.NetworkId, wand.NetworkRevision, wand.NoitaTitle, token.DisplayName.Value,
			stats, alwaysCast, plan.Where(item => item.Key != slot).Select(item => item.Value.ModItem).OfType<SpellItem>().ToArray(), Main.GameUpdateCount);
		_closing = null;
		_message = null;
		_pressed = Button.None;
		SoundEngine.PlaySound(SoundID.MenuOpen with { Volume = .45f });
	}

	private static int FindSource(Player player, Guid token) => token == _lifted && _origin >= 0 && player.inventory[_origin].IsAir
		? _origin : Array.FindIndex(player.inventory, 0, 50, item => item.IsAir);

	private static Dictionary<byte, Item> Plan(Player player, int source, int target, LitePerkItem token, out bool alwaysCastFull)
	{
		alwaysCastFull = false;
		if (source < 0 || token.Identity == Guid.Empty || token.Item.stack != 1 || Progression.Tier() < token.Route.Tier)
			return null;
		Dictionary<byte, Item> plan = new();
		return PerkWandCraft.TryPlan(player, (byte)source, (byte)target, token, plan, out alwaysCastFull) ? plan : null;
	}

	private static bool StillCurrent(Player player, Preview preview) =>
		Cursor?.Identity == preview.Token && player.inventory[preview.Slot].ModItem is NoitaWand wand &&
		wand.NetworkId == preview.Wand && wand.NetworkRevision == preview.Revision;

	private static void Apply(Player player, Preview preview)
	{
		if (NetworkPerkActions.Busy || NetworkSpellMoves.Busy) return;
		if (!StillCurrent(player, preview) || !player.inventory[preview.Source].IsAir || Cursor is not { } token ||
			Plan(player, preview.Source, preview.Slot, token, out _) == null) {
			Close();
			Report("Changed");
			return;
		}

		Item item = Main.mouseItem;
		Ledger.SetCursor(new Item());
		player.inventory[preview.Source] = item;
		if (!NetworkPerkActions.Begin(player, preview.Source, preview.Slot)) {
			player.inventory[preview.Source] = new Item();
			Ledger.SetCursor(item);
			Close();
			Report("Changed");
			return;
		}
		_confirmation = new(preview, Buttons(Panel(preview)).Confirm, Main.GameUpdateCount);
		_completedSlot = -1;
		_pending = preview;
		_preview = _closing = null;
	}

	private static void DrawSlot(On_ItemSlot.orig_Draw_SpriteBatch_ItemArray_int_int_Vector2_Color original,
		SpriteBatch batch, Item[] inventory, int context, int slot, Vector2 position, Color light)
	{
		original(batch, inventory, context, slot, position, light);
		if (!IsBackpack(inventory, context, slot)) return;
		int width = (int)(TextureAssets.InventoryBack.Value.Width * Main.inventoryScale);
		int height = (int)(TextureAssets.InventoryBack.Value.Height * Main.inventoryScale);
		Slots[slot] = new((int)position.X, (int)position.Y, width, height);
	}

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int inventory = layers.FindIndex(layer => layer.Name == "Vanilla: Inventory");
		if (inventory < 0) return;
		layers.Insert(inventory, new LegacyGameInterfaceLayer("NoitaWorld: Wand Craft Input", HandleButtons, InterfaceScaleType.UI));
		int mouse = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
		layers.Insert(mouse < 0 ? layers.Count : mouse,
			new LegacyGameInterfaceLayer("NoitaWorld: Wand Craft", Draw, InterfaceScaleType.UI));
	}

	private static bool HandleButtons()
	{
		Player player = Main.LocalPlayer;
		Finish(player);
		bool down = Main.mouseLeft;
		bool justPressed = down && !_leftDown && Main.mouseLeftRelease;
		bool released = !down && _leftDown;
		_leftDown = down;
		if (!InventoryVisible || _preview is not { } preview || !StillCurrent(player, preview)) {
			_preview = null;
			_pressed = Button.None;
			return true;
		}

		var panel = Panel(preview);
		Point pointer = new(Main.mouseX, Main.mouseY);
		var buttons = Buttons(panel);
		Button hovered = buttons.Confirm.Contains(pointer) ? Button.Confirm : buttons.Cancel.Contains(pointer) ? Button.Cancel : Button.None;
		if (panel.Contains(pointer)) player.mouseInterface = true;
		if (justPressed && panel.Contains(pointer)) {
			Main.mouseLeftRelease = false;
			_pressed = hovered;
			if (hovered != Button.None) SoundEngine.PlaySound(SoundID.MenuTick with { Volume = .55f });
		}
		if (released) {
			var button = _pressed;
			_pressed = Button.None;
			if (button == hovered && button == Button.Confirm) Apply(player, preview);
			if (button == hovered && button == Button.Cancel) {
				Close();
				SoundEngine.PlaySound(SoundID.MenuClose with { Volume = .42f });
			}
		}
		return true;
	}

	private static void Finish(Player player)
	{
		if (_pending is not { } pending || NetworkPerkActions.Busy) return;
		_pending = null;
		if (player.inventory[pending.Slot].ModItem is NoitaWand wand && wand.NetworkId == pending.Wand &&
			wand.NetworkRevision == Protocol.Next(pending.Revision)) {
			_completedSlot = pending.Slot;
			_returnedSlots = pending.Returned.Select(card => Array.FindIndex(player.inventory, 0, 50,
				item => item.ModItem is SpellItem restored && restored.CardId == card.CardId))
				.Where(slot => slot >= 0).Distinct().ToArray();
			// Give the release effect a short head start even when the authority is local.
			_flightAt = Math.Max(Main.GameUpdateCount, _confirmation.Started + LaunchLead);
			Report("Done", _flightAt - Main.GameUpdateCount + FlightTicks);
		}
		else Report("Changed");
	}

	private static void Close()
	{
		_closing = _preview;
		_closedAt = Main.GameUpdateCount;
		_preview = null;
		_pressed = Button.None;
	}

	private static void Report(string key, ulong delay = 0)
	{
		_message = T(key);
		_messageFrom = Main.GameUpdateCount + delay;
		_messageUntil = _messageFrom + 110;
	}

	private static string T(string key, params object[] args) => Language.GetTextValue(ModIdentity.LocalizationPrefix + "PerkCraft." + key, args);
}
