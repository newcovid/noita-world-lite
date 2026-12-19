using System;
using System.Numerics;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

/// <summary>the ranged attack's pixel ray, after the four-pixel sight gate.</summary>
public static class AnimalSurfaceRay
{
	public readonly record struct Cell(int Material, int Platform, bool Body = false);
	public static bool Blocked(Vector2 from, Vector2 to, int ignoredMaterial, Func<int, int, Cell> cell) => Trace(from, to, ignoredMaterial, cell).Hit;
	public static AnimalPathInput.Ray Trace(Vector2 from, Vector2 to, int ignoredMaterial, Func<int, int, Cell> cell)
	{
		if (Vector2.DistanceSquared(from,to) < .5f) return new(cell((int)to.X,(int)to.Y).Platform == 1, from);
		bool hit = CellRay.Walk(from.X,from.Y,to.X,to.Y,(x,y)=> {
			Cell value=cell(x,y);
			return value.Material == ignoredMaterial || value.Platform != 1 && !value.Body;
		},out float x, out float y);
		return new(hit, new(x,y));
	}

	/// <summary>
	/// Classify one terrain cell for rays (IK limb walkers/animators and creature sight/path rays). Solid host tiles
	/// (such as Terraria grass/mushroom/jungle/leaf tiles whose chemistry material has native platform_type 0, or
	/// unchunked host dirt/mud tiles) remain solid platforms (platform 1), while loose Noita matter cells keep native
	/// platform_type and resting-powder checks.
	/// </summary>
	public static Cell TerrainCell(CellWorld cells, int x, int y)
	{
		if (cells?.Rules is not { } rules || !cells.InBounds(x, y))
			return new(0, -1);
		CellChunk chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (chunk == null) {
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			if (cells.Solids?.SolidCells(tx, ty) is { } solid && (solid >> bit & 1UL) != 0)
				return new(cells.Solids.SolidMaterial(tx, ty), 1);
			ushort unchunked = cells.MaterialAt(x, y, out bool occupied);
			if (unchunked == 0)
				return new(0, occupied ? 1 : -1);
			chunk = cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			if (chunk == null)
				return new(unchunked, BodyPlatform.Type(rules.Defs[unchunked]));
		}
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, index = ly << CellChunk.Bits | lx;
		ushort loose = chunk.ReadMaterial(index);
		if (loose == 0) {
			if (chunk.IsSolidAt(lx, ly))
				return new(chunk.SolidMatAt(index), 1);
			ushort hostLiquid = chunk.HostAt(lx, ly);
			return hostLiquid == 0 ? new(0, -1) : new(hostLiquid, BodyPlatform.Type(rules.Defs[hostLiquid]));
		}
		int platform = BodyPlatform.Type(rules.Defs[loose]);
		if (rules.LiquidCell[loose] && rules.Sand[loose] && platform != 0 && cells.M.Kind[loose] != CellKind.Solid)
			platform = (chunk.Flags[index] & CellChunk.Stuck) != 0 || chunk.Fall[index] == 0 ? 1 : 0;
		return new(loose, platform);
	}
}
