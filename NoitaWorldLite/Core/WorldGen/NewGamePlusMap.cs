using System;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.WorldGen;

/// <summary>
/// What new game+'s map script (<see cref="BiomeMapScript.NewGamePlus"/>) changes with the round n it reads
/// (NEW_GAME_PLUS_COUNT), as the script's own branches decide, in the 64-column map's coordinates:
/// <list type="bullet">
/// <item>even n: the main path's layers become the tower's (solid_wall_tower_1…); a multiple of 3 instead shuffles the
/// layers' biomes among the basic ones;</item>
/// <item>a multiple of 5: solid walls on both sides of the main path (map column 23 on the west, rows 15–39);</item>
/// <item>a multiple of 7: the surface biome (the one at map cell (16, 5)) becomes desert, winter or hills2 by
/// (n / 7) mod 3;</item>
/// <item>n = 3 or n ≥ 25: the hell's orb room goes on the map's last row (rows 44–46 otherwise);</item>
/// <item>a multiple of 11: the script's branch is empty (its lines are commented out).</item>
/// </list>
/// The positions the script rolls come from the world's seed, so they are compared between maps of one seed.
/// </summary>
public readonly record struct NewGamePlusMap(bool Tower, bool Walls, string Surface, int HellOrbRow)
{
	public const int WallColumn = 23, WallRow0 = 15, WallRows = 25, SurfaceX = 16, SurfaceY = 5, LastRow = 47;
	public const string HellOrbRoom = "orbroom_08";

	/// <summary>What the script's branches make of round <paramref name="n"/> (the hell orb row: the last, or -1 for one of rows 44–46).</summary>
	public static NewGamePlusMap Rules(int n) => new(
		Tower: n % 2 == 0 && n % 3 != 0,
		Walls: n % 5 == 0,
		Surface: n % 7 != 0 ? "hills" : ((n / 7) % 3) switch { 0 => "desert", 1 => "winter", _ => "hills2" },
		HellOrbRow: n == 3 || n >= 25 ? LastRow : -1);

	/// <summary>The same features read from a painted map (the script's own 64-column map, <see cref="BiomeTable.SourceMap"/>).</summary>
	public static NewGamePlusMap Observe(BiomeTable table)
	{
		var map = table.SourceMap ?? table.Map;
		string Name(int x, int y) => table.ByColor.TryGetValue(map.GetPixel(x, y) | 0xFF000000, out var b) ? Path.GetFileNameWithoutExtension(b.file) : null;
		bool tower = false;
		int hell = int.MinValue;
		for (int y = 0; y < map.Height; y++)
			for (int x = 0; x < map.Width; x++) {
				string name = Name(x, y);
				tower |= name == "solid_wall_tower_1";
				if (name == HellOrbRoom)
					hell = Math.Max(hell, y);
			}
		bool walls = Enumerable.Range(WallRow0, WallRows).All(y => Name(WallColumn, y) is "solid_wall" || Name(WallColumn, y)?.StartsWith("orbroom_", StringComparison.Ordinal) == true);
		return new(tower, walls, Name(SurfaceX, SurfaceY), hell == LastRow ? LastRow : hell >= 44 && hell < LastRow ? -1 : hell);
	}
}
