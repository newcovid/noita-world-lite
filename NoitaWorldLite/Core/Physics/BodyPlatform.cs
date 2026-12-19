using System.Collections.Generic;
using System.Numerics;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// Which rigid bodies characters stand on (MF-10): Noita's character collision takes only body cells whose
/// material's platform_type is 1. Measured in vanilla (2026-10-23): the player and a sheep dropped on a body stand
/// on wood_prop, metal_prop and rock_box2d, and fall through rock_box2d_nohit, metal_chain_nohit, metal_wire_nohit,
/// glass_box2d, item_box2d, tnt and gold_box2d.
/// </summary>
public static class BodyPlatform
{
	public static bool CarriesCharacters(MaterialDef material) => Type(material) == 1;

	/// <summary>The exact material-cell subset used for character contacts, with no fixture-outline simplification.</summary>
	public static List<Vector2[]> CharacterPolygons(bool[,] mask)
	{
		var polygons = new List<Vector2[]>();
		foreach (var (x, y, w, h) in PhysicsWorld.Boxes(mask))
			polygons.Add([new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)]);
		return polygons;
	}

	/// <summary>Native platform_type from the registered material profile.</summary>
	public static int Type(MaterialDef material) => int.TryParse(material?.S("platform_type"), out int value) ? value : -1;
}
