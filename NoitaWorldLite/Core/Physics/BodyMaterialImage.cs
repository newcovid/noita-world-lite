using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>PhysicsAddBodyImage's material image: Noita's RGB lookup and Noita's cell scan.</summary>
public static class BodyMaterialImage
{
	/// <summary>Installed material definitions in source order, translated to this world's material ids.</summary>
	public static IReadOnlyDictionary<uint, ushort> Palette(IEnumerable<MaterialDef> definitions, Func<string, ushort> id)
	{
		var entries = new List<(uint, ushort)>();
		foreach (var material in definitions) {
			// The stock rock_box2d image palette uses its first declared Wang colour.
			string wang = material.OtherWangColors.Count > 0 ? material.OtherWangColors[0] : material.S("wang_color");
			if (wang.Length > 0) entries.Add((MaterialsXml.ArgbHexToRgba(wang), id(material.Name)));
		}
		return Palette(entries);
	}
	/// <summary>
	/// Definitions in native material-id order, including air. Colours are packed RGBA (0xAABBGGRR);
	/// alpha does not distinguish definitions, and the first definition of an RGB wins.
	/// </summary>
	public static IReadOnlyDictionary<uint, ushort> Palette(IEnumerable<(uint Colour, ushort Material)> definitions)
	{
		var palette = new Dictionary<uint, ushort>();
		foreach (var (colour, material) in definitions) palette.TryAdd(colour & 0x00ffffff, material);
		return palette;
	}

	/// <summary>
	/// Row-major material ids for the creation source mask. A positive mapped id changes the current material;
	/// air, unknown colours and coordinates outside the material image keep it. Missing source pixels
	/// neither acquire nor change a material. Each image starts with its primary material. Damage must
	/// retain these initial assignments rather than decode again with the damaged mask.
	/// </summary>
	public static ushort[] Decode(bool[,] sourceMask, PngImage image, ushort primary, IReadOnlyDictionary<uint, ushort> palette)
	{
		ArgumentNullException.ThrowIfNull(sourceMask);
		if (image != null) ArgumentNullException.ThrowIfNull(palette);
		int width = sourceMask.GetLength(0), height = sourceMask.GetLength(1);
		var cells = new ushort[checked(width * height)];
		ushort current = primary;
		for (int y = 0; y < height; y++) {
			for (int x = 0; x < width; x++) {
				if (!sourceMask[x, y]) continue;
				if (image != null && x < image.Width && y < image.Height) {
					uint rgba = image.GetPixel(x, y);
					// The native PNG loader clears the RGB of a fully transparent pixel. Other alpha
					// values retain straight RGB, including 1 and 128.
					uint rgb = (rgba & 0xff000000) != 0 ? rgba & 0x00ffffff : 0;
					if (palette.TryGetValue(rgb, out ushort material) && material != 0) current = material;
				}
				cells[y * width + x] = current;
			}
		}
		return cells;
	}
}
