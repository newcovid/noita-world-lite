using System;
using System.IO;
using NoitaWorld.Core.Physics;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public static partial class BodyKeep
{
	private static TagCompound SaveSurface(NormalImageSurface surface, byte flags, uint color)
	{
		if (!surface.Valid(surface.Colors.Length) || !new NormalBodyStyle(0, flags, color).Valid)
			throw new InvalidDataException("body normal surface");
		return new() { ["colors"] = Array.ConvertAll(surface.Colors, c => unchecked((int)c)), ["bits"] = surface.Normals,
			["flags"] = (int)flags, ["color"] = unchecked((int)color) };
	}

	private static NormalImageSurface LoadSurface(TagCompound saved, int count, out byte flags, out uint color)
	{
		int rawFlags = saved.GetInt("flags");
		flags = (byte)rawFlags; color = unchecked((uint)saved.GetInt("color"));
		var surface = new NormalImageSurface(Array.ConvertAll(saved.GetIntArray("colors"), c => unchecked((uint)c)), saved.GetByteArray("bits"));
		if (!surface.Valid(count) || rawFlags != flags || !new NormalBodyStyle(0, flags, color).Valid)
			throw new InvalidDataException("saved body normal surface");
		return surface;
	}
}
