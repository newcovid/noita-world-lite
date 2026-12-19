using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

public sealed partial class WorldGenerator
{
	private readonly Dictionary<string, BiomeBackdrop> _backdrops = new();

	public BiomeBackdrop BackgroundRule(string file)
	{
		if (string.IsNullOrEmpty(file)) return null;
		if (_backdrops.TryGetValue(file, out var found)) return found;
		BiomeDef def = Biome(file);
		var origin = def.StaticTile ? StaticRect(file) : default;
		return _backdrops[file] = new BiomeBackdrop(def, Image(def.StaticBackgroundMask), origin.x, origin.y);
	}

	/// <summary>Biome backgrounds follow their native height/mask; the host world may be a translated sky window.</summary>
	public bool BackgroundTile(int x, int y) => BackgroundRule(BiomeAt(x + WorldScale.NoitaPixelsPerTile / 2,
		y + WorldScale.NoitaPixelsPerTile / 2))?.CoversTile(x, y) == true;
}
