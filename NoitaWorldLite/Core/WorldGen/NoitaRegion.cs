using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>What the topology and pixel scenes say about a Noita pixel before the biome's materials are filled in.</summary>
public enum GenCell : byte
{
	/// <summary>Outside the biome(s) generated.</summary>
	None,
	Air,
	/// <summary>The biome's ground: filled from its &lt;Materials&gt; layers (white in templates and pixel scenes).</summary>
	Ground,
	/// <summary>A material given by colour (wang_color).</summary>
	Fixed,
}

/// <summary>A spawn function call made during generation; the runtime replays it for the entities (D7).</summary>
/// <param name="Size">The w and h the function gets: 10 for a wang map pixel, 1 for a pixel-scene pixel, 512 for init.</param>
public readonly record struct SpawnCall(string Biome, string Function, int X, int Y, bool OpenPath, int Size = 10,
	PlacedImage? Site = null, bool FixedEntity = false);

/// <summary>EntityLoad / CreateItemActionEntity seen during generation (previews and tests; the runtime replays the calls).</summary>
public readonly record struct EntitySpawn(string File, float X, float Y);

public readonly record struct PlacedImage(string File, int X, int Y, int Width = 0, int Height = 0);

/// <summary>A named structure chosen by a biome script, with its native selection inputs and entity markers.</summary>
public sealed record ScriptedMapScene(PlacedImage Image, string Biome, string Function, int CallX, int CallY,
	string Visual, string Background)
{
	public readonly SortedDictionary<uint, string> Palette = new();
	public readonly List<ScriptedSceneMarker> Markers = new();

	private static readonly HashSet<string> Materials = new()
	{
		"coalmine/physics_swing_puzzle.png", "coalmine/oiltank_puzzle.png", "coalmine/receptacle_oil.png",
		"coalmine/wandtrap_h_02.png", "coalmine/wandtrap_h_04.png", "coalmine/wandtrap_h_06.png", "coalmine/wandtrap_h_07.png",
		"excavationsite/receptacle_steam.png",
		"excavationsite/puzzleroom_01.png", "excavationsite/puzzleroom_02.png", "excavationsite/puzzleroom_03.png",
		"excavationsite/gunpowderpool_01.png", "excavationsite/gunpowderpool_02.png",
		"excavationsite/gunpowderpool_03.png", "excavationsite/gunpowderpool_04.png",
		"snowcave/receptacle_water.png", "snowcave/puzzle_capsule.png", "snowcave/puzzle_capsule_b.png",
		"snowcave/buried_eye.png", "vault/lab_puzzle.png", "vault/electric_tunnel_room.png",
		"crypt/room_liquid_funnel.png", "crypt/room_liquid_funnel_b.png",
		"crypt/room_gate_drop.png", "crypt/room_gate_drop_b.png", "crypt/water_lava.png",
		"solid_wall_hidden_cavern.png",
	};

	internal static bool Includes(string file, string biome)
	{
		const string root = "data/biome_impl/";
		if (!file.StartsWith(root, System.StringComparison.Ordinal))
			return false;
		string asset = file[root.Length..];
		return Materials.Contains(asset) || (asset is "cavern.png" or "friendroom.png") &&
			biome.StartsWith("data/biome/friend_", System.StringComparison.Ordinal);
	}
}

/// <summary>An entity chosen by a scene's native spawn colour. Both positions are in source pixels.</summary>
public readonly record struct ScriptedSceneMarker(string Function, int X, int Y, EntitySpawn Entity, string Material);

/// <summary>
/// A pixel scene a biome script loaded (LoadPixelScene) whose pixels reach past that biome's own map cells. Noita loads a
/// scene whole wherever it lands: the hall's init puts hall_b, hall_br and hall_bottom into the cells under it and hall_r
/// into the cell beside it, a holy mountain's altar_top reaches 40 px into the layer above. The generator stamps the
/// biome's own cells at once and the rest over the neighbouring cells once they are made (<see cref="WorldGenerator.GenerateArea"/>).
/// </summary>
/// <param name="CallX">Where the script call that loaded it was made (its map cell decides the order: a later cell's scenes go over an earlier one's).</param>
/// <param name="SpawnColors">The loading biome's spawn colours (ARGB): open space where they land.</param>
public sealed record SceneStamp(string Material, string Visual, int X, int Y, string Biome, int CallX, int CallY, int Order,
	IReadOnlyDictionary<uint, ushort> Overrides, IReadOnlySet<uint> SpawnColors);

/// <summary>A generated rectangle of the Noita world (Noita px): cells, materials, and what was spawned and loaded.</summary>
public sealed class NoitaRegion
{
	public int X0, Y0, Width, Height;
	public RegionKinds Kind;
	public RegionMaterials Mat;
	/// <summary>Colours from pixel scenes' visual images (RGBA, 0 = none): drawn instead of the material texture.</summary>
	public RegionVisuals Visual;
	/// <summary>The pixels a pixel scene set (null when none): in an area they go over the other biomes' terrain, as Noita
	/// loads a scene over whatever ground is there.</summary>
	public bool[] Stamped;

	public readonly List<SpawnCall> Calls = new();
	public readonly List<EntitySpawn> Entities = new();

	/// <summary>While a biome is made: the Y of the spawn call each of <see cref="Entities"/> came from (its own Y when
	/// placed without one). A strip keeps an entity by its call, wherever the call's random offset put it.</summary>
	public readonly List<float> EntityCallY = new();
	public readonly List<PlacedImage> Scenes = new(), Backgrounds = new();
	public readonly Dictionary<PlacedImage, ScriptedMapScene> ScriptedScenes = new();
	/// <summary>Structural bounds which need to survive host terrain blending.</summary>
	internal readonly List<PlacedImage> FixedSiteFootprints = new();
	/// <summary>Scenes of this region's scripts that reach past their biome's cells (<see cref="SceneStamp"/>); in an area, the ones it stamped over its other cells.</summary>
	public readonly List<SceneStamp> Spills = new();
	public readonly Dictionary<uint, int> UnknownColors = new();
	public readonly Dictionary<string, int> Errors = new();
	/// <summary>How long each biome of an area took to make (GenerateArea), for finding the slow ones.</summary>
	public readonly List<(string biome, double ms)> Timings = new();

	public NoitaRegion(int x0, int y0, int width, int height)
	{
		X0 = x0;
		Y0 = y0;
		Width = width;
		Height = height;
		Kind = new RegionKinds(width * height);
		Mat = new RegionMaterials(width * height);
		Visual = new RegionVisuals(width * height);
	}

	public bool Contains(int x, int y) => (uint)(x - X0) < (uint)Width && (uint)(y - Y0) < (uint)Height;

	public int Index(int x, int y) => (y - Y0) * Width + (x - X0);

	public ushort Get(int x, int y) => Contains(x, y) ? Mat[Index(x, y)] : (ushort)0;

	public GenCell KindAt(int x, int y) => Contains(x, y) ? Kind[Index(x, y)] : GenCell.None;

	/// <summary>Map cells containing material after the biome scripts and scenes have run; empty cells keep their spawns.</summary>
	public bool[] MaterialCells()
	{
		int cols = (Width + 511) / 512, rows = (Height + 511) / 512;
		var cells = new bool[cols * rows];
		for (int row = 0; row < rows; row++)
			for (int col = 0; col < cols; col++) {
				bool found = false;
				for (int y = row * 512; y < System.Math.Min(Height, (row + 1) * 512) && !found; y++)
					for (int x = col * 512; x < System.Math.Min(Width, (col + 1) * 512); x++) {
						int i = y * Width + x;
						if (Mat[i] != 0 && Kind[i] is GenCell.Ground or GenCell.Fixed) { found = true; break; }
					}
				cells[row * cols + col] = found;
			}
		return cells;
	}

	public void Error(string message)
	{
		if (message.Length > 200)
			message = message[..200];
		Errors[message] = Errors.GetValueOrDefault(message) + 1;
	}
}
