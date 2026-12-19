using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>A dry surface floor with the three-by-three clearance used by vanilla's bedless spawn.</summary>
public static class SurfaceSpawn
{
	public readonly record struct Sample(bool Blocked, bool Support, bool Wet, bool Structure);
	public readonly record struct Check(bool Surface, bool Standable, bool Dry, bool Clear, bool OutsideStructures)
	{
		public bool Valid => Surface && Standable && Dry && Clear && OutsideStructures;
	}
	public readonly record struct Structure(string Name, int Left, int Top, int Right, int Bottom)
	{
		public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
	}

	public static Structure Scene(PlacedImage scene, NoitaRegion region, int tileX, int tileY) => new(scene.File,
		tileX + WorldGenerator.FloorDiv(Math.Max(region.X0, scene.X) - region.X0, WorldScale.NoitaPixelsPerTile),
		tileY + WorldGenerator.FloorDiv(Math.Max(region.Y0, scene.Y) - region.Y0, WorldScale.NoitaPixelsPerTile),
		tileX + (Math.Min(region.X0 + region.Width, scene.X + scene.Width) - region.X0 + WorldScale.TileMask) / WorldScale.NoitaPixelsPerTile,
		tileY + (Math.Min(region.Y0 + region.Height, scene.Y + scene.Height) - region.Y0 + WorldScale.TileMask) / WorldScale.NoitaPixelsPerTile);

	public static Check Inspect(int x, int y, int surface, Func<int, int, Sample> tile)
	{
		if (y < 4) return default;
		bool standable = true, dry = true, clear = true, outside = true;
		for (int tx = x - 1; tx <= x + 1; tx++) {
			Sample floor = tile(tx, y);
			standable &= floor.Support;
			dry &= !floor.Wet;
			outside &= !floor.Structure;
			for (int ty = y - 3; ty < y; ty++) {
				Sample air = tile(tx, ty);
				clear &= !air.Blocked;
				dry &= !air.Wet;
				outside &= !air.Structure;
			}
		}
		return new(y <= surface, standable, dry, clear, outside);
	}
	public static bool Valid(int x, int y, int surface, Func<int, int, Sample> tile) => Inspect(x, y, surface, tile).Valid;
	public static bool NaturalSupport(bool solid, bool terrariaGround, bool noitaGround, bool centre) =>
		solid && (terrariaGround || noitaGround && centre);

	/// <summary>
	/// Is a column on a side's spawn ground, within <see cref="FusionSite.SpawnLimit"/> of the trunk's middle? The west
	/// side starts where Noita's player starts, at the mountain's left entrance (<paramref name="start"/>, the tile column of
	/// Noita x 227), and runs out past the World Tree; without it, and on the east side, beyond the trunk.
	/// </summary>
	public static bool OnSide(int x, int trunk, int width, int side, int start = -1) =>
		Math.Abs(x - trunk - width / 2) <= FusionSite.SpawnLimit && (side < 0 ? x < (start >= 0 ? start : trunk - 1) : x > trunk + width);

	/// <summary>A side's spawn columns, the current one first, then the nearest to Noita's start (west) or to the trunk past its clearance.</summary>
	public static IEnumerable<int> Columns(int trunk, int width, int side, int current, int start = -1)
	{
		int middle = trunk + width / 2;
		int target = side >= 0 ? trunk + width + FusionSite.SpawnClearance : start >= 0 ? start : trunk - FusionSite.SpawnClearance;
		return Enumerable.Range(middle - FusionSite.SpawnLimit, 2 * FusionSite.SpawnLimit + 1)
			.Where(x => OnSide(x, trunk, width, side, start)).OrderBy(x => x == current ? -1 : Math.Abs(x - target));
	}

	/// <summary>Noita's player start (x 227 in map column 35) as a tile column, given the tile column where map column 35 begins.</summary>
	public static int StartColumn(int column35) => column35 + 227 / WorldScale.NoitaPixelsPerTile;

	public static bool FollowsSpawn(bool homeless, int homeX, int homeY, int oldX, int oldY) =>
		homeless && homeX == oldX && homeY == oldY;
}
