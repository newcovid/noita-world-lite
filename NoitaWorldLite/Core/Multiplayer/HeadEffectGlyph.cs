using System;
using System.IO;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

public enum HeadEffectGlyph : byte { Projectile = 1, Explosion, Melee, Electricity }

/// <summary>Stock direct-child UI icons, separate from the material-stain status catalog.</summary>
public static class HeadEffectGlyphs
{
	public const int MaxGlyphs = 4;
	internal static bool ScanDue(int entityId, long frame, bool visible) => visible || ((ulong)frame + (uint)entityId) % 20 == 0;

	public static string IconPath(HeadEffectGlyph glyph) => glyph switch {
		HeadEffectGlyph.Projectile => "data/ui_gfx/status_indicators/curse_wither_projectile.png",
		HeadEffectGlyph.Explosion => "data/ui_gfx/status_indicators/curse_wither_explosion.png",
		HeadEffectGlyph.Melee => "data/ui_gfx/status_indicators/curse_wither_melee.png",
		HeadEffectGlyph.Electricity => "data/ui_gfx/status_indicators/curse_wither_electricity.png",
		_ => null,
	};

	internal static int Collect(NoitaEntity owner, Span<HeadEffectGlyph> glyphs)
	{
		int count = 0, seen = 0;
		foreach (NoitaEntity child in owner.Children) {
			if (!child.Alive || child.First("UIIconComponent") is not { } icon || !icon.B("display_above_head")) continue;
			string path = icon.S("icon_sprite_file");
			for (int id = 1; id <= MaxGlyphs; id++) {
				var glyph = (HeadEffectGlyph)id;
				if ((seen & (1 << id)) != 0 || IconPath(glyph) != path) continue;
				glyphs[count++] = glyph;
				seen |= 1 << id;
				break;
			}
		}
		return count;
	}

	public static bool Same(ReadOnlySpan<HeadEffectGlyph> left, ReadOnlySpan<HeadEffectGlyph> right) =>
		System.Runtime.InteropServices.MemoryMarshal.AsBytes(left).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(right));

	public static void WriteList(BinaryWriter writer, ReadOnlySpan<HeadEffectGlyph> glyphs)
	{
		if (glyphs.Length > MaxGlyphs) throw new InvalidDataException("head effect glyph count");
		int seen = 0;
		foreach (HeadEffectGlyph glyph in glyphs) Check(glyph, ref seen);
		writer.Write((byte)glyphs.Length);
		foreach (HeadEffectGlyph glyph in glyphs) writer.Write((byte)glyph);
	}

	public static HeadEffectGlyph[] ReadList(BinaryReader reader)
	{
		int count = reader.ReadByte();
		if (count > MaxGlyphs) throw new InvalidDataException("head effect glyph count");
		if (count == 0) return Array.Empty<HeadEffectGlyph>();
		var glyphs = new HeadEffectGlyph[count];
		int seen = 0;
		for (int i = 0; i < count; i++) {
			glyphs[i] = (HeadEffectGlyph)reader.ReadByte();
			Check(glyphs[i], ref seen);
		}
		return glyphs;
	}

	private static void Check(HeadEffectGlyph glyph, ref int seen)
	{
		int id = (int)glyph;
		if (id < 1 || id > MaxGlyphs || (seen & (1 << id)) != 0) throw new InvalidDataException("head effect glyph identity");
		seen |= 1 << id;
	}
}
