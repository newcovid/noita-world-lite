using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Wand;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;

namespace NoitaWorld.Content.UI;

/// <summary>
/// Drawing in Noita's interface style with Noita's own files, read at runtime: inventory sprites from
/// data/ui_gfx/inventory and data/ui_gfx/decorations, and text in the font Noita uses for the current language
/// (pixel or generated). Sprites and pixel text are point-sampled. Generated and host fallback text are queued
/// for their own batches inside <see cref="Begin"/>/<see cref="End"/>.
/// </summary>
public static class NoitaGui
{
	public const int Px = WandUiLayout.Px;

	/// <summary>Noita writes stat names light grey and their values white.</summary>
	public static readonly Color Label = new(200, 200, 200);
	public static readonly Color Value = Color.White;

	private static string _language;
	private static PixelFont _font;
	internal const float CompactFontSize = 16f;
	internal static readonly (float Size, int Pixels)[] WandTextSizes = [(28f, 4), (20f, 3), (CompactFontSize, Px)];
	private static float _generatedFontSize = CompactFontSize;
	private static int _pixelFontScale = Px;
	private static readonly List<(GeneratedUiFont Font, string Text, Vector2 Pos, Vector2 Scale, Color Color)> Generated = new();
	private static readonly List<(string Text, Vector2 Pos, Color Color, float Scale)> Smooth = new();

	public static Texture2D Tex(string path) => NoitaRuntime.Texture1x(path) is { IsLoaded: true } a ? a.Value : null;

	private static PixelFont Font
	{
		get {
			string language = NoitaRuntime.Translations == null ? "en" : NoitaRuntime.Language;
			if (language != _language) {
				_language = language;
				_font = NoitaRuntime.Vfs == null ? null : PixelFont.ForLanguage(NoitaRuntime.Vfs, language);
			}
			return _font;
		}
	}

	internal static void PreloadPixelFont()
	{
		if (NoitaRuntime.Vfs != null && Font is { } font) _ = Tex(font.Texture);
	}

	public static void Unload()
	{
		_language = null;
		_font = null;
		Generated.Clear();
		Smooth.Clear();
	}

	/// <summary>Restarts the interface batch with point sampling (pixel art at whole Noita pixels).</summary>
	public static void Begin(SpriteBatch sb) => Begin(sb, CompactFontSize);

	internal static void Begin(SpriteBatch sb, float generatedFontSize, int pixelFontScale = Px)
	{
		_generatedFontSize = generatedFontSize;
		_pixelFontScale = pixelFontScale;
		sb.End();
		sb.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Main.UIScaleMatrix);
	}

	/// <summary>Draws the queued text and leaves the batch as the interface layer began it.</summary>
	public static void End(SpriteBatch sb)
	{
		sb.End();
		if (Generated.Count > 0) {
			GeneratedUiFonts.BeginBatch(sb);
			foreach (var (generatedFont, text, pos, scale, color) in Generated) {
				// A later font lookup within the same batch can retire an already queued atlas.
				if (generatedFont.Texture.IsDisposed)
					Smooth.Add((text, pos, color, FallbackScale(generatedFont.Font.Size * generatedFont.Scale)));
				else
					generatedFont.Draw(sb, text, pos, scale, color);
			}
			sb.End();
			Generated.Clear();
		}
		sb.Begin(SpriteSortMode.Deferred, null, null, null, null, null, Main.UIScaleMatrix);
		DynamicSpriteFont font = FontAssets.MouseText.Value;
		foreach (var (text, pos, color, scale) in Smooth) {
			sb.DrawString(font, text, pos + new Vector2(1.5f), Color.Black * (color.A / 255f), 0, Vector2.Zero, scale, SpriteEffects.None, 0);
			sb.DrawString(font, text, pos, color, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
		}
		Smooth.Clear();
		_generatedFontSize = CompactFontSize;
		_pixelFontScale = Px;
	}

	private static float FallbackScale(float size) => Math.Min(1f, 0.72f * size / CompactFontSize);

	private static bool PixelText(string s) => Font is { } f && f.CanDraw(s) && Tex(f.Texture) != null;

	public static int TextWidth(string s) => TextWidth(s, _generatedFontSize, _pixelFontScale);

	internal static int TextWidth(string s, float size, int pixelScale) =>
		string.IsNullOrEmpty(s) ? 0 : PixelText(s) ? Font.Measure(s) * pixelScale :
			(int)Math.Ceiling(GeneratedUiFonts.ForRole(nominalSize: size, fitUiScale: true) is { } generated && generated.Font.CanDraw(s) ? generated.Measure(s).X :
				FontAssets.MouseText.Value.MeasureString(s).X * FallbackScale(size));

	public static void Text(SpriteBatch sb, string s, int x, int y, Color color) => TextAt(sb, s, x, y, color);

	internal static void TextAt(SpriteBatch sb, string s, float x, float y, Color color) =>
		TextAt(sb, s, x, y, color, _generatedFontSize, _pixelFontScale);

	internal static void TextAt(SpriteBatch sb, string s, float x, float y, Color color, float size, int pixelScale)
	{
		if (string.IsNullOrEmpty(s))
			return;
		if (PixelText(s)) {
			int scale = pixelScale;
			Texture2D tex = Tex(Font.Texture);
			foreach (var (g, gx, gy) in Font.Layout(s, WandUiLayout.Line / Px))
				sb.Draw(tex, new Vector2(x + gx * scale, y + gy * scale), new Rectangle(g.X, g.Y, g.W, g.H), color, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
			return;
		}
		if (GeneratedUiFonts.ForRole(nominalSize: size, fitUiScale: true) is { } generated && generated.Font.CanDraw(s)) {
			GeneratedText(generated, s, new Vector2(x, y), new Vector2(generated.Scale), color);
			return;
		}
		Smooth.Add((s, new Vector2(x, y - 1), color, FallbackScale(size)));
	}

	internal static void GeneratedText(GeneratedUiFont font, string text, Vector2 position, Vector2 scale, Color color) =>
		Generated.Add((font, text, position, scale, color));

	public static List<string> Wrap(string s, int maxWidth) => PixelFont.Wrap(s, maxWidth, TextWidth);

	/// <summary>A Noita sprite at Noita's interface scale.</summary>
	public static void Sprite(SpriteBatch sb, string path, int x, int y)
	{
		if (Tex(path) is { } tex)
			sb.Draw(tex, new Vector2(x, y), null, Color.White, 0, Vector2.Zero, Px, SpriteEffects.None, 0);
	}

	/// <summary>A Noita 9×9 frame (3 px corners) stretched over <paramref name="r"/>.</summary>
	public static void NinePiece(SpriteBatch sb, string path, UiRect r, Color? tint = null)
	{
		if (Tex(path) is not { } tex)
			return;
		int c = 3, s = c * Px;
		int[] xs = { r.X, r.X + s, r.Right - s, r.Right }, ys = { r.Y, r.Y + s, r.Bottom - s, r.Bottom };
		for (int j = 0; j < 3; j++)
			for (int i = 0; i < 3; i++) {
				var dest = new Rectangle(xs[i], ys[j], xs[i + 1] - xs[i], ys[j + 1] - ys[j]);
				if (dest.Width > 0 && dest.Height > 0)
					sb.Draw(tex, dest, new Rectangle(i * c, j * c, c, c), tint ?? Color.White);
			}
	}

	/// <summary>
	/// The panel Noita draws behind its quick bar and spell storage (a 26 px high strip of data/ui_gfx/inventory/background.png):
	/// its ends as they are, its dotted middle repeated, its rows stretched for more than one row of boxes.
	/// </summary>
	public static void BarPanel(SpriteBatch sb, UiRect r)
	{
		if (Tex(WandUiFiles.Background) is not { } tex)
			return;
		// the spell storage's panel: x 187-512, y 17-42; ends and top/bottom rows 6 px, the dotted border repeats every 4 px
		const int sx = 187, ex = 513, sy = 17, ey = 43, cap = 6, mid = 20;
		int capPx = cap * Px;
		void Column(int srcX, int srcW, int x)
		{
			int w = srcW * Px;
			sb.Draw(tex, new Rectangle(x, r.Y, w, capPx), new Rectangle(srcX, sy, srcW, cap), Color.White);
			sb.Draw(tex, new Rectangle(x, r.Y + capPx, w, Math.Max(0, r.H - 2 * capPx)), new Rectangle(srcX, sy + cap, srcW, ey - sy - 2 * cap), Color.White);
			sb.Draw(tex, new Rectangle(x, r.Bottom - capPx, w, capPx), new Rectangle(srcX, ey - cap, srcW, cap), Color.White);
		}
		Column(sx, cap, r.X);
		for (int x = r.X + capPx; x < r.Right - capPx; x += mid * Px)
			Column(sx + cap + 2, Math.Min(mid * Px, r.Right - capPx - x) / Px, x);
		Column(ex - cap, cap, r.Right - capPx);
	}

	/// <summary>A Noita box sprite (20 px) at a box position; 24 px frames (hovered, selected) centered on it.</summary>
	public static void BoxSprite(SpriteBatch sb, string path, UiRect box)
	{
		if (Tex(path) is not { } tex)
			return;
		int dx = (tex.Width * Px - box.W) / 2, dy = (tex.Height * Px - box.H) / 2;
		sb.Draw(tex, new Vector2(box.X - dx, box.Y - dy), null, Color.White, 0, Vector2.Zero, Px, SpriteEffects.None, 0);
	}

	/// <summary>The animated orange frame Noita draws around the hovered box (highlight.xml: two 19 px frames).</summary>
	public static void Highlight(SpriteBatch sb, UiRect box)
	{
		if (Tex(WandUiFiles.Highlight) is not { } tex)
			return;
		int frame = (int)(Main.GlobalTimeWrappedHourly / 0.23f) % 2;
		sb.Draw(tex, new Vector2(box.X + (box.W - 18 * Px) / 2, box.Y + (box.H - 18 * Px) / 2), new Rectangle(frame * 19, 1, 18, 18), Color.White, 0, Vector2.Zero, Px, SpriteEffects.None, 0);
	}
}
