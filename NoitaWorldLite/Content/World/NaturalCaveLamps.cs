using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>Activates and validates ceiling-mounted mine lanterns in ordinary caves.</summary>
public sealed class NaturalCaveLamps : ModSystem
{
	internal const string File = "data/entities/props/physics/lantern_small.xml";

	internal static bool RegisterAt(Guid worldId, Point roofTile, bool checkStructures = true)
	{
		if (worldId == Guid.Empty || !RoofAndRoom(roofTile.X, roofTile.Y))
			return false;
		if (checkStructures && !ClearOfStructures(new Rectangle((roofTile.X - 1) * WorldScale.TileWorldPixels,
			(roofTile.Y + 1) * WorldScale.TileWorldPixels, 3 * WorldScale.TileWorldPixels, 3 * WorldScale.TileWorldPixels),
			3 * WorldScale.TileWorldPixels))
			return false;
		int x = roofTile.X * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile / 2;
		int y = (roofTile.Y + 1) * WorldScale.NoitaPixelsPerTile;
		Guid id = SpawnIdentity.Derive(worldId, File, x, y);
		NoitaSpawns.AddCaveLamp(File, x, y, id);
		return true;
	}

	internal static bool RoofAndRoom(int x, int y)
	{
		if (!WorldGen.InWorld(x, y, 8)) return false;
		Tile roof = Main.tile[x, y];
		if (!IsNaturalCeilingSupport(roof)) return false;
		for (int dy = -1; dy <= 4; dy++) {
			for (int dx = -2; dx <= 2; dx++) {
				Tile tile = Main.tile[x + dx, y + dy];
				if (IsProtectedTileOrWall(tile)) return false;
				if (dy is >= 1 and <= 3 && Math.Abs(dx) <= 1 && (tile.HasTile || tile.LiquidAmount != 0))
					return false;
			}
		}
		return true;
	}

	internal static bool Ready => TWorld.Instance != null && PhysicsSystem.World != null && MatterSystem.World != null;

	internal static NoitaEntity Activate(in NoitaSpawns.Stored call)
	{
		int tx = call.X >> WorldScale.TileBits, ty = (call.Y >> WorldScale.TileBits) - 1;
		if (!WorldGen.InWorld(tx, ty, 8) || !RoofAndRoom(tx, ty) ||
			TileSolids.SolidMask(tx, ty, out _) != WorldScale.FullTileMask)
			return null;
		int left = (tx - 1) * WorldScale.NoitaPixelsPerTile, right = (tx + 2) * WorldScale.NoitaPixelsPerTile;
		int top = call.Y, bottom = top + 3 * WorldScale.NoitaPixelsPerTile;
		if (PhysicsSystem.World.BoxesNear(left, top, right, bottom).Count != 0) return null;
		for (int y0 = top; y0 < bottom; y0++)
			for (int x0 = left; x0 < right; x0++) {
				MatterSystem.World.MaterialAt(x0, y0, out bool occupied);
				if (occupied) return null;
			}
		// Actual WAK Body2 init and Joint2 offsets, using the roof underside as the integer saved point.
		// This puts the joint half a Noita pixel below the stone, along its original upward ray.
		float x = call.X - 1.25f, y = call.Y + 1f;
		if (!BodyRig.GroundAlong(new Vector2(call.X, call.Y + .5f), new Vector2(0f, -10f))) return null;
		var entity = NoitaSpawnReplay.LoadWorldThing(File, x, y, identity: call.Identity);
		if (entity != null) TerrainProtection.MarkEnvironment(entity);
		return entity;
	}
}
