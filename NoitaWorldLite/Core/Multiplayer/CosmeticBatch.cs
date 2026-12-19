using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A cosmetic particle as the owner emitted it (world px, px per frame, packed colour, frames).</summary>
public readonly record struct ParticleShot(float X, float Y, float VX, float VY, uint Color, float Life, float Gravity, float Drag, byte Flags,
	float AirForce = 0, float AirScale = 1, bool Continuous = false, byte CellType = 0, bool NativeSlot = false)
{
	public CastStamp Stamp { get; init; }
	public const byte Glow = 1, Fade = 2, Collide = 4;
	/// <summary>The colour's alpha is Noita's starting alpha (a particle emitter's particle, <c>Particles.Emit</c>'s noitaAlpha).</summary>
	public const byte NoitaAlpha = 8;
	public const byte DrawLong = 16, DrawOnGrid = 32;
	public const byte RasterFlags = DrawLong | DrawOnGrid | GridParticleGlow.AppearanceMask;
	public GridParticleAppearance Appearance => GridParticleGlow.AppearanceOf(Flags);
	internal bool FractionalLife => Continuous || NativeSlot;
	internal int Bytes => FractionalLife ? CosmeticBatch.ContinuousParticleBytes : CosmeticBatch.ParticleBytes;
	/// <summary>Every flag a particle can carry.</summary>
	public const byte All = Glow | Fade | Collide | NoitaAlpha | RasterFlags;
	internal bool Sendable =>
		MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f && MathF.Abs(VX) <= 1e4f && MathF.Abs(VY) <= 1e4f &&
		CellType <= 4 && Life is >= 0f and <= ushort.MaxValue &&
		MathF.Abs(Gravity) <= 1e3f && MathF.Abs(Drag) <= 1f && (Drag >= 0f || NativeSlot) &&
		MathF.Abs(AirForce) <= 1e4f && MathF.Abs(AirScale) <= 1e4f &&
		!((NativeSlot || (Flags & GridParticleGlow.AppearanceMask) != 0) && (Flags & NoitaAlpha) == 0) &&
		!(Continuous && (Flags & (NoitaAlpha | DrawLong | DrawOnGrid)) != NoitaAlpha);
}

/// <summary>The world layer chosen by a native sprite particle emitter.</summary>
public enum SpriteParticleLayer : byte { Legacy, Rear, Front, AfterScene }

/// <summary>A sprite effect as it stood when the owner made it (the sprite file, its animation, motion, colour and age).</summary>
public sealed record SpriteShot(string Sprite, string Animation, float X, float Y, float VX, float VY, float Rotation, float AngularVel,
	float ScaleX, float ScaleY, float ScaleVelX, float ScaleVelY, float Gravity, float Slowdown, uint Color, float[] Rgba, float[] RgbaVel, float FadeStart, byte Flags, ushort Age, ushort Lifetime)
{
	public CastStamp Stamp { get; init; }
	public const byte Additive = 1, Emissive = 2, Centered = 4, ExplosionAnimation = 32;
	private const int LayerShift = 3;
	private const byte LayerMask = 3 << LayerShift;

	public SpriteParticleLayer Layer => (SpriteParticleLayer)((Flags & LayerMask) >> LayerShift);
	public static byte LayerBits(SpriteParticleLayer layer) => (byte)((byte)layer << LayerShift);

	internal bool ValidFlags => (Flags & ~(Additive | Emissive | Centered | LayerMask | ExplosionAnimation)) == 0 &&
		(Layer == SpriteParticleLayer.Legacy ||
			((Flags & Emissive) != 0) == (Layer == SpriteParticleLayer.AfterScene) &&
			((Flags & ExplosionAnimation) == 0 || Layer == SpriteParticleLayer.Rear));
	public const int MaxFogApertureFrames = 30;
	public const float MaxFogApertureScale = 32f;
	internal const float FogApertureMarker = -1f;

	// A detached, short fog-only sprite uses the existing record bytes. Legacy replay always paints transparent
	// Color and only rebuilds that tint if RgbaVel is nonzero. RGB can therefore carry the three 16-bit chunks of
	// the server clock, with aperture alpha in A. Negative FadeStart is reserved for this exact inert record.
	public static SpriteShot FogAperture(string sprite, string animation, float x, float y, float rotation, float sx, float sy,
		float alpha, ushort age, ushort lifetime, long sentAt)
	{
		if (sentAt is < 0 or >= (1L << 48))
			throw new ArgumentOutOfRangeException(nameof(sentAt));
		float Chunk(int shift) => (ushort)(sentAt >> shift) / 65535f;
		return new(sprite, animation, x, y, 0f, 0f, rotation, 0f, sx, sy, 0f, 0f, 0f, 0f, 0,
			new[] { Chunk(0), Chunk(16), Chunk(32), alpha }, new float[4], FogApertureMarker, 0, age, lifetime);
	}

	public bool TryGetFogAperture(out long sentAt)
	{
		sentAt = 0;
		if (FadeStart != FogApertureMarker || Color != 0 || Flags != 0 || VX != 0f || VY != 0f || AngularVel != 0f ||
			ScaleVelX != 0f || ScaleVelY != 0f || Gravity != 0f || Slowdown != 0f || Age >= Lifetime ||
			Lifetime > MaxFogApertureFrames || string.IsNullOrEmpty(Animation) ||
			Math.Abs(ScaleX) is not (> 0f and <= MaxFogApertureScale) ||
			Math.Abs(ScaleY) is not (> 0f and <= MaxFogApertureScale) || RgbaVel is not [0f, 0f, 0f, 0f] ||
			Rgba is not [>= 0f and <= 1f, >= 0f and <= 1f, >= 0f and <= 1f, > 0f and <= 1f])
			return false;
		long Chunk(int index) => (long)MathF.Round(Rgba[index] * 65535f);
		sentAt = Chunk(0) | Chunk(1) << 16 | Chunk(2) << 32;
		return true;
	}

	/// <summary>Keep the owner's age and skip complete frames spent in transport.</summary>
	public int FogApertureAge(double elapsedMs) =>
		double.IsNaN(elapsedMs) ? Lifetime : Math.Min(Lifetime, Age + (int)Math.Clamp(elapsedMs * 0.06, 0, Lifetime));

	internal bool Sendable
	{
		get {
			if (Sprite == null || Protocol.Utf8.GetByteCount(Sprite) > 256 || Protocol.Utf8.GetByteCount(Animation ?? "") > 64 ||
				!Sprite.StartsWith("data/", StringComparison.Ordinal) || Sprite.Contains("..") || Sprite.Contains('\\') || Sprite.Contains(':') ||
				!(Sprite.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || Sprite.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) ||
				!(MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f && MathF.Abs(VX) <= 1e4f && MathF.Abs(VY) <= 1e4f &&
				  MathF.Abs(Rotation) <= 1e4f && MathF.Abs(AngularVel) <= 1e3f &&
				  MathF.Abs(ScaleX) <= 1e3f && MathF.Abs(ScaleY) <= 1e3f && MathF.Abs(ScaleVelX) <= 1e3f && MathF.Abs(ScaleVelY) <= 1e3f &&
				  MathF.Abs(Gravity) <= 1e3f && MathF.Abs(Slowdown) <= 1e3f && MathF.Abs(FadeStart) <= 2f) ||
				Rgba is not { Length: 4 } || RgbaVel is not { Length: 4 } ||
				!ValidFlags || FadeStart == FogApertureMarker && !TryGetFogAperture(out _))
				return false;
			for (int i = 0; i < 4; i++)
				if (!(MathF.Abs(Rgba[i]) <= 2f && MathF.Abs(RgbaVel[i]) <= 2f))
					return false;
			return true;
		}
	}
}

/// <summary>A Terraria sound (vanilla sound files only) at a world position.</summary>
public sealed record SoundShot(string Path, int[] Variants, float Volume, float Pitch, float PitchVariance, byte MaxInstances, byte Limit, float X, float Y)
{
	public CastStamp Stamp { get; init; }
	internal bool Sendable
	{
		get {
			if (Path == null || Protocol.Utf8.GetByteCount(Path) > 128 ||
				!Path.StartsWith("Terraria/Sounds/", StringComparison.Ordinal) || Path.Contains("..") || Path.Contains('\\') || Path.Contains(':') ||
				Variants is not { Length: <= 32 } ||
				!(MathF.Abs(Volume) <= 4f && MathF.Abs(Pitch) <= 4f && MathF.Abs(PitchVariance) <= 4f &&
				  MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f))
				return false;
			foreach (int variant in Variants)
				if (variant is < short.MinValue or > short.MaxValue)
					return false;
			return true;
		}
	}
}
public readonly record struct LightShot(float X, float Y, uint Rgb)
{
	public CastStamp Stamp { get; init; }
	internal bool Sendable => MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f;
	public static implicit operator LightShot((float X, float Y, uint Rgb) p) => new(p.X, p.Y, p.Rgb);
}
public readonly record struct ShakeShot(float X, float Y, float Strength)
{
	public CastStamp Stamp { get; init; }
	internal bool Sendable => MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f && Strength is >= 0f and <= CosmeticBatch.MaxShake;
	public static implicit operator ShakeShot((float X, float Y, float Strength) p) => new(p.X, p.Y, p.Strength);
}

/// <summary>
/// What a client shows of one server tick's cosmetic effects around its player (MP S3): particles, sprite effects, flashes of
/// light (colour in hundredths), sounds and camera shakes. Clients play them in their own particle system; nothing here
/// changes the world.
/// </summary>
public sealed class CosmeticBatch
{
	private const byte NativeSlotPlacement = 0x80;
	public uint Tick;
	public long SampledAt;
	public readonly List<ParticleShot> Particles = new();
	/// <summary>Already sampled FIRE births in Noita px and px/s, including native lifetime and dimensions.</summary>
	public readonly List<FireParticles.Record> Fire = new();
	public readonly List<SpriteShot> Sprites = new();
	public readonly List<LightShot> Lights = new();
	public readonly List<SoundShot> Sounds = new();
	/// <summary>Noita camera shake strength the wire accepts (scripts shake by up to 200).</summary>
	public const float MaxShake = 1000;

	public readonly List<ShakeShot> Shakes = new();

	public readonly List<NativeSoundShot> NativeSounds = new();
	public readonly record struct DamageNumber(int Target, float X, float Y, int Amount, bool Critical)
	{
		internal bool Sendable => Target > 0 && Amount >= 0 && (Amount > 0 || !Critical) && MathF.Abs(X) <= 1e7f && MathF.Abs(Y) <= 1e7f;
	}
	public readonly List<DamageNumber> DamageNumbers = new();

	internal static bool SendableFire(in FireParticles.Record p) =>
		p.ValidBirth && MathF.Abs(p.X) <= 1e7f && MathF.Abs(p.Y) <= 1e7f && MathF.Abs(p.VX) <= 1e4f && MathF.Abs(p.VY) <= 1e4f;
	public bool Empty => Particles.Count == 0 && Fire.Count == 0 && Sprites.Count == 0 && Lights.Count == 0 &&
		Sounds.Count == 0 && Shakes.Count == 0 && NativeSounds.Count == 0 && DamageNumbers.Count == 0;

	public void Clear()
	{
		Tick = 0;
		SampledAt = 0;
		Particles.Clear();
		Fire.Clear();
		Sprites.Clear();
		Lights.Clear();
		Sounds.Clear();
		Shakes.Clear();
		NativeSounds.Clear();
		DamageNumbers.Clear();
	}

	public const int ParticleBytes = 40, MaxParticles = 1000, MaxOthers = 200;
	public const int FireBytes = 24;
	public const int MaxNativeSounds = 24;
	public const int MaxDamageNumbers = 64;
	public const int DamageNumberBytes = 17;
	internal const float NativeSoundReach = 2400f / WorldScale.WorldPixelsPerNoitaPixel;
	internal const int ContinuousParticleBytes = ParticleBytes + sizeof(float) - sizeof(ushort);

	// Use the same peer radius as Terraria's position-scoped cosmetic sounds. The worker still applies event attenuation.
	internal int CopyNativeSoundsNear(CosmeticBatch destination, float noitaX, float noitaY, Predicate<int> canReceive = null)
	{
		int bytes = 0;
		for (int index = 0; index < NativeSounds.Count && destination.NativeSounds.Count < MaxNativeSounds; index++) {
			if (canReceive?.Invoke(index) == false)
				continue;
			NativeSoundShot shot = NativeSounds[index];
			float dx = shot.X - noitaX, dy = shot.Y - noitaY;
			if (dx * dx + dy * dy < NativeSoundReach * NativeSoundReach) {
				destination.NativeSounds.Add(shot);
				bytes += shot.Bytes;
			}
		}
		return bytes;
	}

	public void Write(BinaryWriter w) => Write(w, 0);
	internal void Write(BinaryWriter w, uint viewer)
	{
		w.Write(Tick);
		w.Write(SampledAt);
		w.Write((ushort)Particles.Count);
		foreach (ParticleShot p in Particles) {
			w.Write(p.X); w.Write(p.Y); w.Write(p.VX); w.Write(p.VY); w.Write(p.Color);
			if (p.CellType > 4) throw new InvalidDataException("cosmetic particle cell type");
			w.Write((byte)(p.CellType << 1 | (p.Continuous ? 1 : 0) | (p.NativeSlot ? NativeSlotPlacement : 0)));
			if (p.FractionalLife) w.Write(p.Life);
			else w.Write((ushort)p.Life);
			w.Write(p.Gravity); w.Write(p.Drag); w.Write(p.Flags);
			w.Write(p.AirForce); w.Write(p.AirScale);
		}
		w.Write((ushort)Fire.Count);
		foreach (FireParticles.Record p in Fire) {
			if (!p.ValidBirth) throw new InvalidDataException("fire particle birth");
			w.Write(p.X); w.Write(p.Y); w.Write(p.VX); w.Write(p.VY); w.Write(p.Color);
			w.Write(p.Life); w.Write(p.InitialLife); w.Write(p.Width); w.Write(p.Height);
		}
		w.Write((byte)Sprites.Count);
		foreach (SpriteShot s in Sprites) {
			Protocol.Text(w, s.Sprite, 256); Protocol.Text(w, s.Animation ?? "", 64);
			w.Write(s.X); w.Write(s.Y); w.Write(s.VX); w.Write(s.VY); w.Write(s.Rotation); w.Write(s.AngularVel);
			w.Write(s.ScaleX); w.Write(s.ScaleY); w.Write(s.ScaleVelX); w.Write(s.ScaleVelY); w.Write(s.Gravity); w.Write(s.Slowdown); w.Write(s.Color);
			for (int i = 0; i < 4; i++) w.Write(s.Rgba[i]);
			for (int i = 0; i < 4; i++) w.Write(s.RgbaVel[i]);
			w.Write(s.FadeStart); w.Write(s.Flags); w.Write(s.Age); w.Write(s.Lifetime);
		}
		w.Write((byte)Lights.Count);
		foreach (var (x, y, rgb) in Lights) { w.Write(x); w.Write(y); w.Write(rgb); }
		w.Write((byte)Sounds.Count);
		foreach (SoundShot s in Sounds) {
			Protocol.Text(w, s.Path, 128);
			w.Write((byte)s.Variants.Length);
			foreach (int v in s.Variants) w.Write((short)v);
			w.Write(s.Volume); w.Write(s.Pitch); w.Write(s.PitchVariance); w.Write(s.MaxInstances); w.Write(s.Limit); w.Write(s.X); w.Write(s.Y);
		}
		w.Write((byte)Shakes.Count);
		foreach (var (x, y, strength) in Shakes) { w.Write(x); w.Write(y); w.Write(strength); }
		if (NativeSounds.Count > MaxNativeSounds) throw new InvalidDataException("native cosmetic sounds");
		w.Write((byte)NativeSounds.Count);
		foreach (NativeSoundShot shot in NativeSounds)
			shot.Write(w);
		if (DamageNumbers.Count > MaxDamageNumbers) throw new InvalidDataException("cosmetic damage numbers");
		w.Write((byte)DamageNumbers.Count);
		foreach (var number in DamageNumbers) {
			w.Write(number.Target); w.Write(number.X); w.Write(number.Y); w.Write(number.Amount); w.Write(number.Critical);
		}
		var tags = new CastMemberWriter(w,viewer);
		for (int i = 0; i < Particles.Count; i++) tags.Add(i, Particles[i].Stamp);
		for (int i = 0; i < Fire.Count; i++) tags.Add(1024 + i, Fire[i].Stamp);
		for (int i = 0; i < Sprites.Count; i++) tags.Add(2048 + i, Sprites[i].Stamp);
		for (int i = 0; i < Lights.Count; i++) tags.Add(3072 + i, Lights[i].Stamp);
		for (int i = 0; i < Sounds.Count; i++) tags.Add(4096 + i, Sounds[i].Stamp);
		for (int i = 0; i < Shakes.Count; i++) tags.Add(5120 + i, Shakes[i].Stamp);
		for (int i = 0; i < NativeSounds.Count; i++) tags.Add(6144 + i, NativeSounds[i].Stamp);
	}

	public static CosmeticBatch Read(BinaryReader r)
	{
		var b = new CosmeticBatch { Tick = r.ReadUInt32(), SampledAt = r.ReadInt64() };
		if (b.SampledAt < 0) throw new InvalidDataException("cosmetic batch time");
		int n = r.ReadUInt16();
		if (n > MaxParticles) throw new InvalidDataException("cosmetic particles");
		for (int i = 0; i < n; i++) {
			float x = Protocol.Finite(r, 1e7f), y = Protocol.Finite(r, 1e7f), vx = Protocol.Finite(r, 1e4f), vy = Protocol.Finite(r, 1e4f);
			uint color = r.ReadUInt32();
			byte placement = r.ReadByte(), cellType = (byte)((placement & ~NativeSlotPlacement) >> 1);
			if (cellType > 4) throw new InvalidDataException("cosmetic particle cell type");
			bool continuous = (placement & 1) != 0, nativeSlot = (placement & NativeSlotPlacement) != 0;
			float life = continuous || nativeSlot ? Protocol.Finite(r, ushort.MaxValue) : r.ReadUInt16();
			float gravity = Protocol.Finite(r, 1e3f), drag = Protocol.Finite(r, 1f); byte flags = r.ReadByte();
			float air = Protocol.Finite(r, 1e4f), airScale = Protocol.Finite(r, 1e4f);
			if (life < 0 || drag < 0 && !nativeSlot ||
				((nativeSlot || (flags & GridParticleGlow.AppearanceMask) != 0) && (flags & ParticleShot.NoitaAlpha) == 0) ||
				continuous && (flags & (ParticleShot.NoitaAlpha | ParticleShot.DrawLong | ParticleShot.DrawOnGrid)) != ParticleShot.NoitaAlpha)
				throw new InvalidDataException("cosmetic particle");
			b.Particles.Add(new(x, y, vx, vy, color, life, gravity, drag, flags, air, airScale, continuous, cellType, nativeSlot));
		}
		n = r.ReadUInt16();
		if (n > MaxParticles) throw new InvalidDataException("cosmetic fire particles");
		for (int i = 0; i < n; i++) {
			var p = new FireParticles.Record {
				X = Protocol.Finite(r, 1e7f), Y = Protocol.Finite(r, 1e7f), VX = Protocol.Finite(r, 1e4f), VY = Protocol.Finite(r, 1e4f),
				Color = r.ReadUInt32(), Life = r.ReadSByte(), InitialLife = r.ReadSByte(), Width = r.ReadByte(), Height = r.ReadByte(),
			};
			if (!p.ValidBirth) throw new InvalidDataException("fire particle birth");
			b.Fire.Add(p);
		}
		n = r.ReadByte();
		if (n > MaxOthers) throw new InvalidDataException("cosmetic sprites");
		for (int i = 0; i < n; i++) {
			string sprite = Protocol.Text(r, 256), anim = Protocol.Text(r, 64);
			if (!sprite.StartsWith("data/", StringComparison.Ordinal) || sprite.Contains("..") || sprite.Contains('\\') || sprite.Contains(':') ||
				!(sprite.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || sprite.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
				throw new InvalidDataException("cosmetic sprite");
			float x = Protocol.Finite(r, 1e7f), y = Protocol.Finite(r, 1e7f), vx = Protocol.Finite(r, 1e4f), vy = Protocol.Finite(r, 1e4f);
			float rot = Protocol.Finite(r, 1e4f), av = Protocol.Finite(r, 1e3f);
			float sx = Protocol.Finite(r, 1e3f), sy = Protocol.Finite(r, 1e3f), svx = Protocol.Finite(r, 1e3f), svy = Protocol.Finite(r, 1e3f);
			float g = Protocol.Finite(r, 1e3f), slow = Protocol.Finite(r, 1e3f);
			uint color = r.ReadUInt32();
			var rgba = new float[4]; var rgbaVel = new float[4];
			for (int k = 0; k < 4; k++) rgba[k] = Protocol.Finite(r, 2f);
			for (int k = 0; k < 4; k++) rgbaVel[k] = Protocol.Finite(r, 2f);
			float fade = Protocol.Finite(r, 2f); byte flags = r.ReadByte(); ushort age = r.ReadUInt16(), lifetime = r.ReadUInt16();
			var shot = new SpriteShot(sprite, anim, x, y, vx, vy, rot, av, sx, sy, svx, svy, g, slow, color, rgba, rgbaVel, fade, flags, age, lifetime);
			if (!shot.ValidFlags || fade == SpriteShot.FogApertureMarker && !shot.TryGetFogAperture(out _))
				throw new InvalidDataException("cosmetic sprite flags or fog aperture");
			b.Sprites.Add(shot);
		}
		n = r.ReadByte();
		if (n > MaxOthers) throw new InvalidDataException("cosmetic lights");
		for (int i = 0; i < n; i++)
			b.Lights.Add((Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e7f), r.ReadUInt32()));
		n = r.ReadByte();
		if (n > MaxOthers) throw new InvalidDataException("cosmetic sounds");
		for (int i = 0; i < n; i++) {
			string path = Protocol.Text(r, 128);
			if (!path.StartsWith("Terraria/Sounds/", StringComparison.Ordinal) || path.Contains("..") || path.Contains('\\') || path.Contains(':'))
				throw new InvalidDataException("cosmetic sound");
			var variants = new int[r.ReadByte()];
			if (variants.Length > 32) throw new InvalidDataException("cosmetic sound variants");
			for (int k = 0; k < variants.Length; k++) variants[k] = r.ReadInt16();
			float volume = Protocol.Finite(r, 4f), pitch = Protocol.Finite(r, 4f), pv = Protocol.Finite(r, 4f);
			byte max = r.ReadByte(), limit = r.ReadByte();
			b.Sounds.Add(new(path, variants, volume, pitch, pv, max, limit, Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e7f)));
		}
		n = r.ReadByte();
		if (n > MaxOthers) throw new InvalidDataException("cosmetic shakes");
		for (int i = 0; i < n; i++)
			b.Shakes.Add((Protocol.Finite(r, 1e7f), Protocol.Finite(r, 1e7f), Protocol.Finite(r, MaxShake)));
		n = r.ReadByte();
		if (n > MaxNativeSounds) throw new InvalidDataException("native cosmetic sounds");
		for (int i = 0; i < n; i++)
			b.NativeSounds.Add(NativeSoundShot.Read(r));
		n = r.ReadByte();
		if (n > MaxDamageNumbers) throw new InvalidDataException("cosmetic damage numbers");
		for (int i = 0; i < n; i++) {
			int target = r.ReadInt32();
			float x = Protocol.Finite(r, 1e7f), y = Protocol.Finite(r, 1e7f);
			int amount = r.ReadInt32();
			byte flags = r.ReadByte();
			if (target <= 0 || amount < 0 || flags > 1 || amount == 0 && flags != 0) throw new InvalidDataException("cosmetic damage number");
			b.DamageNumbers.Add(new(target, x, y, amount, flags != 0));
		}
		CastMemberWriter.Read(r, (slot, stamp) => {
			int i = slot & 1023;
			switch (slot >> 10) {
				case 0 when i < b.Particles.Count: b.Particles[i] = b.Particles[i] with { Stamp = stamp }; break;
				case 1 when i < b.Fire.Count: b.Fire[i] = b.Fire[i] with { Stamp = stamp }; break;
				case 2 when i < b.Sprites.Count: b.Sprites[i] = b.Sprites[i] with { Stamp = stamp }; break;
				case 3 when i < b.Lights.Count: b.Lights[i] = b.Lights[i] with { Stamp = stamp }; break;
				case 4 when i < b.Sounds.Count: b.Sounds[i] = b.Sounds[i] with { Stamp = stamp }; break;
				case 5 when i < b.Shakes.Count: b.Shakes[i] = b.Shakes[i] with { Stamp = stamp }; break;
				case 6 when i < b.NativeSounds.Count: b.NativeSounds[i] = b.NativeSounds[i] with { Stamp = stamp }; break;
				default: throw new InvalidDataException("cast cosmetic member");
			}
		});
		return b;
	}
}
