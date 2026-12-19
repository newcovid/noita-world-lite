using System;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Read-only tile grid view exposing dimensions and whether a tile carries a qualifying safe building wall
/// (e.g. Terraria's <c>Main.wallHouse</c>).
/// </summary>
public interface IBuildingWallGrid
{
	int Width { get; }
	int Height { get; }
	bool HasBuildingWall(int x, int y);
}

/// <summary>
/// Shared terrain-mode selector mirroring <c>MatterTileMode</c> for headless policy checks.
/// </summary>
public enum BuildingPolicyMode : byte
{
	Off,
	ExceptBuildings,
	Everywhere,
}

/// <summary>
/// Unified "Except buildings" tile protection shared by spell destruction, chemical terrain reactions,
/// multiplayer prediction, and headless tests. Protects every tile directly in front of a qualifying building
/// wall and the 1-tile outer 8-neighbor border around it (Chebyshev distance &lt;= 1, including corners) so rooms
/// filled with Terraria Smart Cursor preserve their enclosing walls, floor, ceiling, and corners.
/// </summary>
public static class BuildingProtection
{
	/// <summary>Outer protection margin in tiles (Chebyshev distance) around any qualifying building wall.</summary>
	public const int BorderTiles = 1;

	/// <summary>
	/// Returns true when tile (<paramref name="x"/>, <paramref name="y"/>) is in bounds and sits either directly
	/// in front of a qualifying building wall or within its 1-tile 8-neighbor outer border (Chebyshev distance &lt;= 1).
	/// Neighbor reads are clamped strictly inside [0, Width) x [0, Height).
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool IsProtectedTile<TGrid>(in TGrid grid, int x, int y) where TGrid : struct, IBuildingWallGrid
	{
		int width = grid.Width, height = grid.Height;
		if (width <= 0 || height <= 0 || (uint)x >= (uint)width || (uint)y >= (uint)height)
			return false;
		if (grid.HasBuildingWall(x, y))
			return true;
		int x0 = x > BorderTiles ? x - BorderTiles : 0;
		int x1 = x < width - BorderTiles ? x + BorderTiles : width - 1;
		int y0 = y > BorderTiles ? y - BorderTiles : 0;
		int y1 = y < height - BorderTiles ? y + BorderTiles : height - 1;
		// Column-major order matches Terraria's Tilemap storage (x * Height + y).
		for (int nx = x0; nx <= x1; nx++) {
			for (int ny = y0; ny <= y1; ny++) {
				if (nx == x && ny == y)
					continue;
				if (grid.HasBuildingWall(nx, ny))
					return true;
			}
		}
		return false;
	}

	/// <summary>
	/// Convenience overload using a wall predicate delegate for callers outside tight loops.
	/// </summary>
	public static bool IsProtectedTile(int width, int height, Func<int, int, bool> hasBuildingWall, int x, int y)
	{
		ArgumentNullException.ThrowIfNull(hasBuildingWall);
		var grid = new DelegateWallGrid(width, height, hasBuildingWall);
		return IsProtectedTile(in grid, x, y);
	}

	/// <summary>
	/// Evaluates whether a tile may be altered under <paramref name="mode"/> when considering building walls.
	/// Out-of-bounds coordinates always return false.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool AllowsTile<TGrid>(in TGrid grid, int x, int y, BuildingPolicyMode mode)
		where TGrid : struct, IBuildingWallGrid
	{
		int width = grid.Width, height = grid.Height;
		if (width <= 0 || height <= 0 || (uint)x >= (uint)width || (uint)y >= (uint)height)
			return false;
		return mode switch {
			BuildingPolicyMode.Off => false,
			BuildingPolicyMode.ExceptBuildings => !IsProtectedTile(in grid, x, y),
			_ => true,
		};
	}

	private readonly struct DelegateWallGrid(int width, int height, Func<int, int, bool> hasBuildingWall) : IBuildingWallGrid
	{
		public int Width => width;
		public int Height => height;
		public bool HasBuildingWall(int x, int y) => hasBuildingWall(x, y);
	}
}
