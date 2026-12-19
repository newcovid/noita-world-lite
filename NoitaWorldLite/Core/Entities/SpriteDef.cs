using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

public readonly record struct SpriteFrameEvent(int Frame, string Name, bool CheckPhysicsMaterial, bool OnFinished, float Probability, float MaxDistance);

public sealed class RectAnimation
{
	public string Name { get; init; } = "default";
	public int FrameCount { get; init; } = 1;
	public int FrameWidth { get; init; }
	public int FrameHeight { get; init; }
	/// <summary>Seconds per frame.</summary>
	public float FrameWait { get; init; } = 0.1f;
	public int FramesPerRow { get; init; } = 1;
	public int PosX { get; init; }
	public int PosY { get; init; }
	public bool Loop { get; init; } = true;
	public bool ShrinkByOnePixel { get; init; }
	public string NextAnimation { get; init; } = "";
	public bool HasOffset { get; init; }
	public float OffsetX { get; init; }
	public float OffsetY { get; init; }
	public IReadOnlyList<SpriteFrameEvent> Events { get; init; } = Array.Empty<SpriteFrameEvent>();

	/// <summary>Source rectangle (x, y, w, h) of a frame in the image, in Noita pixels.</summary>
	public (int X, int Y, int W, int H) Frame(int index)
	{
		int perRow = Math.Max(1, FramesPerRow);
		int col = index % perRow, row = index / perRow;
		int w = FrameWidth - (ShrinkByOnePixel ? 1 : 0), h = FrameHeight - (ShrinkByOnePixel ? 1 : 0);
		return (PosX + col * FrameWidth, PosY + row * FrameHeight, Math.Max(1, w), Math.Max(1, h));
	}

	/// <summary>Native sprite particles advance after crossing the authored duration, retaining fractional ticks.</summary>
	internal int ParticleFrame(int elapsedTicks, float speed)
	{
		if (FrameCount <= 1) return 0;
		double ticksPerFrame = Math.Max(1, FrameWait * 60d);
		double frame = Math.Max(0, Math.Ceiling(elapsedTicks * (double)speed / ticksPerFrame) - 1);
		return Loop ? (int)(frame % FrameCount) : (int)Math.Min(frame, FrameCount - 1);
	}

	// The native pass keeps the fractional interval and can advance several atlas frames in one update.
	internal void AdvanceShadedFrame(ref int frame, ref float remainder)
	{
		if (FrameCount <= 1 || !(FrameWait > 0f)) return;
		remainder += WorldScale.NoitaEntityDelta;
		if (remainder < FrameWait) return;
		int step = (int)(remainder / FrameWait);
		remainder -= step * FrameWait;
		int next = frame + step;
		frame = Loop ? next % FrameCount : Math.Min(next, FrameCount - 1);
	}
}

/// <summary>A sprite: either a plain PNG or a Noita sprite XML (image + offsets + rect animations).</summary>
public sealed class SpriteDef
{
	/// <summary>The file it was loaded from (a numbered variant resolved), to load the same sprite elsewhere.</summary>
	public string File { get; init; }
	public string ImageFile { get; init; }
	public float OffsetX { get; init; }
	public float OffsetY { get; init; }
	public string DefaultAnimation { get; init; } = "";
	public bool Emissive { get; init; }
	public bool Additive { get; init; }
	public Dictionary<string, RectAnimation> Animations { get; } = new(StringComparer.Ordinal);
	/// <summary>An image laid out like <see cref="ImageFile"/> that marks each named hotspot with one pixel per frame.</summary>
	public string HotspotsFile { get; init; } = "";
	/// <summary>The colour (0xRRGGBB) each named hotspot is painted with in <see cref="HotspotsFile"/>.</summary>
	public Dictionary<string, uint> Hotspots { get; } = new(StringComparer.Ordinal);

	public RectAnimation Get(string name) =>
		name != null && Animations.TryGetValue(name, out var a) ? a
		: Animations.TryGetValue(DefaultAnimation, out var d) ? d
		: Animations.Values.FirstOrDefault();

	private static readonly Dictionary<string, SpriteDef> Cache = new(StringComparer.Ordinal);

	private static readonly System.Text.RegularExpressions.Regex Variant = new(@"\$\[(\d+)-(\d+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);
	// The native pass owns the resource-variant stream independently of Lua and the entity engine.
	private static double _variantState = 764199354d;

	public static SpriteDef Load(NoitaVfs vfs, string file)
	{
		if (string.IsNullOrEmpty(file))
			return null;
		lock (Cache) {
			// "$[1-8]": one of the numbered files, picked each time (a portal's whirls, sparks, notes): each particle its own,
			// each sprite component its own once
			if (file.Contains("$["))
				file = Variant.Replace(file, m => {
					int lo = int.Parse(m.Groups[1].Value), hi = int.Parse(m.Groups[2].Value);
					return NoitaRandom.Range(ref _variantState, lo, hi).ToString(System.Globalization.CultureInfo.InvariantCulture);
				});
			if (Cache.TryGetValue(file, out var cached))
				return cached;
			SpriteDef def = null;
			try {
				if (file.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) {
					def = vfs.Exists(file) ? new SpriteDef { File = file, ImageFile = file } : null;
				}
				else if (vfs.Exists(file)) {
					XElement el = EntityXml.ParseXml(vfs.ReadText(file));
					if (el != null) {
						def = new SpriteDef {
							File = file,
							ImageFile = (string)el.Attribute("filename") ?? "",
							OffsetX = F(el, "offset_x"),
							OffsetY = F(el, "offset_y"),
							DefaultAnimation = (string)el.Attribute("default_animation") ?? "",
							Emissive = (string)el.Attribute("emissive") == "1",
							Additive = (string)el.Attribute("additive") == "1",
							HotspotsFile = (string)el.Attribute("hotspots_filename") ?? "",
						};
						foreach (XElement h in el.Elements("Hotspot"))
							if ((string)h.Attribute("name") is { Length: > 0 } name && (string)h.Attribute("color") is { } color &&
								uint.TryParse(color.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint rgb))
								def.Hotspots[name] = rgb & 0xFFFFFF;
						foreach (XElement a in el.Elements("RectAnimation")) {
							var anim = new RectAnimation {
								Name = (string)a.Attribute("name") ?? "default",
								FrameCount = Math.Max(1, (int)F(a, "frame_count", 1)),
								FrameWidth = (int)F(a, "frame_width"),
								FrameHeight = (int)F(a, "frame_height"),
								FrameWait = F(a, "frame_wait", 0.1f),
								FramesPerRow = Math.Max(1, (int)F(a, "frames_per_row", 1)),
								PosX = (int)F(a, "pos_x"),
								PosY = (int)F(a, "pos_y"),
								Loop = (string)a.Attribute("loop") != "0",
								ShrinkByOnePixel = (string)a.Attribute("shrink_by_one_pixel") == "1",
								NextAnimation = (string)a.Attribute("next_animation") ?? "",
								HasOffset = (string)a.Attribute("has_offset") == "1",
								OffsetX = F(a, "offset_x"),
								OffsetY = F(a, "offset_y"),
								Events = ReadEvents(a),
							};
							anim = FillSize(vfs, def.ImageFile, anim);
							def.Animations[anim.Name] = anim;
						}
					}
				}
			}
			catch (Exception) {
				def = null;
			}
			Cache[file] = def;
			return def;
		}
	}

	private static RectAnimation FillSize(NoitaVfs vfs, string image, RectAnimation a)
	{
		if (a.FrameWidth > 0 && a.FrameHeight > 0)
			return a;
		return a; // frame size missing: renderer falls back to the whole image
	}

	private static float F(XElement el, string attr, float fallback = 0) =>
		(string)el.Attribute(attr) is { } s ? NoitaComponent.ToFloat(s, fallback) : fallback;

	private static IReadOnlyList<SpriteFrameEvent> ReadEvents(XElement animation)
	{
		List<SpriteFrameEvent> events = null;
		foreach (XElement element in animation.Elements("Event")) {
			if ((string)element.Attribute("name") is not { Length: > 0 } name)
				continue;
			(events ??= new()).Add(new((int)F(element, "frame"), name, (string)element.Attribute("check_physics_material") == "1",
				(string)element.Attribute("on_finished") == "1", F(element, "probability", 1), F(element, "max_distance", 500)));
		}
		return events is null ? Array.Empty<SpriteFrameEvent>() : events;
	}

	public static void ClearCache()
	{
		lock (Cache)
			Cache.Clear();
	}
}
