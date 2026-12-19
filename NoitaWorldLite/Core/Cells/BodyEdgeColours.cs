using System;
using System.Xml.Linq;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Noita's pixel_* colours on the cells of a body made from a material grid (rigid-body materials, cell_type solid;
/// terrain edges): by which of its four side neighbours belong to the same body, a cell takes its material's
/// pixel_top_left … pixel_left colour in place of its texture colour, worked out again whenever the body loses
/// cells. A lone cell (pixel_lonely) and one with all four neighbours (pixel_all_around) keep their colour, as do
/// cells whose entry the material leaves out; pixels a picture colours (a pixel scene's colours, an image body)
/// take none.
/// </summary>
public static class BodyEdgeColours
{
	/// <summary>The attributes in Noita's order of the index.</summary>
	private static readonly string[] Names = {
		"pixel_lonely", "pixel_top_left", "pixel_top", "pixel_top_right", "pixel_right",
		"pixel_bottom_right", "pixel_bottom", "pixel_bottom_left", "pixel_left", "pixel_all_around",
	};

	/// <summary>The index by neighbours present (up × 8 + left × 4 + right × 2 + down).</summary>
	private static readonly byte[] Table = { 0, 1, 1, 1, 3, 3, 2, 2, 7, 8, 7, 8, 5, 4, 6, 9 };

	/// <summary>
	/// A material's ten pixel_* colours (RGBA, red in the low byte; 0 where it leaves one out), or null when it sets none
	/// of those Noita uses (top_left … left).
	/// </summary>
	public static uint[] Parse(XElement graphics)
	{
		if (graphics == null)
			return null;
		var colours = new uint[Names.Length];
		bool any = false;
		for (int k = 0; k < Names.Length; k++)
			if (graphics.Attribute(Names[k])?.Value is { Length: > 0 } v) {
				colours[k] = MaterialsXml.ArgbHexToRgba(v);
				any |= k is >= 1 and <= 8;
			}
		return any ? colours : null;
	}

	/// <summary>The pixel_* entry a cell takes from its side neighbours in the same body.</summary>
	public static int Index(bool up, bool left, bool right, bool down) => Table[(up ? 8 : 0) | (left ? 4 : 0) | (right ? 2 : 0) | (down ? 1 : 0)];

	/// <summary>The colour a cell shows: its entry's, or its own for the lone, the all-round and the entries left out.</summary>
	public static uint Colour(uint[] colours, int index, uint own) => index is >= 1 and <= 8 && colours[index] != 0 ? colours[index] | 0xFF000000 : own;

	/// <summary>
	/// Recolours a body's picture (RGBA, row by row, w × h) by its cells: <paramref name="cell"/> says which pixels are cells
	/// of the body, <paramref name="own"/> gives a pixel's colour before its edge.
	/// </summary>
	public static void Apply(uint[] colours, int w, int h, Func<int, int, bool> cell, Func<int, int, uint> own, uint[] into)
	{
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (cell(x, y))
					into[y * w + x] = Colour(colours, Index(y > 0 && cell(x, y - 1), x > 0 && cell(x - 1, y), x < w - 1 && cell(x + 1, y), y < h - 1 && cell(x, y + 1)), own(x, y));
	}
}
