using System;
using System.Collections.Generic;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// Where Noita goes in a Terraria world (D12). The trunk: the mountain on the surface and, below it, Noita's whole
/// main path, every layer with a holy mountain after each and the Laboratory at the end, in every world size
/// (small, medium and large worlds all play the whole way). Where the world is deep enough the layers keep Noita's
/// own height; where not, each keeps the top of itself, all in the same proportion, and in the shallowest worlds
/// the holy mountains keep only their temple room. Noita y = 0 (the top of the mines) sits at the surface. Rows and
/// columns are Noita biome-map cells (512 Noita pixels, converted by WorldScale).
/// </summary>
public sealed class FusionLayout
{
	public const int CellTiles = BiomeTable.CellSize / WorldScale.NoitaPixelsPerTile;

	/// <summary>
	/// A main-path layer (or holy mountain) placed at a Terraria tile row: its map rows from <paramref name="Row0"/>
	/// (<paramref name="Rows"/> of them on Noita's map), of which <paramref name="Height"/> tiles are placed, starting
	/// <paramref name="Skip"/> tiles below the first row's top.
	/// </summary>
	public readonly record struct Band(string Name, int Row0, int Rows, int TileY, bool Temple, int Skip, int Height)
	{
		public Band(string name, int row0, int rows, int tileY, bool temple) : this(name, row0, rows, tileY, temple, 0, rows * CellTiles) { }

		public int Bottom => TileY + Height;

		/// <summary>Where the first row's top would be (Noita's own geometry: the Laboratory lines up with it).</summary>
		public int RowTop => TileY - Skip;

		/// <summary>The map rows any of it comes from.</summary>
		public int FirstRow => Row0 + Skip / CellTiles;
		public int RowsPlaced => (Skip + Height + CellTiles - 1) / CellTiles - Skip / CellTiles;
	}

	/// <summary>A holy mountain's temple room (altar.png: Noita px 260–542 of its cell) and a little over it.</summary>
	public const int TempleRoom = 288 / WorldScale.NoitaPixelsPerTile;

	public int Col0, Col1;           // map columns of the trunk (inclusive)
	public int TileX0;               // Terraria tile column of Col0's left edge
	public int SurfaceY;             // Terraria tile row of Noita y = 0
	public readonly List<Band> Bands = new();
	public string Profile = "";
	public bool Compact;

	public int Width => (Col1 - Col0 + 1) * CellTiles;
	public int Bottom => Bands.Count == 0 ? SurfaceY : Bands[^1].Bottom;

	/// <summary>
	/// The centre block, the map columns placed underground with the trunk's rows on either side of it (Noita's
	/// layers spread sideways, as on its map). Always holds the trunk's columns; the world generator narrows it where
	/// Terraria's own places must stay (the dungeon, the temple, the beaches, a share of each underground biome).
	/// </summary>
	public int Wide0, Wide1;

	/// <summary>
	/// A block of Noita's map placed apart from the centre (the west with the lake and the snow, the east with
	/// the desert): map columns [Col0, Col1] with the trunk's rows, the first column's left edge at Terraria tile TileX0.
	/// </summary>
	public readonly record struct Block(string Name, int Col0, int Col1, int TileX0)
	{
		public int Width => (Col1 - Col0 + 1) * CellTiles;
		public int ColX(int col) => TileX0 + (col - Col0) * CellTiles;
	}

	public readonly List<Block> Blocks = new();

	/// <summary>
	/// Noita's map under the last holy mountain, rows 40–47 (the lava sea, the western gold, the orb rooms and
	/// the hell essence room, the blocks' depths), under the layers on the same rows, where the world is deep enough for
	/// it at Noita's own height (all three sizes); else null. The Laboratory's cells in it are the Laboratory's; the
	/// Great Work in hell's are hell's sub-world's (WovenRegions.InSubWorld).
	/// </summary>
	public Band? Deep;

	public const int DeepRow0 = 40, DeepRows = 8;

	/// <summary>The layers and the deep rows under them.</summary>
	public IEnumerable<Band> AllBands => Deep is { } d ? Bands.Append(d) : Bands;

	/// <summary>Noita's west and east beside the centre block: (name, first column, last column).</summary>
	public static readonly (string name, int col0, int col1)[] SideBlocks = { ("west", 4, 23), ("east", 45, 65) };

	/// <summary>Terraria tile column of a map column's left edge, on the trunk's grid.</summary>
	public int ColX(int col) => TileX0 + (col - Col0) * CellTiles;

	public int WideX0 => ColX(Wide0);
	public int WideX1 => ColX(Wide1 + 1);

	/// <summary>The centre block's columns for a world this wide (the whole of Noita's centre in large worlds).</summary>
	public static (int col0, int col1) CentreColumns(int worldTilesX) => FusionDimensions.TerrariaBudget(worldTilesX) switch {
		>= 4032 => (24, 44),
		>= 2032 => (27, 42),
		_ => (30, 40),
	};

	/// <summary>
	/// The map columns a band spreads over. Compact bands keep their width around the Laboratory, which owns only
	/// the cells covered by its own placement. Legacy bands reserve those columns for their entire height.
	/// </summary>
	public (int col0, int col1) BandColumns(Band b)
	{
		if (Compact || Deep is { } d && b == d)
			return (Wide0, Wide1);
		int c1 = Wide1;
		if (HasLab) {
			var (_, ly) = LabTile;
			if (b.TileY < ly + LabRowsHere * CellTiles && b.Bottom > ly)
				c1 = Math.Min(c1, Math.Max(Col1, LabCol0 - 1));
		}
		return (Wide0, c1);
	}

	/// <summary>
	/// The Laboratory, the end of the main path: boss_arena_top (map cell 40, 37) over the arena, whose spliced scene
	/// fills columns 38–43 and rows 38–41 (more than the biome's cells on the map). Rows 37–40 come along: the arena
	/// with the lava over it, and the top of the lava sea under its arches (row 41 is the rest of that sea). It lies
	/// east of the last holy mountain, its row 39 level with that temple as on Noita's map. Only profiles that reach
	/// the last holy mountain (temple_end) have it. Its bottom row (the lava sea) reaches one row below the trunk and
	/// comes along only where the world is deep enough for it: it must not cost the trunk a profile.
	/// </summary>
	public const int LabCol0 = 38, LabCols = 6, LabRow0 = 37, LabRows = 4, LabTempleRow = 39;

	public bool HasLab => Bands.Count > 0 && Bands[^1].Name == "temple_end";

	/// <summary>The lowest row the plan may use (the underworld, minus a margin).</summary>
	public int MaxBottom = int.MaxValue;

	/// <summary>The Laboratory's rows here: all four, or without the lava sea under the arena where the world is too shallow.</summary>
	public int LabRowsHere => HasLab && LabTile.y + LabRows * CellTiles <= MaxBottom ? LabRows : LabRows - 1;

	/// <summary>Terraria tile of the Laboratory's top-left corner (only when <see cref="HasLab"/>).</summary>
	public (int x, int y) LabTile => (TileX0 + (LabCol0 - Col0) * CellTiles, Bands[^1].RowTop - (LabTempleRow - LabRow0) * CellTiles);

	/// <summary>The lowest tile row Noita uses: the trunk's bottom or the Laboratory's.</summary>
	public int FullBottom => Math.Max(Deep?.Bottom ?? 0, HasLab ? Math.Max(Bottom, LabTile.y + LabRowsHere * CellTiles) : Bottom);

	/// <summary>The Laboratory's map cells (left out of the deep rows: the Laboratory places them).</summary>
	public bool InLab(int col, int row) => HasLab && col >= LabCol0 && col < LabCol0 + LabCols && row >= LabRow0 && row < LabRow0 + LabRowsHere;

	/// <summary>The deep floor and the Laboratory to the right of the trunk are placed by the Laboratory pass.</summary>
	public bool LabOwnsCell(int col, int row) => InLab(col, row) && (row >= DeepRow0 || col > Col1);

	/// <summary>Noita's main path from the mines down: (name, first row, rows, holy mountain).</summary>
	public static readonly (string name, int row0, int rows, bool temple)[] MainPath = {
		("coalmine", 14, 2, false), ("temple1", 16, 1, true),
		("excavationsite", 17, 2, false), ("temple2", 19, 1, true),
		("snowcave", 20, 3, false), ("temple3", 23, 1, true),
		("snowcastle", 24, 2, false), ("temple4", 26, 1, true),
		("rainforest", 27, 3, false), ("temple5", 30, 1, true),
		("vault", 31, 3, false), ("temple6", 34, 1, true),
		("crypt", 35, 4, false), ("temple_end", 39, 1, true),
	};

	/// <summary>This layout's main path (<see cref="PathOf"/> of the map it was planned from; the base map's is <see cref="MainPath"/>).</summary>
	public (string name, int row0, int rows, bool temple)[] Path = MainPath;

	/// <summary>
	/// The main path as a map has it, down the holy mountains' column (world cell -1, the base map's column 34)
	/// from the mines' row (14) to the last holy mountain (temple_wall_ending): a holy mountain on each temple_altar row
	/// and a layer over each run of rows between, each named as the base map's slot at its first row. The base map gives
	/// <see cref="MainPath"/> itself; new game+'s has four holy mountains before the last. A map whose column has no last
	/// holy mountain gets the base map's path.
	/// </summary>
	public static (string name, int row0, int rows, bool temple)[] PathOf(BiomeTable t)
	{
		int col = t.Map.Width / 2 - 1;
		string NameAt(int row) => t.At(col, row) is { } f ? System.IO.Path.GetFileNameWithoutExtension(f) : "";
		string Slot(int row, bool temple) =>
			MainPath.FirstOrDefault(m => m.temple == temple && m.row0 == row).name ?? (temple ? "temple_r" : "layer_r") + row;
		var path = new List<(string name, int row0, int rows, bool temple)>();
		int start = MainPath[0].row0;
		for (int row = start; row < t.Map.Height; row++) {
			string n = NameAt(row);
			bool end = n == "temple_wall_ending";
			if (!end && !n.StartsWith("temple_altar", StringComparison.Ordinal))
				continue;
			if (row > start)
				path.Add((Slot(start, false), start, row - start, false));
			path.Add((end ? "temple_end" : Slot(row, true), row, 1, true));
			start = row + 1;
			if (end)
				return path.ToArray();
		}
		return MainPath;
	}

	/// <summary>The trunk's map columns for a world this wide (always including the holy mountain's columns 33–35).</summary>
	public static (int col0, int col1) Columns(int worldTilesX) => FusionDimensions.TerrariaBudget(worldTilesX) switch {
		>= 8032 => (30, 39),
		>= 4032 => (31, 38),
		>= 2032 => (32, 37),
		_ => (33, 37), // the holy mountain's 33–35 and the mountain's 35–37
	};

	/// <summary>
	/// Plans the trunk with its left edge at <paramref name="tileX0"/> and Noita y = 0 at <paramref name="surfaceY"/>,
	/// keeping its bottom above <paramref name="maxBottomY"/> (the underworld, minus a margin). The whole path always:
	/// "full" at Noita's own height where it fits; else "compressed N%" (the layers' share of their own height), the
	/// holy mountains whole while the layers keep half their height or more, cut to their temple room below that.
	/// </summary>
	public static FusionLayout Plan(int worldTilesX, int tileX0, int surfaceY, int maxBottomY,
		(string name, int row0, int rows, bool temple)[] path = null, bool compact = false)
	{
		path ??= MainPath;
		if (compact) {
			// Reserve the entire path and the original deep rows, including the tails of the side biomes.
			int required = (path.Sum(b => b.rows) + DeepRows) * CellTiles;
			surfaceY = Math.Min(surfaceY, maxBottomY - required);
		}
		var (c0, c1) = Columns(worldTilesX);
		var (w0, w1) = CentreColumns(worldTilesX);
		var l = new FusionLayout {
			Col0 = c0, Col1 = c1, TileX0 = tileX0, SurfaceY = surfaceY, MaxBottom = maxBottomY,
			Wide0 = Math.Min(c0, w0), Wide1 = Math.Max(c1, w1), Path = path, Compact = compact,
		};
		int avail = (int)Math.Min(int.MaxValue / 2, (long)maxBottomY - surfaceY);
		int temples = path.Count(m => m.temple);
		int layerTiles = path.Where(m => !m.temple).Sum(m => m.rows) * CellTiles;
		int temple = CellTiles;
		double scale = 1;
		if (avail < layerTiles + temples * CellTiles) {
			scale = (avail - temples * CellTiles) / (double)layerTiles;
			if (scale < 0.5) {
				temple = TempleRoom;
				scale = (avail - temples * TempleRoom) / (double)layerTiles;
			}
		}
		// a two-row layer thinner than most of Noita's own screen (30 tiles at our scale) is no layer: no room for Noita
		if (scale * 2 * CellTiles < 192 / WorldScale.NoitaPixelsPerTile) {
			l.Profile = "none";
			return l;
		}
		int y = surfaceY;
		foreach (var (name, row0, rows, isTemple) in path) {
			int height = isTemple ? temple : scale >= 1 ? rows * CellTiles : (int)(rows * CellTiles * scale);
			int skip = isTemple ? CellTiles - temple : 0;
			l.Bands.Add(new Band(name, row0, rows, y, isTemple, skip, height));
			y += height;
		}
		l.Profile = scale >= 1 ? "full" : $"compressed {Math.Round(scale * 100)}%" + (temple < CellTiles ? ", temple rooms" : "");
		// the deep rows at Noita's height, where the world is deep enough
		int deepRows = compact ? Math.Clamp((maxBottomY - y) / CellTiles, 0, DeepRows) : DeepRows;
		if (scale >= 1 && temple == CellTiles && deepRows > 0 && y + deepRows * CellTiles <= maxBottomY) {
			l.Deep = new Band("deep", DeepRow0, deepRows, y, false);
			l.Profile = compact ? $"compact, deep {deepRows}/{DeepRows}" : "full, deep rows";
		}
		return l;
	}

	/// <summary>The mountain over the trunk: map cells (column, row) Noita builds the start from, at and above the surface.</summary>
	public static readonly (int col, int row)[] Mountain = {
		(36, 11), (36, 12), (35, 13), (36, 13), (37, 13), (34, 14), (38, 14),
	};

	/// <summary>Noita px of a map cell's corner.</summary>
	public static (int x, int y) CellOrigin(BiomeTable table, int col, int row) =>
		((col - table.Map.Width / 2) * BiomeTable.CellSize + table.OffsetX, (row - table.OffsetY) * BiomeTable.CellSize);
}
