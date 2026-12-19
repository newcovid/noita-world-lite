using System;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A character's saved sprite, by material name; the client keeps the server's copy for saving and travel.</summary>
public sealed record StainState(int Width, int Height, string[] Materials)
{
	public void Write(BinaryWriter writer)
	{
		Validate(Width, Height, Materials.Length);
		string[] names = Materials.Distinct(StringComparer.Ordinal).ToArray();
		if (names.Length > 128) throw new InvalidDataException("stain materials");
		writer.Write((ushort)Width); writer.Write((ushort)Height); writer.Write((byte)names.Length);
		foreach (string name in names) Protocol.Text(writer, name, 128);
		foreach (string material in Materials) writer.Write((byte)Array.IndexOf(names, material));
	}

	public static StainState Read(BinaryReader reader)
	{
		int width = reader.ReadUInt16(), height = reader.ReadUInt16(), count = reader.ReadByte();
		Validate(width, height, width * height);
		if (count > 128 || width * height > 0 && count == 0) throw new InvalidDataException("stain materials");
		var names = new string[count];
		for (int i = 0; i < count; i++) names[i] = Protocol.Text(reader, 128);
		var pixels = new string[width * height];
		for (int i = 0; i < pixels.Length; i++) {
			int index = reader.ReadByte();
			if (index >= count) throw new InvalidDataException("stain material index");
			pixels[i] = names[index];
		}
		return new(width, height, pixels);
	}

	private static void Validate(int width, int height, int count)
	{
		if (width < 0 || height < 0 || width > 4096 || height > 4096 || (long)width * height > 4096 ||
			(long)width * height != count || (width == 0) != (height == 0))
			throw new InvalidDataException("stain dimensions");
	}
}
