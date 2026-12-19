using System;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

public readonly record struct VerticalStrip(int ParentX, int Tiles, int NoitaX);

/// <summary>Projects the fitted Noita strips onto a sky or hell window.</summary>
public sealed class VerticalConnection
{
	public SubworldArea Area { get; }
	public int ParentWidth { get; }
	public VerticalStrip[] Strips { get; }
	public int ExtraTiles { get; }
	public float Right => Area.Right + ExtraTiles * WorldScale.NoitaPixelsPerTile;
	public int Width => (Area.Cols * FusionLayout.CellTiles + ExtraTiles + SubworldArea.Margin * 2 + 199) / 200 * 200;

	public VerticalConnection(SubworldArea area, int parentWidth, bool appendParentColumns, params VerticalStrip[] strips)
	{
		Area = area;
		ParentWidth = parentWidth;
		Strips = strips.OrderBy(s => s.ParentX).ToArray();
		int end = 0;
		foreach (VerticalStrip s in Strips) {
			if (s.Tiles <= 0 || s.ParentX < end || s.ParentX + s.Tiles > parentWidth)
				throw new ArgumentException("Vertical projection strips must fit the parent without overlapping");
			end = s.ParentX + s.Tiles;
		}
		ExtraTiles = appendParentColumns ? parentWidth - Strips.Sum(s => s.Tiles) : 0;
	}

	public float? ToSource(float parentX)
	{
		if (!(parentX >= 0 && parentX < ParentWidth))
			return null;
		int passed = 0;
		foreach (VerticalStrip s in Strips) {
			if (parentX >= s.ParentX && parentX < s.ParentX + s.Tiles) {
				float sourceX = s.NoitaX + (parentX - s.ParentX) * WorldScale.NoitaPixelsPerTile;
				return ContainsNativeColumn(sourceX) ? sourceX : null;
			}
			if (parentX >= s.ParentX + s.Tiles) passed += s.Tiles;
		}
		return ExtraTiles > 0 ? Area.Right + (parentX - passed) * WorldScale.NoitaPixelsPerTile : null;
	}

	public float ToParent(float mapX, float fallback)
	{
		foreach (VerticalStrip s in Strips)
			if (mapX >= s.NoitaX && mapX < s.NoitaX + s.Tiles * WorldScale.NoitaPixelsPerTile)
				return s.ParentX + (mapX - s.NoitaX) / WorldScale.NoitaPixelsPerTile;
		if (ExtraTiles == 0 && ContainsNativeColumn(mapX))
			return NearestParentColumn(mapX, fallback);
		if (mapX < Area.Right || mapX >= Right) return fallback;
		float rank = (mapX - Area.Right) / WorldScale.NoitaPixelsPerTile;
		int at = 0;
		foreach (VerticalStrip s in Strips) {
			int gap = s.ParentX - at;
			if (rank < gap) return at + rank;
			rank -= gap;
			at = s.ParentX + s.Tiles;
		}
		return at + rank;
	}

	private bool ContainsNativeColumn(float x) => x >= Area.X0 && x < Area.Right;

	/// <summary>Return from native columns that have no counterpart in the fused parent.</summary>
	private float NearestParentColumn(float mapX, float fallback)
	{
		const int scale = WorldScale.NoitaPixelsPerTile;
		float distance = float.PositiveInfinity, parentX = fallback;
		foreach (VerticalStrip s in Strips) {
			int left = Math.Max(Area.X0, s.NoitaX), right = Math.Min(Area.Right, s.NoitaX + s.Tiles * scale);
			if (left >= right) continue;
			float nearest = Math.Clamp(mapX, left + scale / 2f, right - scale / 2f);
			float delta = Math.Abs(nearest - mapX);
			if (delta < distance) {
				distance = delta;
				parentX = s.ParentX + (nearest - s.NoitaX) / scale;
			}
		}
		return parentX;
	}
}
