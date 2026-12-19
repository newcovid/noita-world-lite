using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct LateSpriteStream(Guid WorldSession, uint RunEpoch, Guid RegistryEpoch)
{
	internal void Validate()
	{
		if (WorldSession == Guid.Empty || RegistryEpoch == Guid.Empty)
			throw new InvalidDataException("late sprite stream");
	}
}

public enum LateSpriteStage : byte { World, AfterScene, None }
public enum LateSpriteSampling : byte { Ordinary, Default, Smooth }
public enum LateSpriteRetirementReason : byte { Removed, InterestExit }
public readonly record struct LateSpriteOwner(int EntityId, int ComponentId)
{
	internal bool Valid => EntityId > 0 && ComponentId > 0;
}

public readonly record struct LateSpriteRgba(float R, float G, float B, float A);

/// <summary>The current stain renderer's unmirrored reference pose, independent of entity image-table bindings.</summary>
public readonly record struct LateSpriteStainLayout(int X, int Y, int Width, int Height,
	float AnchorX, float AnchorY, float HitboxX, float HitboxY, bool Fade);

/// <summary>Only display values: these do not install or alter formal material rules.</summary>
public readonly record struct LateSpriteStainMaterial(ushort Material, uint Colour, byte LiquidStainFlags);

/// <summary>A snapshot-local material grid. The caller's buffer is copied and never exposed writable.</summary>
public sealed class LateSpriteStainGrid
{
	public const int MaxSide = 128, MaxCells = 2048;
	private readonly ushort[] _pixels;
	public ushort Id { get; }
	public int Width { get; }
	public int Height { get; }
	public ReadOnlySpan<ushort> Pixels => _pixels;
	public LateSpriteStainGrid(ushort id, int width, int height, ReadOnlySpan<ushort> pixels)
	{
		if (id == 0 || width is < 1 or > MaxSide || height is < 1 or > MaxSide ||
			(long)width * height > MaxCells || pixels.Length != width * height)
			throw new InvalidDataException("late sprite stain grid");
		Id = id; Width = width; Height = height; _pixels = pixels.ToArray();
	}
}

public readonly record struct LateSpriteStain(ushort Grid, LateSpriteStainLayout Layout, uint BaseTint, bool Invisible);
public enum LateSpriteFlashMode : byte { None, SourceAlphaMask }
public readonly record struct LateSpriteHit(uint HitTick, SpriteHitColor Colour);

/// <summary>Eligibility and sampled hit state; a mask takes priority over stain/invisibility when rendered.</summary>
public readonly record struct LateSpriteAppearance(uint ObservedThroughTick, LateSpriteFlashMode FlashMode,
	LateSpriteHit? Hit, LateSpriteStain? Stain)
{
	public static LateSpriteAppearance None(uint observedThroughTick) => new(observedThroughTick, LateSpriteFlashMode.None, null, null);
}

/// <summary>The selected animation's immutable rendering data, including authored offsets.</summary>
public readonly record struct LateSpriteAnimation(string Name, int FrameCount, int FrameWidth, int FrameHeight,
	float FrameWait, int FramesPerRow, int PosX, int PosY, bool Loop, bool ShrinkByOnePixel,
	string NextAnimation, bool HasOffset, float OffsetX, float OffsetY);

public readonly record struct LateSpriteDefinition(ushort Id, string File, string Image, int ImageWidth, int ImageHeight,
	float OffsetX, float OffsetY, bool Emissive, bool Additive, LateSpriteAnimation? Animation = null);

/// <summary>One sampled Sprite colour operation. Its component identity supplies the world sort key.</summary>
public readonly record struct LateSpriteColour(ushort Definition, short SourceX, short SourceY, ushort Width, ushort Height,
	float X, float Y, float Rotation, float OriginX, float OriginY, float ScaleX, float ScaleY,
	byte Effects, uint Tint, bool Lit, bool Additive, LateSpriteSampling Sampling, float Depth, bool NativeCoverage);

public readonly record struct LateSpriteComponent(LateSpriteOwner Owner, ulong Generation, bool CachedAfterScene,
	LateSpriteStage Stage, bool Enabled, bool Visible, bool Ready, bool Eligible, ulong ChildId,
	LateSpriteAppearance Appearance, LateSpriteColour? Colour = null);

/// <summary>Current effect state at CapturedTick; motion is in world pixels per update.</summary>
public readonly record struct LateSpriteFx(ushort Definition, float X, float Y, float VX, float VY,
	float Rotation, float AngularVelocity, float Gravity, float ScaleX, float ScaleY,
	float ScaleVelocityX, float ScaleVelocityY, float Slowdown, uint Colour, LateSpriteRgba Rgba,
	LateSpriteRgba RgbaVelocity, float FadeStart, bool Additive, bool Emissive, SpriteParticleLayer Layer,
	bool Centered, bool VelocityRotation, float AnimationSpeed, int Delay, int Age, int Lifetime);

/// <summary>GlobalOrdinal is sampled before selecting interest. A particle has no component owner.</summary>
public readonly record struct LateSpriteChild(ulong ChildId, int GlobalOrdinal, LateSpriteOwner Owner,
	ulong Generation, LateSpriteFx? Fx = null, CastEventKey? Birth = null);

public readonly record struct LateSpriteRetirement(LateSpriteOwner Owner, ulong ChildId, uint ObservedTick,
	LateSpriteRetirementReason Reason);

/// <summary>A complete immutable interest view. Every collection is copied and contains only immutable values.</summary>
public sealed class LateSpriteSnapshot
{
	public const int MaxBytes = 4 * 1024 * 1024, MaxResources = 8192, MaxDefinitions = 4096;
	public const int MaxLifetime = 10_000_000;
	private const uint Signature = 0x33534C4E;

	public LateSpriteStream Stream { get; }
	public uint Revision { get; }
	public uint CapturedTick { get; }
	/// <summary>Environment.TickCount64 milliseconds when the state at CapturedTick was sampled, including queue age.</summary>
	public long SampledAt { get; }
	public int Bytes { get; }
	public IReadOnlyList<LateSpriteDefinition> Definitions { get; }
	public IReadOnlyList<LateSpriteComponent> Components { get; }
	public IReadOnlyList<LateSpriteChild> Children { get; }
	public IReadOnlyList<LateSpriteRetirement> Retirements { get; }
	public IReadOnlyList<LateSpriteStainGrid> StainGrids { get; }
	public IReadOnlyList<LateSpriteStainMaterial> StainPalette { get; }

	public LateSpriteSnapshot(LateSpriteStream stream, uint revision, uint capturedTick, long sampledAt,
		IEnumerable<LateSpriteDefinition> definitions, IEnumerable<LateSpriteComponent> components,
		IEnumerable<LateSpriteChild> children, IEnumerable<LateSpriteStainGrid> stainGrids,
		IEnumerable<LateSpriteStainMaterial> stainPalette, IEnumerable<LateSpriteRetirement> retirements = null)
	{
		Stream = stream; Revision = revision; CapturedTick = capturedTick; SampledAt = sampledAt;
		Definitions = Copy(definitions, MaxDefinitions);
		Components = Copy(components, MaxResources);
		Children = Copy(children, MaxResources);
		Retirements = Copy(retirements ?? Array.Empty<LateSpriteRetirement>(), MaxResources);
		StainGrids = Copy(stainGrids, MaxResources);
		StainPalette = Copy(stainPalette, ushort.MaxValue);
		Validate();
		using var counter = new SizeStream();
		using var writer = new BinaryWriter(counter, Protocol.Utf8, leaveOpen: true);
		WriteTo(writer, counter);
		Bytes = checked((int)counter.Length);
	}

	private static ReadOnlyCollection<T> Copy<T>(IEnumerable<T> source, int max)
	{
		if (source == null) throw new ArgumentNullException(nameof(source));
		if (source is ICollection<T> items) {
			int count = items.Count;
			if (count > max) throw new InvalidDataException("late sprite count");
			var snapshot = new T[count];
			items.CopyTo(snapshot, 0);
			return Array.AsReadOnly(snapshot);
		}
		var copy = new List<T>();
		foreach (T item in source) {
			if (copy.Count == max) throw new InvalidDataException("late sprite count");
			copy.Add(item);
		}
		return Array.AsReadOnly(copy.ToArray());
	}

	private void Validate()
	{
		Stream.Validate();
		if (Revision == 0 || SampledAt < 0) throw new InvalidDataException("late sprite revision or time");
		var palette = new HashSet<ushort>();
		foreach (var material in StainPalette)
			if (material.Material == 0 || !palette.Add(material.Material)) throw new InvalidDataException("late sprite stain palette");
		var grids = new Dictionary<ushort, LateSpriteStainGrid>();
		foreach (var grid in StainGrids) {
			if (grid == null || !grids.TryAdd(grid.Id, grid)) throw new InvalidDataException("late sprite stain grid identity");
			foreach (ushort material in grid.Pixels)
				if (material != 0 && !palette.Contains(material)) throw new InvalidDataException("late sprite stain material reference");
		}
		var definitions = new Dictionary<ushort, LateSpriteDefinition>();
		foreach (var d in Definitions) {
			if (d.Id == 0 || !definitions.TryAdd(d.Id, d) || !Path(d.File, false) || !Path(d.Image, true) ||
				d.ImageWidth is < 1 or > 4096 || d.ImageHeight is < 1 or > 4096)
				throw new InvalidDataException("late sprite definition");
			Finite(d.OffsetX, 1e4f); Finite(d.OffsetY, 1e4f);
			if (d.Animation is { } a) {
				Text(a.Name, 64); Text(a.NextAnimation, 64);
				Finite(a.FrameWait, 1e6f); Finite(a.OffsetX, 1e4f); Finite(a.OffsetY, 1e4f);
				if (a.FrameCount is < 1 or > 65535 || a.FrameWidth is < 0 or > 4096 || a.FrameHeight is < 0 or > 4096 ||
					a.FrameWait < 0 || a.FramesPerRow is < 1 or > 65535 || a.PosX < 0 || a.PosY < 0)
					throw new InvalidDataException("late sprite animation");
				int columns = Math.Min(a.FrameCount, a.FramesPerRow);
				long rows = (a.FrameCount + (long)a.FramesPerRow - 1) / a.FramesPerRow;
				// RectAnimation.Frame keeps the authored stride and trims only the sampled rectangle.
				int trimX = a.ShrinkByOnePixel && a.FrameWidth > 1 ? 1 : 0;
				int trimY = a.ShrinkByOnePixel && a.FrameHeight > 1 ? 1 : 0;
				if (a.PosX + (long)columns * a.FrameWidth - trimX > d.ImageWidth ||
					a.PosY + rows * a.FrameHeight - trimY > d.ImageHeight)
					throw new InvalidDataException("late sprite animation crop");
			}
		}
		var components = new Dictionary<LateSpriteOwner, LateSpriteComponent>();
		var componentChildren = new Dictionary<ulong, LateSpriteComponent>();
		foreach (var c in Components) {
			if (!c.Owner.Valid || c.Generation == 0 || !components.TryAdd(c.Owner, c) || !Enum.IsDefined(c.Stage) ||
				c.ChildId != 0 && !c.CachedAfterScene ||
				c.Stage == LateSpriteStage.AfterScene && (!c.CachedAfterScene || c.ChildId == 0) ||
				c.Stage == LateSpriteStage.World && c.CachedAfterScene ||
				c.Eligible != c.Colour.HasValue || c.Eligible && (!c.Enabled || !c.Visible || !c.Ready || c.Stage == LateSpriteStage.None))
				throw new InvalidDataException("late sprite component");
			if (c.ChildId != 0 && !componentChildren.TryAdd(c.ChildId, c))
				throw new InvalidDataException("late sprite component child");
			if (c.Colour is { } p) {
				if (!definitions.TryGetValue(p.Definition, out var d) || p.SourceX < 0 || p.SourceY < 0 ||
					p.Width == 0 || p.Height == 0 || p.SourceX + (int)p.Width > d.ImageWidth ||
					p.SourceY + (int)p.Height > d.ImageHeight || p.Effects > 3 || !Enum.IsDefined(p.Sampling) ||
					c.Stage == LateSpriteStage.AfterScene && p.Lit ||
					p.NativeCoverage && (c.Stage != LateSpriteStage.World || p.Lit || !p.Additive || p.Sampling != LateSpriteSampling.Default))
					throw new InvalidDataException("late sprite colour");
				Finite(p.X, 1e7f); Finite(p.Y, 1e7f); Finite(p.Rotation, 1e4f);
				Finite(p.OriginX, 1e4f); Finite(p.OriginY, 1e4f);
				Finite(p.ScaleX, 1e3f); Finite(p.ScaleY, 1e3f); Finite(p.Depth, 1e4f);
			}
			var appearance = c.Appearance;
			if (appearance.ObservedThroughTick != CapturedTick || !Enum.IsDefined(appearance.FlashMode))
				throw new InvalidDataException("late sprite appearance observation");
			if (appearance.Hit is { } hit && (appearance.FlashMode != LateSpriteFlashMode.SourceAlphaMask ||
				hit.Colour is not (SpriteHitColor.White or SpriteHitColor.Red) ||
				unchecked(CapturedTick - hit.HitTick) >= EntitySpriteFlashBatch.Lifetime))
				throw new InvalidDataException("late sprite sampled hit");
			if (appearance.Stain is { } stain) {
				if (c.Colour is not { } colour || !grids.ContainsKey(stain.Grid))
					throw new InvalidDataException("late sprite stain reference");
				var layout = stain.Layout; var image = definitions[colour.Definition];
				if (layout.X is < 0 or > short.MaxValue || layout.Y is < 0 or > short.MaxValue ||
					layout.Width is < 1 or > LateSpriteStainGrid.MaxSide || layout.Height is < 1 or > LateSpriteStainGrid.MaxSide ||
					layout.X + layout.Width > image.ImageWidth || layout.Y + layout.Height > image.ImageHeight ||
					layout.HitboxX <= 0 || layout.HitboxY <= 0)
					throw new InvalidDataException("late sprite stain layout");
				Finite(layout.AnchorX, 1024); Finite(layout.AnchorY, 1024);
				Finite(layout.HitboxX, 1024); Finite(layout.HitboxY, 1024);
			}
		}
		var ids = new HashSet<ulong>();
		int ordinal = -1, particles = 0;
		foreach (var child in Children) {
			if (child.ChildId == 0 || !ids.Add(child.ChildId) || child.GlobalOrdinal <= ordinal)
				throw new InvalidDataException("late sprite child order or identity");
			ordinal = child.GlobalOrdinal;
			if (child.Fx is { } f) {
				particles++;
				if (child.Owner != default || child.Generation != 0 || componentChildren.ContainsKey(child.ChildId) ||
					!definitions.ContainsKey(f.Definition) || !f.Emissive || f.Layer != SpriteParticleLayer.AfterScene ||
					f.Delay is < 0 or > MaxLifetime || f.Age is < 0 or > MaxLifetime || f.Lifetime is < 1 or > MaxLifetime)
					throw new InvalidDataException("late sprite effect");
				Finite(f.X, 1e7f); Finite(f.Y, 1e7f); Finite(f.VX, 1e4f); Finite(f.VY, 1e4f);
				Finite(f.Rotation, 1e4f); Finite(f.AngularVelocity, 1e3f); Finite(f.Gravity, 1e3f);
				Finite(f.ScaleX, 1e3f); Finite(f.ScaleY, 1e3f);
				Finite(f.ScaleVelocityX, 1e3f); Finite(f.ScaleVelocityY, 1e3f);
				Finite(f.Slowdown, 1); Finite(f.FadeStart, 1e3f); Finite(f.AnimationSpeed, 1e4f);
				if (f.Slowdown < 0)
					throw new InvalidDataException("late sprite effect range");
				Rgba(f.Rgba, unit: true); Rgba(f.RgbaVelocity, unit: false);
			}
			else if (!componentChildren.TryGetValue(child.ChildId, out var component) ||
				child.Owner != component.Owner || child.Generation != component.Generation)
				throw new InvalidDataException("late sprite child reference");
		}
		if (Components.Count + particles > MaxResources || componentChildren.Keys.Any(id => !ids.Contains(id)))
			throw new InvalidDataException("late sprite resource closure");
		var goneChildren = new HashSet<ulong>();
		var goneOwners = new HashSet<LateSpriteOwner>();
		foreach (var gone in Retirements) {
			if (!Enum.IsDefined(gone.Reason) || gone.Owner != default && !gone.Owner.Valid ||
				gone.Owner == default && gone.ChildId == 0 ||
				gone.Owner != default && (!goneOwners.Add(gone.Owner) || components.ContainsKey(gone.Owner)) ||
				gone.ChildId != 0 && (!goneChildren.Add(gone.ChildId) || ids.Contains(gone.ChildId)))
				throw new InvalidDataException("late sprite retirement");
		}
	}

	private static void Rgba(LateSpriteRgba c, bool unit)
	{
		foreach (float v in new[] { c.R, c.G, c.B, c.A }) {
			Finite(v, unit ? 1 : 1e3f);
			if (unit && v < 0) throw new InvalidDataException("late sprite rgba");
		}
	}
	private static void Finite(float value, float max)
	{
		if (!float.IsFinite(value) || Math.Abs(value) > max) throw new InvalidDataException("late sprite finite range");
	}
	private static void Text(string text, int max)
	{
		if (text == null || Protocol.Utf8.GetByteCount(text) > max) throw new InvalidDataException("late sprite text");
	}
	private static bool Path(string path, bool image)
	{
		Text(path, 256);
		return path.StartsWith("data/", StringComparison.Ordinal) && !path.Contains("..") && !path.Contains('\\') &&
			!path.Contains(':') && !path.Contains('$') && (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
			!image && path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
	}

	/// <summary>A fresh buffer on every call; changing encoded bytes cannot change this snapshot.</summary>
	public byte[] Encode()
	{
		using var stream = new MemoryStream(Bytes);
		using var w = new BinaryWriter(stream, Protocol.Utf8, leaveOpen: true);
		WriteTo(w, stream);
		// The immutable snapshot's exact size was counted at construction; this buffer belongs only to this call.
		return stream.GetBuffer();
	}

	private void WriteTo(BinaryWriter w, Stream stream)
	{
		w.Write(Signature); WriteStream(w, Stream);
		w.Write(Revision); w.Write(CapturedTick); w.Write(SampledAt);
		w.Write((ushort)Definitions.Count); w.Write((ushort)Components.Count);
		w.Write((ushort)Children.Count); w.Write((ushort)Retirements.Count);
		w.Write((ushort)StainGrids.Count); w.Write((ushort)StainPalette.Count);
		foreach (var d in Definitions) {
			w.Write(d.Id); Protocol.Text(w, d.File, 256); Protocol.Text(w, d.Image, 256);
			w.Write((ushort)d.ImageWidth); w.Write((ushort)d.ImageHeight);
			w.Write(d.OffsetX); w.Write(d.OffsetY); w.Write(d.Emissive); w.Write(d.Additive);
			w.Write(d.Animation.HasValue);
			if (d.Animation is { } a) {
				Protocol.Text(w, a.Name, 64); w.Write((ushort)a.FrameCount);
				w.Write((ushort)a.FrameWidth); w.Write((ushort)a.FrameHeight); w.Write(a.FrameWait);
				w.Write((ushort)a.FramesPerRow); w.Write(a.PosX); w.Write(a.PosY);
				w.Write(a.Loop); w.Write(a.ShrinkByOnePixel); Protocol.Text(w, a.NextAnimation, 64);
				w.Write(a.HasOffset); w.Write(a.OffsetX); w.Write(a.OffsetY);
			}
			Bound(stream);
		}
		foreach (var material in StainPalette) {
			w.Write(material.Material); w.Write(material.Colour); w.Write(material.LiquidStainFlags);
		}
		foreach (var grid in StainGrids) {
			w.Write(grid.Id); w.Write((byte)grid.Width); w.Write((byte)grid.Height);
			if (BitConverter.IsLittleEndian) w.Write(MemoryMarshal.AsBytes(grid.Pixels));
			else foreach (ushort material in grid.Pixels) w.Write(material);
			Bound(stream);
		}
		foreach (var c in Components) {
			WriteOwner(w, c.Owner); w.Write(c.Generation); w.Write(c.CachedAfterScene); w.Write((byte)c.Stage);
			w.Write(c.Enabled); w.Write(c.Visible); w.Write(c.Ready); w.Write(c.Eligible); w.Write(c.ChildId);
			w.Write(c.Colour.HasValue);
			if (c.Colour is { } p) {
				w.Write(p.Definition); w.Write(p.SourceX); w.Write(p.SourceY); w.Write(p.Width); w.Write(p.Height);
				w.Write(p.X); w.Write(p.Y); w.Write(p.Rotation); w.Write(p.OriginX); w.Write(p.OriginY);
				w.Write(p.ScaleX); w.Write(p.ScaleY); w.Write(p.Effects); w.Write(p.Tint);
				w.Write(p.Lit); w.Write(p.Additive); w.Write((byte)p.Sampling); w.Write(p.Depth); w.Write(p.NativeCoverage);
			}
			w.Write(c.Appearance.ObservedThroughTick); w.Write((byte)c.Appearance.FlashMode);
			w.Write(c.Appearance.Hit.HasValue);
			if (c.Appearance.Hit is { } hit) { w.Write(hit.HitTick); w.Write((byte)hit.Colour); }
			w.Write(c.Appearance.Stain.HasValue);
			if (c.Appearance.Stain is { } stain) {
				w.Write(stain.Grid); w.Write(stain.BaseTint); w.Write(stain.Invisible);
				var layout = stain.Layout;
				w.Write((short)layout.X); w.Write((short)layout.Y); w.Write((byte)layout.Width); w.Write((byte)layout.Height);
				w.Write(layout.AnchorX); w.Write(layout.AnchorY); w.Write(layout.HitboxX); w.Write(layout.HitboxY); w.Write(layout.Fade);
			}
			Bound(stream);
		}
		foreach (var c in Children) {
			w.Write(c.ChildId); w.Write(c.GlobalOrdinal); w.Write(c.Fx.HasValue);
			if (c.Fx is { } f) WriteFx(w, f);
			else { WriteOwner(w, c.Owner); w.Write(c.Generation); }
			Bound(stream);
		}
		foreach (var r in Retirements) {
			WriteOwner(w, r.Owner); w.Write(r.ChildId); w.Write(r.ObservedTick); w.Write((byte)r.Reason);
			Bound(stream);
		}
		var tags = new CastMemberWriter(w, 0);
		for (int i = 0; i < Children.Count; i++) tags.AddKey(i, Children[i].Birth);
	}

	private sealed class SizeStream : Stream
	{
		private long _length;
		public override bool CanRead => false;
		public override bool CanSeek => false;
		public override bool CanWrite => true;
		public override long Length => _length;
		public override long Position { get => _length; set => throw new NotSupportedException(); }
		private void Advance(int count) { _length += count; Bound(this); }
		public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
		public override void Write(ReadOnlySpan<byte> buffer) => Advance(buffer.Length);
		public override void WriteByte(byte value) => Advance(1);
		public override void Flush() { }
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
	}

	private static void Bound(Stream stream)
	{
		if (stream.Length > MaxBytes) throw new InvalidDataException("late sprite snapshot bytes");
	}
	internal static void WriteStream(BinaryWriter w, LateSpriteStream stream)
	{
		w.Write(stream.WorldSession.ToByteArray()); w.Write(stream.RunEpoch); w.Write(stream.RegistryEpoch.ToByteArray());
	}
	internal static LateSpriteStream ReadStream(BinaryReader r) => new(Protocol.Guid(r), r.ReadUInt32(), Protocol.Guid(r));
	private static void WriteOwner(BinaryWriter w, LateSpriteOwner owner) { w.Write(owner.EntityId); w.Write(owner.ComponentId); }
	private static LateSpriteOwner ReadOwner(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32());
	internal static bool Bool(BinaryReader r) => r.ReadByte() switch {
		0 => false, 1 => true, _ => throw new InvalidDataException("late sprite boolean")
	};
	private static void WriteRgba(BinaryWriter w, LateSpriteRgba c) { w.Write(c.R); w.Write(c.G); w.Write(c.B); w.Write(c.A); }
	private static LateSpriteRgba ReadRgba(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
	private static void WriteFx(BinaryWriter w, LateSpriteFx f)
	{
		w.Write(f.Definition); w.Write(f.X); w.Write(f.Y); w.Write(f.VX); w.Write(f.VY);
		w.Write(f.Rotation); w.Write(f.AngularVelocity); w.Write(f.Gravity); w.Write(f.ScaleX); w.Write(f.ScaleY);
		w.Write(f.ScaleVelocityX); w.Write(f.ScaleVelocityY); w.Write(f.Slowdown); w.Write(f.Colour);
		WriteRgba(w, f.Rgba); WriteRgba(w, f.RgbaVelocity); w.Write(f.FadeStart);
		w.Write(f.Additive); w.Write(f.Emissive); w.Write((byte)f.Layer);
		w.Write(f.Centered); w.Write(f.VelocityRotation); w.Write(f.AnimationSpeed);
		w.Write(f.Delay); w.Write(f.Age); w.Write(f.Lifetime);
	}
	private static LateSpriteFx ReadFx(BinaryReader r) => new(r.ReadUInt16(),
		r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
		r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
		r.ReadUInt32(), ReadRgba(r), ReadRgba(r), r.ReadSingle(), Bool(r), Bool(r),
		(SpriteParticleLayer)r.ReadByte(), Bool(r), Bool(r), r.ReadSingle(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32());

	public static LateSpriteSnapshot Decode(ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length is < 1 or > MaxBytes) throw new InvalidDataException("late sprite snapshot bytes");
		using var stream = new MemoryStream(bytes.ToArray(), writable: false);
		using var r = new BinaryReader(stream, Protocol.Utf8);
		if (r.ReadUInt32() != Signature) throw new InvalidDataException("late sprite snapshot signature");
		var identity = ReadStream(r);
		uint revision = r.ReadUInt32(), tick = r.ReadUInt32(); long at = r.ReadInt64();
		int nd = r.ReadUInt16(), nc = r.ReadUInt16(), nn = r.ReadUInt16(), nr = r.ReadUInt16();
		int ng = r.ReadUInt16(), np = r.ReadUInt16();
		if (nd > MaxDefinitions || nc > MaxResources || nn > MaxResources || nr > MaxResources || ng > MaxResources)
			throw new InvalidDataException("late sprite count");
		var definitions = new LateSpriteDefinition[nd]; var components = new LateSpriteComponent[nc];
		var children = new LateSpriteChild[nn]; var retirements = new LateSpriteRetirement[nr];
		var grids = new LateSpriteStainGrid[ng]; var palette = new LateSpriteStainMaterial[np];
		for (int i = 0; i < nd; i++) {
			ushort id = r.ReadUInt16(); string file = Protocol.Text(r, 256), image = Protocol.Text(r, 256);
			int width = r.ReadUInt16(), height = r.ReadUInt16(); float ox = r.ReadSingle(), oy = r.ReadSingle();
			bool emissive = Bool(r), additive = Bool(r);
			LateSpriteAnimation? animation = Bool(r) ? new LateSpriteAnimation(Protocol.Text(r, 64), r.ReadUInt16(),
				r.ReadUInt16(), r.ReadUInt16(), r.ReadSingle(), r.ReadUInt16(), r.ReadInt32(), r.ReadInt32(),
				Bool(r), Bool(r), Protocol.Text(r, 64), Bool(r), r.ReadSingle(), r.ReadSingle()) : null;
			definitions[i] = new(id, file, image, width, height, ox, oy, emissive, additive, animation);
		}
		for (int i = 0; i < np; i++) palette[i] = new(r.ReadUInt16(), r.ReadUInt32(), r.ReadByte());
		for (int i = 0; i < ng; i++) {
			ushort id = r.ReadUInt16(); int width = r.ReadByte(), height = r.ReadByte();
			if (width is < 1 or > LateSpriteStainGrid.MaxSide || height is < 1 or > LateSpriteStainGrid.MaxSide ||
				width * height > LateSpriteStainGrid.MaxCells) throw new InvalidDataException("late sprite stain grid");
			var pixels = new ushort[width * height];
			for (int p = 0; p < pixels.Length; p++) pixels[p] = r.ReadUInt16();
			grids[i] = new(id, width, height, pixels);
		}
		for (int i = 0; i < nc; i++) {
			var owner = ReadOwner(r); ulong generation = r.ReadUInt64(); bool cached = Bool(r);
			var stage = (LateSpriteStage)r.ReadByte();
			bool enabled = Bool(r), visible = Bool(r), ready = Bool(r), eligible = Bool(r);
			ulong child = r.ReadUInt64();
			LateSpriteColour? colour = Bool(r) ? new LateSpriteColour(r.ReadUInt16(), r.ReadInt16(), r.ReadInt16(),
				r.ReadUInt16(), r.ReadUInt16(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(),
				r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadByte(), r.ReadUInt32(),
				Bool(r), Bool(r), (LateSpriteSampling)r.ReadByte(), r.ReadSingle(), Bool(r)) : null;
			uint observed = r.ReadUInt32(); var mode = (LateSpriteFlashMode)r.ReadByte();
			LateSpriteHit? hit = Bool(r) ? new(r.ReadUInt32(), (SpriteHitColor)r.ReadByte()) : null;
			LateSpriteStain? stain = Bool(r) ? new(r.ReadUInt16(), ReadStain(r, out uint tint, out bool invisible), tint, invisible) : null;
			components[i] = new(owner, generation, cached, stage, enabled, visible, ready, eligible, child,
				new(observed, mode, hit, stain), colour);
		}
		for (int i = 0; i < nn; i++) {
			ulong id = r.ReadUInt64(); int order = r.ReadInt32();
			children[i] = Bool(r) ? new(id, order, default, 0, ReadFx(r)) : new(id, order, ReadOwner(r), r.ReadUInt64());
		}
		for (int i = 0; i < nr; i++) retirements[i] = new(ReadOwner(r), r.ReadUInt64(), r.ReadUInt32(), (LateSpriteRetirementReason)r.ReadByte());
		CastMemberWriter.Read(r, (i, stamp) => {
			if (i >= children.Length || !children[i].Fx.HasValue) throw new InvalidDataException("cast late particle");
			children[i] = children[i] with { Birth = stamp.Key };
		});
		Protocol.End(r);
		return new(identity, revision, tick, at, definitions, components, children, grids, palette, retirements);
	}

	private static LateSpriteStainLayout ReadStain(BinaryReader r, out uint tint, out bool invisible)
	{
		tint = r.ReadUInt32(); invisible = Bool(r);
		return new(r.ReadInt16(), r.ReadInt16(), r.ReadByte(), r.ReadByte(),
			r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), Bool(r));
	}
}
