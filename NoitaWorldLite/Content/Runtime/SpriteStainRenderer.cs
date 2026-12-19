using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Projects creature stains through the installed sprite's generated reference-pose UV map.</summary>
public sealed class SpriteStainRenderer : ModSystem
{
	private const int MaxFrameSide = SpriteStainLayout.MaxSide, MaxFrames = 128, MaxPoses = 256;
	private const string MapRoot = "data/generated/sprite_uv_maps/";
	/// <summary>Display-only material values owned by one complete late view.</summary>
	internal sealed class Palette
	{
		private readonly Dictionary<ushort, LateSpriteStainMaterial> _entries = new();
		internal Palette(IEnumerable<LateSpriteStainMaterial> entries)
		{
			ArgumentNullException.ThrowIfNull(entries);
			foreach (var entry in entries)
				if (entry.Material == 0 || !_entries.TryAdd(entry.Material, entry))
					throw new InvalidDataException("sprite stain display palette");
		}
		internal bool TryGet(ushort material, out LateSpriteStainMaterial entry) => _entries.TryGetValue(material, out entry);
	}

	private readonly struct DisplayMaterials
	{
		private readonly NoitaMaterials _rules;
		private readonly Palette _palette;
		internal DisplayMaterials(NoitaMaterials rules) { _rules = rules; _palette = null; }
		internal DisplayMaterials(Palette palette) { _rules = null; _palette = palette; }
		internal bool Available => _rules != null || _palette != null;
		internal Palette Identity => _palette;
		internal bool TryGet(ushort material, out LateSpriteStainMaterial entry)
		{
			if (_palette != null) return _palette.TryGet(material, out entry);
			entry = default;
			if (_rules == null || material >= _rules.LiquidStains.Length) return false;
			entry = new(material, _rules.Table.Color[material], _rules.LiquidStains[material]);
			return true;
		}
	}
	private sealed record Pose(PngImage Sprite, PngImage Map, Rectangle Bounds, bool MaskReference);
	private sealed class Frame
	{
		internal Texture2D Texture;
		internal Color[] Colors;
		internal uint[] StagedAtlas;
		internal int AtlasSlot = -1;
		internal bool AtlasHasStains;
		internal Pose Pose;
		internal SpriteStains Stains;
		internal Rectangle Source;
		internal SpriteStainLayout Layout;
		internal uint Version;
		internal bool Invisible;
		internal Palette Palette;
		internal ulong Used;
	}
	private static readonly Dictionary<string, Pose> WormPoses = new(StringComparer.Ordinal);
	private static NoitaVfs _wormVfs;
	private readonly Dictionary<(string Image, Rectangle Bounds, bool Mina), Pose> _poses = new();
	private readonly Dictionary<object, Frame> _frames = new();
	private readonly List<object> _expired = new();
	private readonly bool[] _atlasSlots = new bool[MaxFrames];

	public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

	internal static Texture2D MappedFrame(SpriteBehaviour sprite, Rectangle source, bool invisible)
	{
		if (sprite.Entity is not CreatureProxy owner)
			return null;
		if (EntitySpriteStain.WormEntity(owner.FilePath) != WormStainFamily.None) {
			var (pixels, segmentLayout, visible) = Stains.RenderSegmentStains(sprite);
			return visible ? ModContent.GetInstance<SpriteStainRenderer>().GetFrame(sprite, sprite.Def.ImageFile,
				source, pixels, pixels.Revision, segmentLayout, invisible) : null;
		}
		var (stains, version) = Stains.RenderStains(owner);
		return stains != null && TryLayout(sprite, owner, out SpriteStainLayout layout)
			? ModContent.GetInstance<SpriteStainRenderer>().GetFrame(sprite, sprite.Def.ImageFile, source, stains, version, layout, invisible)
			: null;
	}

	internal static Texture2D MinaFrame(object owner, Player player, WitchSprite witch, Rectangle source,
		SpriteStains stains, uint version, bool invisible)
	{
		if (witch.Body.Get(WitchSprite.Stand) is not { } standing)
			return null;
		var (x, y, width, height) = standing.Frame(0);
		var (offsetX, offsetY) = witch.Origin(standing);
		Vector2 hitbox = new Vector2(player.width, player.height) / WitchSprite.Scale;
		// The stable standing frame maps onto the existing gameplay grid in costume-pixel units.
		Vector2 anchor = new(hitbox.X / 2f - offsetX, hitbox.Y - witch.FeetBelowHotspot - witch.GroundLift(standing, 0) - offsetY);
		var layout = new SpriteStainLayout(x, y, width, height, anchor.X, anchor.Y, hitbox.X, hitbox.Y, true);
		return ModContent.GetInstance<SpriteStainRenderer>().GetFrame(owner, witch.Body.ImageFile, source, stains,
			version, layout, invisible, mina: true);
	}

	internal static Texture2D RemoteFrame(object owner, string image, Rectangle source, in EntitySpriteStain stain, bool invisible) =>
		ModContent.GetInstance<SpriteStainRenderer>().GetFrame(owner, image, source, stain.Pixels, stain.Tick, stain.Layout, invisible);

	internal static Texture2D SnapshotFrame(object owner, string image, Rectangle source, SpriteStains stains, uint version,
		in SpriteStainLayout layout, bool invisible, Palette palette) =>
		ModContent.GetInstance<SpriteStainRenderer>().GetFrameWithMaterials(owner, image, source, stains, version,
			layout, invisible, new DisplayMaterials(palette));

	internal static bool TryLayout(SpriteBehaviour sprite, CreatureProxy owner, out SpriteStainLayout layout)
	{
		layout = default;
		if (owner.First("SpriteStainsComponent") is not { } settings)
			return false;
		if (SelectedSprite(owner, settings) != sprite || !TryReference(sprite, out var reference, out var bounds))
			return false;
		var (x, y, width, height) = (bounds.X, bounds.Y, bounds.Width, bounds.Height);
		if (Stains.UsesReference(owner, sprite)) {
			layout = new(x, y, width, height, 0, 0, width, height, settings.B("fade_stains_towards_srite_top", true));
			return true;
		}
		Vector2 offset = sprite.StainAnchor(reference);
		Vector2 hitbox = new Vector2(owner.Npc.width, owner.Npc.height) / NoitaScale.Px;
		Vector2 anchor = owner.OriginFromCenter + hitbox / 2f - offset;
		layout = new(x, y, width, height, anchor.X, anchor.Y, hitbox.X, hitbox.Y, settings.B("fade_stains_towards_srite_top", true));
		return true;
	}

	internal static SpriteBehaviour SelectedSprite(NoitaEntity owner, NoitaComponent settings)
	{
		int target = settings.I("sprite_id");
		foreach (var component in owner.Components)
			if (component is SpriteBehaviour sprite && target-- == 0) return sprite;
		return null;
	}

	internal static bool TryStainSurface(SpriteBehaviour sprite, out Rectangle bounds, out PngImage mask)
	{
		mask = null;
		bounds = default;
		if (sprite == null || !TryReference(sprite, out _, out bounds)) return false;
		mask = NoitaRuntime.Image(MapRoot + sprite.Def.ImageFile.Replace('/', '.'));
		return mask != null && bounds.Width <= mask.Width && bounds.Height <= mask.Height;
	}

	internal static bool TrySegmentReference(SpriteBehaviour sprite, NoitaComponent settings, out SpriteStainLayout layout, out PngImage mask)
	{
		layout = default;
		mask = null;
		if (!TryReference(sprite, out _, out var bounds) || settings.B("fade_stains_towards_srite_top", true))
			return false;
		string image = sprite.Def.ImageFile;
		var (family, segment) = EntitySpriteStain.WormSprite(image);
		if (family == WormStainFamily.None || family != EntitySpriteStain.WormEntity(sprite.Entity.FilePath))
			return false;
		SpriteStainLayout expected = EntitySpriteStain.WormLayoutFor(family, segment);
		if (bounds != Bounds(expected) || GetWormPose(image, family, segment) is not { } pose)
			return false;
		layout = expected;
		// Contact reads alpha in the raw top-left map. Animation crops apply only when projecting the stain.
		mask = pose.Map;
		return true;
	}

	private static bool TryReference(SpriteBehaviour sprite, out RectAnimation reference, out Rectangle bounds)
	{
		reference = null;
		bounds = default;
		if (sprite.Def is not { ImageFile.Length: > 0 } definition)
			return false;
		var animations = definition.Animations.Values.GetEnumerator();
		if (!animations.MoveNext())
			return false;
		reference = animations.Current;
		var (x, y, width, height) = reference.Frame(0);
		bounds = new Rectangle(x, y, width, height);
		return width is >= 1 and <= MaxFrameSide && height is >= 1 and <= MaxFrameSide;
	}

	private static Rectangle Bounds(SpriteStainLayout layout) => new(layout.X, layout.Y, layout.Width, layout.Height);

	private static Pose GetWormPose(string image, WormStainFamily family, int segment)
	{
		// Only whitelisted stock sheets enter this CPU cache, including on a dedicated server.
		if (_wormVfs != NoitaRuntime.Vfs) {
			WormPoses.Clear();
			_wormVfs = NoitaRuntime.Vfs;
		}
		if (!WormPoses.TryGetValue(image, out Pose pose))
			WormPoses[image] = pose = ReadPose(image, Bounds(EntitySpriteStain.WormLayoutFor(family, segment)), false, family, segment);
		return pose;
	}

	private Pose GetPose(string image, Rectangle bounds, bool mina)
	{
		var (family, segment) = EntitySpriteStain.WormSprite(image);
		if (!mina && family != WormStainFamily.None && bounds == Bounds(EntitySpriteStain.WormLayoutFor(family, segment)))
			return GetWormPose(image, family, segment);
		var key = (Image: image, Bounds: bounds, Mina: mina);
		if (!_poses.TryGetValue(key, out Pose pose)) {
			if (_poses.Count == MaxPoses)
				return null;
			_poses[key] = pose = ReadPose(key.Image, key.Bounds, key.Mina);
		}
		return pose;
	}

	private Texture2D GetFrame(object owner, string image, Rectangle source, SpriteStains stains, uint version,
		in SpriteStainLayout layout, bool invisible, bool mina = false) =>
		GetFrameWithMaterials(owner, image, source, stains, version, layout, invisible, new DisplayMaterials(MatterSystem.Rules), mina);

	private Texture2D GetFrameWithMaterials(object owner, string image, Rectangle source, SpriteStains stains, uint version,
		in SpriteStainLayout layout, bool invisible, DisplayMaterials materials, bool mina = false)
	{
		if (source.Width is < 1 or > MaxFrameSide || source.Height is < 1 or > MaxFrameSide)
			return null;
		Pose pose = GetPose(image, Bounds(layout), mina);
		if (pose == null || !new Rectangle(0, 0, pose.Sprite.Width, pose.Sprite.Height).Contains(source) || !materials.Available)
			return null;
		bool fade = layout.Fade || invisible;
		Vector2 anchor = new(layout.AnchorX, layout.AnchorY), hitbox = new(layout.HitboxX, layout.HitboxY);
		if (!_frames.TryGetValue(owner, out Frame frame)) {
			if (_frames.Count == MaxFrames)
				return null;
			_frames[owner] = frame = new Frame();
		}
		frame.Used = Main.GameUpdateCount;
		int scale = mina ? (int)WitchSprite.Scale : 1;
		int width = source.Width * scale, height = source.Height * scale;
		bool resize = frame.Texture == null || frame.Texture.IsDisposed || frame.Texture.Width != width || frame.Texture.Height != height;
		if (!resize && frame.Pose == pose && frame.Stains == stains && frame.Version == version && frame.Source == source &&
			frame.Layout == layout && frame.Invisible == invisible && frame.Palette == materials.Identity)
			return frame.Texture;
		if (resize) {
			frame.Texture?.Dispose();
			frame.Texture = new Texture2D(Main.instance.GraphicsDevice, width, height);
			frame.Colors = new Color[width * height];
		}
		bool useAtlas = SpriteStainAtlas.Fits(layout.Width, layout.Height);
		if (useAtlas) {
			if (frame.StagedAtlas == null || frame.Stains != stains || frame.Version != version || frame.Layout != layout ||
				frame.Pose != pose || frame.Palette != materials.Identity)
				StageAtlasWithMaterials(frame, pose, stains, layout, materials);
			if (frame.AtlasHasStains && frame.AtlasSlot < 0) {
				frame.AtlasSlot = Array.IndexOf(_atlasSlots, false);
				_atlasSlots[frame.AtlasSlot] = true;
			}
		}
		bool changed = resize;
		for (int y = 0; y < source.Height; y++)
			for (int x = 0; x < source.Width; x++) {
				int ax = source.X + x, ay = source.Y + y, i = y * scale * width + x * scale;
				uint rgba = pose.Sprite.GetPixel(ax, ay);
				Color color = Color.Transparent;
				if ((rgba >> 24) != 0) {
					uint uv = pose.Map.GetPixel(ax, ay);
					bool mapped = !pose.MaskReference || ReferencePixel(pose, uv);
					color = useAtlas ? ShadeAtlas(rgba, uv, frame.StagedAtlas, layout.Width, layout.Height, frame.AtlasSlot,
						fade, invisible, mapped && frame.AtlasHasStains)
						: ShadeWithMaterials(rgba, mapped ? uv : 0, pose.Bounds, stains, anchor, hitbox, materials, fade, invisible);
				}
				changed |= frame.Colors[i] != color;
				if (scale == 1)
					frame.Colors[i] = color;
				else
					for (int row = 0; row < scale; row++)
						frame.Colors.AsSpan(i + row * width, scale).Fill(color);
			}
		if (changed)
			frame.Texture.SetData(frame.Colors);
		frame.Pose = pose;
		frame.Stains = stains;
		frame.Version = version;
		frame.Source = source;
		frame.Layout = layout;
		frame.Invisible = invisible;
		frame.Palette = materials.Identity;
		return frame.Texture;
	}

	private static bool ReferencePixel(Pose pose, uint uv)
	{
		int x = Coordinate((byte)uv, pose.Bounds.Width), y = Coordinate((byte)(uv >> 8), pose.Bounds.Height);
		return (uv >> 24) != 0 && x < pose.Bounds.Width && y < pose.Bounds.Height && ReferenceCell(pose, x, y);
	}

	private static bool ReferenceCell(Pose pose, int x, int y) =>
		pose.Map.Alpha(pose.Bounds.X + x, pose.Bounds.Y + y) > 0 && pose.Sprite.Alpha(pose.Bounds.X + x, pose.Bounds.Y + y) > 0;

	private static Pose ReadPose(string imageFile, Rectangle bounds, bool mina, WormStainFamily family = WormStainFamily.None, int segment = -1)
	{
		try {
			PngImage map = NoitaRuntime.Image(MapRoot + imageFile.Replace('/', '.'));
			PngImage image = NoitaRuntime.Image(imageFile);
			if (map == null || image == null || map.Width != image.Width || map.Height != image.Height ||
				!new Rectangle(0, 0, map.Width, map.Height).Contains(bounds))
				return null;
			// The native grid uses the first reference frame's extent. The larger worms and Mina author UV remaps.
			bool identity = !mina && family is not (WormStainFamily.OrdinaryWorm or WormStainFamily.BigWorm);
			bool mapped = false;
			var (frames, stride) = EntitySpriteStain.WormFrames(family, segment);
			for (int frame = 0; frame < frames; frame++) {
				int start = bounds.X + frame * stride;
				if (start + bounds.Width > map.Width)
					return null;
				for (int row = 0; row < bounds.Height; row++)
					for (int col = 0; col < bounds.Width; col++) {
						uint uv = map.GetPixel(start + col, bounds.Y + row);
						if ((uv >> 24) == 0 || image.Alpha(start + col, bounds.Y + row) == 0)
							continue;
						int x = Coordinate((byte)uv, bounds.Width), y = Coordinate((byte)(uv >> 8), bounds.Height);
						if (x >= bounds.Width || y >= bounds.Height || identity && (x != col || y != row))
							return null;
						mapped = true;
					}
			}
			return mapped ? new Pose(image, map, bounds, MaskReference: mina) : null;
		}
		catch (Exception e) when (e is InvalidDataException or NotSupportedException) { return null; }
	}

	private static int Coordinate(byte encoded, int extent) => (encoded * extent + 127) / 255;

	private static void StageAtlasWithMaterials(Frame frame, Pose pose, SpriteStains stains, in SpriteStainLayout layout, DisplayMaterials materials)
	{
		int length = layout.Width * layout.Height;
		if (frame.StagedAtlas == null || frame.StagedAtlas.Length != length)
			frame.StagedAtlas = new uint[length];
		frame.AtlasHasStains = false;
		for (int y = 0; y < layout.Height; y++) {
			uint left = 0;
			for (int x = 0; x < layout.Width; x++) {
				uint current = 0;
				// Contact uses the raw map's top-left extent. Mina also retains its adapted body silhouette.
				if (pose.MaskReference ? ReferenceCell(pose, x, y) : pose.Map.Alpha(x, y) > 0) {
					ushort material = ReferenceMaterial(stains, x, y, layout.AnchorX, layout.AnchorY, layout.HitboxX, layout.HitboxY);
					if (material != 0 && materials.TryGet(material, out var display)) {
						var (rgb, alpha) = MaterialTint(display, x, y);
						current = SpriteStainAtlas.Pack(rgb.X, rgb.Y, rgb.Z, alpha);
					}
				}
				frame.AtlasHasStains |= current != 0;
				frame.StagedAtlas[y * layout.Width + x] = SpriteStainAtlas.Stage(current, left);
				left = current;
			}
		}
	}

	internal static Color ShadeAtlas(uint rgba, uint uv, ReadOnlySpan<uint> staged, int width, int height, int slot,
		bool fade = false, bool invisible = false, bool mapped = true)
	{
		byte v = (byte)(uv >> 8);
		var stain = mapped ? SpriteStainAtlas.Sample(staged, width, height, slot, (byte)uv, v) : default;
		var color = SpriteStainAtlas.Project(rgba, stain, v, fade, invisible);
		return new Color(color.X, color.Y, color.Z, color.W);
	}

	private static ushort ReferenceMaterial(SpriteStains stains, int x, int y, float anchorX, float anchorY, float hitboxX, float hitboxY)
	{
		int lx = (int)MathF.Floor((anchorX + x + 0.5f) * stains.Width / hitboxX);
		int ly = (int)MathF.Floor((anchorY + y + 0.5f) * stains.Height / hitboxY);
		return (uint)lx < stains.Width && (uint)ly < stains.Height ? stains[lx, ly] : (ushort)0;
	}

	private static Color ShadeWithMaterials(uint rgba, uint uv, Rectangle reference, SpriteStains stains, Vector2 anchor, Vector2 hitbox,
		DisplayMaterials materials, bool fade, bool invisible)
	{
		var source = new Color { PackedValue = rgba };
		Vector3 rgb = source.ToVector3();
		float stainAlpha = 0f;
		if ((uv >> 24) != 0) {
			int x = Coordinate((byte)uv, reference.Width), y = Coordinate((byte)(uv >> 8), reference.Height);
			// The host samples its existing hitbox grid. Use the reference pose's unmirrored local position.
			if ((uint)x < reference.Width && (uint)y < reference.Height) {
				ushort material = ReferenceMaterial(stains, x, y, anchor.X, anchor.Y, hitbox.X, hitbox.Y);
				if (material != 0 && materials.TryGet(material, out var display)) {
					var (color, alpha) = MaterialTint(display, x, y);
					float height = fade ? Math.Min((byte)(uv >> 8) / 255f + 0.35f, 1f) : 1f;
					stainAlpha = alpha * height;
					rgb = Vector3.Lerp(rgb, color * height, Math.Min(stainAlpha * 1.5f, 1f));
				}
			}
		}
		float coverage = source.A / 255f * (invisible ? Math.Min(0.125f + stainAlpha, 1f) : 1f);
		return new Color(rgb.X * coverage, rgb.Y * coverage, rgb.Z * coverage, coverage);
	}

	private static (Vector3 Color, float Alpha) MaterialTint(LateSpriteStainMaterial material, int x, int y)
	{
		// The save state has material IDs. Stable visual noise reproduces the native ranges without advancing game RNG.
		uint random = unchecked((uint)(x + 1) * 0x9e3779b9u ^ (uint)(y + 1) * 0x85ebca6bu ^ material.Material * 0xc2b2ae35u);
		int flags = material.LiquidStainFlags;
		if ((flags & 5) != 0) {
			float shade = Unit(ref random) * 0.05f;
			return (new Vector3(shade), ((flags & 4) != 0 ? 0.2f : 0.1f) + Unit(ref random) * 0.2f);
		}
		if ((flags & 2) != 0) {
			var color = new Color { PackedValue = material.Colour };
			var factor = new Vector3(0.7f + Unit(ref random) * 0.1f, 0.7f + Unit(ref random) * 0.1f, 0.7f + Unit(ref random) * 0.1f);
			return (color.ToVector3() * factor, color.A / 255f * (0.75f + Unit(ref random) * 0.25f));
		}
		return default;
	}

	private static float Unit(ref uint random) => NoitaRandom.EngineUnit(ref random);

	public override void PostUpdateEverything()
	{
		if (Main.GameUpdateCount % 120 != 0 || _frames.Count == 0)
			return;
		foreach (var (sprite, frame) in _frames)
			if (Main.GameUpdateCount - frame.Used > 180)
				_expired.Add(sprite);
		foreach (object owner in _expired) {
			Release(_frames[owner]);
			_frames.Remove(owner);
		}
		_expired.Clear();
	}

	internal static void RetireRemoteFrame(object owner)
	{
		Main.QueueMainThreadAction(() => {
			var renderer = ModContent.GetInstance<SpriteStainRenderer>();
			if (renderer._frames.Remove(owner, out Frame frame))
				renderer.Release(frame);
		});
	}

	internal static void TouchRemoteFrame(object owner)
	{
		if (owner != null && ModContent.GetInstance<SpriteStainRenderer>()._frames.TryGetValue(owner, out Frame frame))
			frame.Used = Main.GameUpdateCount;
	}

	public override void OnWorldUnload()
	{
		// A disconnected client can unload its world on the TCP thread.
		if (Program.IsMainThread)
			Clear();
		else
			Main.QueueMainThreadAction(Clear);
	}
	public override void Unload() => Main.QueueMainThreadAction(Clear);

	private void Release(Frame frame)
	{
		if (frame.AtlasSlot >= 0)
			_atlasSlots[frame.AtlasSlot] = false;
		frame.Texture?.Dispose();
	}

	private void Clear()
	{
		foreach (Frame frame in _frames.Values)
			Release(frame);
		_frames.Clear();
		_poses.Clear();
	}
}
