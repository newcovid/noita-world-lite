using NoitaWorld.Content.Cells;
using NoitaWorld.Core;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

/// <summary>The native pass reaches rigid cells too: liquid melt products replace their cells before the next body rebuild.</summary>
internal static class BodyTemperature
{
	internal static bool React(int x, int y, int temperature)
	{
		if (!SpellTerrain.CanWrite || !TerrainProtection.AllowsSource() || MatterSystem.World is not { } world ||
			!MatterSystem.ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits)) return false;
		ushort material;
		if (Multiplayer.TerrainPrediction.Simulating) material = world.RigidAt(x, y)?.Material ?? 0;
		else if (!BodyCells.TryCell(x, y, out _, out material)) return false;
		if (material == 0) return false;
		ushort target = world.RollTemperatureTarget(material, temperature);
		if (target == 0 || !SpellTerrain.ConsumeBody(x, y, out _)) return false;
		return world.Set(x, y, target, overwriteSolids: true);
	}
}
