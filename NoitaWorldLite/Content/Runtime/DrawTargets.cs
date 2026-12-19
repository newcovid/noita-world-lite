using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Rendering;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.GameContent;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Where entity drawables draw (MP S3): the screen (<see cref="ScreenTarget"/>), or a list of pieces a server sends to its
/// clients (<see cref="PartRecorder"/>), so a remote client sees what the owner's drawing code puts on the screen. Tints
/// come without lighting; a lit piece takes the light where it is drawn (<paramref name="world"/>). A solid piece is a
/// dynamic rigid body's image: a remote client's player stands on it.
/// </summary>
public interface IDrawTarget
{
	/// <summary>Recording for remote clients: pieces clients get another way are skipped (stamped bodies are matter cells there).</summary>
	bool Remote { get; }

	/// <summary>A region of a Noita image (data/…png) at a world position; scale in world pixels per image pixel.</summary>
	void Image(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool solid = false);

	/// <summary>A solid rectangle (rope segments): <paramref name="size"/> in world pixels, origin as a fraction of it.</summary>
	void Quad(Vector2 world, float rotation, Vector2 origin, Vector2 size, Color tint, bool lit);

	/// <summary>A picture made at run time (ground falling as a body); remote clients get its pixels once.</summary>
	void Texture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false);

	/// <summary>A generated rigid-body picture with the narrow sampling rim.</summary>
	void BodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false)
		=> Texture(image, world, rotation, origin, scale, tint, lit, solid);

	void NormalBodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint,
		bool lit, bool solid, NormalBodyStyle style) => BodyTexture(image, world, rotation, origin, scale, tint, lit, solid);

	/// <summary>Light an entity gives (Terraria's AddLight colour); the owner adds it while updating, remote clients from the record.</summary>
	void Light(Vector2 world, Vector3 color);

	/// <summary>Also carry the native mask's width in world pixels and its ungraded RGB.</summary>
	void NativeLight(Vector2 world, Vector3 host, float width, Vector3 color) => Light(world, host);
	void BlinkingLight(Vector2 world, Vector3 host, float width, Vector3 color, LightBlinkHistory history) =>
		NativeLight(world, history.Lit ? host : Vector3.Zero, width, history.Lit ? color : Vector3.Zero);

	/// <summary>A local map reveal and visible-area light circle, radius in Terraria pixels.</summary>
	void XRay(Vector2 world, float radius);
}

/// <summary>
/// A picture the server (or single player) made at run time: its pixels, a texture made where it is drawn (a dedicated
/// server has no graphics device), and the name remote clients know it by (<see cref="RuntimeImages"/>).
/// </summary>
public sealed class RuntimeImage : IDisposable
{
	private static int _next;
	private Texture2D _texture, _bodyTexture;
	private byte[] _sent;
	private bool _encoded;
	private NormalImageDisplay _normalDisplay;

	/// <summary>Live pictures by name (a server finds the pixels to send by it).</summary>
	public static readonly Dictionary<string, RuntimeImage> Live = new(StringComparer.Ordinal);

	public string Path { get; }
	public int Width { get; }
	public int Height { get; }
	/// <summary>Packed colours (Color.PackedValue), row by row.</summary>
	public uint[] Rgba { get; }
	public NormalImageSurface Surface { get; }

	public RuntimeImage(int width, int height, uint[] rgba, NormalImageSurface surface = null)
	{
		Width = width;
		Height = height;
		Rgba = rgba;
		Surface = surface;
		Path = RuntimeImages.Path(++_next);
		lock (Live)
			Live[Path] = this;
	}

	/// <summary>The pixels as remote clients get them; null when the picture is too large to send.</summary>
	public byte[] Encoded
	{
		get {
			if (!_encoded) {
				_encoded = true;
				_sent = RuntimeImages.Encode(Width, Height, Rgba, Surface);
			}
			return _sent;
		}
	}

	public Texture2D Texture
	{
		get {
			if (_texture == null && !Main.dedServ) {
				var colors = new Color[Rgba.Length];
				for (int i = 0; i < colors.Length; i++)
					colors[i] = new Color { PackedValue = Rgba[i] };
				_texture = new Texture2D(Main.instance.GraphicsDevice, Width, Height);
				_texture.SetData(colors);
			}
			return _texture;
		}
	}

	internal Texture2D BodyTexture
	{
		get {
			if (Main.dedServ || Width is < 1 or > RuntimeImages.MaxSide || Height is < 1 or > RuntimeImages.MaxSide ||
				Rgba.Length > RuntimeImages.MaxPixels)
				return null;
			if (_bodyTexture == null || _bodyTexture.IsDisposed)
				_bodyTexture = CreateBodyTexture(Width, Height, Rgba);
			return _bodyTexture;
		}
	}

	internal static Texture2D CreateBodyTexture(int width, int height, uint[] rgba)
	{
		int stride = width + 2;
		var pixels = new uint[stride * (height + 2)];
		uint At(int x, int y) => (uint)x < (uint)width && (uint)y < (uint)height ? rgba[y * width + x] : 0u;
		// Use the same straight-RGB expansion as the matter grid, including a transparent texel outside each side.
		for (int y = -1; y <= height; y++) {
			for (int x = -1; x <= width; x++) {
				uint pixel = At(x, y);
				pixels[(y + 1) * stride + x + 1] = pixel >> 24 != 0 ? pixel
					: MatterPixelColors.ExpandTransparent(At(x - 1, y), At(x + 1, y), At(x, y - 1), At(x, y + 1));
			}
		}
		var texture = new Texture2D(Main.instance.GraphicsDevice, stride, height + 2);
		texture.SetData(pixels);
		return texture;
	}

	public static RuntimeImage Find(string path)
	{
		lock (Live)
			return Live.GetValueOrDefault(path);
	}

	internal NormalImageDisplay NormalDisplay => Surface == null ? null : _normalDisplay ??= new(Width, Height, Rgba, Surface);

	public void Dispose()
	{
		lock (Live)
			Live.Remove(Path);
		DisposeResources();
	}

	private void DisposeResources()
	{
		_normalDisplay?.Dispose(); _normalDisplay = null;
		Texture2D texture = _texture, bodyTexture = _bodyTexture;
		_texture = _bodyTexture = null;
		if (texture != null || bodyTexture != null) {
			if (ReLogic.Content.AssetRepository.IsMainThread) {
				texture?.Dispose();
				bodyTexture?.Dispose();
			}
			else {
				EnqueueDispose(texture, bodyTexture);
			}
		}
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static void EnqueueDispose(Texture2D texture, Texture2D bodyTexture) =>
		Main.QueueMainThreadAction(() => { texture?.Dispose(); bodyTexture?.Dispose(); });

	public static void Clear()
	{
		RuntimeImage[] snapshot;
		lock (Live) {
			if (Live.Count == 0) return;
			snapshot = new RuntimeImage[Live.Count];
			Live.Values.CopyTo(snapshot, 0);
			Live.Clear();
		}
		foreach (RuntimeImage image in snapshot)
			image.DisposeResources();
	}
}

public sealed class ScreenTarget : IDrawTarget
{
	private static readonly ScreenTarget Shared = new();
	private SpriteBatch _sb;
	private bool _pixelFilter;
	private List<SpriteParticleCoverage.Submission> _coverage;
	private Color _coverageTint;
	private bool _deferColor;
	private bool _additive;
	private bool _entityAlbedo;
	private bool _gridRear;
	private bool _recordBodyOccluder;

	public static ScreenTarget For(SpriteBatch sb) => For(sb, false);

	internal static ScreenTarget For(SpriteBatch sb, bool pixelFilter, List<SpriteParticleCoverage.Submission> coverage = null,
		Color coverageTint = default, bool deferColor = false, bool additive = false, bool entityAlbedo = false, bool gridRear = false,
		bool recordBodyOccluder = true)
	{
		Shared._sb = sb;
		Shared._pixelFilter = pixelFilter;
		Shared._coverage = coverage;
		Shared._coverageTint = coverageTint;
		Shared._deferColor = deferColor;
		Shared._additive = additive;
		Shared._entityAlbedo = entityAlbedo;
		Shared._gridRear = gridRear;
		Shared._recordBodyOccluder = recordBodyOccluder;
		return Shared;
	}

	public bool Remote => false;

	internal static Color Light(Color tint, Vector2 world, bool lit)
	{
		if (!lit)
			return tint;
		// Terraria's MultiplyRGB creates an opaque Color. The sprite tint carries authored coverage.
		Color shaded = tint.MultiplyRGB(WorldLight.At(world));
		shaded.A = tint.A;
		return shaded;
	}

	public void Image(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool solid = false)
	{
		if (EntityAlbedo(texture, source ?? texture.Bounds, world, rotation, origin, scale, effects, tint, 0f, lit, spriteCoverage: true)) return;
		BodyOccluder(texture, source ?? texture.Bounds, world, rotation, origin, scale, effects, tint, 0f);
		_sb.Draw(texture, world - Main.screenPosition, source, Light(tint, world, lit), rotation, origin, scale, effects, 0);
	}

	private bool EntityAlbedo(Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, float marker, bool lit, bool spriteCoverage = false)
	{
		if (!_entityAlbedo || !_pixelFilter || _deferColor || EntitySystem.SharedSpritePixelFilter is not { } shader) return false;
		var mask = new Color(_additive ? 255 : 0, 0, 0, (int)tint.A);
		var sprite = new SpriteParticleCoverage.Submission(texture, source, world - Main.screenPosition, rotation, origin, scale, effects,
			marker, mask, tint, Additive: _additive, Premultiplied: true, NativeSpriteCoverage: spriteCoverage, Lit: lit);
		return _gridRear ? ScenePostEffects.RecordGridRearAlbedo(sprite, shader) : ScenePostEffects.RecordForegroundAlbedo(sprite, shader);
	}

	private void BodyOccluder(Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects,
		Color tint, float marker)
	{
		if (!_recordBodyOccluder || !_pixelFilter || _additive || _deferColor) return;
		ScenePostEffects.RecordNormalBodyOccluder(new(texture, source, world - Main.screenPosition, rotation, origin, scale, effects, marker,
			new Color((byte)255, (byte)255, (byte)255, tint.A), tint));
	}

	internal void DefaultSprite(string file, Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool nativeCoverage = false)
	{
		Vector2 position = world - Main.screenPosition;
		float depth = _pixelFilter ? SpritePixelFilter.Mark(file, texture, source) : 0f;
		if (EntityAlbedo(texture, source, world, rotation, origin, scale, effects, tint, depth, lit, spriteCoverage: true)) return;
		if (!nativeCoverage) BodyOccluder(texture, source, world, rotation, origin, scale, effects, tint, depth);
		if (!_deferColor)
			_sb.Draw(texture, position, source, Light(tint, world, lit), rotation, origin, scale, effects, depth);
		_coverage?.Add(new(texture, source, position, rotation, origin, scale, effects, depth, _coverageTint, tint));
		if (nativeCoverage && _pixelFilter && EntitySystem.SharedSpritePixelFilter is { } shader) {
			// Green accumulates squared alpha. Red suppresses the alpha-over union for additive sprites.
			var maskTint = new Color(_additive ? 255 : 0, 0, 0, (int)tint.A);
			ScenePostEffects.RecordEntityCoverage(new(texture, source, position, rotation, origin, scale, effects, depth, maskTint), shader);
		}
	}

	internal void SmoothSprite(string file, Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit)
	{
		float marker = _pixelFilter ? SpritePixelFilter.MarkSmooth(file, texture, source) : 0f;
		if (EntityAlbedo(texture, source, world, rotation, origin, scale, effects, tint, marker, lit, spriteCoverage: true)) return;
		BodyOccluder(texture, source, world, rotation, origin, scale, effects, tint, marker);
		_sb.Draw(texture, world - Main.screenPosition, source, Light(tint, world, lit), rotation, origin, scale, effects, marker);
	}

	internal bool FlashSprite(string file, Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color color)
	{
		if (!_pixelFilter)
			return false;
		float marker = SpritePixelFilter.MarkFlash(file, texture, source);
		if (EntityAlbedo(texture, source, world, rotation, origin, scale, effects, color, marker, lit: false, spriteCoverage: true)) return true;
		BodyOccluder(texture, source, world, rotation, origin, scale, effects, color, marker);
		_sb.Draw(texture, world - Main.screenPosition, source, color, rotation, origin, scale, effects, marker);
		return true;
	}

	public void Quad(Vector2 world, float rotation, Vector2 origin, Vector2 size, Color tint, bool lit)
	{
		var texture = TextureAssets.MagicPixel.Value;
		var source = new Rectangle(0, 0, 1, 1);
		if (EntityAlbedo(texture, source, world, rotation, origin, size, SpriteEffects.None, tint, 0f, lit)) return;
		BodyOccluder(texture, source, world, rotation, origin, size, SpriteEffects.None, tint, 0f);
		_sb.Draw(texture, world - Main.screenPosition, source, Light(tint, world, lit), rotation, origin, size, SpriteEffects.None, 0);
	}

	public void Texture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false)
	{
		if (image.Texture is { } texture)
			Picture(texture, texture.Bounds, world, rotation, origin, scale, tint, lit);
	}

	public void BodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false)
	{
		if (_pixelFilter && image.BodyTexture is { } texture)
			BodyPicture(texture, world, rotation, origin, scale, tint, lit);
		else
			Texture(image, world, rotation, origin, scale, tint, lit, solid);
	}

	public void NormalBodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint,
		bool lit, bool solid, NormalBodyStyle style)
	{
		var display = image.NormalDisplay;
		if (display == null) { BodyTexture(image, world, rotation, origin, scale, tint, lit, solid); return; }
		display.Prepare(rotation, style, world / NoitaScale.Px, origin);
		NormalBodyPicture(display, world, rotation, origin, scale, tint, lit);
	}

	internal void NormalBodyPicture(NormalImageDisplay display, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit)
	{
		if (display.Texture(_pixelFilter) is not { } texture) return;
		world = display.WorldPosition; rotation = 0; origin = Vector2.Zero;
		float marker = _pixelFilter ? SpritePixelFilter.MarkBody(texture) : 0f;
		if (lit && _pixelFilter && ScenePostEffects.RecordNormalBodyAlbedo(new(texture, texture.Bounds, world - Main.screenPosition,
			rotation, origin + display.ColorOrigin, scale, SpriteEffects.None, marker, Color.White, tint), EntitySystem.SharedSpritePixelFilter)) return;
		Picture(texture, texture.Bounds, world, rotation, origin + display.ColorOrigin, scale, tint, lit, marker);
	}

	internal void BodyPicture(Texture2D texture, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit) =>
		Picture(texture, texture.Bounds, world, rotation, origin + Vector2.One, scale, tint, lit, SpritePixelFilter.MarkBody(texture));

	internal bool PixelSprite(RuntimeImage image, Vector2 world, Vector2 origin, Vector2 scale, Color tint, bool touched)
	{
		float marker = _pixelFilter ? SpritePixelFilter.MarkPixelSprite(image.Width, image.Height) : 0f;
		if (marker == 0f || image.Texture is not { } texture)
			return false;
		DrawPixelSprite(texture, world, origin, scale, tint, touched, marker);
		return true;
	}

	internal void PixelSpritePicture(Texture2D texture, Vector2 world, Vector2 origin, Vector2 scale, Color tint, bool touched) =>
		DrawPixelSprite(texture, world, origin, scale, tint, touched, SpritePixelFilter.MarkPixelSprite(texture.Width, texture.Height));

	private void DrawPixelSprite(Texture2D texture, Vector2 world, Vector2 origin, Vector2 scale, Color tint, bool touched, float marker) =>
		Picture(texture, texture.Bounds, world, 0f, origin, scale, tint, lit: true, marker, lightAtCenter: touched);

	/// <summary>
	/// A picture made at run time (a body's pixels), lit where its middle is: its pivot can lie well inside the ground,
	/// where it would read as dark.
	/// </summary>
	public void Picture(Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit)
		=> Picture(texture, source, world, rotation, origin, scale, tint, lit, 0f);

	private void Picture(Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit,
		float marker, bool lightAtCenter = true)
	{
		if (EntityAlbedo(texture, source, world, rotation, origin, scale, SpriteEffects.None, tint, marker, lit)) return;
		BodyOccluder(texture, source, world, rotation, origin, scale, SpriteEffects.None, tint, marker);
		Vector2 d = (new Vector2(source.Width / 2f, source.Height / 2f) - origin) * scale;
		float c = MathF.Cos(rotation), s = MathF.Sin(rotation);
		Vector2 middle = world + new Vector2(c * d.X - s * d.Y, s * d.X + c * d.Y);
		_sb.Draw(texture, world - Main.screenPosition, source, Light(tint, lightAtCenter ? middle : world, lit), rotation, origin, scale, SpriteEffects.None, marker);
	}

	public void Light(Vector2 world, Vector3 color) { }
	public void XRay(Vector2 world, float radius) { }
}

/// <summary>Collects an entity's pieces for remote clients; <see cref="Glow"/> marks the drawable being recorded.</summary>
public sealed class PartRecorder : IDrawTarget
{
	public readonly List<DrawPart> Parts = new();
	internal readonly List<(int Index, uint Tint, bool Invisible, SpriteStainLayout Layout, SpriteStains Pixels)> StainParts = new();
	public bool Glow;
	public RigidPickTier PickTier;
	private byte? _fogApertureKind;

	public bool Remote => true;

	private byte Flags(bool lit, bool solid = false) =>
		(byte)((lit ? DrawPart.Lit : 0) | (Glow ? DrawPart.Glow : 0) | (solid ? DrawPart.Solid : 0));

	private RigidPickTier EffectivePickTier(DrawPictureKind picture) =>
		Glow || _fogApertureKind.HasValue || picture is not (DrawPictureKind.Ordinary or DrawPictureKind.Body or DrawPictureKind.NormalBody)
			? RigidPickTier.None
			: PickTier;

	public void Image(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool solid = false) =>
		RecordImage(file, texture, source, world, rotation, origin, scale, effects, tint, lit, solid, DrawPictureKind.Ordinary);

	internal void DefaultSprite(string file, Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit) =>
		RecordImage(file, texture, source, world, rotation, origin, scale, effects, tint, lit, false, DrawPictureKind.DefaultSprite);

	internal void SmoothSprite(string file, Texture2D texture, Rectangle source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit) =>
		RecordImage(file, texture, source, world, rotation, origin, scale, effects, tint, lit, false, DrawPictureKind.SmoothSprite);

	private void RecordImage(string file, Texture2D texture, Rectangle? source, Vector2 world, float rotation, Vector2 origin, Vector2 scale,
		SpriteEffects effects, Color tint, bool lit, bool solid, DrawPictureKind picture)
	{
		if (file == null || Parts.Count >= DrawPart.MaxParts)
			return;
		Rectangle src = source ?? new Rectangle(0, 0, texture?.Width ?? 0, texture?.Height ?? 0);
		if (src.Width <= 0 || src.Height <= 0) {
			// a dedicated server loads no textures: the image's own size
			if (NoitaRuntime.Image(file) is not { } img)
				return;
			src = new Rectangle(0, 0, img.Width, img.Height);
		}
		DrawPictureKind targetPicture = _fogApertureKind.HasValue ? DrawPictureKind.FogAperture : picture;
		var part = new DrawPart(file, (short)src.X, (short)src.Y, (ushort)src.Width, (ushort)src.Height, world.X, world.Y, rotation,
			origin.X, origin.Y, scale.X, scale.Y, (byte)effects, tint.PackedValue, _fogApertureKind.HasValue ? (byte)0 : Flags(lit, solid),
			Picture: targetPicture, PickTier: EffectivePickTier(targetPicture));
		if (picture == DrawPictureKind.SmoothSprite && !part.ValidSmoothSprite ||
			picture == DrawPictureKind.DefaultSprite && !part.ValidDefaultSprite)
			part = part with { Picture = DrawPictureKind.Ordinary, PickTier = EffectivePickTier(DrawPictureKind.Ordinary) };
		if (_fogApertureKind is not byte kind || part.ValidFogAperture(kind))
			Parts.Add(part);
	}

	internal void FogAperture(byte kind, SpriteDef sprite, RectAnimation animation, int frame, Vector2 position, float rotation, Vector2 scale,
		Color tint, bool flipX, float offsetX, float offsetY)
	{
		_fogApertureKind = kind;
		try { SpriteRenderer.DrawSprite(this, sprite, animation, frame, position, rotation, scale, tint, false, flipX, offsetX, offsetY); }
		finally { _fogApertureKind = null; }
	}

	public void Quad(Vector2 world, float rotation, Vector2 origin, Vector2 size, Color tint, bool lit)
	{
		if (Parts.Count < DrawPart.MaxParts)
			Parts.Add(new(null, 0, 0, 1, 1, world.X, world.Y, rotation, origin.X, origin.Y, size.X, size.Y, 0, tint.PackedValue, Flags(lit)));
	}

	public void Texture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false)
		=> RecordTexture(image, world, rotation, origin, scale, tint, Flags(lit, solid));

	public void BodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, bool lit, bool solid = false)
		=> RecordTexture(image, world, rotation, origin, scale, tint, Flags(lit, solid), Glow ? DrawPictureKind.Ordinary : DrawPictureKind.Body);

	public void NormalBodyTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint,
		bool lit, bool solid, NormalBodyStyle style)
	{
		int before = Parts.Count;
		RecordTexture(image, world, rotation, origin, scale, tint, Flags(lit, solid), DrawPictureKind.NormalBody);
		if (Parts.Count > before) Parts[^1] = Parts[^1] with { NormalStyle = style };
	}

	internal void PixelSprite(RuntimeImage image, Vector2 world, Vector2 origin, Vector2 scale, Color tint) =>
		RecordTexture(image, world, 0f, origin, scale, tint, DrawPart.Lit, DrawPictureKind.PixelSprite);

	internal bool PixelSprite(string file, Vector2 world, Vector2 origin, Vector2 scale, Color tint)
	{
		if (string.IsNullOrEmpty(file) || !EntityFrame.SafeImage(file) || NoitaRuntime.Image(file) is not { } png ||
			!DrawPart.FullPictureSize(png.Width, png.Height))
			return false;
		if (Parts.Count < DrawPart.MaxParts)
			Parts.Add(new(file, 0, 0, (ushort)png.Width, (ushort)png.Height, world.X, world.Y, 0f, origin.X, origin.Y, scale.X, scale.Y,
				0, tint.PackedValue, DrawPart.Lit, Picture: DrawPictureKind.PixelSprite));
		return true;
	}

	private void RecordTexture(RuntimeImage image, Vector2 world, float rotation, Vector2 origin, Vector2 scale, Color tint, byte flags,
		DrawPictureKind picture = DrawPictureKind.Ordinary)
	{
		// a picture too large to send is not shown remotely
		if (Parts.Count < DrawPart.MaxParts && image.Encoded != null)
			Parts.Add(new(image.Path, 0, 0, (ushort)image.Width, (ushort)image.Height, world.X, world.Y, rotation, origin.X, origin.Y,
				scale.X, scale.Y, 0, tint.PackedValue, flags, Picture: picture, PickTier: EffectivePickTier(picture)));
	}

	public void XRay(Vector2 world, float radius)
	{
		if (Parts.Count < DrawPart.MaxParts)
			Parts.Add(new(null, 0, 0, 1, 1, world.X, world.Y, 0, 0, 0, radius, 0, 0, 0, DrawPart.XRay));
	}

	public void Light(Vector2 world, Vector3 color) => NativeLight(world, color, 0f, Vector3.Zero);

	public void NativeLight(Vector2 world, Vector3 host, float width, Vector3 color) => RecordLight(world, host, width, color, default);

	public void BlinkingLight(Vector2 world, Vector3 host, float width, Vector3 color, LightBlinkHistory history) =>
		RecordLight(world, host, width, color, history);

	private void RecordLight(Vector2 world, Vector3 host, float width, Vector3 color, LightBlinkHistory history)
	{
		if (Parts.Count >= DrawPart.MaxParts || !float.IsFinite(world.X) || !float.IsFinite(world.Y))
			return;
		static uint Hundredths(float v) => float.IsFinite(v) ? (uint)Math.Clamp(MathF.Round(v * 100), 0, 255) : 0u;
		uint tint = Hundredths(host.X) | Hundredths(host.Y) << 8 | Hundredths(host.Z) << 16 | 0xFF000000u;
		var part = new DrawPart(null, 0, 0, 1, 1, world.X, world.Y, 0, color.X, color.Y, width, color.Z, 0, tint, DrawPart.Light);
		if (part.HasNativeLight && history.Count != 0) {
			Parts.Add(part with {
				Picture = DrawPictureKind.BlinkingLight, SourceX = (short)(history.Tick & LightBlinkHistory.TickMask),
				SourceY = history.Bits, Width = (ushort)history.Count,
			});
			return;
		}
		if (history.Count != 0 && !history.Lit)
			part = part with { Tint = 0xFF000000u };
		Parts.Add(part.HasNativeLight ? part : part with { OriginX = 0f, OriginY = 0f, ScaleX = 0f, ScaleY = 0f });
	}
}
