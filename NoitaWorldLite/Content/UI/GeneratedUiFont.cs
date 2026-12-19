using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace NoitaWorld.Content.UI;

/// <summary>Client-owned masks for the active language's generated fonts.</summary>
internal sealed record GeneratedUiFont(GeneratedFont Font, Texture2D Texture, float Scale)
{
	private float LineStep => WandUiLayout.Line / Scale;

	internal Vector2 Measure(string text)
	{
		var (width, height) = Font.Measure(text, LineStep);
		return new Vector2(width, height) * Scale;
	}

	internal float InkWidth(string text)
	{
		float left = float.PositiveInfinity, right = float.NegativeInfinity;
		foreach (var (glyph, x, _) in Font.Layout(text, LineStep))
			if (glyph.Width != 0 && glyph.Height != 0) {
				left = Math.Min(left, x);
				right = Math.Max(right, x + glyph.Width);
			}
		return float.IsFinite(left) ? (right - left) * Scale : 0;
	}

	internal void Draw(SpriteBatch batch, string text, Vector2 topLeft, Vector2 scale, Color tint)
	{
		foreach (var (glyph, x, y) in Font.Layout(text, LineStep))
			if (glyph.Width != 0 && glyph.Height != 0)
				batch.Draw(Texture, topLeft + new Vector2(x, y) * scale,
					new Rectangle(glyph.X, glyph.Y, glyph.Width, glyph.Height), tint, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
	}
}

internal sealed class GeneratedUiFonts : ModSystem
{
	private static readonly Dictionary<string, (GeneratedFont Font, Texture2D Texture)> Atlases = new();
	private static readonly Dictionary<(string Role, float Size, int AtlasSize), GeneratedUiFont> Roles = new();
	private static string _language;
	private static NoitaVfs _vfs;
	private static GraphicsDevice _device;
	private static Effect _effect;

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		byte[] code = Mod.GetFileBytes("Effects/GeneratedText.fxb");
		Main.QueueMainThreadAction(() => {
			try { _effect = new Effect(Main.instance.GraphicsDevice, code); }
			catch (Exception error) { Mod.Logger.Warn("Could not load the Noita generated font shader.", error); }
		});
		Main.OnPreDraw += Preload;
	}

	public override void Unload()
	{
		Main.OnPreDraw -= Preload;
		Main.QueueMainThreadAction(() => {
			Clear();
			_effect?.Dispose();
			_effect = null;
		});
	}

	private static void Preload(GameTime time)
	{
		if (!Main.gameMenu) return;
		_ = ForRole();
		foreach (var (size, _) in NoitaGui.WandTextSizes)
			_ = ForRole(nominalSize: size, fitUiScale: true);
		var config = ModContent.GetInstance<NoitaWorldClientConfig>();
		if (config.FungalShiftBanner || config.BiomeEntryBanner || config.ImportantNoticeBanner || config.TerrariaEventBanner)
			PreloadForInterface("font_important_message_title", 48f);
	}

	internal static void PreloadForInterface(string role, float nominalSize)
	{
		// Select the same atlas as Terraria's InterfaceScaleType.UI draw, including its integer width.
		int width = PlayerInput.RealScreenWidth > 0 ? PlayerInput.RealScreenWidth : Main.screenWidth;
		int interfaceWidth = (int)(width * (1f / Main.UIScale));
		_ = ForRasterSize(role, nominalSize, nominalSize * (interfaceWidth / (float)WorldScale.ReferenceWidth));
	}

	internal static GeneratedUiFont ForRole(string role = "font_default", float nominalSize = 24f, bool fitUiScale = false) =>
		ForRasterSize(role, nominalSize, nominalSize * (fitUiScale ? Main.UIScale : Main.screenWidth / (float)WorldScale.ReferenceWidth));

	private static GeneratedUiFont ForRasterSize(string role, float nominalSize, float rasterSize)
	{
		if (_effect == null || NoitaRuntime.Vfs is not { } vfs) return null;
		string language = NoitaRuntime.Language;
		GraphicsDevice device = Main.instance.GraphicsDevice;
		if (_language != language || !ReferenceEquals(_vfs, vfs) || !ReferenceEquals(_device, device)) {
			Clear();
			_language = language;
			_vfs = vfs;
			_device = device;
		}
		// The world and interface draws can use different widths in a single frame. Each atlas
		// serves a range of raster sizes and its texture belongs to this device and data source.
		var key = (role, nominalSize, GeneratedFont.AtlasSize(rasterSize));
		if (Roles.TryGetValue(key, out var cached)) return cached;
		GeneratedUiFont result = null;
		try {
			string file = GeneratedFont.FileForSize(PixelFont.DefaultFontFile(vfs, language, role), rasterSize);
			if (file != null) {
				if (!Atlases.TryGetValue(file, out var entry)) {
					var font = GeneratedFont.Load(vfs, file);
					var (width, height, pixels) = font.LoadCoverage(vfs);
					var texture = new Texture2D(device, width, height, false, SurfaceFormat.Alpha8) { Name = font.Texture };
					try { texture.SetData(pixels); }
					catch { texture.Dispose(); throw; }
					Atlases[file] = entry = (font, texture);
				}
				result = new(entry.Font, entry.Texture, nominalSize / entry.Font.Size);
			}
		}
		catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
			NotSupportedException or ArgumentException) {
			NoitaWorldMod.Instance?.Logger.Warn($"Could not load the Noita generated font for {language}/{role}.", error);
		}
		Roles[key] = result;
		return result;
	}

	internal static void BeginBatch(SpriteBatch batch, Matrix? transform = null) =>
		batch.Begin(SpriteSortMode.Deferred, BlendState.NonPremultiplied, SamplerState.PointClamp, DepthStencilState.None,
			RasterizerState.CullCounterClockwise, _effect, transform ?? Main.UIScaleMatrix);

	private static void Clear()
	{
		foreach (var entry in Atlases.Values) entry.Texture.Dispose();
		Atlases.Clear();
		Roles.Clear();
		_language = null;
		_vfs = null;
		_device = null;
	}
}
