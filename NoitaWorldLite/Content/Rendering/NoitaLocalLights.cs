using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Rendering;

/// <summary>Camera-space light RGB and temporary fog-hole alpha, plus a separate sample of the host light.</summary>
internal sealed class NoitaLocalLights(GraphicsDevice device) : IDisposable
{
	private const string LightMask = "data/temp/light_mask_inv_pow22_smoothed_center.png";
	private const int MaxSources = 256;
	private const int MaxFogMasks = 96;
	private const int MaxLightMapSide = 512;
	private readonly record struct Source(Vector2 Center, float Width, Vector3 Color);
	private readonly record struct FogMask(string File, Texture2D Texture, Rectangle Source, Vector2 Position,
		float Rotation, Vector2 Origin, Vector2 Scale, SpriteEffects Effects, Color Tint);
	private static readonly List<Source> Sources = new();
	private static readonly List<FogMask> FogMasks = new();
	private static readonly IDrawTarget MaskCollector = new FogMaskCollector();
	private static readonly BlendState MaskBlend = new() {
		ColorWriteChannels = ColorWriteChannels.Alpha,
		AlphaSourceBlend = Blend.One,
		AlphaDestinationBlend = Blend.InverseSourceAlpha
	};
	private RenderTarget2D _local;
	private Texture2D _host;
	private Color[] _hostPixels = Array.Empty<Color>();
	private uint _hostStep = uint.MaxValue;
	private int _hostLeft = int.MinValue, _hostTop = int.MinValue;
	private static uint _lightStep;

	internal static void NotifyLightTiles() => _lightStep++;

	internal static bool HasFogMasks => FogMasks.Count > 0;
	internal static int LastFogMaskDrawCount { get; private set; }
	internal static (string File, Rectangle Source, byte Alpha)? LastFogMaskDraw { get; private set; }

	internal static void WarmFogMasks()
	{
		if (!Main.dedServ) {
			_ = NoitaRuntime.Texture1x(DrawPart.TorchFogAtlas);
			_ = NoitaRuntime.Texture1x("data/particles/explosion_flare_fog_of_war_hole_small.png");
			_ = NoitaRuntime.Texture1x(DrawPart.LightFogAtlas);
			_ = NoitaRuntime.Texture1x(DrawPart.ElectricTorchFogAtlas);
			_ = NoitaRuntime.Texture1x(DrawPart.WraithFogAtlas);
			_ = NoitaRuntime.Texture1x(DrawPart.SunSeedFogAtlas);
		}
	}

	internal static void BeginFrame()
	{
		Sources.Clear();
		FogMasks.Clear();
		LastFogMaskDrawCount = 0;
		LastFogMaskDraw = null;
	}

	internal static void Submit(Vector2 position, float width, Vector3 color)
	{
		if (!ScenePostEffects.CapturesNativeLights || Sources.Count >= MaxSources || width <= 0f || !float.IsFinite(width)
			|| !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z)
			|| color == Vector3.Zero)
			return;
		Vector2 screen = position - Main.screenPosition;
		float half = width * 0.5f;
		if (screen.X + half < 0f || screen.Y + half < 0f || screen.X - half > Main.screenWidth || screen.Y - half > Main.screenHeight)
			return;
		Sources.Add(new Source(position, width, color));
	}

	internal static void SubmitFogAperture(SpriteDef sprite, RectAnimation animation, int frame, Vector2 world, float rotation,
		Vector2 scale, Color tint, bool flipX, float offsetX, float offsetY, float strength)
	{
		if (!ScenePostEffects.CapturesFog)
			return;
		int before = FogMasks.Count;
		if (before < MaxFogMasks)
			SpriteRenderer.DrawSprite(MaskCollector, sprite, animation, frame, world, rotation, scale, tint, false, flipX, offsetX, offsetY);
		if (FogMasks.Count > before)
			return;
		int width = animation?.FrameWidth ?? 0, height = animation?.FrameHeight ?? 0;
		if (width <= 0 || height <= 0) {
			if (NoitaRuntime.Image(sprite.ImageFile) is not { } image)
				return;
			(width, height) = (image.Width, image.Height);
		}
		float radius = Math.Min(Math.Abs(width * scale.X), Math.Abs(height * scale.Y)) * NoitaScale.Px * 0.5f;
		NoitaFog.RevealTemporary(world, radius, strength);
	}

	internal static void SubmitFogAperture(in DrawPart part)
	{
		if (!ScenePostEffects.CapturesFog)
			return;
		Vector2 world = new(part.X, part.Y), scale = new(part.ScaleX, part.ScaleY);
		Color tint = new() { PackedValue = part.Tint };
		int before = FogMasks.Count;
		if (before < MaxFogMasks && NoitaRuntime.Texture1x(part.Image) is { IsLoaded: true } asset)
			MaskCollector.Image(part.Image, asset.Value, new Rectangle(part.SourceX, part.SourceY, part.Width, part.Height),
				world, part.Rotation, new Vector2(part.OriginX, part.OriginY), scale, (SpriteEffects)part.Effects, tint, false);
		if (FogMasks.Count == before)
			NoitaFog.RevealTemporary(world, Math.Min(part.Width * scale.X, part.Height * scale.Y) * 0.5f, tint.A / 255f);
	}

	// Resolve frame cropping, mirroring and anchoring through the regular sprite path, without painting the world.
	private sealed class FogMaskCollector : IDrawTarget
	{
		public bool Remote => false;

		public void Image(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin,
			Vector2 scale, SpriteEffects effects, Color tint, bool lit, bool solid = false)
		{
			if (texture == null || texture.IsDisposed || tint.A == 0 || scale.X == 0f || scale.Y == 0f
				|| !float.IsFinite(world.X) || !float.IsFinite(world.Y) || !float.IsFinite(rotation)
				|| !float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(scale.X) || !float.IsFinite(scale.Y))
				return;
			Rectangle frame = source ?? texture.Bounds;
			if (frame.Width <= 0 || frame.Height <= 0 || !texture.Bounds.Contains(frame))
				return;
			FogMasks.Add(new FogMask(file, texture, frame, world, rotation, origin, scale, effects, tint));
		}

		public void Quad(Vector2 world, float rotation, Vector2 origin, Vector2 size, Color tint, bool lit) { }
		public void Texture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false) { }
		public void Light(Vector2 world, Vector3 color) { }
		public void XRay(Vector2 world, float radius) { }
	}

	internal Texture2D RenderLocal(SpriteBatch batch, int width, int height, Matrix worldToScreen)
	{
		Texture2D lightMask = Sources.Count > 0 && NoitaRuntime.Texture1x(LightMask) is { IsLoaded: true } mask ? mask.Value : null;
		if (lightMask == null && !HasFogMasks)
			return null;
		const int pixel = WorldScale.WorldPixelsPerNoitaPixel;
		int w = (width + pixel - 1) / pixel, h = (height + pixel - 1) / pixel;
		if (_local == null || _local.Width != w || _local.Height != h) {
			_local?.Dispose();
			_local = new RenderTarget2D(device, w, h, false, SurfaceFormat.HalfVector4, DepthFormat.None);
		}
		device.SetRenderTarget(_local);
		device.Clear(Color.Transparent);
		Matrix worldToLight = worldToScreen * Matrix.CreateScale(w / (float)width, h / (float)height, 1f);
		try {
			if (lightMask != null)
				DrawLights(batch, lightMask, worldToLight);
			if (HasFogMasks)
				DrawFogMasks(batch, worldToLight);
		}
		finally {
			device.SetRenderTarget(null);
		}
		return _local;
	}

	private static void DrawLights(SpriteBatch batch, Texture2D image, Matrix worldToLight)
	{
		batch.Begin(SpriteSortMode.Deferred, SpriteRenderer.AdditiveBlend, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullNone, null, worldToLight);
		try {
			Vector2 origin = new(image.Width * 0.5f, image.Height * 0.5f);
			foreach (Source source in Sources)
				batch.Draw(image, source.Center, null, new Color(source.Color), 0f, origin,
					new Vector2(source.Width / image.Width, source.Width / image.Height), SpriteEffects.None, 0f);
		}
		finally { batch.End(); }
	}

	private static void DrawFogMasks(SpriteBatch batch, Matrix worldToLight)
	{
		batch.Begin(SpriteSortMode.Deferred, MaskBlend, SamplerState.LinearClamp,
			DepthStencilState.None, RasterizerState.CullNone, null, worldToLight);
		try {
			foreach (FogMask mask in FogMasks)
				batch.Draw(mask.Texture, mask.Position, mask.Source, mask.Tint, mask.Rotation, mask.Origin, mask.Scale, mask.Effects, 0f);
		}
		finally { batch.End(); }
		LastFogMaskDrawCount = FogMasks.Count;
		FogMask last = FogMasks[^1];
		LastFogMaskDraw = (last.File, last.Source, last.Tint.A);
	}

	internal Texture2D SampleHost(int width, int height, Matrix worldToScreen, out Vector4 uvTransform)
	{
		uvTransform = default;
		if (MathF.Abs(worldToScreen.M12) > 0.0001f || MathF.Abs(worldToScreen.M21) > 0.0001f)
			return null;
		Matrix inverse = Matrix.Invert(worldToScreen);
		const int tile = WorldScale.TileWorldPixels;
		Vector2 first = Vector2.Transform(Vector2.Zero, inverse) / tile;
		Vector2 last = Vector2.Transform(new Vector2(width, height), inverse) / tile;
		Vector2 min = Vector2.Min(first, last), max = Vector2.Max(first, last);
		if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(max.X) || !float.IsFinite(max.Y)
			|| max.X - min.X > MaxLightMapSide - 4 || max.Y - min.Y > MaxLightMapSide - 4)
			return null;
		int left = (int)MathF.Floor(min.X) - 1, top = (int)MathF.Floor(min.Y) - 1;
		int w = (int)MathF.Ceiling(max.X - min.X) + 3, h = (int)MathF.Ceiling(max.Y - min.Y) + 3;
		uvTransform = new Vector4((last.X - first.X) / w, (last.Y - first.Y) / h, (first.X - left) / w, (first.Y - top) / h);
		bool sizeChanged = _host == null || _host.IsDisposed || _host.Width != w || _host.Height != h;
		if (!sizeChanged && _hostStep == _lightStep && _hostLeft == left && _hostTop == top)
			return _host;
		bool changed = sizeChanged;
		if (sizeChanged) {
			_host?.Dispose();
			_host = new Texture2D(device, w, h);
			_hostPixels = new Color[w * h];
		}
		for (int y = 0; y < h; y++) {
			for (int x = 0; x < w; x++) {
				int i = y * w + x;
				Color sample = Lighting.GetColor(left + x, top + y);
				changed |= sample != _hostPixels[i];
				_hostPixels[i] = sample;
			}
		}
		if (changed)
			_host.SetData(_hostPixels);
		_hostStep = _lightStep;
		_hostLeft = left;
		_hostTop = top;
		return _host;
	}

	public void Dispose()
	{
		BeginFrame();
		_local?.Dispose();
		_host?.Dispose();
	}
}
