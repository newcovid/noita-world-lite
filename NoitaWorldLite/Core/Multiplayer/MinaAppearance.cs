using System;
using System.IO;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

[Flags]
internal enum MinaAppearanceFlags : byte
{
	Worn = 1,
	NativeInvisibility = 2,
	Invisible = 4,
	Stains = 8,
}

/// <summary>A server-owned sample for a player slot within one actor connection and life.</summary>
internal readonly record struct MinaAppearance(byte Slot, uint Actor, uint Life, uint Tick,
	MinaAppearanceFlags Flags, SpriteStains Pixels = null)
{
	internal const int HeaderBytes = 14;
	internal bool Worn => (Flags & MinaAppearanceFlags.Worn) != 0;
	internal bool NativeInvisibility => (Flags & MinaAppearanceFlags.NativeInvisibility) != 0;
	internal bool Invisible => (Flags & MinaAppearanceFlags.Invisible) != 0;
	internal bool IsNewerThan(in MinaAppearance previous) => Actor != previous.Actor ? Actor > previous.Actor :
		Life != previous.Life ? Life > previous.Life : unchecked((int)(Tick - previous.Tick)) > 0;

	internal void Write(BinaryWriter writer, byte[] grid)
	{
		writer.Write(Slot); writer.Write(Actor); writer.Write(Life); writer.Write(Tick); writer.Write((byte)Flags);
		if (grid != null) writer.Write(grid);
	}

	internal static MinaAppearance Read(BinaryReader reader, int materialCount)
	{
		if (reader.BaseStream.Length - reader.BaseStream.Position > HeaderBytes + EntitySpriteStain.MaxEncodedGrid)
			throw new InvalidDataException("Mina appearance size");
		byte slot = reader.ReadByte();
		uint actor = reader.ReadUInt32(), life = reader.ReadUInt32(), tick = reader.ReadUInt32();
		var flags = (MinaAppearanceFlags)reader.ReadByte();
		const MinaAppearanceFlags allowed = MinaAppearanceFlags.Worn | MinaAppearanceFlags.NativeInvisibility |
			MinaAppearanceFlags.Invisible | MinaAppearanceFlags.Stains;
		var appearance = new MinaAppearance(slot, actor, life, tick, flags);
		if (slot == byte.MaxValue || actor == 0 || life == 0 || (flags & ~allowed) != 0 ||
			flags != 0 && !appearance.Worn || appearance.Invisible && !appearance.NativeInvisibility)
			throw new InvalidDataException("Mina appearance identity or flags");
		if ((flags & MinaAppearanceFlags.Stains) != 0)
			appearance = appearance with { Pixels = EntitySpriteStain.ReadGrid(reader, materialCount) };
		Protocol.End(reader);
		return appearance;
	}
}
