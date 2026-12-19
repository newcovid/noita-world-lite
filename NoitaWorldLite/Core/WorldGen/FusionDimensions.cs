namespace NoitaWorld.Core.WorldGen;

/// <summary>Native surface columns beside the retained Terraria width, with room below its deepest surface.</summary>
public static class FusionDimensions
{
	public const int FirstSurfaceColumn = 4, LastSurfaceColumn = 65;
	public const int SurfaceColumns = LastSurfaceColumn - FirstSurfaceColumn + 1;
	public const int UndergroundRows = 47 - 14 + 1;
	public const int UnderworldRows = 200, OverlapUnderworld = 40;
	public const int MinimumHeight = ((UndergroundRows * FusionLayout.CellTiles + UnderworldRows - OverlapUnderworld + 73) / 74) * 100;
	public static readonly (int w, int h)[] Sizes = {
		(5032 + SurfaceColumns * FusionLayout.CellTiles, MinimumHeight),
		(6232 + SurfaceColumns * FusionLayout.CellTiles, MinimumHeight),
		(8632 + SurfaceColumns * FusionLayout.CellTiles, MinimumHeight + 400),
	};

	// Compact presets use the corresponding standard worlds' Terraria feature budgets.
	public static readonly (int w, int h)[] CompactSizes = { (11600, 5550), (13000, 5700), (15600, 6000) };

	public static int CompactSize(int width, int height) => System.Array.IndexOf(CompactSizes, (width, height));

	internal static int BudgetWorldWidth(int worldWidth)
	{
		int compact = System.Array.FindIndex(CompactSizes, size => size.w == worldWidth);
		return compact >= 0 ? Sizes[compact].w : worldWidth;
	}

	public static int TerrariaBudget(int worldWidth) => BudgetWorldWidth(worldWidth) - SurfaceColumns * FusionLayout.CellTiles;
	public static int RegionClass(int worldWidth) => TerrariaBudget(worldWidth) >= 4032 ? 0 : TerrariaBudget(worldWidth) >= 2032 ? 1 : 2;
}
