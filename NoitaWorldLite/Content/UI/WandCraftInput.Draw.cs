
using System;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameContent;

namespace NoitaWorld.Content.UI;

public sealed partial class WandCraftInput
{
	private const int ReleaseTicks = 23, LaunchLead = 5, FlightTicks = 20, LandingTicks = 54;
	private const int PanelMaxWidth = 392, PanelMargin = 24, PanelBaseHeight = 142, StatRowHeight = 24, AlwaysCastRowHeight = 28;
	private const int PanelTopMin = 14, PanelBottomMargin = 18, PanelHorizontalPadding = 17, HeaderLineY = 47, StatsStartY = 59;
	private const int ConfirmButtonWidth = 114, CancelButtonWidth = 78, ButtonHeight = 28, ButtonBottomOffset = 43;
	private const int ReleaseFadeEnd = 16, ReleaseFadeDelay = 3, ReleaseFadeTicks = 13, CloseFadeTicks = 8, BannerFadeTicks = 18;
	private const float OpenEaseTicks = 10f, HoverLerp = .32f;
	private static readonly Color Gold = new(239, 198, 119);
	private static readonly Color Ember = new(214, 110, 53);
	private static readonly Color SparkCore = new(255, 240, 191);
	private static readonly Color Quiet = new(194, 184, 164);
	private static readonly Color Ink = new(24, 19, 16);
	private static float _confirmGlow, _cancelGlow;
	private static ulong _hoverTick;
	private static int[] _returnedSlots = [];

	private static int ViewWidth => (int)(Main.instance.GraphicsDevice.PresentationParameters.BackBufferWidth / Main.UIScale);
	private static int ViewHeight => (int)(Main.instance.GraphicsDevice.PresentationParameters.BackBufferHeight / Main.UIScale);

	private static Rectangle Panel(Preview view)
	{
		int width = Math.Min(PanelMaxWidth, ViewWidth - PanelMargin);
		int height = PanelBaseHeight + view.Stats.Length * StatRowHeight + (view.AlwaysCast == null ? 0 : AlwaysCastRowHeight) + ReturnHeight(view);
		return new((ViewWidth - width) / 2 + PanelMargin / 2, Math.Max(PanelTopMin, Math.Min(ViewHeight * 7 / 20, ViewHeight - height - PanelBottomMargin)), width, height);
	}

	private static int ReturnHeight(Preview view) => view.Returned.Length switch { 0 => 0, 1 => 36, _ => 50 };
	private static (Rectangle Confirm, Rectangle Cancel) Buttons(Rectangle box) =>
		(new(box.Right - (ConfirmButtonWidth + 16), box.Bottom - ButtonBottomOffset, ConfirmButtonWidth, ButtonHeight),
		new(box.Right - (ConfirmButtonWidth + CancelButtonWidth + 28), box.Bottom - ButtonBottomOffset, CancelButtonWidth, ButtonHeight));

	private static bool Draw()
	{
		if (!InventoryVisible || !NoitaRuntime.Available) return true;
		SpriteBatch batch = Main.spriteBatch;
		Point pointer = new(Main.mouseX, Main.mouseY);
		ulong now = Main.GameUpdateCount;
		int releaseAge = _confirmation is { } confirmation
			? (int)Math.Min(ReleaseTicks, now - confirmation.Started) : ReleaseTicks;
		bool releasing = releaseAge < ReleaseTicks;
		NoitaGui.Begin(batch);
		if (_preview is { } view)
			DrawPreview(batch, view, pointer, Ease(Math.Min(1, (now - view.Opened) / OpenEaseTicks)), false, 1f);
		else if (_pending is { } pending)
			DrawPreview(batch, pending, pointer, 1f, true, 1f, hideConfirm: releasing);
		else if (_confirmation is { } submitted && releaseAge < ReleaseFadeEnd)
			DrawPreview(batch, submitted.Preview, pointer, 1f, true,
				1 - Ease(Math.Max(0, releaseAge - ReleaseFadeDelay) / (float)ReleaseFadeTicks), hideConfirm: true);
		else if (_closing is { } closing && now - _closedAt < CloseFadeTicks)
			DrawPreview(batch, closing, pointer, 1f, false, 1 - Ease((now - _closedAt) / (float)CloseFadeTicks));
		else if (Cursor != null) {
			var target = Slots.FirstOrDefault(pair => pair.Value.Contains(pointer) && Main.LocalPlayer.inventory[pair.Key].ModItem is Items.NoitaWand).Value;
			if (!target.IsEmpty) {
				Corners(batch, target, Gold, 9);
				string text = T("TargetHint");
				Rectangle hint = new(Math.Min(target.Right + 11, ViewWidth - NoitaGui.TextWidth(text) - 26),
					target.Y + 7, NoitaGui.TextWidth(text) + 22, 27);
				Frame(batch, hint, false, 1f);
				NoitaGui.Text(batch, text, hint.X + 11, hint.Y + 6, Gold);
			}
		}

		if (_confirmation is { } action && _preview == null) {
			if (releasing)
				DrawReleasedButton(batch, action.Button, releaseAge);
			if (_completedSlot >= 0 && now >= _flightAt && now - _flightAt < FlightTicks + LandingTicks &&
				Slots.TryGetValue(_completedSlot, out Rectangle completed))
				DrawSuccess(batch, action.Button.Center, completed, (int)(now - _flightAt));
		}
		if (_message != null && now >= _messageFrom && now < _messageUntil && _preview == null) {
			float alpha = Math.Min(1f, (_messageUntil - now) / (float)BannerFadeTicks);
			int width = Math.Min(ViewWidth - PanelMargin, NoitaGui.TextWidth(_message) + PanelMargin);
			var label = new Rectangle((ViewWidth - width) / 2, ViewHeight - 77, width, ButtonHeight);
			Frame(batch, label, false, alpha);
			Label(batch, _message, label.X + PanelMargin / 2, label.Y + 7, width - PanelMargin, Gold * alpha);
		}
		NoitaGui.End(batch);
		return true;
	}

	private static void DrawPreview(SpriteBatch batch, Preview view, Point pointer, float opening, bool waiting,
		float closing, bool hideConfirm = false)
	{
		Rectangle box = Panel(view);
		float alpha = (0.80f + 0.20f * opening) * closing;
		int left = box.X + PanelHorizontalPadding;
		if (Slots.TryGetValue(view.Slot, out Rectangle slot)) {
			Corners(batch, slot, Gold * closing, 9);
			if (opening < 1f) {
				Vector2 start = new(slot.Right + 4, slot.Bottom + 4);
				Vector2 end = new(box.Left + 10, box.Top + 5);
				MoteTrail(batch, start, end, opening, 1f - opening, Quiet);
			}
		}
		Frame(batch, box, true, alpha);
		Fill(batch, new(left, box.Y + HeaderLineY, (int)((box.Width - PanelHorizontalPadding * 2) * opening), 2), Gold * (0.6f * alpha));
		Label(batch, view.Name, left, box.Y + 13, box.Width - 130, Color.White * alpha);
		Label(batch, view.Ingredient, left, box.Y + 30, box.Width - PanelHorizontalPadding * 2, Quiet * alpha);
		NoitaGui.Text(batch, T("Title"), box.Right - PanelHorizontalPadding - NoitaGui.TextWidth(T("Title")), box.Y + 13, Gold * alpha);
		int y = box.Y + StatsStartY;
		if (view.Stats.Length > 0) {
			NoitaGui.Text(batch, T("Before"), box.Right - 155, y, Quiet * alpha);
			NoitaGui.Text(batch, T("After"), box.Right - 86, y, Gold * alpha);
			y += 21;
		}
		foreach (Stat stat in view.Stats) {
			if (NoitaGui.Tex(stat.Before.Icon) is { } icon)
				batch.Draw(icon, new Vector2(left, y + 1), null, Quiet * alpha, 0, Vector2.Zero, 2f, SpriteEffects.None, 0);
			Label(batch, stat.Before.Label, left + StatRowHeight, y, box.Width - 196, Quiet * alpha);
			NoitaGui.Text(batch, stat.Before.Value, box.Right - 155, y, Quiet * alpha);
			NoitaGui.Text(batch, "→", box.Right - 110, y, Quiet * alpha);
			NoitaGui.Text(batch, stat.After.Value, box.Right - 86, y, stat.Accent * alpha);
			y += StatRowHeight;
		}
		if (view.AlwaysCast != null) {
			string text = T("AlwaysCast") + "  " + view.AlwaysCast;
			Label(batch, text, left, y + 2, box.Width - PanelHorizontalPadding * 2, Gold * alpha);
			y += AlwaysCastRowHeight;
		}
		if (view.Returned.Length > 0) {
			Fill(batch, new(left, y + 1, box.Width - 34, 2), Quiet * (.32f * alpha));
			string label = T("Returned") + "  ";
			int returned = view.Returned.Sum(card => card.Item.stack);
			string total = view.Returned.Length > 1 ? $"×{returned}  {T("Keep")}" :
				NoitaRuntime.T(view.Returned[0].Action.NameKey) + $" ×{returned}" +
				(view.Returned[0].UsesRemaining >= 0 ? "  " + T("Uses", view.Returned[0].UsesRemaining) : "");
			Label(batch, label + total, left, y + 10, box.Width - 34, Quiet * alpha);
			if (view.Returned.Length > 1) {
				for (int i = 0; i < view.Returned.Length; i++) {
					var sprite = TextureAssets.Item[view.Returned[i].Type];
					if (sprite is { IsLoaded: true } )
						batch.Draw(sprite.Value, new Rectangle(left + i * 23, y + 29, 18, 18), Color.White * alpha);
				}
			}
		}

		NoitaGui.Text(batch, T("Spend"), left, box.Bottom - 35, Quiet * alpha);
		var buttons = Buttons(box);
		if (_hoverTick != Main.GameUpdateCount) {
			_hoverTick = Main.GameUpdateCount;
			_confirmGlow = MathHelper.Lerp(_confirmGlow, buttons.Confirm.Contains(pointer) && !waiting ? 1f : 0f, HoverLerp);
			_cancelGlow = MathHelper.Lerp(_cancelGlow, buttons.Cancel.Contains(pointer) && !waiting ? 1f : 0f, HoverLerp);
		}
		DrawButton(batch, buttons.Cancel, T("Cancel"), alpha, _cancelGlow, _pressed == Button.Cancel, false, waiting);
		if (!hideConfirm) {
			var confirm = buttons.Confirm;
			string label = T(waiting ? "Waiting" : "Confirm");
			if (waiting)
				NoitaGui.Text(batch, label, confirm.Center.X - NoitaGui.TextWidth(label) / 2, confirm.Y + 7, Quiet * alpha);
			else
				DrawButton(batch, confirm, label, alpha, _confirmGlow, _pressed == Button.Confirm, true, false);
		}
	}

	private static void DrawButton(SpriteBatch batch, Rectangle bounds, string text, float alpha,
		float hover, bool pressed, bool important, bool waiting)
	{
		Rectangle face = bounds;
		face.Y += pressed ? 2 : 0;
		Fill(batch, new(bounds.X + 2, bounds.Y + 3, bounds.Width, bounds.Height), Color.Black * (.85f * alpha));
		Color edge = important ? Color.Lerp(new(153, 110, 58), Gold, hover) : Color.Lerp(new(85, 74, 62), Quiet, hover);
		Color fill = important ? Color.Lerp(new(64, 40, 22), new(111, 73, 28), hover) :
			Color.Lerp(Ink, new(51, 42, 33), hover);
		float opacity = waiting ? .54f * alpha : alpha;
		Fill(batch, face, fill * opacity);
		Edge(batch, face, edge * opacity);
		if (hover > .01f && !pressed && !waiting)
			Fill(batch, new(face.X + 4, face.Bottom - 3, (int)((face.Width - 8) * hover), 1), Gold * (.65f * alpha));
		NoitaGui.Text(batch, text, face.Center.X - NoitaGui.TextWidth(text) / 2, face.Y + 7, (important ? Gold : Quiet) * opacity);
	}

	private static void Frame(SpriteBatch batch, Rectangle box, bool selected, float opacity)
	{
		Fill(batch, new(box.X + 4, box.Y + 5, box.Width, box.Height), Color.Black * (.54f * opacity));
		string frame = selected ? WandUiFiles.FrameSelected : WandUiFiles.Frame;
		if (NoitaGui.Tex(frame) != null) {
			Fill(batch, new(box.X + 3, box.Y + 3, box.Width - 6, box.Height - 6), Ink * (.70f * opacity));
			NoitaGui.NinePiece(batch, frame, new(box.X, box.Y, box.Width, box.Height), Color.White * opacity);
		}
		else {
			Fill(batch, box, Ink * opacity);
			Edge(batch, box, Quiet * opacity);
		}
	}

	private static void DrawReleasedButton(SpriteBatch batch, Rectangle bounds, int age)
	{
		if (age < 14) {
			Rectangle face = bounds;
			int shake = Math.Max(0, 4 - age / 2) * (age % 4 < 2 ? -1 : 1);
			face.Offset(shake, age == 0 ? 2 : 0);
			float alpha = 1f - Ease(Math.Max(0, age - 3) / 11f);
			DrawButton(batch, face, T("Confirm"), alpha, 1f, false, true, false);
			float flash = Math.Max(0, 1f - age / 5f);
			Edge(batch, face, SparkCore * flash);
			Fill(batch, new(face.X + 2, face.Y + 2, face.Width - 4, 2), Gold * flash);
		}

		// Each fragment starts within the original face, independently of the visual shake.
		for (int i = 0; i < 24; i++) {
			int ticks = age - i % 4;
			if (ticks < 0) continue;
			float t = ticks / NoitaScale.TicksPerSecondF;
			float alpha = Math.Max(0f, 1f - ticks / (16f + i % 6));
			int dx = (i * 37 % 101) - 50, dy = (i * 13 % 23) - 11;
			int x = bounds.Center.X + dx * bounds.Width / 114 + (int)((dx * 2f + 16) * t);
			int y = bounds.Center.Y + dy + (int)((dy * 8f - 34) * t + 144 * t * t);
			int size = i % 5 == 0 ? 6 : 3;
			Color color = i % 4 == 0 ? SparkCore : i % 3 == 0 ? Ember : Gold;
			Fill(batch, new(x - size / 2, y - size / 2, i % 5 == 0 ? size + 3 : size, size), color * alpha);
		}
	}

	private static void DrawSuccess(SpriteBatch batch, Point launch, Rectangle slot, int age)
	{
		Vector2 target = slot.Center.ToVector2();
		if (age < FlightTicks) {
			CraftTrail(batch, launch.ToVector2(), target, MathHelper.SmoothStep(0, 1, age / (float)FlightTicks), 1f);
			return;
		}
		int landing = age - FlightTicks;
		float phase = landing / (float)LandingTicks;
		Corners(batch, slot, Gold * (1f - phase), 10 + (int)(4 * (1f - phase)));
		Glint(batch, slot.Center, landing, 1f);
		Sparks(batch, target, landing / NoitaScale.TicksPerSecondF, 28, 1f);
		foreach (int returned in _returnedSlots) {
			if (!Slots.TryGetValue(returned, out Rectangle bounds) || landing < 5) continue;
			float point = Math.Min((landing - 5) / 13f, 1f);
			if (point < 1f) CraftTrail(batch, target, bounds.Center.ToVector2(), MathHelper.SmoothStep(0, 1, point), .67f);
			else {
				Corners(batch, bounds, Quiet * (1f - phase), 7);
				Glint(batch, bounds.Center, landing - 18, .68f);
				Sparks(batch, bounds.Center.ToVector2(), (landing - 18) / NoitaScale.TicksPerSecondF, 11, .66f);
			}
		}
	}

	private static void CraftTrail(SpriteBatch batch, Vector2 from, Vector2 to, float t, float strength)
	{
		for (int i = 10; i >= 0; i--) {
			float point = t - i * .042f;
			if (point < 0) continue;
			Vector2 pos = Vector2.Lerp(from, to, point);
			pos.Y -= MathF.Sin(point * MathF.PI) * 47f;
			int x = (int)MathF.Round(pos.X), y = (int)MathF.Round(pos.Y);
			if (i == 0) {
				Fill(batch, new(x - 7, y - 3, 14, 6), Gold * (.75f * strength));
				Fill(batch, new(x - 3, y - 7, 6, 14), Gold * (.75f * strength));
				Fill(batch, new(x - 4, y - 4, 8, 8), SparkCore * strength);
				continue;
			}
			int width = i < 4 ? 7 : 4;
			float alpha = strength * (1f - i / 12f);
			int scatter = i % 2 == 0 ? i : -i;
			Fill(batch, new(x - width / 2, y + scatter - 2, width, i < 5 ? 4 : 3), (i < 7 ? Gold : Ember) * alpha);
		}
	}

	private static void Glint(SpriteBatch batch, Point center, int age, float strength)
	{
		if (age >= 10) return;
		float opacity = (1 - age / 10f) * strength;
		int length = 8 + age * 2;
		Fill(batch, new(center.X - length, center.Y - 1, length * 2, 2), Gold * opacity);
		Fill(batch, new(center.X - 1, center.Y - length, 2, length * 2), Gold * opacity);
		Fill(batch, new(center.X - 3, center.Y - 3, 6, 6), SparkCore * opacity);
	}

	private static void MoteTrail(SpriteBatch batch, Vector2 from, Vector2 to, float t, float alpha, Color color)
	{
		for (int i = 0; i < 9; i++) {
			float point = t - i * .050f;
			if (point < 0) break;
			Vector2 at = Vector2.Lerp(from, to, point);
			at.Y -= MathF.Sin(point * MathF.PI) * 24;
			Fill(batch, new((int)at.X, (int)at.Y, i == 0 ? 4 : 2, i == 0 ? 4 : 2), color * (alpha * (1f - i / 10f)));
		}
	}

	private static void Sparks(SpriteBatch batch, Vector2 from, float time, int count, float strength)
	{
		for (int i = 0; i < count; i++) {
			float duration = .22f + i % 7 * .065f;
			if (time > duration) continue;
			float angle = i * 2.3999632f;
			float speed = 19 + i * 13 % 79;
			Vector2 velocity = new(MathF.Cos(angle) * speed, MathF.Sin(angle) * speed - 16);
			Vector2 pos = from + velocity * time + new Vector2(0, time * time * 105);
			float opacity = (1f - time / duration) * strength;
			int pixel = time < .17f ? (i % 5 == 0 ? 7 : 4) : 3;
			Color color = i % 4 == 0 ? SparkCore : i % 3 == 0 ? Ember : Gold;
			Fill(batch, new((int)pos.X, (int)pos.Y, pixel, pixel), color * opacity);
		}
	}

	private static void Corners(SpriteBatch batch, Rectangle box, Color color, int length)
	{
		Fill(batch, new(box.Left, box.Top, length, 2), color);
		Fill(batch, new(box.Left, box.Top, 2, length), color);
		Fill(batch, new(box.Right - length, box.Top, length, 2), color);
		Fill(batch, new(box.Right - 2, box.Top, 2, length), color);
		Fill(batch, new(box.Left, box.Bottom - 2, length, 2), color);
		Fill(batch, new(box.Left, box.Bottom - length, 2, length), color);
		Fill(batch, new(box.Right - length, box.Bottom - 2, length, 2), color);
		Fill(batch, new(box.Right - 2, box.Bottom - length, 2, length), color);
	}

	private static void Label(SpriteBatch batch, string text, int x, int y, int width, Color color)
	{
		if (width < 15) return;
		if (NoitaGui.TextWidth(text) > width) {
			while (text.Length > 0 && NoitaGui.TextWidth(text + "…") > width) text = text[..^1];
			text += "…";
		}
		NoitaGui.Text(batch, text, x, y, color);
	}

	private static float Ease(float t) => 1 - (1 - t) * (1 - t) * (1 - t);
	private static void Fill(SpriteBatch batch, Rectangle rect, Color color) => batch.Draw(TextureAssets.MagicPixel.Value, rect, color);
	private static void Edge(SpriteBatch batch, Rectangle rect, Color color)
	{
		Fill(batch, new(rect.Left, rect.Top, rect.Width, 1), color);
		Fill(batch, new(rect.Left, rect.Bottom - 1, rect.Width, 1), color);
		Fill(batch, new(rect.Left, rect.Top, 1, rect.Height), color);
		Fill(batch, new(rect.Right - 1, rect.Top, 1, rect.Height), color);
	}
}
