using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>A source rectangle with an optional cut in the repeated vertical transit rows.</summary>
public readonly record struct SubworldArea(int Index, int Col0, int Row0, int Cols, int Rows, int XOffset = 0, int CutRow = 0, int CutRows = 0)
{
	public const int Margin = 100, PxPerTile = WorldScale.NoitaPixelsPerTile, SkyIndex = 100, HellIndex = 200, ParallelLimit = 16;
	public const int PreviousCompactHellWidth = 3200, PreviousCompactHellColumns = 22, CompactHellColumns = 28;
	// whole map sections (200 x 150 tiles): Terraria draws the map section by section, and SubworldLibrary resizes the
	// world map to exactly the world size + 1 when a sub-world is larger than the last world, so a partial last section
	// reads past it (Main.DrawToMap_Section crashed in a 3400-tall sky). The extra tiles widen the right and bottom margins.
	public int Width => (Cols * FusionLayout.CellTiles + Margin * 2 + 199) / 200 * 200;
	public int RetainedRows => Rows - CutRows;
	public int Height => (RetainedRows * FusionLayout.CellTiles + Margin * 2 + 149) / 150 * 150;
	public int WorldHeight => Height + (IsSky(Index) ? 600 : 0);
	public int Surface => IsSky(Index) ? Height : 40;
	public int Rock => IsSky(Index) ? Height + 100 : 90;
	public int SkyExit => Height - Margin;
	public float CameraBottom(float viewportHeight, float zoom) => Height * 16 - viewportHeight / Math.Min(1, Math.Max(0.1f, zoom));
	public int X0 => (Col0 - 35) * 512 + XOffset;
	public int Y0 => (Row0 - 14) * 512;
	public int Right => X0 + Cols * 512;
	public int NativeRightTile => Margin + Cols * FusionLayout.CellTiles;
	public int Bottom => Y0 + Rows * 512;
	public string Name => Index switch {
		SkyIndex => "NoitaSky",
		HellIndex => "NoitaHell",
		_ when IsSky(Index) => ParallelName(Horizontal(Index)) + "Sky",
		_ when IsHell(Index) => ParallelName(Horizontal(Index)) + "Hell",
		< 0 => "ParallelWest" + -Index,
		_ => "ParallelEast" + Index,
	};
	public string ContentName => Name + (IsParallel(Index) ? "_Fused" : "");
	public string SaveName => "NoitaWorld_" + ContentName;

	public static SubworldArea Sky => new(SkyIndex, 0, -40, 70, 50);
	public static SubworldArea Hell => new(HellIndex, 25, 43, 21, 47);
	public static bool IsParallel(int index) => index != 0 && Math.Abs((long)index) <= ParallelLimit;
	public static bool IsFused(int index) => index == 0 || IsParallel(index);
	public static bool IsSky(int index) => index == SkyIndex || IsParallel(index - 1000);
	public static bool IsHell(int index) => index == HellIndex || IsParallel(index - 2000);
	public static bool IsHellBiome(string file) =>
		System.IO.Path.GetFileNameWithoutExtension(file) is "the_end" or NewGamePlusMap.HellOrbRoom or "essenceroom_hell";
	public static int Horizontal(int index) => IsParallel(index) ? index : IsSky(index) && index != SkyIndex ? index - 1000 : IsHell(index) && index != HellIndex ? index - 2000 : 0;
	public static int SkyOf(int index) => index == 0 ? SkyIndex : IsParallel(index) ? 1000 + index : throw new ArgumentOutOfRangeException(nameof(index));
	public static int HellOf(int index) => index == 0 ? HellIndex : IsParallel(index) ? 2000 + index : throw new ArgumentOutOfRangeException(nameof(index));
	private static string ParallelName(int index) => index < 0 ? "ParallelWest" + -index : "ParallelEast" + index;
	public static IEnumerable<int> Indices()
	{
		yield return SkyIndex;
		yield return HellIndex;
		for (int k = -ParallelLimit; k <= ParallelLimit; k++)
			if (k != 0) {
				yield return k;
				yield return SkyOf(k);
				yield return HellOf(k);
			}
	}
	public static int MapWidth(WorldGenerator.Kind kind) => kind == WorldGenerator.Kind.Normal ? 70 : 64; // the NG+ and nightmare maps are 64 columns

	public static SubworldArea Parallel(int index, WorldGenerator.Kind kind)
	{
		if (!IsParallel(index))
			throw new ArgumentOutOfRangeException(nameof(index));
		return new(index, 0, 0, 70, 48, index * MapWidth(kind) * 512);
	}

	public static SubworldArea? For(int index, WorldGenerator.Kind kind, int compactSize = -1, int savedWidth = 0) => index switch {
		_ when IsSky(index) => Sky with { Index = index, XOffset = Horizontal(index) * MapWidth(kind) * 512,
			// On the narrow NG+ map the gourd room's west slices extend one column beyond the repeated map.
			Col0 = compactSize < 0 || kind == WorldGenerator.Kind.Normal ? 0 : kind == WorldGenerator.Kind.NewGamePlus ? 2 : 3,
			Cols = compactSize < 0 ? Sky.Cols : MapWidth(kind) + (kind == WorldGenerator.Kind.NewGamePlus ? 1 : 0),
			// Rows -40 and -39 are above the Moon. Keep every playable Great Work row below it.
			CutRow = compactSize >= 0 ? Sky.Row0 : 0, CutRows = compactSize >= 0 ? 2 : 0 },
		_ when IsHell(index) => Hell with { Index = index, XOffset = Horizontal(index) * MapWidth(kind) * 512,
			Col0 = compactSize >= 0 ? Hell.Col0 - 1 : Hell.Col0,
			Cols = compactSize < 0 ? Hell.Cols : savedWidth == PreviousCompactHellWidth ? PreviousCompactHellColumns : CompactHellColumns },
		_ when IsParallel(index) => Parallel(index, kind),
		_ => null,
	};

	private int CutY => (CutRow - 14) * BiomeTable.CellSize;
	private int CutEndY => CutY + CutRows * BiomeTable.CellSize;

	internal bool CutIntersects(PlacedImage scene) =>
		CutRows > 0 && scene.Width > 0 && scene.Height > 0 && scene.X < Right && scene.X + scene.Width > X0 &&
		scene.Y < CutEndY && scene.Y + scene.Height > CutY;

	/// <summary>The source bands, with local positions independent of the distance between them on Noita's map.</summary>
	public IEnumerable<(int row, int rows, int placedRow)> Bands()
	{
		if (CutRows == 0) {
			yield return (Row0, Rows, 0);
			yield break;
		}
		int first = CutRow - Row0;
		yield return (Row0, first, 0);
		yield return (CutRow + CutRows, RetainedRows - first, first);
	}

	public (float x, float y) ToMap(float tileX, float tileY)
	{
		float y = (tileY - Margin) * PxPerTile + Y0;
		return ((tileX - Margin) * PxPerTile + X0, CutRows > 0 && y >= CutY ? y + CutRows * BiomeTable.CellSize : y);
	}

	public (float x, float y) ToTile(float x, float y)
	{
		if (CutRows > 0 && y >= CutY && y < CutEndY)
			throw new ArgumentOutOfRangeException(nameof(y), "The source point is in an omitted transit row.");
		float localY = y - Y0 - (CutRows > 0 && y >= CutEndY ? CutRows * BiomeTable.CellSize : 0);
		return ((x - X0) / PxPerTile + Margin, localY / PxPerTile + Margin);
	}

	public bool Contains(float x, float y) => x >= X0 && x < Right && y >= Y0 && y < Bottom &&
		(CutRows == 0 || y < CutY || y >= CutEndY);

	public static (int x, int y) ParallelPosition(double x, double y, int mapWidth) =>
		((int)Math.Floor((x + mapWidth * 256.0) / (mapWidth * 512.0)), y < -7168 ? -1 : y >= 17408 ? 1 : 0);
}

/// <summary>A main-world entrance, retaining the translation of the cells it replaced.</summary>
public readonly record struct HellZone(int X, int Y, int Width, int Height, int MapX, int MapY)
{
	public bool Contains(float x, float y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
	public (float x, float y) ToMap(float x, float y) => (MapX + (x - X) * WorldScale.NoitaPixelsPerTile, MapY + (y - Y) * WorldScale.NoitaPixelsPerTile);
	public (float x, float y) Exit => (X + Width / 2f, Y - 5);

	public HellZone? Clip(int underworld)
	{
		int bottom = Math.Min(Y + Height, underworld);
		return bottom > Y ? this with { Height = bottom - Y } : null;
	}
}
