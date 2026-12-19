using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Graphics.PackedVector;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Data;
using ReLogic.Content;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Rendering;

/// <summary>Optional surface sky, drawn in Terraria's own sky batch before its sun and landscape.</summary>
public sealed class NativeSky : ModSystem
{
	private const string PalettePath = "data/weather_gfx/parallax_colors.bmp";
	private const string WeatherPath = "data/global/weather_config.xml";
	private const string FarCloudPath = "data/weather_gfx/parallax_clounds_01.png";
	private const string NearCloudPath = "data/weather_gfx/parallax_clounds_02.png";
	private const float SkyHeight = WorldScale.VirtualHeight; // Noita's stock VIRTUAL_RESOLUTION_Y.
	private const float FarDistance = 50f, NearDistance = 30f;
	private static readonly (string Path, float End)[] LightPalette = {
		("data/weather_gfx/clut_day.png", 0.35f),
		("data/weather_gfx/clut_dusk.png", 0.60f),
		("data/weather_gfx/clut_night.png", 0.85f),
		("data/weather_gfx/clut_dawn.png", 1f),
	};
	private static readonly (string Path, int Height, float Distance)[] StormBanks = {
		("data/weather_gfx/storm_clouds_01.png", 112, 20f),
		("data/weather_gfx/storm_clouds_02.png", 126, 35f),
		("data/weather_gfx/storm_clouds_03.png", 144, 45f),
	};
	// Native records 7, 6 and 5 use BMP rows 120, 100 and 80.
	private static readonly (string Path, int Width, float Distance, int Palette)[] MountainLayers = {
		("data/weather_gfx/parallax_mountains_02.png", 800, 40f, 8),
		("data/weather_gfx/parallax_mountains_layer_02.png", 1024, 25f, 7),
		("data/weather_gfx/parallax_mountains_layer_01.png", 1024, 25f, 6),
	};

	private Texture2D _gradient;
	private Asset<Texture2D> _farCloud, _nearCloud;
	private readonly Asset<Texture2D>[] _stormClouds = new Asset<Texture2D>[StormBanks.Length];
	private readonly Asset<Texture2D>[] _mountains = new Asset<Texture2D>[MountainLayers.Length];
	private readonly float[] _stormShift = new float[StormBanks.Length];
	private Vector3[][] _palette;
	private Vector3[] _lightPalette;
	private float _farShift, _nearShift, _farY, _nearY, _windFactor;
	private (float Offset, float FarMin, float FarMax, float NearMin, float NearMax) _weather;
	private (float ClearAlpha, float FullAlpha, float ClearY, float FullY) _storm;
	private bool _worldReady, _requested, _failed;
	private bool _lightPaletteRequested;
	private bool _globalBackgroundStyle, _mountainFrame, _mountainsDrawn, _mountainsRequested, _mountainsFailed;
	private float _mountainNearY, _mountainFarY;
	private static bool Enabled => ModContent.GetInstance<NoitaWorldClientConfig>().NativeSky;
	private static bool MountainsEnabled => ModContent.GetInstance<NoitaWorldClientConfig>() is
		{ NativeSky: true, NativeSkyMountains: true };

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	public override void Load()
	{
		On_Main.DoDraw += DrawFrame;
		On_Main.DrawStarsInBackground += DrawSky;
		On_Main.DrawSurfaceBG_DrawBackMountainsLayer += DrawStockMountain;
	}

	public override void PostSetupContent() => _globalBackgroundStyle = ModContent.GetContent<GlobalBackgroundStyle>().Any();

	public override void Unload()
	{
		On_Main.DoDraw -= DrawFrame;
		On_Main.DrawStarsInBackground -= DrawSky;
		On_Main.DrawSurfaceBG_DrawBackMountainsLayer -= DrawStockMountain;
		Texture2D gradient = _gradient;
		Main.QueueMainThreadAction(() => gradient?.Dispose());
	}

	public override void OnWorldLoad()
	{
		if (Enabled)
			RequestAssets();
		if (MountainsEnabled)
			RequestMountains();
	}

	public override void OnWorldUnload()
	{
		_worldReady = false;
		_farShift = _nearShift = 0f;
		Array.Clear(_stormShift);
	}

	public override void PostUpdateEverything()
	{
		if (MountainsEnabled)
			RequestMountains();
		if (!_worldReady || !Enabled || _failed)
			return;

		// The original advances source U by -wind * lerp(.4, .1, clamp(wind)).
		// Terraria's signed wind is scaled into the range used by the native weather preset.
		float wind = Math.Clamp(Main.windSpeedCurrent, -1f, 1f) * 4f;
		float delta = -wind * MathHelper.Lerp(0.4f, 0.1f, Math.Clamp(wind, 0f, 1f)) * _windFactor;
		_farShift = Wrap(_farShift + delta, 1066f);
		_nearShift = Wrap(_nearShift + delta * FarDistance / NearDistance, 1140f);
		for (int bank = 0; bank < StormBanks.Length; bank++)
			_stormShift[bank] = Wrap(_stormShift[bank] + delta * FarDistance / StormBanks[bank].Distance, 256f);
	}

	private void DrawFrame(On_Main.orig_DoDraw original, Main self, GameTime time)
	{
		_mountainFrame = MountainsEnabled;
		try { original(self, time); }
		finally {
			_mountainFrame = false;
			_mountainsDrawn = false;
		}
	}

	private void DrawStockMountain(On_Main.orig_DrawSurfaceBG_DrawBackMountainsLayer original, Main self, int textureIndex)
	{
		if (!_mountainsDrawn || textureIndex == Main.oceanBG)
			original(self, textureIndex);
	}

	private bool StockMountainScene()
	{
		if (_globalBackgroundStyle || Main.shimmerAlpha > 0f || Main.LocalPlayer.ZoneBeach
			|| Main.bgAlphaFarBackLayer[3] > 0f || WorldGen.remixWorldGen || WorldGen.drunkWorldGen)
			return false;

		var loader = LoaderManager.Get<SurfaceBackgroundStylesLoader>();
		loader.ChooseStyle(out int style, out _);
		if (style >= 0)
			return false;
		for (int i = loader.VanillaCount; i < Main.bgAlphaFarBackLayer.Length; i++) {
			if (Main.bgAlphaFarBackLayer[i] > 0f || Main.bgAlphaFrontLayer[i] > 0f)
				return false;
		}
		return true;
	}

	private void DrawSky(On_Main.orig_DrawStarsInBackground original, Main self, Main.SceneArea area, bool artificial)
	{
		bool draw = !artificial && !Main.gameMenu && !Main.mapFullscreen && Main.BackgroundEnabled && Enabled
			&& Main.screenPosition.Y < (Main.worldSurface + 1.0) * WorldScale.TileWorldPixels
			&& area.totalWidth > 0f && area.totalHeight > 0f && PrepareForDraw(self.GraphicsDevice);
		if (draw) {
			try { DrawGradient(area); }
			catch (Exception error) { Fail(error); }
		}
		original(self, area, artificial);
		if (draw && !_failed) {
			try {
				bool mountains = _mountainFrame && StockMountainScene() && PrepareMountains();
				DrawClouds(area, mountains);
				_mountainsDrawn |= mountains;
			}
			catch (Exception error) { Fail(error); }
		}
	}

	private void RequestMountains()
	{
		if (_mountainsRequested || !NoitaRuntime.Available)
			return;
		_mountainsRequested = true;
		try {
			var weather = XElement.Parse(NoitaRuntime.Vfs.ReadText(WeatherPath));
			_mountainNearY = ReadField(weather, "mountains_01_offset_y");
			_mountainFarY = ReadField(weather, "mountains_02_offset_y");
			for (int i = 0; i < _mountains.Length; i++) {
				_mountains[i] = NoitaRuntime.Texture1x(MountainLayers[i].Path);
				if (_mountains[i] == null)
					throw new InvalidDataException($"Missing Noita mountain layer {MountainLayers[i].Path}.");
			}
		}
		catch (Exception error) { FailMountains(error); }
	}

	private bool PrepareMountains()
	{
		if (_mountainsFailed)
			return false;
		for (int i = 0; i < _mountains.Length; i++) {
			if (_mountains[i] is not { IsLoaded: true } asset)
				return false;
			if (asset.Value.IsDisposed)
				return false;
			if (asset.Value.Width != MountainLayers[i].Width || asset.Value.Height != 512) {
				FailMountains(new InvalidDataException($"Unexpected dimensions in {MountainLayers[i].Path}."));
				return false;
			}
		}
		return true;
	}

	private void RequestAssets()
	{
		if (_requested || _failed || !NoitaRuntime.Available)
			return;
		_requested = true;
		try {
			NoitaVfs files = NoitaRuntime.Vfs;
			_palette = ReadPalette(files.ReadBytes(PalettePath));
			var weather = XElement.Parse(files.ReadText(WeatherPath));
			_weather = (ReadField(weather, "parallax_offset_y"), ReadField(weather, "clouds_01_offset_y_min"),
				ReadField(weather, "clouds_01_offset_y_max"), ReadField(weather, "clouds_02_offset_y_min"), ReadField(weather, "clouds_02_offset_y_max"));
			_farCloud = NoitaRuntime.Texture1x(FarCloudPath);
			_nearCloud = NoitaRuntime.Texture1x(NearCloudPath);
			_storm = (ReadField(weather, "storm_alpha_0"), ReadField(weather, "storm_alpha_1"),
				ReadField(weather, "storm_clouds_pos_y_0"), ReadField(weather, "storm_clouds_pos_y_1"));
			for (int bank = 0; bank < StormBanks.Length; bank++)
				_stormClouds[bank] = NoitaRuntime.Texture1x(StormBanks[bank].Path);
			if (_farCloud == null || _nearCloud == null)
				throw new InvalidDataException("The Noita sky cloud layers could not be loaded.");
		}
		catch (Exception error) { Fail(error); }
	}

	private bool PrepareForDraw(GraphicsDevice graphics)
	{
		RequestAssets();
		if (_failed || _farCloud is not { IsLoaded: true } || _nearCloud is not { IsLoaded: true })
			return false;
		try {
			if (_gradient == null) {
				if (_farCloud.Value is not { Width: 1066, Height: 512 } || _nearCloud.Value is not { Width: 1140, Height: 512 })
					throw new InvalidDataException("Unexpected dimensions in the Noita sky cloud layers.");
				CreateGradient(graphics);
			}
			if (!_worldReady) {
				var random = new Random(Main.worldID);
				_farY = MathHelper.Lerp(_weather.FarMin, _weather.FarMax, random.NextSingle());
				_nearY = MathHelper.Lerp(_weather.NearMin, _weather.NearMax, random.NextSingle());
				_windFactor = 1f + 0.5f * random.NextSingle();
				_worldReady = true;
			}
			return true;
		}
		catch (Exception error) {
			Fail(error);
			return false;
		}
	}

	private void CreateGradient(GraphicsDevice graphics)
	{
		var pixels = new HalfVector4[256];
		Vector3 dark = new(0.5f, 0.55f, 0.7f);
		for (int y = 0; y < pixels.Length; y++) {
			// Native weather_background.png is 16 px high. The shader's lerp can exceed 1.
			float uv = (y + 0.5f) * SkyHeight / (16f * pixels.Length);
			float blend = Math.Clamp(uv * 0.15f, 0f, 1.4f) - 0.05f;
			pixels[y] = new HalfVector4(new Vector4(Vector3.Lerp(dark, Vector3.One, blend), 1f));
		}
		_gradient = new Texture2D(graphics, 1, pixels.Length, false, SurfaceFormat.HalfVector4);
		_gradient.SetData(pixels);
	}

	private void DrawGradient(Main.SceneArea area)
	{
		Color color = PaletteColor(_palette[0]);
		Main.spriteBatch.Draw(_gradient, new Rectangle(0, 0, (int)area.totalWidth, (int)area.totalHeight), color);
	}

	private void DrawClouds(Main.SceneArea area, bool mountains)
	{
		float scale = area.totalHeight / SkyHeight;
		float cameraX = Main.screenPosition.X / NoitaScale.Px;
		// Terraria's own surface acts as the native cloud system's vertical origin.
		float cameraY = (Main.screenPosition.Y - (float)(Main.worldSurface * WorldScale.TileWorldPixels)) / NoitaScale.Px;
		// Terraria already eases cloudAlpha across rain start and stop.
		float rain = Math.Clamp(Main.cloudAlpha, 0f, 1f);
		float stormAlpha = Math.Clamp(MathHelper.Lerp(_storm.ClearAlpha, _storm.FullAlpha, rain), 0f, 1f);
		float stormY = MathHelper.Lerp(_storm.ClearY, _storm.FullY, rain) + _weather.Offset;
		bool storm = stormAlpha >= 1f / 255f;
		DrawCloudLayer(_farCloud.Value, PaletteColor(_palette[1]), area, scale,
			cameraX / FarDistance + _farShift, cameraY / FarDistance - _farY - _weather.Offset);
		if (storm)
			DrawStormBank(2, area, scale, cameraX, cameraY, stormY, stormAlpha);
		if (mountains)
			DrawMountainLayer(0, area, scale, cameraX, cameraY, _mountainFarY);
		DrawCloudLayer(_nearCloud.Value, PaletteColor(_palette[2]), area, scale,
			cameraX / NearDistance + _nearShift, cameraY / NearDistance - _nearY - _weather.Offset);
		if (storm)
			DrawStormBank(1, area, scale, cameraX, cameraY, stormY, stormAlpha);
		if (mountains) {
			DrawMountainLayer(1, area, scale, cameraX, cameraY, _mountainNearY);
			DrawMountainLayer(2, area, scale, cameraX, cameraY, _mountainNearY);
		}
		if (storm)
			DrawStormBank(0, area, scale, cameraX, cameraY, stormY, stormAlpha);
	}

	private void DrawMountainLayer(int index, Main.SceneArea area, float scale, float cameraX, float cameraY, float offset)
	{
		var layer = MountainLayers[index];
		// The native generic weather pass offsets each texture by projected camera translation divided by distance.
		float parallax = scale / layer.Distance;
		DrawCloudLayer(_mountains[index].Value, PaletteColor(_palette[layer.Palette]), area, scale,
			cameraX * parallax, -cameraY * parallax - offset - _weather.Offset);
	}

	private void DrawStormBank(int bank, Main.SceneArea area, float scale, float cameraX, float cameraY, float y, float alpha)
	{
		if (_stormClouds[bank] is not { IsLoaded: true } asset)
			return;
		Texture2D texture = asset.Value;
		var layer = StormBanks[bank];
		if (texture.Width != 256 || texture.Height != layer.Height)
			return;

		// The native special bank path uses projected camera translation, then clamps the bank's top at the viewport.
		float parallaxScale = scale / layer.Distance;
		DrawCloudLayer(texture, PaletteColor(_palette[3 + bank]) * alpha, area, scale,
			cameraX * parallaxScale + _stormShift[bank], -cameraY * parallaxScale - y, storm: true);
	}

	private static void DrawCloudLayer(Texture2D texture, Color color, Main.SceneArea area, float scale, float sourceX, float layerY, bool storm = false)
	{
		// Normal clouds fill the view. Native storm banks retain the texture's own height.
		float y = (storm ? Math.Min(0f, layerY) : Math.Max(layerY, SkyHeight - texture.Height)) * scale;
		float period = texture.Width * scale;
		for (float x = -Wrap(sourceX, texture.Width) * scale; x < area.totalWidth; x += period)
			Main.spriteBatch.Draw(texture, new Vector2(x, y), null, color, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
	}

	private static Color PaletteColor(Vector3[] row)
	{
		float x = DayPhase() * (row.Length - 1);
		int left = (int)x;
		return new Color(Vector3.Lerp(row[left], row[Math.Min(left + 1, row.Length - 1)], x - left));
	}

	internal Vector3 LightColor(Vector3 hostColor)
	{
		if (!_lightPaletteRequested && NoitaRuntime.Available) {
			_lightPaletteRequested = true;
			try {
				var colors = new Vector3[LightPalette.Length];
				for (int i = 0; i < colors.Length; i++) {
					string path = LightPalette[i].Path;
					byte[] png = NoitaRuntime.Vfs.ReadBytes(path);
					if (png.Length < 24 || BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)) != 1
						|| BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)) != 1)
						throw new InvalidDataException($"Expected a 1×1 Noita light palette image at {path}.");
					byte[] rgba = PngImage.Decode(png).Rgba;
					colors[i] = new Vector3(rgba[0], rgba[1], rgba[2]) / 255f;
				}
				_lightPalette = colors;
			}
			catch (Exception error) {
				Mod.Logger.Warn("Could not read the Noita sky light palette.", error);
			}
		}
		if (_lightPalette == null)
			return hostColor;

		// The native light CLUT has its own phase intervals and cosine interpolation.
		float phase = DayPhase(), start = 0f;
		for (int i = 0; i < LightPalette.Length; i++) {
			float end = LightPalette[i].End;
			if (phase <= end) {
				float t = Math.Clamp((phase - start) / (end - start), 0f, 1f);
				float blend = (1f - MathF.Cos(MathF.PI * t)) * 0.5f;
				return Vector3.Lerp(_lightPalette[i], _lightPalette[(i + 1) % LightPalette.Length], blend);
			}
			start = end;
		}
		return hostColor;
	}

	private static float DayPhase()
	{
		// Noita's palette runs noon, sunset, midnight, sunrise. Map each Terraria half-day onto it.
		float phase = Main.dayTime ? 0.75f + 0.5f * (float)(Main.time / Main.dayLength)
			: 0.25f + 0.5f * (float)(Main.time / Main.nightLength);
		return Wrap(phase, 1f);
	}

	private static float Wrap(float value, float period) => value - MathF.Floor(value / period) * period;

	private static float ReadField(XElement xml, string name)
	{
		if (float.TryParse(xml.Attribute(name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
			&& float.IsFinite(value) && Math.Abs(value) <= 4096f)
			return value;
		throw new InvalidDataException($"Invalid Noita weather field {name}.");
	}

	private static Vector3[][] ReadPalette(ReadOnlySpan<byte> bmp)
	{
		// The stock palette is uncompressed BGR24. The native pass reads rows at 20-pixel steps.
		if (bmp.Length < 54 || bmp[0] != 'B' || bmp[1] != 'M' || ReadInt(bmp, 14) != 40
			|| ReadInt(bmp, 26) != 0x00180001 || ReadInt(bmp, 30) != 0)
			throw new InvalidDataException("The Noita sky palette must be an uncompressed 24-bit BMP.");
		int offset = ReadInt(bmp, 10), width = ReadInt(bmp, 18), signedHeight = ReadInt(bmp, 22);
		if (offset < 54 || width < 2 || width > 4096 || signedHeight is < -4096 or > 4096 || Math.Abs(signedHeight) <= 180)
			throw new InvalidDataException("Invalid Noita sky palette dimensions.");
		int height = Math.Abs(signedHeight), stride = (width * 3 + 3) & ~3;
		if ((long)offset + (long)height * stride > bmp.Length)
			throw new InvalidDataException("Truncated Noita sky palette.");
		int[] rowY = { 0, 40, 60, 140, 160, 180, 80, 100, 120 };
		var rows = new Vector3[rowY.Length][];
		for (int r = 0; r < rows.Length; r++) {
			int y = signedHeight > 0 ? height - 1 - rowY[r] : rowY[r];
			int start = offset + y * stride;
			var row = new Vector3[width];
			for (int x = 0; x < width; x++) {
				int i = start + x * 3;
				row[x] = new Vector3(bmp[i + 2], bmp[i + 1], bmp[i]) / 255f;
			}
			rows[r] = row;
		}
		return rows;
	}

	private static int ReadInt(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, 4));

	private void Fail(Exception error)
	{
		_failed = true;
		Mod.Logger.Warn("Could not draw the Noita surface sky.", error);
	}

	private void FailMountains(Exception error)
	{
		_mountainsFailed = true;
		Mod.Logger.Warn("Could not draw the Noita surface mountains.", error);
	}
}
