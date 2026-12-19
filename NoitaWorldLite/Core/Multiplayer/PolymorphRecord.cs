using System;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public enum PolymorphStainKind : byte { None, Plain, Random, Unstable }

internal static class PolymorphStain
{
	internal static PolymorphStainKind FromStatus(string id) => id switch {
		"POLYMORPH" => PolymorphStainKind.Plain,
		"POLYMORPH_RANDOM" => PolymorphStainKind.Random,
		"POLYMORPH_UNSTABLE" => PolymorphStainKind.Unstable,
		_ => PolymorphStainKind.None,
	};

	internal static string Status(this PolymorphStainKind kind) => kind switch {
		PolymorphStainKind.Plain => "POLYMORPH",
		PolymorphStainKind.Random => "POLYMORPH_RANDOM",
		PolymorphStainKind.Unstable => "POLYMORPH_UNSTABLE",
		_ => null,
	};

	internal static PolymorphStainKind ReadKind(BinaryReader reader)
	{
		var kind = (PolymorphStainKind)reader.ReadByte();
	if ((byte)kind > (byte)PolymorphStainKind.Unstable) throw new InvalidDataException("polymorph stain cause");
		return kind;
	}
}

/// <summary>The character-owned state carried through a save or world transfer. Time is remaining simulation frames.</summary>
public sealed record PolymorphRecord(int OriginalLife, string File, bool ForGood, int FramesLeft, int ShapeLife, PolymorphStainKind StainCause = default)
{
	private const byte StainExtension = 0x53;
	public const int MaxFrames = 24 * 60 * 60 * 60, MaxLife = 1_000_000;
	public bool Valid => OriginalLife is > 0 and <= MaxLife && ShapeLife is > 0 and <= MaxLife &&
		!string.IsNullOrEmpty(File) && Protocol.Utf8.GetByteCount(File) <= 256 &&
		(byte)StainCause <= (byte)PolymorphStainKind.Unstable &&
		(ForGood ? FramesLeft == 0 : FramesLeft is > 0 and <= MaxFrames);

	public void Write(BinaryWriter w)
	{
		if (!Valid) throw new InvalidDataException("polymorph record");
		w.Write(OriginalLife); Protocol.Text(w, File, 256); w.Write(ForGood); w.Write(FramesLeft); w.Write(ShapeLife);
		w.Write(StainExtension); w.Write((byte)StainCause);
	}

	public static PolymorphRecord Read(BinaryReader r) => ReadStainExtension(r, ReadBase(r));

	private static PolymorphRecord ReadBase(BinaryReader r)
	{
		var saved = new PolymorphRecord(r.ReadInt32(), Protocol.Text(r, 256), r.ReadBoolean(), r.ReadInt32(), r.ReadInt32());
		if (!saved.Valid) throw new InvalidDataException("polymorph record");
		return saved;
	}

	private static PolymorphRecord ReadStainExtension(BinaryReader r, PolymorphRecord saved)
	{
		if (r.ReadByte() != StainExtension) throw new InvalidDataException("polymorph extension");
		return saved with { StainCause = PolymorphStain.ReadKind(r) };
	}

	public byte[] Save()
	{
		using var ms = new MemoryStream();
		using var w = new BinaryWriter(ms);
		Write(w);
		return ms.ToArray();
	}

	public static PolymorphRecord Load(byte[] bytes)
	{
		using var r = Protocol.Reader(bytes);
		PolymorphRecord saved = Read(r);
		Protocol.End(r);
		return saved;
	}
}
