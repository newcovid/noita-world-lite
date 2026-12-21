using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using ReLogic.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;

namespace NoitaWorld.Content.UI;

/// <summary>Stock important-message banners and local log lines.</summary>
public sealed class FungalShiftBannerLayer : ModSystem
{
	private const int Slice = 24;
	private const string TitleRole = "font_important_message_title";
	private const string DefaultArt = "data/ui_gfx/decorations/3piece_important_msg.png";
	private const int MaxNoticeArt = 32, MaxNoticeArtBytes = 64 * 1024;
	private static readonly Dictionary<string, Asset<Texture2D>> NoticeArt = new(StringComparer.OrdinalIgnoreCase);
	private sealed record TextRun(string Text, string Atlas, (PixelFont.Glyph Glyph, int X, int Y)[] Glyphs,
		float Width, float Height, float HostScale, GeneratedUiFont Generated = null)
	{
		internal bool NeedsFontRefresh => Generated?.Texture.IsDisposed == true;
	}
	private static FungalShiftBanner _message;
	private static string _language;
	private static int _viewportWidth;
	private static TextRun _title, _description, _log;
	private static string _blindnessLanguage;
	private static int _blindnessViewportWidth;
	private static TextRun _blindnessLog;
	private static TextRun _biomeTitle;
	private static EntryBiome _biome;
	private static string _biomeLanguage;
	private static int _biomeViewportWidth;
	private static ImportantNotice _important;
	private static bool _importantFromHost;
	private static string _importantLanguage;
	private static int _importantViewportWidth;
	private static TextRun _importantTitle, _importantDescription;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
	{
		int index = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
		if (index >= 0) layers.Insert(index, new LegacyGameInterfaceLayer("NoitaWorld: Fungal shift", () => {
			Draw(Main.spriteBatch);
			return true;
		}, InterfaceScaleType.UI));
	}

	public override void Unload()
	{
		_message = default;
		_language = null;
		_title = _description = _log = null;
		_blindnessLanguage = null;
		_blindnessLog = null;
		_biomeLanguage = null;
		_biomeTitle = null;
		_important = default;
		_importantLanguage = null;
		_importantTitle = _importantDescription = null;
		NoticeArt.Clear();
	}

	internal static void PreloadDefaultArt()
	{
		_ = NoitaGui.Tex(DefaultArt);
		var font = PixelFont.ForLanguage(NoitaRuntime.Vfs, NoitaRuntime.Language, TitleRole);
		if (font != null) _ = NoitaGui.Tex(font.Texture);
		GeneratedUiFonts.PreloadForInterface(TitleRole, 48f);
	}

	internal static void PreloadImportant(ImportantNotice notice)
	{
		PreloadDefaultArt();
		_ = Decoration(notice.Decoration);
		var body = PixelFont.ForLanguage(NoitaRuntime.Vfs, NoitaRuntime.Language);
		if (body != null && notice.Description.Length > 0) _ = NoitaGui.Tex(body.Texture);
	}

	private static Texture2D Decoration(string path)
	{
		if (string.IsNullOrEmpty(path) || path.Equals(DefaultArt, StringComparison.OrdinalIgnoreCase))
			return NoitaGui.Tex(DefaultArt);
		if (!NoticeArt.TryGetValue(path, out var art) && NoticeArt.Count < MaxNoticeArt) {
			try {
				art = NoitaRuntime.Texture("notice:" + path, () => {
					var image = PngImage.Decode(NoitaRuntime.Vfs.Wak.Read(path, MaxNoticeArtBytes), Slice * 3);
					return image is { Width: Slice * 3, Height: Slice } ? image : null;
				});
			}
			catch (Exception error) when (LuaPostFxImages.ImageReadError(error) || error is KeyNotFoundException) {
				LuaHost.ReportMissingApi("GamePrintImportant (unreadable decoration)");
			}
			NoticeArt.Add(path, art);
		}
		return art == null ? NoitaGui.Tex(DefaultArt) : art.IsLoaded ? art.Value : null;
	}

	internal static void Preload(FungalShiftBanner message)
	{
		if (Main.dedServ || string.IsNullOrEmpty(message.Texture) && string.IsNullOrEmpty(message.Log)) return;
		PrepareText(message);
		if (ModContent.GetInstance<NoitaWorldClientConfig>().FungalShiftBanner) {
			_ = NoitaGui.Tex(message.Texture);
			if (_title.Atlas != null) _ = NoitaGui.Tex(_title.Atlas);
		}
		if (_description.Atlas != null) _ = NoitaGui.Tex(_description.Atlas);
		if (_log.Atlas != null) _ = NoitaGui.Tex(_log.Atlas);
	}

	private static void PrepareText(FungalShiftBanner message)
	{
		string language = NoitaRuntime.Language;
		if (_message == message && _language == language && _viewportWidth == Main.screenWidth &&
			_title?.NeedsFontRefresh == false && _description?.NeedsFontRefresh == false && _log?.NeedsFontRefresh == false) return;
		_message = message;
		_language = language;
		_viewportWidth = Main.screenWidth;
		string title = NoitaRuntime.T(message.Title) ?? "";
		string material = NoitaRuntime.T(message.MaterialLabel) ?? "";
		// Lua string.upper folds ASCII bytes in the already translated material argument.
		material = string.Create(material.Length, material, static (buffer, name) => {
			for (int i = 0; i < name.Length; i++) buffer[i] = name[i] is >= 'a' and <= 'z' ? (char)(name[i] - 32) : name[i];
		});
		string description = Format(message.Description);
		var ordinary = PixelFont.ForLanguage(NoitaRuntime.Vfs, language);
		var generated = GeneratedUiFonts.ForRole();
		_title = CreateText(title, PixelFont.ForLanguage(NoitaRuntime.Vfs, language, TitleRole), 1.1f,
			GeneratedUiFonts.ForRole(TitleRole, 48f));
		_description = CreateText(description, ordinary, 0.72f, generated);
		_log = message.Log == message.Description ? _description : CreateText(Format(message.Log), ordinary, 0.72f, generated);

		string Format(string key) => string.IsNullOrEmpty(key) ? "" : NoitaRuntime.T(key).Replace("$0", material, StringComparison.Ordinal);
	}

	private static TextRun BiomeTitle(EntryBiome biome)
	{
		string language = NoitaRuntime.Language;
		if (_biomeTitle == null || _biomeTitle.NeedsFontRefresh || _biome != biome || _biomeLanguage != language ||
			_biomeViewportWidth != Main.screenWidth) {
			_biome = biome;
			_biomeLanguage = language;
			_biomeViewportWidth = Main.screenWidth;
			string name = Language.GetTextValue($"{ModIdentity.LocalizationPrefix}BiomeNames.{biome}");
			string title = NoitaRuntime.T("$log_entered").Replace("$0", name, StringComparison.Ordinal);
			_biomeTitle = CreateText(title, PixelFont.ForLanguage(NoitaRuntime.Vfs, language, TitleRole), 1.1f,
				GeneratedUiFonts.ForRole(TitleRole, 48f));
		}
		return _biomeTitle;
	}

	private static void PrepareImportantText(ImportantNotice notice, bool host)
	{
		string language = NoitaRuntime.Language;
		if (_important == notice && _importantFromHost == host && _importantLanguage == language &&
			_importantViewportWidth == Main.screenWidth && _importantTitle?.NeedsFontRefresh == false &&
			_importantDescription?.NeedsFontRefresh != true) return;
		_important = notice;
		_importantFromHost = host;
		_importantLanguage = language;
		_importantViewportWidth = Main.screenWidth;
		_importantTitle = CreateText(host ? notice.Title : NoitaRuntime.T(notice.Title),
			PixelFont.ForLanguage(NoitaRuntime.Vfs, language, TitleRole), 1.1f,
			GeneratedUiFonts.ForRole(TitleRole, 48f));
		_importantDescription = notice.Description.Length == 0 ? null :
			CreateText(NoitaRuntime.T(notice.Description), PixelFont.ForLanguage(NoitaRuntime.Vfs, language), 0.72f, GeneratedUiFonts.ForRole());
	}

	private static TextRun CreateText(string text, PixelFont font, float hostScale, GeneratedUiFont generated)
	{
		if (font != null && font.CanDraw(text)) {
			var glyphs = font.Layout(text, font.LineHeight).ToArray();
			int height = glyphs.Length == 0 ? 0 : glyphs.Max(glyph => glyph.Y + glyph.Glyph.H);
			return new(text, font.Texture, glyphs, font.Measure(text) * 2f, height * 2f, hostScale);
		}
		if (generated != null && generated.Font.CanDraw(text)) {
			Vector2 measured = generated.Measure(text);
			return new(text, null, [], measured.X, measured.Y, hostScale, generated);
		}
		Vector2 size = FontAssets.MouseText.Value.MeasureString(text) * hostScale;
		return new(text, null, [], size.X, size.Y, hostScale);
	}

	internal static void Draw(SpriteBatch batch)
	{
		if (Main.gameMenu || Main.hideUI || Main.mapFullscreen) return;
		NetworkFungalProfiles.RevealCue();
		var message = FungalShiftRuntime.BannerFor(Main.LocalPlayer);
		long age = FungalShiftRuntime.BannerAge;
		float width = PlayerInput.RealScreenWidth / Main.UIScale, height = PlayerInput.RealScreenHeight / Main.UIScale;
		if (!Main.drawingPlayerChat) {
			int blindnessAge = Main.LocalPlayer.GetModPlayer<NoitaEffectsPlayer>().Blindness.LogAge;
			byte blindnessAlpha = FungalBannerLayout.LogAlpha(blindnessAge);
			byte fungalAlpha = string.IsNullOrEmpty(message.Log) ? (byte)0 : FungalBannerLayout.LogAlpha(age);
			bool blindnessNewer = blindnessAge <= age;
			if (blindnessAlpha > 0) {
				string language = NoitaRuntime.Language;
				if (_blindnessLog == null || _blindnessLog.NeedsFontRefresh || _blindnessLanguage != language ||
					_blindnessViewportWidth != Main.screenWidth) {
					_blindnessLanguage = language;
					_blindnessViewportWidth = Main.screenWidth;
					_blindnessLog = CreateText(NoitaRuntime.T("$log_blindness"), PixelFont.ForLanguage(NoitaRuntime.Vfs, language), 0.72f,
						GeneratedUiFonts.ForRole());
				}
				DrawLog(batch, _blindnessLog, "blindness_log_draw", blindnessAge, width,
					height - (fungalAlpha > 0 && !blindnessNewer ? 16f : 0f), blindnessAlpha);
			}
			if (fungalAlpha > 0) {
				PrepareText(message);
				DrawLog(batch, _log, "fungal_log_draw", age, width,
					height - (blindnessAlpha > 0 && blindnessNewer ? 16f : 0f), fungalAlpha);
			}
		}
		var config = ModContent.GetInstance<NoitaWorldClientConfig>();
		uint now = Main.GameUpdateCount;
		var player = Main.LocalPlayer.GetModPlayer<BiomeEntryPlayer>();
		if (player.First(now, config) is { } notice) {
			uint sinceEntry = unchecked(now - notice.Entered);
			bool draw = notice.Standalone
				? FungalBannerLayout.TryFrame(sinceEntry, out var queued)
				: FungalBannerLayout.TryQueuedFrame(unchecked((int)(notice.Deadline - now)), notice.Presentations++, out queued);
			if (draw) {
				if (notice.Biome is { } biome)
					DrawCentered(batch, NoitaGui.Tex(DefaultArt), BiomeTitle(biome), null, width, height, queued, "biome_banner_draw", sinceEntry);
				else if (notice.Important is { } important) {
					PrepareImportantText(important, notice.Host);
					DrawCentered(batch, Decoration(important.Decoration), _importantTitle, _importantDescription,
						width, height, queued, notice.Modifier ? "biome_modifier_banner_draw" :
							notice.Host ? "terraria_banner_draw" : "important_banner_draw", sinceEntry);
				}
				else {
					PrepareText(notice.Fungal);
					DrawCentered(batch, NoitaGui.Tex(notice.Fungal.Texture), _title, _description, width, height, queued, "fungal_banner_draw", sinceEntry);
				}
			}
			return;
		}
		if (config.BiomeEntryBanner || !player.StandaloneFungal || !config.FungalShiftBanner ||
			string.IsNullOrEmpty(message.Texture) || !FungalBannerLayout.TryFrame(age, out var frame)) return;
		PrepareText(message);
		DrawCentered(batch, NoitaGui.Tex(message.Texture), _title, _description, width, height, frame, "fungal_banner_draw", age);
	}

	private static void DrawCentered(SpriteBatch batch, Texture2D art, TextRun title, TextRun description, float width, float height,
		FungalBannerFrame frame, string observation, long age)
	{
		if (art is not { Width: Slice * 3, Height: Slice }) return;
		bool generatedTitle = title.Generated != null;
		float center = width * 0.5f, anchor = height * 0.65f + (generatedTitle ? 0.2f : 0f);
		float top = anchor + (title.Height - FungalBannerLayout.Height) / 2f;
		float descriptionY = anchor + title.Height + (generatedTitle ? 20f : 16f);
		float fullMiddle = MathF.Min(title.Width, width - FungalBannerLayout.Cap * 2f);
		if (fullMiddle <= 0) return;
		float middle = fullMiddle * frame.Open;
		float left = center - middle / 2f - FungalBannerLayout.Cap;
		Color color = new(frame.Alpha, frame.Alpha, frame.Alpha, frame.Alpha);
		var titleAtlas = title.Atlas != null ? NoitaGui.Tex(title.Atlas) : null;
		var descriptionAtlas = description?.Atlas != null ? NoitaGui.Tex(description.Atlas) : null;
		float titleOpen = middle / title.Width;
		float descriptionOpen = MathF.Min(titleOpen, (width - 16) / MathF.Max(1, description?.Width ?? 0));

		NoitaGui.Begin(batch);
		DrawPiece(batch, art, 0, left, top, FungalBannerLayout.Cap, color);
		DrawPiece(batch, art, Slice, left + FungalBannerLayout.Cap, top, middle, color);
		DrawPiece(batch, art, 2 * Slice, left + FungalBannerLayout.Cap + middle, top, FungalBannerLayout.Cap, color);
		bool titleLoaded = DrawGlyphs(batch, title, titleAtlas, center, anchor, titleOpen, color, snapCentered: true);
		bool descriptionLoaded = description == null || DrawGlyphs(batch, description, descriptionAtlas, center, descriptionY,
			descriptionOpen, color, snapCentered: true);
		NoitaGui.End(batch);
		if (!titleLoaded) DrawHostText(batch, title, center, anchor, titleOpen, color);
		if (!descriptionLoaded) DrawHostText(batch, description, center, descriptionY, descriptionOpen, color);
		RuntimeDiagnostics.Observer?.Event(observation, new { age, left, top, middle, alpha = frame.Alpha, title = title.Text,
			description = description?.Text ?? "" });
	}

	private static void DrawLog(SpriteBatch batch, TextRun log, string observation, long age, float width, float height, byte alpha)
	{
		const float x = 64.2f;
		float y = height - 50.8f;
		float open = Math.Clamp((width - x - 16f) / MathF.Max(1f, log.Width), 0f, 1f);
		if (open <= 0f || y < 0f) return;
		float center = x + log.Width * open * 0.5f;
		Color color = new(alpha, alpha, alpha, alpha);
		var atlas = log.Atlas != null ? NoitaGui.Tex(log.Atlas) : null;
		if (atlas != null || log.Generated != null) {
			NoitaGui.Begin(batch);
			DrawGlyphs(batch, log, atlas, center, y, open, color);
			NoitaGui.End(batch);
		}
		else DrawHostText(batch, log, center, y, open, color);
		RuntimeDiagnostics.Observer?.Event(observation, new { age, x, y, alpha, text = log.Text });
	}

	private static void DrawPiece(SpriteBatch batch, Texture2D atlas, int sourceX, float x, float y, float width, Color color) =>
		batch.Draw(atlas, new Vector2(x, y), new Rectangle(sourceX, 0, Slice, Slice), color, 0, Vector2.Zero,
			new Vector2(width / Slice, FungalBannerLayout.Height / (float)Slice), SpriteEffects.None, 0);

	private static bool DrawGlyphs(SpriteBatch batch, TextRun run, Texture2D atlas, float center, float y, float open, Color color,
		bool snapCentered = false)
	{
		float left = center - run.Width * open / 2f;
		if (run.Generated is { } generated) {
			if (snapCentered) left = MathF.Round(left) + 0.2f;
			NoitaGui.GeneratedText(generated, run.Text, new Vector2(left, y), new Vector2(open, 1f) * generated.Scale, color);
			return true;
		}
		if (atlas == null) return false;
		foreach (var (glyph, x, dy) in run.Glyphs)
			batch.Draw(atlas, new Vector2(left + x * 2 * open, y + dy * 2), new Rectangle(glyph.X, glyph.Y, glyph.W, glyph.H),
				color, 0, Vector2.Zero, new Vector2(2 * open, 2), SpriteEffects.None, 0);
		return true;
	}

	private static void DrawHostText(SpriteBatch batch, TextRun run, float center, float y, float open, Color color)
	{
		if (run.Text.Length == 0) return;
		var font = FontAssets.MouseText.Value;
		var scale = new Vector2(run.HostScale * open, run.HostScale);
		float x = center - run.Width * open / 2f;
		batch.DrawString(font, run.Text, new Vector2(x, y), color, 0, Vector2.Zero, scale, SpriteEffects.None, 0);
	}
}
