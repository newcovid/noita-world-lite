using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Multiplayer;

public enum DrawPictureKind : byte { Ordinary, Body, PixelSprite, FogAperture, SmoothSprite, BlinkingLight, NormalBody, DefaultSprite }

/// <summary>Replicated pickaxe eligibility and minimum pickaxe tier for a remote rigid-body image part.</summary>
public enum RigidPickTier : byte { None = 0, Any = 1, Hard = 2, Sacred = 3 }

/// <summary>
/// One piece of a remote entity's look (MP S3): what the server's entity drawing put on the screen, resolved to a region of
/// a Noita image (or a solid quad when <see cref="Image"/> is null), a world position, rotation, origin, scale, mirroring
/// and tint. Lit pieces take the client's own lighting where they are; glowing ones are drawn again additively; a light
/// (<see cref="Light"/>) is no picture but light the client adds where it is, its colour in the tint's red, green and blue
/// (hundredths). A positive ScaleX can carry the native mask width in world pixels, with RGB in OriginX, OriginY and ScaleY.
/// ScaleX zero is the host-light-only record. A solid piece (<see cref="Solid"/>) is a dynamic rigid body's image: the client's player stands on its
/// opaque pixels. The image is a Noita file (data/…png) or one the server made at run time (<see cref="RuntimeImages"/>).
/// An XRay part carries a display-only reveal circle, its radius in ScaleX.
/// <see cref="Picture"/> selects whole-image sampling or a temporary fog aperture.
/// <see cref="Depth"/> and <see cref="SortKey"/> carry the server's ordering metadata.
/// Clients draw pieces as they are: no entity factory, scripts, collision or death callbacks run there.
/// </summary>
public readonly record struct DrawPart(string Image, short SourceX, short SourceY, ushort Width, ushort Height, float X, float Y,
	float Rotation, float OriginX, float OriginY, float ScaleX, float ScaleY, byte Effects, uint Tint, byte Flags, uint StainBinding = 0,
	DrawPictureKind Picture = DrawPictureKind.Ordinary, NormalBodyStyle NormalStyle = default, float Depth = 0, int SortKey = 0,
	RigidPickTier PickTier = RigidPickTier.None)
{
	public const byte Lit = 1, Glow = 2, Light = 4, Solid = 8, XRay = 16;
	public const byte StainSprite = 32, Invisible = 64;
	public const int MaxParts = 64;
	public const float MaxNativeLightWidth = 8192f;
	internal const float MaxDepth = 1e4f;

	public static RigidPickTier PickTierForPower(int requiredPickPower) =>
		requiredPickPower < 0 ? RigidPickTier.None
		: requiredPickPower >= LooseDig.SacredPick ? RigidPickTier.Sacred
		: requiredPickPower >= LooseDig.HardPick ? RigidPickTier.Hard
		: RigidPickTier.Any;

	public int RequiredPickPower => PickTier switch {
		RigidPickTier.Any => 0,
		RigidPickTier.Hard => LooseDig.HardPick,
		RigidPickTier.Sacred => LooseDig.SacredPick,
		_ => -1,
	};

	public bool CanPickaxe(int toolPickPower) => PickTier != RigidPickTier.None && toolPickPower >= RequiredPickPower;

	internal bool ValidPickTier => PickTier == RigidPickTier.None ||
		(byte)PickTier <= (byte)RigidPickTier.Sacred && Image != null &&
		Picture is DrawPictureKind.Ordinary or DrawPictureKind.Body or DrawPictureKind.NormalBody &&
		(Flags & (Light | XRay | Glow | StainSprite | Invisible)) == 0;

	internal const byte RemoteFadeEffect = 1, TerminalBlinkEffect = 2;
	internal const string LightFogAtlas = "data/particles/fog_of_war_hole_128.png";
	internal const string TorchFogAtlas = "data/particles/explosion_flare_fog_of_war_hole.png";
	internal const string ElectricTorchFogAtlas = "data/particles/explosion_flare_fog_of_war_hole_big.png";
	internal const string WraithFogAtlas = "data/particles/fog_of_war_hole.png";
	internal const string SunSeedFogAtlas = "data/particles/explosion_flare.png";

	/// <summary>Mapped colour and changed ownership belong to one sampled grid pose for the whole entity look.</summary>
	internal bool CanInterpolateNormalGrid(in DrawPart previous)
	{
		if (Picture != DrawPictureKind.NormalBody || previous.Picture != DrawPictureKind.NormalBody) return true;
		if (!Equals(NormalStyle.Visibility, previous.NormalStyle.Visibility)) return false;
		if (!Equals(NormalStyle.Characters, previous.NormalStyle.Characters)) return false;
		if (!Equals(NormalStyle.Fire, previous.NormalStyle.Fire)) return false;
		if (NormalStyle.ColorMap == null && previous.NormalStyle.ColorMap == null) return true;
		return Equals(NormalStyle.ColorMap, previous.NormalStyle.ColorMap) &&
			X == previous.X && Y == previous.Y && OriginX == previous.OriginX && OriginY == previous.OriginY &&
			Width == previous.Width && Height == previous.Height && ScaleX == previous.ScaleX && ScaleY == previous.ScaleY &&
			NormalStyle.Pose == previous.NormalStyle.Pose && (NormalStyle.Pose.HasValue || Rotation == previous.Rotation);
	}

	public bool HasNativeLight => Flags == Light && Image == null && ScaleX is > 0f and <= MaxNativeLightWidth &&
		OriginX is >= 0f and <= 1f && OriginY is >= 0f and <= 1f && ScaleY is >= 0f and <= 1f;

	internal bool IsTerminalBlink => Picture == DrawPictureKind.BlinkingLight && Effects == TerminalBlinkEffect;
	internal bool IsSampledFade => Picture == DrawPictureKind.Ordinary && Effects == RemoteFadeEffect && HasNativeLight;
	internal bool IsDetachedLight => IsTerminalBlink || IsSampledFade;

	// BlinkingLight uses the crop fields for phase history. The terminal record adds the full fade duration in Height.
	internal bool ValidBlinkingLight(uint tick)
	{
		if (!HasNativeLight || Rotation != 0f || SourceX < 0 || Width is < 1 or > LightBlinkHistory.MaxSamples ||
			SourceY < 0 || SourceY >= (1 << Width))
			return false;
		uint age = BlinkAge(tick);
		return Effects == 0 && Height == 1 && age == 0 ||
			IsTerminalBlink && Height is >= 1 and <= LightBlinkHistory.MaxFadeTicks && age > 0 && age <= Height;
	}

	private uint BlinkAge(uint tick) => unchecked(tick - (uint)SourceX) & LightBlinkHistory.TickMask;
	internal uint BlinkEnd(uint tick) => unchecked(tick - BlinkAge(tick));

	internal bool LightOnAt(uint tick) => Picture != DrawPictureKind.BlinkingLight ||
		LightBlinkHistory.Visible(SourceY, Width, (uint)SourceX, tick, LightBlinkHistory.TickMask);

	internal float LightStrength(LightBlinkPhase phase)
	{
		if (!IsTerminalBlink || phase.History)
			return LightOnAt(phase.Tick) ? 1f : 0f;
		uint age = unchecked(phase.Tick - phase.End - 1);
		return age < Height && (SourceY & 1) != 0 ? 1f - age / (float)Height : 0f;
	}

	internal bool HasStainBinding => (Flags & StainSprite) != 0;
	internal bool CanShowStains => Picture == DrawPictureKind.DefaultSprite && Image?.StartsWith("data/enemies_gfx/", StringComparison.Ordinal) == true &&
		(Flags & (Lit | Glow | Light | Solid | XRay)) == Lit &&
		Width is >= 1 and <= SpriteStainLayout.MaxSide && Height is >= 1 and <= SpriteStainLayout.MaxSide;

	internal bool ValidSmoothSprite => Image != null && EntityFrame.SafeImage(Image) &&
		SourceX >= 0 && SourceY >= 0 && Width is >= 1 and <= 4096 && Height is >= 1 and <= 4096 &&
		ScaleX > 0f && ScaleY > 0f && Effects <= 3 && StainBinding == 0 && Flags is 0 or Lit or Glow;

	internal bool ValidDefaultSprite => Image != null && EntityFrame.SafeImage(Image) &&
		SourceX >= 0 && SourceY >= 0 && Width is >= 1 and <= 4096 && Height is >= 1 and <= 4096 &&
		ScaleX > 0f && ScaleY > 0f && Effects <= 3 &&
		(HasStainBinding ? CanShowStains && StainBinding != 0 : StainBinding == 0 && Flags is 0 or Lit or Glow);

	internal static bool FullPictureSize(int width, int height) => width is >= 1 and <= RuntimeImages.MaxSide &&
		height is >= 1 and <= RuntimeImages.MaxSide && width * height <= RuntimeImages.MaxPixels;

	internal bool ValidFogAperture(byte kind) =>
		Picture == DrawPictureKind.FogAperture && Effects <= 1 && Flags == 0 && StainBinding == 0 && Tint >> 24 != 0 &&
		MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f && MathF.Abs(Rotation) <= 1e4f &&
		ScaleX is >= 0.125f and <= 64f && ScaleY is >= 0.125f and <= 64f &&
		((kind, Image) switch {
			(EntityLook.Projectile, LightFogAtlas) => SourceX == 0 && SourceY == 0 && Width == 128 && Height == 128 &&
				OriginY == 65f && OriginX is 65f or 63f,
			(EntityLook.Projectile, SunSeedFogAtlas) => SourceX == 0 && SourceY == 1 && Width == 32 && Height == 32 &&
				OriginX == 16f && OriginY == 16f,
			(EntityLook.Thing, TorchFogAtlas) => SourceX == 0 && SourceY == 1 && Width == 32 && Height == 32 &&
				OriginX == 16f && OriginY == 16f,
			(EntityLook.Thing, ElectricTorchFogAtlas) => SourceX == 0 && SourceY == 1 && Width == 48 && Height == 48 &&
				OriginY == 24.5f && OriginX is 24.5f or 23.5f,
			(EntityLook.Thing, WraithFogAtlas) => SourceX == 0 && SourceY == 1 && Width == 32 && Height == 32 &&
				OriginX == 16f && OriginY == 16f,
			_ => false
		});
}

/// <summary>
/// A cosmetic emitter of a remote entity that the client runs itself (MP S3): a particle emitter (Noita's
/// ParticleEmitterComponent without create_real_particles) or a sprite emitter (SpriteParticleEmitterComponent). The server
/// sends what the emitter is, when that changes, instead of every particle it emits; the client emits its own particles
/// from it at the entity. <see cref="Values"/> holds the emitter's numbers in the order of <see cref="P"/> or <see cref="S"/>.
/// </summary>
public sealed class EmitterSpec : IEquatable<EmitterSpec>
{
	/// <summary>A particle emitter, a sprite emitter, and a particle emitter of custom_style FIRE (its numbers as a particle
	/// emitter's, emitting fire pixels: <see cref="Cells.FireParticles"/>).</summary>
	public const byte Particle = 0, Sprite = 1, Fire = 2;
	public const int MaxEmitters = 16;

	/// <summary>Particle emitter numbers: offset and positions in Noita px, velocities in Noita px/s, lifetimes in seconds,
	/// gravity already in world px per tick², the image animation's phase, speed and emission probability, the share of the velocity
	/// lost per tick.</summary>
	public static class P
	{
		public const int OffsetX = 0, OffsetY = 1, IntervalMin = 2, IntervalMax = 3, Chance = 4, Gravity = 5, LifeMin = 6, LifeMax = 7,
			AreaMin = 8, AreaMax = 9, Away = 10, VelXMin = 11, VelXMax = 12, VelYMin = 13, VelYMax = 14, CountMin = 15, CountMax = 16,
			TrailGap = 17, PosXMin = 18, PosXMax = 19, PosYMin = 20, PosYMax = 21, Phase = 22, Speed = 23, Probability = 24, Drag = 25,
			AirForce = 26, AirScale = 27, Attractor = 28, Count = 29;
		public const byte Glow = 1, Fade = 2, Trail = 4, Loop = 8, Raytrace = 16, UseRotation = 32, NoCollide = 64, OnlyInEmpty = 128;
	}

	/// <summary>Sprite emitter numbers, as SpriteParticleEmitterComponent names them (velocities in Noita px/s, colour change per second).</summary>
	public static class S
	{
		public const int IntervalMin = 0, IntervalMax = 1, CountMin = 2, CountMax = 3, VelX = 4, VelY = 5, GravityY = 6, Scale = 7,
			ScaleVel = 8, Lifetime = 9, LifeMin = 10, LifeMax = 11, R = 12, G = 13, B = 14, A = 15, DR = 16, DG = 17, DB = 18, DA = 19,
			PosXMin = 20, PosXMax = 21, PosYMin = 22, PosYMax = 23, VelXMin = 24, VelXMax = 25, VelYMin = 26, VelYMax = 27,
			RotMin = 28, RotMax = 29, AngularVel = 30, ScaleY = 31, ScaleVelY = 32, ScaleXMin = 33, ScaleXMax = 34, ScaleYMin = 35,
			ScaleYMax = 36, Slowdown = 37, Rotation = 38, AngularMin = 39, AngularMax = 40, AlphaMin = 41, AlphaMax = 42, AnimMin = 43, AnimMax = 44, Delay = 45, CameraDistance = 46,
			BoxScaleX = 47, BoxScaleY = 48, HitMinX = 49, HitMaxX = 50, HitMinY = 51, HitMaxY = 52, Count = 53;
		public const byte Additive = 1, Emissive = 2, Centered = 4, RandomRotation = 8, VelocityRotation = 16, CameraBound = 32,
			AwayFromCentre = 64, InsideHitbox = 128;
	}

	public byte Kind;
	/// <summary>The particle emitter's image_animation_file ("" for none), the sprite emitter's sprite_file.</summary>
	public string File = "";
	/// <summary>Material particle colour, or the layer enum for a sprite emitter.</summary>
	public uint Color;
	// Textured authored slots are sampled at birth and sent as individual particles.
	internal ushort TextureMaterial;
	// Runtime-only cached glow weight for local emission (replaces ConditionalWeakTable lookup).
	internal ushort GlowWeight { get; private set; } = 255;
	internal bool HasGlowWeight { get; private set; }
	internal void SetGlowWeight(ushort weight) { GlowWeight = weight; HasGlowWeight = true; }
	public SpriteParticleLayer SpriteLayer => Kind == Sprite ? (SpriteParticleLayer)Color : SpriteParticleLayer.Legacy;
	public byte Flags;
	/// <summary>Ordinary particle emitter draw style (the <see cref="ParticleShot.RasterFlags"/> bits).</summary>
	public byte Raster;
	/// <summary>Noita cell_type of an ordinary cosmetic particle, used by its contact rule.</summary>
	public byte CellType;
	public GridParticleAppearance ParticleAppearance => GridParticleGlow.AppearanceOf(Raster);
	/// <summary>The server tick the particle emitter's image animation stood at its phase (0 without an image).</summary>
	public uint Clock;
	public float[] Values = Array.Empty<float>();
	/// <summary>An authored radial sector centred on the particle emitter's rotation, in degrees.</summary>
	public float? SectorDegrees;
	internal EmitterSpec Freeze()
	{
		var copy = (EmitterSpec)MemberwiseClone(); copy.Values = (float[])Values.Clone(); return copy;
	}

	public static int ValueCount(byte kind) => kind == Sprite ? S.Count : P.Count;

	public bool Equals(EmitterSpec other) => other != null && Kind == other.Kind && File == other.File && Color == other.Color &&
		Flags == other.Flags && Raster == other.Raster && CellType == other.CellType && Clock == other.Clock && SectorDegrees == other.SectorDegrees &&
		TextureMaterial == other.TextureMaterial && Values.AsSpan().SequenceEqual(other.Values);

	public override bool Equals(object obj) => Equals(obj as EmitterSpec);

	public override int GetHashCode() => HashCode.Combine(Kind, File, Color, Flags, Raster, Clock, SectorDegrees, Values.Length);

	/// <summary>Bytes it takes in a frame.</summary>
	public int Bytes => 1 + 2 + Encoding.UTF8.GetByteCount(File) + 4 + 1 + (Kind == Particle ? 1 : 0) + 4 + 1 + WireValueCount * 4;
	private int WireValueCount => Values.Length + (SectorDegrees.HasValue ? 1 : 0);

	/// <summary>A spec a client accepts (<see cref="Read"/>): a Noita file of its kind, finite numbers in range.</summary>
	public static bool Sendable(EmitterSpec e)
	{
		if (e == null || e.Kind > Fire || e.Values.Length != ValueCount(e.Kind) || e.File == null || Encoding.UTF8.GetByteCount(e.File) > 256 ||
			!FileOk(e.Kind, e.File) || e.TextureMaterial != 0 || (e.Raster & ~ParticleShot.RasterFlags) != 0 || e.Kind != Particle && e.Raster != 0 ||
			!e.ValidSpriteLayer || !e.ValidSector || e.CellType > 4 || e.Kind != Particle && e.CellType != 0)
			return false;
		foreach (float v in e.Values)
			if (!float.IsFinite(v) || Math.Abs(v) > 1e6f)
				return false;
		return true;
	}

	private bool ValidSpriteLayer => Kind != Sprite || Color <= (uint)SpriteParticleLayer.AfterScene &&
		(SpriteLayer == SpriteParticleLayer.Legacy || ((Flags & S.Emissive) != 0) == (SpriteLayer == SpriteParticleLayer.AfterScene));
	private bool ValidSector => SectorDegrees == null || Kind == Particle && SectorDegrees is >= 0 and <= 360;

	private static bool FileOk(byte kind, string file) => kind != Sprite
		? file.Length == 0 || EntityFrame.SafeImage(file)
		: file.StartsWith("data/", StringComparison.Ordinal) && !file.Contains("..") && !file.Contains('\\') && !file.Contains(':') &&
			(file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".png", StringComparison.OrdinalIgnoreCase));

	public void Write(BinaryWriter w)
	{
		w.Write(Kind);
		Protocol.Text(w, File, 256);
		w.Write(Color);
		w.Write(Flags);
		if (Kind == Particle)
			w.Write((byte)(Raster | CellType));
		w.Write(Clock);
		w.Write((byte)WireValueCount);
		foreach (float v in Values)
			w.Write(v);
		if (SectorDegrees is float sector) w.Write(sector);
	}

	public static EmitterSpec Read(BinaryReader r)
	{
		var e = new EmitterSpec { Kind = r.ReadByte() };
		if (e.Kind > Fire)
			throw new InvalidDataException("emitter kind");
		e.File = Protocol.Text(r, 256);
		if (!FileOk(e.Kind, e.File))
			throw new InvalidDataException("emitter file");
		e.Color = r.ReadUInt32();
		e.Flags = r.ReadByte();
		if (!e.ValidSpriteLayer)
			throw new InvalidDataException("emitter sprite layer");
		if (e.Kind == Particle) {
			byte raster = r.ReadByte();
			e.CellType = (byte)(raster & 15);
			e.Raster = (byte)(raster & ParticleShot.RasterFlags);
			if (e.CellType > 4) throw new InvalidDataException("emitter particle cell type");
		}
		e.Clock = r.ReadUInt32();
		int n = r.ReadByte();
		int valueCount = ValueCount(e.Kind);
		bool hasSector = e.Kind == Particle && n == valueCount + 1;
		if (n != valueCount && !hasSector)
			throw new InvalidDataException("emitter values");
		e.Values = new float[valueCount];
		for (int i = 0; i < valueCount; i++)
			e.Values[i] = Protocol.Finite(r, 1e6f);
		if (hasSector) {
			e.SectorDegrees = Protocol.Finite(r, 360);
			if (!e.ValidSector) throw new InvalidDataException("emitter sector");
		}
		return e;
	}
}

/// <summary>
/// What a remote entity is to the client: its pieces, what it counts as, and the cosmetic emitters the client runs at its
/// origin (<see cref="X"/>, <see cref="Y"/> in world px, <see cref="Rotation"/>; all zero when it has none).
/// </summary>
public readonly record struct EntityLook(byte Kind, DrawPart[] Parts, EmitterSpec[] Emitters = null, float X = 0, float Y = 0, float Rotation = 0,
	MatterClearance SourceClearance = null, EntityLimb? Limb = null)
{
	public const byte Thing = 0, Projectile = 1;

	/// <summary>In a frame a client read: the entity's emitters are the ones it was sent before.</summary>
	public static readonly EmitterSpec[] Kept = new EmitterSpec[0];

	public bool HasEmitters => Emitters is { Length: > 0 };

	// Match EntityFrame.Read's Protocol.Finite coordinate limits before a look shares a page with other entities.
	internal bool HasEncodableCoordinates()
	{
		if (Parts == null || Parts.Length > DrawPart.MaxParts) return false;
		if (HasEmitters) {
			if (!ValidPose(X, Y, Rotation)) return false;
			if (!ReferenceEquals(Emitters, Kept) && (Emitters.Length > EmitterSpec.MaxEmitters || !Array.TrueForAll(Emitters, EmitterSpec.Sendable)))
				return false;
		}
		foreach (var part in Parts)
			if (!ValidPose(part.X, part.Y, part.Rotation) ||
				!(MathF.Abs(part.OriginX) <= 1e4f && MathF.Abs(part.OriginY) <= 1e4f &&
				  MathF.Abs(part.ScaleX) <= 1e5f && MathF.Abs(part.ScaleY) <= 1e5f &&
				  MathF.Abs(part.Depth) <= DrawPart.MaxDepth)) return false;
		return true;

		static bool ValidPose(float x, float y, float rotation) =>
			MathF.Abs(x) <= 1e7f && MathF.Abs(y) <= 1e7f && MathF.Abs(rotation) <= 1e4f;
	}

	public bool SameEmitters(EntityLook other) =>
		(Emitters ?? Array.Empty<EmitterSpec>()).AsSpan().SequenceEqual(other.Emitters ?? Array.Empty<EmitterSpec>());

	public bool Same(EntityLook other) => Kind == other.Kind && Parts.AsSpan().SequenceEqual(other.Parts) && X == other.X && Y == other.Y &&
		Rotation == other.Rotation && SameEmitters(other) && Equals(SourceClearance, other.SourceClearance) && Limb == other.Limb;
}

/// <summary>A picture the server made at run time (ground falling as a body), as a client gets it: packed RGBA a pixel.</summary>
public sealed record RuntimePixels(int Width, int Height, uint[] Rgba, NormalImageSurface Surface = null)
{
	public bool Opaque(int x, int y) => (Rgba[y * Width + x] >> 24) != 0;
}

/// <summary>
/// A change to what a client sees of the server's entities: new image names (numbered per client; a run-time image comes
/// with its pixels), entities shown or changed, entities gone, run-time images no longer used. Pages are self-contained
/// given the earlier ones (the stream is ordered).
/// </summary>
public sealed class EntityFrame
{
	public uint Tick;
	public readonly List<(ushort Id, string Path)> Images = new();
	public readonly List<(int Id, EntityLook Look)> Shown = new();
	public readonly List<int> Gone = new();
	/// <summary>Numbers of run-time images the client forgets (they may be given to new images afterwards).</summary>
	public readonly List<ushort> Released = new();
	/// <summary>The names of the released images, as <see cref="Released"/>.</summary>
	public readonly List<string> ReleasedPaths = new();
	/// <summary>The pixels of each run-time image named in <see cref="Images"/> (<see cref="RuntimeImages.Encode"/>).</summary>
	public readonly Dictionary<string, byte[]> Pixels = new(StringComparer.Ordinal);
	/// <summary>Large pictures already prepared on this connection; their pixels do not block ordinary entity updates.</summary>
	public readonly HashSet<string> PreparedImages = new(StringComparer.Ordinal);
	/// <summary>Shown entities whose emitters the client has already (only their origin goes).</summary>
	public readonly HashSet<int> KeptEmitters = new();

	public bool Empty => Images.Count == 0 && Shown.Count == 0 && Gone.Count == 0 && Released.Count == 0;

	private const int PartBytes = 2 + 8 + 8 + 4 + 8 + 8 + 1 + 4 + 1 + sizeof(float) + sizeof(int);
	private const byte HasPicture = 128;
	private const byte HasLimb = 128;
	private const byte KeptMark = 0xFF;

	private int LookBytes(int id, EntityLook look)
	{
		int n = 6 + look.Parts.Length * PartBytes + 1 + (look.SourceClearance?.Bytes ?? sizeof(ushort));
		if (look.Limb.HasValue) n += EntityLimb.Bytes;
		foreach (DrawPart part in look.Parts) {
			if (part.HasStainBinding)
				n += sizeof(uint);
			if (part.Picture != DrawPictureKind.Ordinary)
				n++;
			if (part.Picture == DrawPictureKind.NormalBody)
				n += sizeof(float) + sizeof(byte) + sizeof(uint) + 5 +
					(part.NormalStyle.Pose.HasValue ? 3 * sizeof(double) : 0) + (part.NormalStyle.Visibility?.Bytes.Length ?? 0) +
					(part.NormalStyle.ColorMap?.Bytes.Length ?? 0) + (part.NormalStyle.Characters?.Bytes.Length ?? 0) +
					(part.NormalStyle.Fire?.Bytes.Length ?? 0);
		}
		if (look.HasEmitters) {
			n += 12;
			if (!KeptEmitters.Contains(id))
				foreach (EmitterSpec e in look.Emitters)
					n += e.Bytes;
		}
		return n;
	}

	/// <summary>
	/// The frame as pages of at most <paramref name="maxBody"/> bytes, images by the client's numbers; a new image's name (and
	/// a run-time image's pixels) goes in the page of the first entity drawn with it.
	/// </summary>
	public List<byte[]> Encode(int maxBody, Func<string, ushort> imageId)
	{
		var fresh = new Dictionary<string, ushort>(StringComparer.Ordinal);
		foreach (var (id, path) in Images)
			fresh[path] = id;
		var pages = new List<byte[]>();
		int shown = 0, gone = 0, released = 0;
		do {
			var defs = new List<(ushort Id, string Path)>();
			int s0 = shown, size = 4 + 2 + 2 + 2 + 2;
			while (shown < Shown.Count) {
				var (entity, look) = Shown[shown];
				var need = new List<(ushort Id, string Path)>();
				int extra = LookBytes(entity, look);
				foreach (DrawPart p in look.Parts)
					if (p.Image != null && fresh.TryGetValue(p.Image, out ushort n) && !need.Exists(d => d.Path == p.Image)) {
						need.Add((n, p.Image));
						extra += 4 + Encoding.UTF8.GetByteCount(p.Image);
						if (RuntimeImages.Is(p.Image))
							extra += 1 + (PreparedImages.Contains(p.Image) ? 0 : sizeof(int) +
								(Pixels.TryGetValue(p.Image, out byte[] px) && px.Length <= RuntimeImages.InlineBytes ? px.Length : throw new InvalidOperationException("run-time image needs preparation")));
					}
				if (size + extra > maxBody) {
					if (shown == s0)
						throw new InvalidOperationException("an entity's look does not fit a page");
					break;
				}
				size += extra;
				shown++;
				foreach (var d in need) {
					defs.Add(d);
					fresh.Remove(d.Path);
				}
			}
			int g0 = gone, r0 = released;
			if (shown == Shown.Count) {
				while (gone < Gone.Count && size + 4 <= maxBody) {
					size += 4;
					gone++;
				}
				while (gone == Gone.Count && released < Released.Count && size + 2 <= maxBody) {
					size += 2;
					released++;
				}
			}
			using var ms = new MemoryStream();
			using var w = new BinaryWriter(ms);
			w.Write(Tick);
			w.Write((ushort)defs.Count);
			foreach (var (id, path) in defs) {
				w.Write(id);
				Protocol.Text(w, path, 256);
				if (RuntimeImages.Is(path)) {
					bool inline = !PreparedImages.Contains(path);
					w.Write(inline);
					if (inline) { byte[] px = Pixels[path]; w.Write(px.Length); w.Write(px); }
				}
			}
			w.Write((ushort)(shown - s0));
			for (int i = s0; i < shown; i++) {
				var (id, look) = Shown[i];
				w.Write(id);
				w.Write((byte)(look.Kind | (look.Limb.HasValue ? HasLimb : 0)));
				MatterClearance.Write(w, look.SourceClearance);
				w.Write((byte)look.Parts.Length);
				foreach (DrawPart p in look.Parts) {
					w.Write(p.Image == null ? (ushort)0 : imageId(p.Image));
					w.Write(p.SourceX); w.Write(p.SourceY); w.Write(p.Width); w.Write(p.Height);
					w.Write(p.X); w.Write(p.Y); w.Write(p.Rotation); w.Write(p.OriginX); w.Write(p.OriginY);
					if (p.Effects > 3 || !p.ValidPickTier)
						throw new InvalidDataException("entity part");
					w.Write(p.ScaleX); w.Write(p.ScaleY); w.Write((byte)(p.Effects | ((byte)p.PickTier << 2))); w.Write(p.Tint);
					if ((p.Flags & HasPicture) != 0)
						throw new InvalidDataException("entity part flags");
					w.Write((byte)(p.Flags | (p.Picture != DrawPictureKind.Ordinary ? HasPicture : 0)));
					if (!float.IsFinite(p.Depth) || Math.Abs(p.Depth) > DrawPart.MaxDepth)
						throw new InvalidDataException("entity part depth");
					w.Write(p.Depth); w.Write(p.SortKey);
					if (p.Picture != DrawPictureKind.Ordinary)
						w.Write((byte)p.Picture);
					if (p.HasStainBinding)
						w.Write(p.StainBinding);
					if (p.Picture == DrawPictureKind.NormalBody) {
						if (!p.NormalStyle.Valid) throw new InvalidDataException("normal body style");
						w.Write(p.NormalStyle.Spin); w.Write(p.NormalStyle.Flags); w.Write(p.NormalStyle.Color);
						w.Write(p.NormalStyle.Pose.HasValue);
						if (p.NormalStyle.Pose is { } pose) { w.Write(pose.OffsetX); w.Write(pose.OffsetY); w.Write(pose.Angle); }
						w.Write(p.NormalStyle.Visibility != null);
						if (p.NormalStyle.Visibility is { } visible) {
							if (visible.PixelCount != p.Width * p.Height) throw new InvalidDataException("body visibility dimensions");
							w.Write(visible.Bytes);
						}
						w.Write(p.NormalStyle.ColorMap != null);
						if (p.NormalStyle.ColorMap is { } colorMap) {
							if (colorMap.PixelCount != p.Width * p.Height) throw new InvalidDataException("body colour map dimensions");
							w.Write(colorMap.Bytes);
						}
						w.Write(p.NormalStyle.Characters != null);
						if (p.NormalStyle.Characters is { } characters) {
							if (characters.PixelCount != p.Width * p.Height) throw new InvalidDataException("body character dimensions");
							w.Write(characters.Bytes);
						}
						w.Write(p.NormalStyle.Fire != null);
						if (p.NormalStyle.Fire is { } fire) {
							if (fire.PixelCount != p.Width * p.Height) throw new InvalidDataException("body fire dimensions");
							w.Write(fire.Bytes);
						}
					}
				}
				if (look.Limb is { } limb) {
					if (!limb.Valid(look.Parts)) throw new InvalidDataException("entity limb");
					w.Write(limb.Thigh); w.Write(limb.Calf); w.Write(limb.Knee);
				}
				if (!look.HasEmitters) {
					w.Write((byte)0);
					continue;
				}
				bool kept = KeptEmitters.Contains(id);
				w.Write(kept ? KeptMark : (byte)look.Emitters.Length);
				w.Write(look.X); w.Write(look.Y); w.Write(look.Rotation);
				if (!kept)
					foreach (EmitterSpec e in look.Emitters)
						e.Write(w);
			}
			w.Write((ushort)(gone - g0));
			for (int i = g0; i < gone; i++)
				w.Write(Gone[i]);
			w.Write((ushort)(released - r0));
			for (int i = r0; i < released; i++)
				w.Write(Released[i]);
			pages.Add(ms.ToArray());
		} while (shown < Shown.Count || gone < Gone.Count || released < Released.Count);
		return pages;
	}

	/// <summary>
	/// A page; new image names go into <paramref name="images"/>, which must already hold every number used, and run-time
	/// images' pixels into <paramref name="runtime"/>; released images leave both. A shown look whose emitters are kept
	/// carries <see cref="EntityLook.Kept"/>: the client keeps the ones it has.
	/// </summary>
	public static EntityFrame Read(BinaryReader r, Dictionary<ushort, string> images, Dictionary<string, RuntimePixels> runtime = null,
		IReadOnlyDictionary<string, RuntimePixels> prepared = null)
	{
		var f = new EntityFrame { Tick = r.ReadUInt32() };
		int n = r.ReadUInt16();
		for (int i = 0; i < n; i++) {
			ushort id = r.ReadUInt16();
			string path = Protocol.Text(r, 256);
			bool made = RuntimeImages.Is(path);
			if (id == 0 || !made && !SafeImage(path) || images.TryGetValue(id, out string known) && known != path || made && runtime == null)
				throw new InvalidDataException("entity image");
			if (made) {
				byte inline = r.ReadByte();
				if (inline == 1) {
					int length = r.ReadInt32();
					if (length is < RuntimeImages.HeaderBytes or > RuntimeImages.InlineBytes) throw new InvalidDataException("inline runtime image size");
					runtime[path] = RuntimeImages.Decode(Protocol.Bytes(r, length));
				}
				else if (inline == 0 && prepared != null && prepared.TryGetValue(path, out RuntimePixels pixels)) {
					runtime[path] = pixels; f.PreparedImages.Add(path);
				}
				else throw new InvalidDataException("runtime image not prepared");
			}
			images[id] = path;
			f.Images.Add((id, path));
		}
		n = r.ReadUInt16();
		for (int i = 0; i < n; i++) {
			int id = r.ReadInt32();
			byte wireKind = r.ReadByte(), kind = (byte)(wireKind & ~HasLimb);
			var clearance = MatterClearance.Read(r);
			byte count = r.ReadByte();
			if (id <= 0 || kind > EntityLook.Projectile || count > DrawPart.MaxParts)
				throw new InvalidDataException("entity look");
			var parts = new DrawPart[count];
			int stainParts = 0;
			int terminalTick = -1;
			bool wormStains = false;
			for (int k = 0; k < count; k++) {
				ushort image = r.ReadUInt16();
				short sx = r.ReadInt16(), sy = r.ReadInt16();
				ushort width = r.ReadUInt16(), height = r.ReadUInt16();
				float x = Protocol.Finite(r, 1e7f), y = Protocol.Finite(r, 1e7f), rot = Protocol.Finite(r, 1e4f);
				float ox = Protocol.Finite(r, 1e4f), oy = Protocol.Finite(r, 1e4f), scx = Protocol.Finite(r, 1e5f), scy = Protocol.Finite(r, 1e5f);
				byte wireEffects = r.ReadByte(), fx = (byte)(wireEffects & 3);
				var pickTier = (RigidPickTier)(wireEffects >> 2);
				uint tint = r.ReadUInt32();
				byte wireFlags = r.ReadByte(), flags = (byte)(wireFlags & ~HasPicture);
				float depth = Protocol.Finite(r, DrawPart.MaxDepth);
				int sortKey = r.ReadInt32();
				DrawPictureKind picture = (wireFlags & HasPicture) == 0 ? DrawPictureKind.Ordinary : (DrawPictureKind)r.ReadByte();
				string path = null;
				if (image != 0 && !images.TryGetValue(image, out path) || sx < 0 || sy < 0 || width > 4096 || height > 4096 ||
					(wireEffects & ~0x0F) != 0 ||
					(flags & DrawPart.XRay) != 0 && (flags != DrawPart.XRay || image != 0 || scx <= 0 || scx > 4096))
					throw new InvalidDataException("entity part");
				if ((wireFlags & HasPicture) != 0 && picture == DrawPictureKind.Ordinary)
					throw new InvalidDataException("entity picture kind");
				uint binding = (flags & DrawPart.StainSprite) != 0 ? r.ReadUInt32() : 0;
				var normal = picture == DrawPictureKind.NormalBody ? new NormalBodyStyle(r.ReadSingle(), r.ReadByte(), r.ReadUInt32()) : default;
				if (picture == DrawPictureKind.NormalBody && r.ReadBoolean()) normal = normal with { Pose = new(r.ReadDouble(), r.ReadDouble(), r.ReadDouble()) };
				if (picture == DrawPictureKind.NormalBody && r.ReadBoolean()) {
					int visibleCount = width * height;
					if (visibleCount is <= 0 or > 1024 * 1024) throw new InvalidDataException("body visibility dimensions");
					byte[] bits = r.ReadBytes((visibleCount + 7) / 8);
					if (!NormalBodyVisibility.ValidBits(visibleCount, bits)) throw new InvalidDataException("body visibility dimensions");
					normal = normal with { Visibility = new(visibleCount, bits) };
				}
				if (picture == DrawPictureKind.NormalBody && r.ReadBoolean()) {
					int colorCount = width * height;
					if (colorCount is <= 0 or > 1024 * 1024) throw new InvalidDataException("body colour map dimensions");
					byte[] bits = r.ReadBytes((colorCount * 3 + 7) / 8);
					if (!NormalBodyColorMap.ValidBits(colorCount, bits)) throw new InvalidDataException("body colour map dimensions");
					normal = normal with { ColorMap = new(colorCount, bits) };
				}
				if (picture == DrawPictureKind.NormalBody && r.ReadBoolean()) {
					int characterCount = checked(width * height), bytes = (characterCount + 7) / 8;
					byte[] bits = r.ReadBytes(bytes);
					if (!NormalBodyVisibility.ValidBits(characterCount, bits)) throw new InvalidDataException("body character dimensions");
					normal = normal with { Characters = new(characterCount, bits) };
				}
				if (picture == DrawPictureKind.NormalBody && r.ReadBoolean()) {
					int fireCount = checked(width * height);
					if (fireCount is < 1 or > 1024 * 1024) throw new InvalidDataException("body fire dimensions");
					byte[] rows = r.ReadBytes(fireCount);
					if (rows.Length != fireCount) throw new InvalidDataException("body fire length");
					normal = normal with { Fire = new(rows) };
				}
				if (!normal.Valid) throw new InvalidDataException("normal body style");
				var part = new DrawPart(path, sx, sy, width, height, x, y, rot, ox, oy, scx, scy, fx, tint, flags, binding, picture, normal, depth, sortKey, pickTier);
				if (!part.ValidPickTier)
					throw new InvalidDataException("entity part pick tier");
				if (RuntimeImages.Is(path) && runtime != null && runtime.TryGetValue(path, out var sourcePixels) &&
					sourcePixels.Surface != null && picture != DrawPictureKind.NormalBody)
					throw new InvalidDataException("normal image picture kind");
				if (picture == DrawPictureKind.FogAperture && !part.ValidFogAperture(kind))
					throw new InvalidDataException("entity fog aperture");
				if (picture == DrawPictureKind.BlinkingLight && !part.ValidBlinkingLight(f.Tick))
					throw new InvalidDataException("entity blinking light");
				if (part.IsTerminalBlink) {
					if (kind != EntityLook.Thing || terminalTick >= 0 && terminalTick != sx)
						throw new InvalidDataException("entity terminal light");
					terminalTick = sx;
				}
				if (picture is not (DrawPictureKind.Ordinary or DrawPictureKind.FogAperture or DrawPictureKind.BlinkingLight) && !ValidPicture(part, runtime))
					throw new InvalidDataException("entity picture");
				if (part.HasStainBinding) {
					bool worm = EntitySpriteStain.WormSprite(path).Family != WormStainFamily.None;
					if (kind != EntityLook.Thing || !part.CanShowStains || binding == 0 || ++stainParts > EntitySpriteStain.MaxBindings ||
						worm && !EntitySpriteStain.WormCrop(part))
						throw new InvalidDataException("entity stain sprite");
					wormStains |= worm;
				}
				else if ((flags & DrawPart.Invisible) != 0)
					throw new InvalidDataException("entity stain visibility");
				parts[k] = part;
			}
			if ((stainParts > 1 || wormStains) && !DistinctWormStains(parts))
				throw new InvalidDataException("entity stain bindings");
			EntityLimb? limb = null;
			if ((wireKind & HasLimb) != 0) {
				limb = new(r.ReadByte(), r.ReadByte(), r.ReadByte());
				if (!limb.Value.Valid(parts)) throw new InvalidDataException("entity limb");
			}
			byte emitters = r.ReadByte();
			if (terminalTick >= 0 && (emitters != 0 || Array.Exists(parts, p => !p.IsDetachedLight)))
				throw new InvalidDataException("entity terminal light look");
			if (emitters == 0) {
				f.Shown.Add((id, new(kind, parts, SourceClearance: clearance, Limb: limb)));
				continue;
			}
			if (emitters != KeptMark && emitters > EmitterSpec.MaxEmitters)
				throw new InvalidDataException("entity emitters");
			float ex = Protocol.Finite(r, 1e7f), ey = Protocol.Finite(r, 1e7f), er = Protocol.Finite(r, 1e4f);
			EmitterSpec[] specs = EntityLook.Kept;
			if (emitters != KeptMark) {
				specs = new EmitterSpec[emitters];
				for (int k = 0; k < specs.Length; k++)
					specs[k] = EmitterSpec.Read(r);
			}
			f.Shown.Add((id, new(kind, parts, specs, ex, ey, er, clearance, limb)));
		}
		n = r.ReadUInt16();
		for (int i = 0; i < n; i++)
			f.Gone.Add(r.ReadInt32());
		n = r.ReadUInt16();
		for (int i = 0; i < n; i++) {
			ushort id = r.ReadUInt16();
			if (!images.TryGetValue(id, out string path) || !RuntimeImages.Is(path))
				throw new InvalidDataException("entity image release");
			images.Remove(id);
			runtime?.Remove(path);
			f.Released.Add(id);
			f.ReleasedPaths.Add(path);
		}
		return f;
	}

	/// <summary>Only images of the player's own Noita data (data/…png), never a path out of it.</summary>
	public static bool SafeImage(string path) =>
		path.StartsWith("data/", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
		!path.Contains("..") && !path.Contains('\\') && !path.Contains(':');

	private static bool DistinctWormStains(DrawPart[] parts)
	{
		Span<uint> bindings = stackalloc uint[EntitySpriteStain.MaxBindings];
		Span<int> segments = stackalloc int[3];
		segments.Clear();
		WormStainFamily family = WormStainFamily.None;
		int count = 0;
		foreach (DrawPart part in parts) {
			var (candidate, segment) = EntitySpriteStain.WormSprite(part.Image);
			if (candidate != WormStainFamily.None) {
				if ((family != WormStainFamily.None && candidate != family) || !EntitySpriteStain.WormCrop(part) ||
					++segments[segment] > (segment == 1 ? EntitySpriteStain.WormBodySlots(candidate) : 1))
					return false;
				family = candidate;
			}
			if (!part.HasStainBinding)
				continue;
			if (segment < 0 || bindings[..count].Contains(part.StainBinding))
				return false;
			bindings[count++] = part.StainBinding;
		}
		return true;
	}

	private static bool ValidPicture(in DrawPart part, Dictionary<string, RuntimePixels> runtime)
	{
		if (part.Picture == DrawPictureKind.DefaultSprite)
			return part.ValidDefaultSprite;
		if (part.Picture == DrawPictureKind.SmoothSprite)
			return part.ValidSmoothSprite;
		if (part.Image == null || part.SourceX != 0 || part.SourceY != 0 || part.Effects != 0 ||
			!DrawPart.FullPictureSize(part.Width, part.Height))
			return false;
		bool made = RuntimeImages.Is(part.Image);
		if (made && (runtime == null || !runtime.TryGetValue(part.Image, out RuntimePixels pixels) ||
			part.Width != pixels.Width || part.Height != pixels.Height))
			return false;
		return part.Picture switch {
			DrawPictureKind.Body => made && runtime[part.Image].Surface == null && (part.Flags & ~(DrawPart.Lit | DrawPart.Solid)) == 0,
			DrawPictureKind.NormalBody => made && part.NormalStyle.Valid && runtime[part.Image].Surface != null &&
				(part.NormalStyle.Visibility == null || part.NormalStyle.Visibility.PixelCount == part.Width * part.Height) &&
				(part.NormalStyle.ColorMap == null || part.NormalStyle.ColorMap.PixelCount == part.Width * part.Height) &&
				(part.NormalStyle.Characters == null || part.NormalStyle.Characters.PixelCount == part.Width * part.Height) &&
				(part.Flags & ~(DrawPart.Lit | DrawPart.Solid)) == 0,
			DrawPictureKind.PixelSprite => part.Flags == DrawPart.Lit && part.Rotation == 0f && part.ScaleX > 0f && part.ScaleY > 0f,
			_ => false,
		};
	}
}

/// <summary>
/// What one client was last sent of the server's entities, so each send carries only what changed. Nothing is remembered
/// until <see cref="Sent"/>: a frame held back by the traffic budget is worked out again next time. The numbers of run-time
/// images no look the client has uses any more are released and given out again.
/// </summary>
public sealed class EntityDeltaTracker
{
	private readonly Dictionary<int, EntityLook> _sent = new();
	private readonly Dictionary<string, ushort> _images = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _runtimeUses = new(StringComparer.Ordinal);
	private readonly List<ushort> _free = new();
	private ushort _next;

	public int Known => _sent.Count;
	public bool Knows(int id) => _sent.ContainsKey(id);
	public bool KnowsImage(string path) => _images.ContainsKey(path);
	public bool TryLook(int id, out EntityLook look) => _sent.TryGetValue(id, out look);
	public EntityFrameDelivery Delivery { get; } = new();
	public RuntimeImageDelivery ImageTransfers { get; } = new();
	internal bool KnowsStain(int id, uint binding, string image = null) => _sent.TryGetValue(id, out EntityLook look) &&
		Array.Exists(look.Parts, p => p.StainBinding == binding && (image == null || p.Image == image));

	/// <summary>Run-time images the client holds now.</summary>
	public int RuntimeHeld => _runtimeUses.Count;

	public ushort ImageId(string path) => _images[path];

	private static void Count(Dictionary<string, int> uses, EntityLook look, int delta)
	{
		HashSet<string> seen = null;
		foreach (DrawPart p in look.Parts)
			if (p.Image != null && RuntimeImages.Is(p.Image) && (seen ??= new(StringComparer.Ordinal)).Add(p.Image))
				uses[p.Image] = uses.GetValueOrDefault(p.Image) + delta;
	}

	/// <summary>The frame bringing the client from what it was sent to <paramref name="now"/>; null when nothing changed.</summary>
	public EntityFrame Diff(uint tick, IReadOnlyDictionary<int, EntityLook> now)
	{
		var f = new EntityFrame { Tick = tick };
		var pending = new Dictionary<string, ushort>(StringComparer.Ordinal);
		int fromFree = 0, fresh = 0;
		ushort Number() => fromFree < _free.Count ? _free[_free.Count - 1 - fromFree++] : checked((ushort)(_next + ++fresh));
		var uses = new Dictionary<string, int>(_runtimeUses, StringComparer.Ordinal);
		foreach (var (id, look) in now) {
			bool had = _sent.TryGetValue(id, out EntityLook old);
			if (!look.HasEncodableCoordinates()) {
				if (had) Gone(id, old);
				continue;
			}
			if (had && old.Same(look))
				continue;
			f.Shown.Add((id, look));
			if (had && look.HasEmitters && old.SameEmitters(look))
				f.KeptEmitters.Add(id);
			if (had)
				Count(uses, old, -1);
			Count(uses, look, +1);
			foreach (DrawPart p in look.Parts)
				if (p.Image != null && !_images.ContainsKey(p.Image) && !pending.ContainsKey(p.Image)) {
					ushort n = Number();
					pending[p.Image] = n;
					f.Images.Add((n, p.Image));
				}
		}
		foreach (var (id, look) in _sent)
			if (!now.ContainsKey(id)) Gone(id, look);
		foreach (var (path, n) in uses)
			if (n <= 0 && _images.TryGetValue(path, out ushort number)) {
				f.Released.Add(number);
				f.ReleasedPaths.Add(path);
			}
		return f.Empty ? null : f;

		void Gone(int id, EntityLook old)
		{
			f.Gone.Add(id);
			Count(uses, old, -1);
		}
	}

	/// <summary>The id an image has in <paramref name="f"/> or earlier frames (for encoding before <see cref="Sent"/>).</summary>
	public Func<string, ushort> Ids(EntityFrame f)
	{
		var map = new Dictionary<string, ushort>(_images, StringComparer.Ordinal);
		foreach (var (id, path) in f.Images)
			map[path] = id;
		return path => map[path];
	}

	public void Sent(EntityFrame f)
	{
		foreach (var (id, path) in f.Images) {
			_images[path] = id;
			if (!_free.Remove(id))
				_next = Math.Max(_next, id);
		}
		foreach (var (id, look) in f.Shown) {
			if (_sent.TryGetValue(id, out EntityLook old))
				Count(_runtimeUses, old, -1);
			Count(_runtimeUses, look, +1);
			_sent[id] = look;
		}
		foreach (int id in f.Gone)
			if (_sent.Remove(id, out EntityLook old))
				Count(_runtimeUses, old, -1);
		foreach (string path in f.ReleasedPaths)
			if (_images.Remove(path, out ushort number))
				_free.Add(number);
		List<string> unused = null;
		foreach (var (path, n) in _runtimeUses)
			if (n <= 0)
				(unused ??= new()).Add(path);
		if (unused != null)
			foreach (string path in unused)
				_runtimeUses.Remove(path);
	}

	public void Clear()
	{
		Delivery.Clear(); ImageTransfers.Clear();
		_sent.Clear();
		_images.Clear();
		_runtimeUses.Clear();
		_free.Clear();
		_next = 0;
	}
}

/// <summary>
/// Where a remote rigid body stands solid for the client's player (MP S3): the polygons Noita makes from its image's opaque
/// pixels (<see cref="Physics.BodyOutline.Polygons"/>, the owner's fixtures), each placed as the piece is drawn and taken
/// as the axis-aligned box round it, as the single-player contacts take each fixture's box. Its pixels as boxes
/// (<see cref="Boxes"/>) are where it stands in the matter.
/// </summary>
public static class SolidParts
{
	/// <summary>A physical image may remain in view while its retained native body origin is outside it.</summary>
	public static bool IntersectsView(in DrawPart part, float centerX, float centerY, float halfWidth, float halfHeight)
	{
		DrawPart placed = part;
		if (part.Picture == DrawPictureKind.NormalBody && part.NormalStyle.Pose is { } pose)
			placed = part with { X = part.X + (float)pose.OffsetX * WorldScale.WorldPixelsPerNoitaPixel,
				Y = part.Y + (float)pose.OffsetY * WorldScale.WorldPixelsPerNoitaPixel, Rotation = (float)pose.Angle };
		var (x0, y0, x1, y1) = Place(placed, (0, 0, part.Width, part.Height));
		const float margin = WorldScale.WorldPixelsPerNoitaPixel;
		return x1 + margin >= centerX - halfWidth && x0 - margin <= centerX + halfWidth &&
			y1 + margin >= centerY - halfHeight && y0 - margin <= centerY + halfHeight;
	}

	/// <summary>The opaque pixels of a piece's image region as boxes (image pixels relative to the region).</summary>
	public static List<(int x, int y, int w, int h)> Boxes(int width, int height, Func<int, int, bool> opaque)
	{
		var mask = new bool[width, height];
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				mask[x, y] = opaque(x, y);
		return Physics.PhysicsWorld.Boxes(mask);
	}

	/// <summary>The fixture polygons of a piece's image region (image pixels relative to the region).</summary>
	public static List<System.Numerics.Vector2[]> Polygons(int width, int height, Func<int, int, bool> opaque, bool characterMask = false)
	{
		var mask = new bool[width, height];
		for (int y = 0; y < height; y++)
			for (int x = 0; x < width; x++)
				mask[x, y] = opaque(x, y);
		return characterMask ? Physics.BodyPlatform.CharacterPolygons(mask) : Physics.BodyOutline.Polygons(mask);
	}

	/// <summary>A polygon of the piece's image placed where the piece is drawn: the world-axis box round its vertices.</summary>
	public static (float x0, float y0, float x1, float y1) Place(in DrawPart p, System.Numerics.Vector2[] polygon)
	{
		float cos = MathF.Cos(p.Rotation), sin = MathF.Sin(p.Rotation);
		float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
		foreach (var q in polygon) {
			float u = (q.X - p.OriginX) * p.ScaleX, v = (q.Y - p.OriginY) * p.ScaleY;
			float wx = p.X + u * cos - v * sin, wy = p.Y + u * sin + v * cos;
			x0 = MathF.Min(x0, wx);
			y0 = MathF.Min(y0, wy);
			x1 = MathF.Max(x1, wx);
			y1 = MathF.Max(y1, wy);
		}
		return (x0, y0, x1, y1);
	}

	/// <summary>Where the centre of the piece's image pixel (x, y) is drawn (world px).</summary>
	public static (float x, float y) PixelCentre(in DrawPart p, int x, int y)
	{
		float cos = MathF.Cos(p.Rotation), sin = MathF.Sin(p.Rotation);
		float u = (x + 0.5f - p.OriginX) * p.ScaleX, v = (y + 0.5f - p.OriginY) * p.ScaleY;
		return (p.X + u * cos - v * sin, p.Y + u * sin + v * cos);
	}

	/// <summary>A box of the piece's image placed where the piece is drawn: the world-axis box round its corners.</summary>
	public static (float x0, float y0, float x1, float y1) Place(in DrawPart p, (int x, int y, int w, int h) box)
	{
		float cos = MathF.Cos(p.Rotation), sin = MathF.Sin(p.Rotation);
		float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
		for (int k = 0; k < 4; k++) {
			float u = ((k & 1) == 0 ? box.x : box.x + box.w) - p.OriginX, v = ((k & 2) == 0 ? box.y : box.y + box.h) - p.OriginY;
			u *= p.ScaleX;
			v *= p.ScaleY;
			float wx = p.X + u * cos - v * sin, wy = p.Y + u * sin + v * cos;
			x0 = MathF.Min(x0, wx);
			y0 = MathF.Min(y0, wy);
			x1 = MathF.Max(x1, wx);
			y1 = MathF.Max(y1, wy);
		}
		return (x0, y0, x1, y1);
	}
}
