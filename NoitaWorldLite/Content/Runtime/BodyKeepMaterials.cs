using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Content.Cells;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Runtime;

public static partial class BodyKeep
{
	private static TagCompound SaveMaterials(ushort[] materials, bool[,] mask)
	{
		if (materials.Length != mask.Length) throw new InvalidDataException("Body material dimensions");
		var names = new List<string>(); var lookup = new Dictionary<ushort, int>();
		var indices = new List<int>();
		int width = mask.GetLength(0);
		for (int y = 0; y < mask.GetLength(1); y++) for (int x = 0; x < width; x++) {
			if (!mask[x, y]) continue;
			ushort material = materials[y * width + x];
			if (!lookup.TryGetValue(material, out int index)) {
				lookup.Add(material, index = names.Count);
				names.Add(MatterSystem.Rules.Table.Name(material));
			}
			indices.Add(index);
		}
		return new() { ["names"] = names, ["pixels"] = indices.ToArray() };
	}

	private static ushort[] LoadMaterials(TagCompound saved, bool[,] mask)
	{
		var names = saved.GetList<string>("names");
		var materials = new ushort[names.Count]; var distinct = new HashSet<string>(StringComparer.Ordinal);
		for (int i = 0; i < names.Count; i++) {
			string name = names[i]; ushort material = Matter.Id(name);
			if (!distinct.Add(name) || material == 0 && name != "air") throw new InvalidDataException("Body material palette");
			materials[i] = material;
		}
		int[] indices = saved.GetIntArray("pixels");
		if (indices.Length != BodyDamage.Count(mask)) throw new InvalidDataException("Body material pixel count");
		var pixels = new ushort[mask.Length]; int width = mask.GetLength(0), n = 0;
		for (int y = 0; y < mask.GetLength(1); y++) for (int x = 0; x < width; x++) {
			if (!mask[x, y]) continue;
			int index = indices[n++];
			if ((uint)index >= (uint)materials.Length) throw new InvalidDataException("Body material pixel index");
			pixels[y * width + x] = materials[index];
		}
		return pixels;
	}
}
