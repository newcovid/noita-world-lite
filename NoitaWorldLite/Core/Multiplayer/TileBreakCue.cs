using System.IO;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A host tile that reached Terraria's break or hit sound branch.</summary>
internal readonly record struct TileBreakCue(ushort X, ushort Y, ushort Type, bool Failed)
{
	internal const int MaxPerPacket = 256;

	internal static void Write(BinaryWriter writer, TileBreakCue[] cues)
	{
		writer.Write((ushort)cues.Length);
		foreach (var cue in cues) {
			writer.Write(cue.X); writer.Write(cue.Y); writer.Write(cue.Type); writer.Write(cue.Failed);
		}
	}

	internal static TileBreakCue[] Read(BinaryReader reader, int width, int height, int types)
	{
		int count = reader.ReadUInt16();
		if (count is 0 or > MaxPerPacket) throw new InvalidDataException("tile sound count");
		var cues = new TileBreakCue[count];
		for (int i = 0; i < count; i++) {
			ushort x = reader.ReadUInt16(), y = reader.ReadUInt16(), type = reader.ReadUInt16();
			byte failed = reader.ReadByte();
			if (x >= width || y >= height || type >= types || failed > 1) throw new InvalidDataException("tile sound");
			cues[i] = new(x, y, type, failed != 0);
		}
		Protocol.End(reader);
		return cues;
	}
}
