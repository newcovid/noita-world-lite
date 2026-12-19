using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.World;

/// <summary>Site checks shared by natural upright/hanging/submerged props and their authoritative replay.</summary>
internal static class NaturalFloorProps
{
	internal const int MapMargin = 96;
	internal const int ActivationMargin = 48;
	internal const int LiveWorldMargin = 4;
	private const int DefaultDryMargin = 2;
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;
	private const int ReplayCost = 4;
	private static readonly Dictionary<int, Guid> Pending = new();

	internal static void Clear() => Pending.Clear();

	internal static void Queue(int index, Guid identity, ref int budget)
	{
		if (budget >= ReplayCost && Pending.TryAdd(index, identity))
			budget -= ReplayCost;
	}

	// The Body2 phase calls this after already-restored bodies have obtained their fixtures.
	internal static void ActivatePending(TWorld world)
	{
		if (Pending.Count == 0)
			return;
		var requests = Pending.ToArray();
		Pending.Clear();
		if (MatterSystem.World == null || PhysicsSystem.World == null || !NoitaRuntime.Available)
			return;
		var previous = world.UpdatedEntity;
		try {
			world.UpdatedEntity = null;
			foreach (var (index, identity) in requests) {
				if ((uint)index >= (uint)NoitaSpawns.Calls.Count)
					continue;
				var call = NoitaSpawns.Calls[index];
				if (call.Done || call.Identity != identity)
					continue;
				if (NoitaSpawns.IsWarmBarrel(call) || NaturalWaterBarrel.HandlesStash(call))
					NaturalWaterBarrel.TryActivate(world, index, call);
				else if (NoitaSpawns.IsSnowTank(call))
					NaturalSnowTanks.TryActivate(world, index, call);
				else if (NoitaSpawns.IsCaveCrate(call) || NoitaSpawns.IsExplosiveCrateRegistration(call))
					NaturalCaveCrates.TryActivate(world, index, call);
				else if (NoitaSpawns.IsCavePotion(call))
					NaturalCavePotionReplay.TryActivate(world, index, call);
				else if (NoitaSpawns.IsNaturalProp(call))
					NaturalWorldProps.TryActivate(world, index, call);
			}
		}
		finally {
			world.UpdatedEntity = previous;
		}
	}

	/// <summary>Only a real, owned body can consume a successful spawn and become a saved prop.</summary>
	internal static void Birth(TWorld world, int index, NoitaSpawns.Stored call, string file, Vector2 at, bool body1 = false)
	{
		if (!NoitaSpawnReplay.CanLoadWorldThing(file, at.X, at.Y))
			return;
		var entity = NoitaSpawnReplay.LoadWorldThing(file, at.X, at.Y, identity: call.Identity, markWorldBorn: false);
		if (entity == null)
			return;
		var root = entity.First<PhysicsBodyBehaviour>();
		if (root != null) {
			if (body1) TWorld.SafeCall(root, root.EnsureBody1Built);
			else TWorld.SafeCall(root, root.PrepareForScripts);
		}
		var rig = BodyRig.Of(entity);
		bool hasFixture = root?.OwnedBody?.GetFixtureList() != null ||
			rig is { Built: true, Root: { } rigRoot } && rigRoot.GetFixtureList() != null;
		if (!entity.Alive || !hasFixture) {
			world.Unload(entity);
			return;
		}
		NoitaPersistence.MarkWorldBorn(entity);
		TerrainProtection.MarkEnvironment(entity);
		NoitaSpawns.Calls[index] = call with { Done = true };
		NoitaSpawnReplay.Replayed++;
	}

	internal static bool CheckExisting(TWorld world, int index, NoitaSpawns.Stored call, string file)
	{
		var existing = world.Live.FirstOrDefault(e => e.Alive && e.PersistentId == call.Identity);
		if (existing == null)
			return false;
		var rig = BodyRig.Of(existing);
		bool hasFixture = existing.First<PhysicsBodyBehaviour>()?.OwnedBody?.GetFixtureList() != null ||
			rig is { Built: true, Root: { } rigRoot } && rigRoot.GetFixtureList() != null;
		if (existing.FilePath == file && NoitaPersistence.IsWorldBorn(existing) && hasFixture)
			NoitaSpawns.Calls[index] = call with { Done = true };
		return true;
	}

	internal static bool Near(int x, int y, int cx, int cy, int radius) =>
		Math.Abs(x - cx) < radius && Math.Abs(y - cy) < radius;

	internal static uint Rank(int seed, int x, int y) => NaturalPropCatalog.Hash(seed, 0, x, y);

	internal static bool FlatSolid(Tile tile) => tile.HasTile && !tile.IsActuated && !tile.IsHalfBlock &&
		tile.Slope == SlopeType.Solid && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];

	internal static bool IsProtectedTileOrWall(Tile tile) =>
		TerrainProtection.Circuit(tile) || Main.wallDungeon[tile.WallType] ||
		tile.WallType == WallID.LihzahrdBrickUnsafe ||
		tile.WallType != WallID.None && Main.wallHouse[tile.WallType] ||
		tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Shimmer ||
		tile.HasTile && (TileID.Sets.BasicChest[tile.TileType] ||
			tile.TileType is TileID.DemonAltar or TileID.LihzahrdAltar or TileID.PlanteraBulb or
				TileID.LihzahrdBrick or TileID.Heart or TileID.LifeFruit or TileID.Hive);

	internal static bool IsNaturalFloorSupport(Tile tile) => FlatSolid(tile) && !IsProtectedTileOrWall(tile) && tile.TileType switch {
		TileID.Dirt or TileID.Stone or TileID.ClayBlock or TileID.Silt or TileID.Slush or
		TileID.Grass or TileID.CorruptGrass or TileID.CrimsonGrass or TileID.HallowedGrass or
		TileID.JungleGrass or TileID.MushroomGrass or TileID.AshGrass or
		TileID.Mud or TileID.SnowBlock or TileID.IceBlock or TileID.CorruptIce or TileID.FleshIce or TileID.HallowedIce or
		TileID.Sandstone or TileID.HardenedSand or TileID.CorruptSandstone or TileID.CrimsonSandstone or TileID.HallowSandstone or
		TileID.CorruptHardenedSand or TileID.CrimsonHardenedSand or TileID.HallowHardenedSand or
		TileID.Ebonstone or TileID.Crimstone or TileID.Pearlstone or
		TileID.Granite or TileID.Marble or TileID.Ash or
		TileID.GrayBrick or TileID.SnowBrick or TileID.SandstoneBrick or TileID.Mudstone or TileID.ObsidianBrick or TileID.HellstoneBrick => true,
		_ => false,
	};

	internal static bool IsSnowSupport(Tile tile) => FlatSolid(tile) && !IsProtectedTileOrWall(tile) && tile.TileType is
		TileID.SnowBlock or TileID.IceBlock or TileID.CorruptIce or TileID.FleshIce or TileID.HallowedIce or TileID.Slush or TileID.SnowBrick;

	internal static bool IsDesertSupport(Tile tile) => FlatSolid(tile) && !IsProtectedTileOrWall(tile) && tile.LiquidAmount == 0 && tile.TileType is
		TileID.Sandstone or TileID.HardenedSand or TileID.CorruptSandstone or TileID.CrimsonSandstone or TileID.HallowSandstone or
		TileID.CorruptHardenedSand or TileID.CrimsonHardenedSand or TileID.HallowHardenedSand or TileID.SandstoneBrick;

	internal static bool IsNaturalCeilingSupport(Tile tile) => IsNaturalFloorSupport(tile) && tile.LiquidAmount == 0;

	internal static bool SupportedBy(Rectangle body, int floorY, Func<Tile, bool> predicate)
	{
		int left = body.Left / Tile, right = (body.Right - 1) / Tile;
		if (left < 1 || right >= Main.maxTilesX - 1 || floorY < 1 || floorY >= Main.maxTilesY - 1)
			return false;
		for (int x = left; x <= right; x++)
			if (!predicate(Main.tile[x, floorY]))
				return false;
		return true;
	}

	internal static bool DryNearby(Point point, int margin = DefaultDryMargin)
	{
		if (margin <= 0)
			return Main.tile[point.X, point.Y - 1].LiquidAmount == 0;
		for (int y = point.Y - margin; y <= point.Y + margin; y++)
			for (int x = point.X - margin; x <= point.X + margin; x++)
				if (WorldGen.InWorld(x, y) && Main.tile[x, y].LiquidAmount > 0)
					return false;
		return true;
	}

	internal static bool ClearOfStructures(Rectangle box, int reachOutsideBody)
	{
		// Include the caller's effect or structural clearance around the whole upright envelope.
		int reach = reachOutsideBody + Tile;
		Rectangle region = box;
		region.Inflate(reach, reach);
		int top = Math.Max(1, region.Top / Tile);
		int bottom = Math.Min(Main.maxTilesY - 2, (region.Bottom - 1) / Tile);
		int left = Math.Max(1, region.Left / Tile);
		int right = Math.Min(Main.maxTilesX - 2, (region.Right - 1) / Tile);
		for (int y = top; y <= bottom; y++) {
			for (int x = left; x <= right; x++) {
				if (IsProtectedTileOrWall(Main.tile[x, y]))
					return false;
			}
		}
		return true;
	}

	internal static bool FitsShelf(Point support, Rectangle upright) =>
		upright.Bottom <= support.Y * Tile && upright.Bottom >= support.Y * Tile - Scale && ClearTiles(upright);

	internal static bool ClearTiles(Rectangle box)
	{
		int top = box.Top / Tile, bottom = (box.Bottom - 1) / Tile;
		int left = box.Left / Tile, right = (box.Right - 1) / Tile;
		if (left < 1 || top < 1 || right >= Main.maxTilesX - 1 || bottom >= Main.maxTilesY - 1)
			return false;
		for (int y = top; y <= bottom; y++)
			for (int x = left; x <= right; x++)
				if (Main.tile[x, y].HasTile)
					return false;
		return true;
	}

	internal static bool DryClearTiles(int left, int top, int width, int height)
	{
		if (left < 1 || top < 1 || left + width >= Main.maxTilesX - 1 || top + height >= Main.maxTilesY - 1)
			return false;
		for (int y = top; y < top + height; y++)
			for (int x = left; x < left + width; x++) {
				Tile t = Main.tile[x, y];
				if (t.HasTile || t.LiquidAmount != 0 || IsProtectedTileOrWall(t))
					return false;
			}
		return true;
	}

	internal static bool WithinReplayRange(Point support)
	{
		foreach (Player player in Main.ActivePlayers) {
			if (!player.dead && !player.ghost &&
				Math.Abs((int)(player.Center.X / Tile) - support.X) <= NoitaSpawnReplay.RangeX &&
				Math.Abs((int)(player.Center.Y / Tile) - support.Y) <= NoitaSpawnReplay.RangeY)
				return true;
		}
		return false;
	}

	internal static bool Occupied(TWorld world, Guid identity, Rectangle body)
	{
		foreach (Player player in Main.ActivePlayers)
			if (!player.dead && !player.ghost && body.Intersects(player.Hitbox))
				return true;
		foreach (NPC npc in Main.ActiveNPCs)
			if (body.Intersects(npc.Hitbox))
				return true;

		int left = body.Left / Scale, top = body.Top / Scale;
		int right = (body.Right + Scale - 1) / Scale, bottom = (body.Bottom + Scale - 1) / Scale;
		if (PhysicsSystem.World.BoxesNear(left, top, right, bottom).Count != 0)
			return true;
		for (int y = top; y < bottom; y++)
			for (int x = left; x < right; x++)
				if (MatterSystem.World.Occupied(x, y))
					return true;

		foreach (var piece in NoitaPersistence.Pieces)
			if (BodyKeep.UnbuiltOverlaps(piece, body))
				return true;
		foreach (var call in NoitaSpawns.Calls) {
			if (!call.Done && NoitaSpawns.IsStash(call) &&
				(call.Identity == identity || BodyKeep.UnbuiltOverlaps(call.Body, call.X + call.Dx, call.Y + call.Dy, body)))
				return true;
		}
		foreach (var entity in world.Live)
			if (entity.Alive && entity.First<PhysicsBodyBehaviour>() is { OwnedBody: null } &&
				BodyKeep.UnbuiltOverlaps(entity, body))
				return true;
		return false;
	}
}
