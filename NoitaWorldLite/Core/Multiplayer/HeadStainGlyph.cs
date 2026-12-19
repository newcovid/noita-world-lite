using System;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A live overhead stain, ordered by its one-based stock status index.</summary>
public readonly record struct HeadStainGlyph(ushort Status, ushort Raw, ushort Shown)
{
	public const int MaxGlyphs = 16;
	private const int AmountScale = ushort.MaxValue;
	private static readonly ushort MinRaw = (ushort)Math.Ceiling((double)SpriteStains.On * AmountScale);
	private const float EasePerTick = 5f * WorldScale.FixedDeltaSeconds;

	public float RawAmount => Raw / (float)AmountScale;
	public float ShownAmount => Shown / (float)AmountScale;

	public static HeadStainGlyph FromAmounts(ushort status, float raw, float shown)
	{
		if (status == 0 || !float.IsFinite(raw) || raw < SpriteStains.On || !float.IsFinite(shown))
			throw new ArgumentException("active head stain glyph");
		// Preserve the inclusive raw membership threshold across fixed-point rounding.
		return new(status, Math.Max(MinRaw, Quantize(raw)), Quantize(shown));
	}

	private static ushort Quantize(float amount) => (ushort)MathF.Round(Math.Clamp(amount, 0f, 1f) * AmountScale);

	/// <summary>The eased raw share at a later time, before the icon's fill threshold is applied.</summary>
	public float ShownAt(double ageMilliseconds)
	{
		if (!double.IsFinite(ageMilliseconds) || ageMilliseconds <= 0)
			return ShownAmount;
		// Treat floating-point representations of an exact 60 Hz boundary as that tick.
		double ticks = Math.Floor(ageMilliseconds * (60.0 / 1000.0) + 1e-9);
		if (ticks == 0) return ShownAmount;
		return (float)(RawAmount + (ShownAmount - RawAmount) * Math.Pow(1.0 - EasePerTick, ticks));
	}

	/// <summary>Membership and targets trigger updates. Shown amounts rebase the easing when a snapshot is sent.</summary>
	public static bool SameTargets(ReadOnlySpan<HeadStainGlyph> before, ReadOnlySpan<HeadStainGlyph> after)
	{
		if (before.Length != after.Length) return false;
		for (int i = 0; i < before.Length; i++)
			if (before[i].Status != after[i].Status || before[i].Raw != after[i].Raw)
				return false;
		return true;
	}

	public static void WriteList(BinaryWriter writer, ReadOnlySpan<HeadStainGlyph> glyphs)
	{
		if (glyphs.Length > MaxGlyphs) throw new InvalidDataException("head stain glyph count");
		ushort previous = 0;
		foreach (HeadStainGlyph glyph in glyphs)
			previous = Validate(glyph, previous);

		writer.Write((byte)glyphs.Length);
		foreach (HeadStainGlyph glyph in glyphs) {
			writer.Write(glyph.Status);
			writer.Write(glyph.Raw);
			writer.Write(glyph.Shown);
		}
	}

	public static HeadStainGlyph[] ReadList(BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count > MaxGlyphs) throw new InvalidDataException("head stain glyph count");
		if (count == 0) return Array.Empty<HeadStainGlyph>();

		var glyphs = new HeadStainGlyph[count];
		ushort previous = 0;
		for (int i = 0; i < count; i++) {
			HeadStainGlyph glyph = new(reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16());
			previous = Validate(glyph, previous);
			glyphs[i] = glyph;
		}
		return glyphs;
	}

	private static ushort Validate(HeadStainGlyph glyph, ushort previous)
	{
		if (glyph.Status <= previous || glyph.Raw < MinRaw) throw new InvalidDataException("head stain glyph order or amount");
		return glyph.Status;
	}
}
