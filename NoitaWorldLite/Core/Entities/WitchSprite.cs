using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// Noita's player character as a costume (the witch's robe, Content/Items/WitchRobe.cs), read from the player's install:
/// the body (<see cref="BodyFile"/>), the arm that holds a wand (<see cref="ArmFile"/>), the arm that hangs when the hands
/// are empty (<see cref="HangingArmFile"/>, laid out frame for frame like the body), the body's "right_arm_start" hotspot
/// where the holding arm is attached, the arm's "hand" hotspot where the wand's grip goes, and how far below the sprite's
/// hotspot the feet are (the player entity's collision box). The player's ragdoll parts (<see cref="RagdollList"/>, what
/// Noita leaves when the player dies) and the player ghost (<see cref="GhostFile"/>) dress the dead. Everything is in
/// Noita pixels.
/// </summary>
public sealed class WitchSprite
{
	public const string BodyFile = "data/enemies_gfx/player.xml";
	public const string ArmFile = "data/enemies_gfx/player_arm.xml";
	public const string HangingArmFile = "data/enemies_gfx/player_arm_no_item.xml";
	public const string EntityFile = "data/entities/player_base.xml";
	/// <summary>The image files of the player's ragdoll, one per line (the player entity's ragdoll_filenames_file).</summary>
	public const string RagdollList = "data/ragdolls/player/filenames.txt";
	/// <summary>The ghost of a fallen player, a dark copy of the witch that roams later runs.</summary>
	public const string GhostFile = "data/enemies_gfx/playerghost.xml";
	public const string Shoulder = "right_arm_start";
	public const string HandHotspot = "hand";
	/// <summary>The animation the costume rests in, and whose first frame is its item icon.</summary>
	public const string Stand = "stand";

	/// <summary>
	/// World pixels per Noita pixel for the costume: the 16 visible rows of the standing frame become 48 px, the height of a
	/// Terraria character with its hair (46 px), so the character never looks smaller dressed.
	/// </summary>
	public const float Scale = 3;

	public SpriteDef Body { get; private init; }
	public PngImage BodyImage { get; private init; }
	/// <summary>The arm that holds a wand (null when the install has none: the costume then draws no arm).</summary>
	public SpriteDef Arm { get; private init; }
	/// <summary>The arm that hangs when the hands are empty (null when missing).</summary>
	public SpriteDef HangingArm { get; private init; }
	/// <summary>Noita pixels from the body sprite's hotspot down to the feet: the player's collision_aabb_max_y.</summary>
	public float FeetBelowHotspot { get; private init; } = 2;
	/// <summary>The arm's hand, relative to the arm sprite's own hotspot (its root at the shoulder), in pixels.</summary>
	public (float X, float Y) HandFromRoot { get; private init; } = (4, 1);
	/// <summary>The ragdoll's parts (empty when the install has none): each image is laid out like a standing frame.</summary>
	public IReadOnlyList<RagdollPart> Ragdoll { get; private set; } = Array.Empty<RagdollPart>();
	/// <summary>Rows the ragdoll images sit above the standing frame (its parts put together match the standing body).</summary>
	public int RagdollShift { get; private set; }
	/// <summary>The player ghost (null when missing).</summary>
	public SpriteDef Ghost { get; private init; }

	private PngImage _hotspots;
	private readonly Dictionary<(string Animation, int Frame), (int X, int Y)> _shoulders = new();
	private readonly Dictionary<(RectAnimation Animation, int Frame), Vec2> _bodyHands = new();
	private readonly Dictionary<(string Animation, int Frame), (int X, int Y, int W, int H)> _visible = new();

	internal static RectAnimation KickAnimation(SpriteDef sprite, byte pose)
	{
		if (sprite == null)
			return null;
		string name = (pose & 3) switch {
			1 => "kick_alt",
			2 => "kick_crouched",
			3 => "kick_alt_crouched",
			_ => "kick",
		};
		return sprite.Animations.TryGetValue(name, out var animation) ? animation :
			sprite.Animations.GetValueOrDefault("kick");
	}

	/// <summary>The costume from an install, or null when the body sprite or its image is missing.</summary>
	public static WitchSprite Load(NoitaVfs vfs)
	{
		if (vfs == null)
			return null;
		SpriteDef body = SpriteDef.Load(vfs, BodyFile);
		if (body == null || body.Animations.Count == 0 || string.IsNullOrEmpty(body.ImageFile) || !vfs.Exists(body.ImageFile))
			return null;
		PngImage image, hotspots = null;
		try {
			image = PngImage.Decode(vfs.ReadBytes(body.ImageFile));
			if (vfs.Exists(body.HotspotsFile))
				hotspots = PngImage.Decode(vfs.ReadBytes(body.HotspotsFile));
		}
		catch (Exception) {
			return null;
		}
		SpriteDef arm = SpriteDef.Load(vfs, ArmFile);
		if (arm != null && (string.IsNullOrEmpty(arm.ImageFile) || !vfs.Exists(arm.ImageFile)))
			arm = null;
		SpriteDef hanging = SpriteDef.Load(vfs, HangingArmFile);
		if (hanging != null && (string.IsNullOrEmpty(hanging.ImageFile) || !vfs.Exists(hanging.ImageFile)))
			hanging = null;
		SpriteDef ghost = SpriteDef.Load(vfs, GhostFile);
		if (ghost != null && (ghost.Animations.Count == 0 || string.IsNullOrEmpty(ghost.ImageFile) || !vfs.Exists(ghost.ImageFile)))
			ghost = null;
		var hand = (4f, 1f);
		if (arm != null && arm.Get(arm.DefaultAnimation) is { } held && arm.Hotspots.TryGetValue(HandHotspot, out uint handColor) && vfs.Exists(arm.HotspotsFile)) {
			try {
				PngImage armSpots = PngImage.Decode(vfs.ReadBytes(arm.HotspotsFile));
				if (Find(armSpots, held.Frame(0), handColor) is { } h)
					hand = (h.X - arm.OffsetX, h.Y - arm.OffsetY);
			}
			catch (Exception) {
				// the default hand position stays
			}
		}
		var w = new WitchSprite {
			Body = body, BodyImage = image, _hotspots = hotspots, Arm = arm, HangingArm = hanging, Ghost = ghost,
			FeetBelowHotspot = Feet(vfs), HandFromRoot = hand,
		};
		(w.Ragdoll, w.RagdollShift) = LoadRagdoll(vfs, w);
		return w;
	}

	/// <summary>
	/// The ragdoll's images, each named for its body part, and how many rows they sit above the standing frame: their
	/// opaque pixels put together end on the standing frame's last row.
	/// </summary>
	private static (IReadOnlyList<RagdollPart>, int) LoadRagdoll(NoitaVfs vfs, WitchSprite w)
	{
		try {
			if (!vfs.Exists(RagdollList))
				return (Array.Empty<RagdollPart>(), 0);
			var parts = new List<RagdollPart>();
			int bottom = -1;
			foreach (string line in vfs.ReadText(RagdollList).Split('\n')) {
				string file = line.Trim();
				if (file.Length == 0 || !vfs.Exists(file))
					continue;
				PngImage img = PngImage.Decode(vfs.ReadBytes(file));
				if (Bounds(img, (0, 0, img.Width, img.Height)) is not { W: > 0 } b)
					continue;
				parts.Add(new RagdollPart(file, RagdollPart.Classify(file), img.Width, img.Height, b));
				bottom = Math.Max(bottom, b.Y + b.H);
			}
			if (parts.Count == 0)
				return (Array.Empty<RagdollPart>(), 0);
			// the head first, then the body, the legs last: drawn back to front as Terraria draws its parts
			parts.Sort((a, b) => a.Part.CompareTo(b.Part));
			var stand = w.Visible(Stand, 0);
			return (parts, stand.H > 0 ? stand.Y + stand.H - bottom : 0);
		}
		catch (Exception) {
			return (Array.Empty<RagdollPart>(), 0);
		}
	}

	/// <summary>The body animation's sprite hotspot (the sprite's, unless the animation has its own).</summary>
	public (float X, float Y) Origin(RectAnimation a) => a is { HasOffset: true } ? (a.OffsetX, a.OffsetY) : (Body.OffsetX, Body.OffsetY);

	public bool HasBodyHandHotspots => _hotspots != null && Body.Hotspots.ContainsKey(HandHotspot);

	/// <summary>The player's hand HotspotComponent uses the red pixel in the body animation.</summary>
	public Vec2 BodyHand(RectAnimation animation, int frame)
	{
		if (animation is not { FrameCount: > 0 }) return default;
		frame = Math.Clamp(frame, 0, animation.FrameCount - 1);
		lock (_bodyHands) {
			if (_bodyHands.TryGetValue((animation, frame), out var offset)) return offset;
			if (_hotspots != null && Body.Hotspots.TryGetValue(HandHotspot, out uint color) &&
				Find(_hotspots, animation.Frame(frame), color) is { } point) {
				var origin = Origin(animation);
				offset = new Vec2(point.X - origin.X, point.Y - origin.Y);
			}
			return _bodyHands[(animation, frame)] = offset;
		}
	}

	/// <summary>
	/// Where the holding arm is attached in a body frame, in frame pixels: the frame's "right_arm_start" pixel in the
	/// hotspot image; the first standing frame's when this frame has none.
	/// </summary>
	public (int X, int Y) ShoulderAt(string animation, int frame)
	{
		RectAnimation a = Body.Get(animation);
		string name = a?.Name ?? Stand;
		lock (_shoulders) {
			if (_shoulders.TryGetValue((name, frame), out var s))
				return s;
			(int X, int Y)? found = null;
			if (a != null && _hotspots != null && Body.Hotspots.TryGetValue(Shoulder, out uint color))
				found = Find(_hotspots, a.Frame(Math.Clamp(frame, 0, a.FrameCount - 1)), color);
			if (found == null && (name != Stand || frame != 0) && Body.Animations.ContainsKey(Stand))
				found = ShoulderAt(Stand, 0);
			s = found ?? ((int)Body.OffsetX - 3, (int)Body.OffsetY - 7);
			_shoulders[(name, frame)] = s;
			return s;
		}
	}

	/// <summary>
	/// The pixel of a frame closest to a hotspot colour, relative to the frame: hotspot images mark each hotspot with one
	/// pixel per frame, and a few are painted a shade off the colour their sprite names (the arm's hand).
	/// </summary>
	public static (int X, int Y)? Find(PngImage img, (int X, int Y, int W, int H) frame, uint rgb)
	{
		int best = int.MaxValue;
		(int X, int Y)? at = null;
		int r = (int)(rgb >> 16 & 0xFF), g = (int)(rgb >> 8 & 0xFF), b = (int)(rgb & 0xFF);
		for (int y = 0; y < frame.H; y++)
			for (int x = 0; x < frame.W; x++) {
				int px = frame.X + x, py = frame.Y + y;
				if (px < 0 || py < 0 || px >= img.Width || py >= img.Height)
					continue;
				int i = (py * img.Width + px) * 4;
				if (img.Rgba[i + 3] == 0)
					continue;
				int d = Math.Abs(img.Rgba[i] - r) + Math.Abs(img.Rgba[i + 1] - g) + Math.Abs(img.Rgba[i + 2] - b);
				if (d < best) {
					best = d;
					at = (x, y);
				}
			}
		return best <= 64 ? at : null;
	}

	/// <summary>The player entity's collision box bottom below its position (CharacterDataComponent.collision_aabb_max_y).</summary>
	private static float Feet(NoitaVfs vfs)
	{
		try {
			if (!vfs.Exists(EntityFile))
				return 2;
			XElement root = EntityXml.ParseXml(vfs.ReadText(EntityFile));
			XElement data = root?.DescendantsAndSelf("CharacterDataComponent").FirstOrDefault();
			return (string)data?.Attribute("collision_aabb_max_y") is { } s ? NoitaComponent.ToFloat(s, 2) : 2;
		}
		catch (Exception) {
			return 2;
		}
	}

	/// <summary>The opaque rows and columns of a body frame: (first column, first row, width, height), in Noita pixels.</summary>
	public (int X, int Y, int W, int H) Visible(string animation, int frame)
	{
		RectAnimation a = Body.Get(animation);
		frame = Math.Clamp(frame, 0, a.FrameCount - 1);
		lock (_visible) {
			if (!_visible.TryGetValue((a.Name, frame), out var v))
				_visible[(a.Name, frame)] = v = Bounds(BodyImage, a.Frame(frame)) ?? (0, 0, 0, 0);
			return v;
		}
	}

	/// <summary>The opaque pixels of a rectangle of an image, relative to it; null when it has none.</summary>
	public static (int X, int Y, int W, int H)? Bounds(PngImage img, (int X, int Y, int W, int H) r)
	{
		int x0 = r.W, y0 = r.H, x1 = -1, y1 = -1;
		for (int py = 0; py < r.H; py++)
			for (int px = 0; px < r.W; px++)
				if (r.X + px < img.Width && r.Y + py < img.Height && img.Alpha(r.X + px, r.Y + py) > 0) {
					x0 = Math.Min(x0, px); y0 = Math.Min(y0, py);
					x1 = Math.Max(x1, px); y1 = Math.Max(y1, py);
				}
		return x1 < 0 ? null : (x0, y0, x1 - x0 + 1, y1 - y0 + 1);
	}

	/// <summary>
	/// Noita pixels to raise a frame of an animation with its own hotspot (the intro's lying and getting up) so that its
	/// lowest opaque row rests where the standing frame's does; 0 for the animations placed by the sprite's hotspot.
	/// </summary>
	public int GroundLift(RectAnimation a, int frame)
	{
		if (a is not { HasOffset: true } || !Body.Animations.ContainsKey(Stand))
			return 0;
		var v = Visible(a.Name, frame);
		var s = Visible(Stand, 0);
		if (v.H == 0 || s.H == 0)
			return 0;
		float own = v.Y + v.H - a.OffsetY, standing = s.Y + s.H - Body.OffsetY;
		return (int)MathF.Round(own - standing);
	}

	/// <summary>
	/// An image in stone grey: each pixel a warm grey of its brightness, its alpha kept (the costume of a character turned
	/// to stone is the witch's own frames in this grey).
	/// </summary>
	public static PngImage Stone(PngImage src)
	{
		var o = new PngImage(src.Width, src.Height);
		for (int i = 0; i < src.Rgba.Length; i += 4) {
			float l = 0.3f * src.Rgba[i] + 0.59f * src.Rgba[i + 1] + 0.11f * src.Rgba[i + 2];
			int v = (int)Math.Clamp(60 + l * 0.75f, 0, 255);
			o.Rgba[i] = (byte)v;
			o.Rgba[i + 1] = (byte)Math.Max(0, v - 4);
			o.Rgba[i + 2] = (byte)Math.Max(0, v - 10);
			o.Rgba[i + 3] = src.Rgba[i + 3];
		}
		return o;
	}

	/// <summary>The item icon: the first standing frame cut to its pixels.</summary>
	public PngImage IconImage()
	{
		RectAnimation a = Body.Get(Stand);
		var (x, y, w, h) = a.Frame(0);
		PngImage frame = BodyImage.Crop(x, y, w, h);
		return Bounds(frame, (0, 0, w, h)) is { } b ? frame.Crop(b.X, b.Y, b.W, b.H) : frame;
	}
}

/// <summary>Which part of the body a ragdoll image is: Terraria throws a dead character's head, body and legs apart.</summary>
public enum WitchPart : byte { Head, Body, Legs }

/// <summary>One image of the player's ragdoll: its file, the part it is, its size and its opaque pixels.</summary>
public sealed record RagdollPart(string File, WitchPart Part, int Width, int Height, (int X, int Y, int W, int H) Opaque)
{
	/// <summary>The part an image is, by its name: the head, the thighs and legs, and the rest (torso, arms, hands) the body.</summary>
	public static WitchPart Classify(string file)
	{
		string name = System.IO.Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
		return name.Contains("head") ? WitchPart.Head : name.Contains("thigh") || name.Contains("leg") || name.Contains("foot") ? WitchPart.Legs : WitchPart.Body;
	}

	/// <summary>The centre of the part's opaque pixels, in its image: the point it turns round when it is thrown.</summary>
	public (float X, float Y) Center => (Opaque.X + Opaque.W / 2f, Opaque.Y + Opaque.H / 2f);
}
