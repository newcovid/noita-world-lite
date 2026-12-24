using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// How the matter layer meets Terraria (fuse, don't replace). The host fills it in: - synthetic materials that
/// stand for Terraria tiles and liquids (obsidian, crispy honey, Terraria's honey and shimmer while they flow) so
/// Noita reactions can produce or move them; - reaction overrides where Terraria's result must win (lava + water →
/// obsidian, not Noita's rock); - tile-bound materials: resting full blocks of them turn into the equivalent
/// Terraria tile (sand, stone, gold...); - liquid-bound materials: resting Noita water / lava / honey go back to
/// Terraria's own liquid.
/// </summary>
public sealed class FusionSpec
{
	/// <summary>
	/// A material Noita doesn't have. With <paramref name="Parent"/> (a Noita material) it is a copy of that one under its
	/// own name: the parent's motion, look, tags (less <paramref name="DropTags"/>) and reactions, so nothing of Noita's
	/// makes it unless a fusion rule does. Without <paramref name="Parent"/>, <paramref name="Durability"/>,
	/// <paramref name="Hp"/>, <paramref name="Tags"/> and optional <paramref name="PickPower"/> supply its material stats.
	/// </summary>
	public sealed record Synthetic(
		string Name,
		CellKind Kind,
		float Density,
		uint Color,
		string Parent = null,
		string[] DropTags = null,
		int Durability = 0,
		int Hp = 100,
		string[] Tags = null,
		int? PickPower = null,
		bool? Conductive = null,
		ushort Glow = 0,
		bool ProtectedLiquid = false);

	/// <summary>
	/// For every material pair matching (In1, In2) (names or [tags]), all of Noita's reactions between them are replaced
	/// by this one. Outputs may be names, [tags] or "air".
	/// </summary>
	public sealed record Override(string In1, string In2, string Out1, string Out2, int Probability = 80);

	public readonly List<Synthetic> SyntheticMaterials = new();
	public readonly List<Override> Overrides = new();
	/// <summary>Materials that crystallize into Terraria tiles (the host knows which tile).</summary>
	public readonly HashSet<string> TileBound = new();
	/// <summary>Materials that settle into a Terraria liquid: name → liquid kind (1 water, 2 lava, 3 honey, 4 shimmer).</summary>
	public readonly Dictionary<string, byte> LiquidBound = new();
}
