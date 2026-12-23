using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// A pickaxe through loose matter: one swing clears the cells of the tile it hits. What becomes of each cell is the
/// host's call: it stays (<see cref="Stays"/>: liquids, gases, fire, indestructible matter, matter harder than the
/// pickaxe), it goes (<see cref="Gone"/>), or it goes and counts toward a host item (any positive number, e.g. the
/// tile it would crystallize into).
/// </summary>
public static class LooseDig
{
	public const int Stays = -1, Gone = 0;
	public const int HardPick = 55, SacredPick = 210;

	/// <summary>
	/// Required pickaxe power for a loose cell of <paramref name="material"/>: explicit material pickaxe gate when set
	/// (<see cref="NoitaMaterials.ExplicitPickPower"/>), else durability &gt;= 14 requires <see cref="SacredPick"/> (210),
	/// durability 11..13 requires <see cref="HardPick"/> (55), durability &lt; 11 requires 0;
	/// liquids, host-bound liquids, gases, fire, and <c>[indestructible]</c> materials return -1.
	/// </summary>
	public static int PickFor(NoitaMaterials rules, ushort material)
	{
		if (rules == null || material == 0 || material >= rules.Table.Count)
			return -1;
		if (rules.Table.Kind[material] is not (CellKind.Solid or CellKind.Powder) || rules.LiquidKind[material] > 0 ||
			rules.HasTag(material, "[indestructible]"))
			return -1;
		if (rules.ExplicitPickPower != null && material < rules.ExplicitPickPower.Length && rules.ExplicitPickPower[material] >= 0)
			return rules.ExplicitPickPower[material];
		int durability = rules.Durability[material];
		return durability >= 14 ? SacredPick : durability >= 11 ? HardPick : 0;
	}

	/// <summary>
	/// Clears the cells of the tile whose top-left cell is (<paramref name="x0"/>, <paramref name="y0"/>) that
	/// <paramref name="outcome"/> (material, burning) lets go, adding each positive outcome's cells to
	/// <paramref name="counted"/>. Returns how many cells went.
	/// </summary>
	public static int Dig(CellWorld w, int x0, int y0, Func<ushort, bool, int> outcome, Dictionary<int, int> counted)
	{
		int n = 0;
		for (int y = y0; y < y0 + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = x0; x < x0 + WorldScale.NoitaPixelsPerTile; x++) {
				ushort m = w.Get(x, y);
				if (m == 0)
					continue;
				int o = outcome(m, w.IsBurning(x, y));
				if (o == Stays || !w.Set(x, y, 0))
					continue;
				n++;
				if (o > 0)
					counted[o] = counted.GetValueOrDefault(o) + 1;
			}
		return n;
	}

	/// <summary>Would a swing at that tile take anything?</summary>
	public static bool Any(CellWorld w, int x0, int y0, Func<ushort, bool, int> outcome, Func<int, int, CellWorld> viewAt = null)
	{
		for (int y = y0; y < y0 + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = x0; x < x0 + WorldScale.NoitaPixelsPerTile; x++) {
				CellWorld view = viewAt?.Invoke(x, y) ?? w;
				if (view != null && view.Get(x, y) is var m and not 0 && outcome(m, view.IsBurning(x, y)) != Stays)
					return true;
			}
		return false;
	}
}
