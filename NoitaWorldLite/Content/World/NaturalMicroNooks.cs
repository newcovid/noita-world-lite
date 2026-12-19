using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>
/// Builds subtle, biome-themed ruined stone/brick nooks inside existing natural cave cavities during PostWorldGen
/// and populates each nook with a small Noita prop cluster (never altering vanilla structures, chests, wires, or progression).
/// </summary>
internal static class NaturalMicroNooks
{
	private const int Tile = WorldScale.TileWorldPixels;
	private const int NookHalfWidth = 6; // 13 tiles wide shelf/nook ([cx-6..cx+6])
	private const int NookHeight = 7;    // 7 tiles clear headroom above shelf
	private const int SafetyPad = 10;    // generous radius around nook checked for zero protected structures
	private const int MinNookSpacing = 140;
	private const int NookSalt = 0x5A7700C1;

	internal readonly record struct NookResult(int NooksBuilt, int PropsRegistered);

	private readonly record struct Candidate(int X, int Y, NaturalBiome Biome, NaturalDepthBand Depth, uint Rank);

	private readonly record struct BiomePalette(ushort BrickTile, ushort RuinedWall);

	internal static NookResult Generate(WorldFileData world, float density, List<(int X, int Y)> occupied)
	{
		int targetNooks = NaturalPropCatalog.ScaledNookCount(Main.maxTilesX, Main.maxTilesY, density);
		if (targetNooks <= 0 || world == null || world.UniqueId == Guid.Empty)
			return new(0, 0);

		int surface = Math.Max(MapMargin + 16, (int)Math.Ceiling(Main.worldSurface) + 12);
		int cavern = Math.Max(surface + 16, (int)Math.Ceiling(Main.rockLayer));
		int underworld = Math.Min(Main.UnderworldLayer, Main.maxTilesY - MapMargin - 16);
		int deepLimit = Math.Min(Main.maxTilesY - 80, Main.UnderworldLayer + 90);
		if (surface >= underworld)
			return new(0, 0);

		var candidates = new List<Candidate>();
		int minX = MapMargin + 20, maxX = Main.maxTilesX - MapMargin - 20;

		// Strided scan looking for genuine existing natural cave floors with open air above them.
		for (int y = surface; y < deepLimit; y += 3) {
			for (int x = minX; x < maxX; x += 4) {
				if (Near(x, y, Main.spawnTileX, Main.spawnTileY, 72))
					continue;
				Tile floor = Main.tile[x, y];
				if (!IsNaturalFloorSupport(floor) || Main.tile[x, y - 1].HasTile || Main.tile[x, y - 1].LiquidAmount != 0)
					continue;
				// Require an actual pre-existing cave cavity (at least 5x4 open dry air) so we only enhance real caves.
				if (!IsNaturalCaveCavity(x, y))
					continue;
				NaturalBiome biome = ClassifyLocalBiome(x, y, underworld);
				if (biome is NaturalBiome.None or NaturalBiome.Ocean)
					continue;
				NaturalDepthBand depth = ClassifyDepth(y, surface, cavern, underworld);
				uint rank = NaturalPropCatalog.Hash(world.Seed, NookSalt, x, y);
				candidates.Add(new(x, y, biome, depth, rank));
			}
		}

		if (candidates.Count == 0)
			return new(0, 0);

		int spacing = Math.Max(90, (int)Math.Round(MinNookSpacing / MathF.Sqrt(Math.Max(1f, density))));
		var selected = NaturalPropCatalog.SelectBalanced(
			candidates,
			c => c.X,
			c => c.Y,
			c => c.Rank,
			c => IsSafeNookSite(c.X, c.Y),
			targetNooks,
			spacing,
			Main.maxTilesX,
			Main.maxTilesY,
			occupied,
			globalMinDistanceTiles: 24);

		int built = 0, props = 0;
		foreach (var nook in selected) {
			if (!IsSafeNookSite(nook.X, nook.Y))
				continue;
			int placed = BuildAndPopulate(world, nook, occupied);
			if (placed > 0) {
				built++;
				props += placed;
			}
		}
		return new(built, props);
	}

	private static bool IsNaturalCaveCavity(int cx, int floorY)
	{
		// Verify existing dry open air pocket above floor and solid rock beneath/around.
		int airCount = 0;
		for (int dy = 1; dy <= 5; dy++)
			for (int dx = -3; dx <= 3; dx++) {
				Tile t = Main.tile[cx + dx, floorY - dy];
				if (t.LiquidAmount != 0 || IsProtectedTileOrWall(t))
					return false;
				if (!t.HasTile)
					airCount++;
			}
		if (airCount < 22)
			return false;
		// Verify solid natural support beneath at least 3 of the center-floor tiles so shelf sits naturally on cave ground.
		int groundCount = 0;
		for (int dx = -3; dx <= 3; dx++) {
			Tile beneath = Main.tile[cx + dx, floorY];
			Tile deeper = Main.tile[cx + dx, floorY + 1];
			if (beneath.HasTile && !beneath.IsActuated || deeper.HasTile && !deeper.IsActuated)
				groundCount++;
		}
		return groundCount >= 5;
	}

	private static bool IsSafeNookSite(int cx, int floorY)
	{
		int x0 = cx - NookHalfWidth - SafetyPad, x1 = cx + NookHalfWidth + SafetyPad;
		int y0 = floorY - NookHeight - SafetyPad, y1 = floorY + SafetyPad;
		if (!WorldGen.InWorld(x0, y0, 4) || !WorldGen.InWorld(x1, y1, 4))
			return false;

		for (int y = y0; y <= y1; y++) {
			for (int x = x0; x <= x1; x++) {
				Tile t = Main.tile[x, y];
				if (IsProtectedTileOrWall(t))
					return false;
				// Avoid touching any frame-important furniture/decorations (pots, hearts, statues, campfires, chests, etc.) inside the edit zone.
				if (x >= cx - NookHalfWidth - 2 && x <= cx + NookHalfWidth + 2 &&
					y >= floorY - NookHeight - 2 && y <= floorY + 3) {
					if (t.LiquidAmount != 0)
						return false;
					if (t.HasTile && Main.tileFrameImportant[t.TileType])
						return false;
				}
			}
		}
		return true;
	}

	private static int BuildAndPopulate(WorldFileData world, Candidate nook, List<(int X, int Y)> occupied)
	{
		int cx = nook.X, floorY = nook.Y;
		int roofY = floorY - NookHeight;
		var palette = PaletteFor(nook.Biome);

		// 1. Gently clear headroom inside the nook cavity (11 tiles wide x 6 tiles tall above the shelf).
		for (int y = roofY + 1; y < floorY; y++) {
			for (int x = cx - 5; x <= cx + 5; x++) {
				Tile t = Main.tile[x, y];
				if (t.HasTile && !Main.tileFrameImportant[t.TileType] && !IsProtectedTileOrWall(t)) {
					t.HasTile = false;
					t.Slope = SlopeType.Solid;
					t.IsHalfBlock = false;
				}
			}
		}

		// 2. Build a weathered 13-tile biome brick shelf at floorY with natural support feet underneath.
		for (int x = cx - NookHalfWidth; x <= cx + NookHalfWidth; x++) {
			PlaceSolidBrick(x, floorY, palette.BrickTile);
			// Fill 1-2 tiles underneath edges/gaps so the brick shelf sits firmly on cave rock.
			for (int dy = 1; dy <= 2; dy++) {
				Tile below = Main.tile[x, floorY + dy];
				if (!below.HasTile && below.LiquidAmount == 0 && !IsProtectedTileOrWall(below))
					PlaceSolidBrick(x, floorY + dy, palette.BrickTile);
			}
		}

		// 3. Add a subtle weathered natural (non-housing) backwall accent behind the center of the shelf.
		if (palette.RuinedWall != WallID.None && !Main.wallHouse[palette.RuinedWall]) {
			for (int y = floorY - 4; y <= floorY - 1; y++) {
				for (int x = cx - 4; x <= cx + 4; x++) {
					// Weathered irregular top corners for a ruined feel.
					if (y == floorY - 4 && Math.Abs(x - cx) >= 3 &&
						(NaturalPropCatalog.Hash(world.Seed, NookSalt ^ 0x11, x, y) & 1) == 0)
						continue;
					Tile t = Main.tile[x, y];
					if (t.WallType == WallID.None)
						t.WallType = palette.RuinedWall;
				}
			}
		}

		// 4. Add a small 3-tile ceiling lintel at roofY so a hanging lantern always has solid rock above it.
		bool hasLintel = true;
		for (int x = cx - 1; x <= cx + 1; x++) {
			Tile ceiling = Main.tile[x, roofY];
			if (ceiling.LiquidAmount != 0 || IsProtectedTileOrWall(ceiling)) {
				hasLintel = false;
				break;
			}
		}
		if (hasLintel) {
			for (int x = cx - 1; x <= cx + 1; x++) {
				Tile ceiling = Main.tile[x, roofY];
				if (!ceiling.HasTile || !IsNaturalCeilingSupport(ceiling))
					PlaceSolidBrick(x, roofY, palette.BrickTile);
			}
		}

		// Reframe modified tiles cleanly with Terraria borders.
		for (int y = roofY - 1; y <= floorY + 3; y++)
			for (int x = cx - NookHalfWidth - 1; x <= cx + NookHalfWidth + 1; x++)
				if (WorldGen.InWorld(x, y, 2))
					WorldGen.SquareTileFrame(x, y, resetFrame: true);

		// 5. Populate with a thematic 3-4 prop Noita cluster (widely spaced along the 13-tile shelf so bodies never collide).
		int placed = 0;
		uint variant = NaturalPropCatalog.Hash(world.Seed, NookSalt ^ 0x29, cx, floorY);

		// Ceiling light at (cx, roofY)
		if (hasLintel) {
			bool hung = (nook.Biome & (NaturalBiome.Underworld | NaturalBiome.Evil)) != 0
				? NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("lantern_hanging"), new Point(cx, roofY))
				: (variant & 1) == 0
					? NaturalCaveLamps.RegisterAt(world.UniqueId, new Point(cx, roofY))
					: NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("lantern_hanging"), new Point(cx, roofY));
			if (hung) {
				occupied.Add((cx, roofY));
				placed++;
			}
		}

		// Three non-overlapping floor slots along the 13-tile shelf: left (cx - 4), center (cx), right (cx + 4)
		Point leftSlot = new(cx - 4, floorY);
		Point centerSlot = new(cx, floorY);
		Point rightSlot = new(cx + 4, floorY);

		switch (nook.Biome) {
			case NaturalBiome.Snow:
				if (NaturalSnowTanks.RegisterAt(world.UniqueId, leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
				if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("box_small"), rightSlot)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				break;

			case NaturalBiome.Desert:
				if (WarmBarrelSites.RegisterAt(world.UniqueId, leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
				if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey((variant & 2) == 0 ? "sandbag" : "torch_stand"), rightSlot)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				break;

			case NaturalBiome.Jungle:
			case NaturalBiome.Mushroom:
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("barrel_radioactive"), leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
				if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("box_small"), rightSlot)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				break;

			case NaturalBiome.Corruption:
			case NaturalBiome.Crimson:
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey((variant & 2) == 0 ? "barrel_radioactive" : "barrel_oil"), leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
				if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
				if (NaturalCaveCrates.RegisterAt(world.UniqueId, rightSlot, explosive: true)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				break;

			case NaturalBiome.Underworld:
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey((variant & 2) == 0 ? "barrel_oil" : "trap_ignite"), leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
				if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
				if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("torch_stand"), rightSlot)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				break;

			default: // ForestCaves, Caverns, Hallow
				bool alchemyStyle = (variant % 3) == 0;
				if (alchemyStyle) {
					if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("torch_stand"), leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
					if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
					if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("box_small"), rightSlot)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				}
				else {
					if (NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey("barrel_oil"), leftSlot)) { occupied.Add((leftSlot.X, leftSlot.Y)); placed++; }
					if (NaturalCavePotions.RegisterAt(world, centerSlot, nook.Biome, nook.Depth)) { occupied.Add((centerSlot.X, centerSlot.Y)); placed++; }
					if (NaturalCaveCrates.RegisterAt(world.UniqueId, rightSlot, explosive: (variant & 4) != 0)) { occupied.Add((rightSlot.X, rightSlot.Y)); placed++; }
				}
				break;
		}

		// Record nook center too so scattered props stay out of the immediate nook interior.
		occupied.Add((cx, floorY));
		return placed;
	}

	private static void PlaceSolidBrick(int x, int y, ushort tileType)
	{
		Tile t = Main.tile[x, y];
		t.HasTile = true;
		t.TileType = tileType;
		t.Slope = SlopeType.Solid;
		t.IsHalfBlock = false;
		t.IsActuated = false;
	}

	private static BiomePalette PaletteFor(NaturalBiome biome) => biome switch {
		NaturalBiome.Snow => new(TileID.SnowBrick, WallID.SnowWallUnsafe),
		NaturalBiome.Desert => new(TileID.SandstoneBrick, WallID.Sandstone),
		NaturalBiome.Jungle => new(TileID.Mudstone, WallID.JungleUnsafe),
		NaturalBiome.Mushroom => new(TileID.Mudstone, WallID.MushroomUnsafe),
		NaturalBiome.Corruption => new(TileID.GrayBrick, WallID.CorruptionUnsafe1),
		NaturalBiome.Crimson => new(TileID.GrayBrick, WallID.CrimsonUnsafe1),
		NaturalBiome.Underworld => new(TileID.ObsidianBrick, WallID.ObsidianBackUnsafe),
		_ => new(TileID.GrayBrick, WallID.CaveUnsafe),
	};

	internal static NaturalBiome ClassifyLocalBiome(int x, int y, int underworldY)
	{
		if (y >= underworldY)
			return NaturalBiome.Underworld;
		if (WorldGen.oceanDepths(x, y))
			return NaturalBiome.Ocean;

		int snow = 0, desert = 0, jungle = 0, mushroom = 0, corrupt = 0, crimson = 0, hallow = 0;
		for (int dy = -6; dy <= 6; dy += 3) {
			for (int dx = -6; dx <= 6; dx += 3) {
				int sx = x + dx, sy = y + dy;
				if (!WorldGen.InWorld(sx, sy)) continue;
				Tile t = Main.tile[sx, sy];
				if (!t.HasTile) continue;
				ushort id = t.TileType;
				if (TileID.Sets.SnowBiome[id] > 0) snow++;
				if (TileID.Sets.SandBiome[id] > 0 || id is TileID.Sandstone or TileID.HardenedSand) desert++;
				if (TileID.Sets.JungleBiome[id] > 0 || id == TileID.JungleGrass) jungle++;
				if (TileID.Sets.MushroomBiome[id] > 0 || id == TileID.MushroomGrass) mushroom++;
				if (TileID.Sets.Corrupt[id]) corrupt++;
				if (TileID.Sets.Crimson[id]) crimson++;
				if (TileID.Sets.Hallow[id]) hallow++;
			}
		}

		if (mushroom >= 3) return NaturalBiome.Mushroom;
		if (jungle >= 4) return NaturalBiome.Jungle;
		if (snow >= 4) return NaturalBiome.Snow;
		if (desert >= 4) return NaturalBiome.Desert;
		if (corrupt >= 4) return NaturalBiome.Corruption;
		if (crimson >= 4) return NaturalBiome.Crimson;
		if (hallow >= 4) return NaturalBiome.Hallow;
		return y >= Main.rockLayer ? NaturalBiome.Caverns : NaturalBiome.ForestCaves;
	}

	internal static NaturalDepthBand ClassifyDepth(int y, int surface, int cavern, int underworld)
	{
		if (y >= underworld) return NaturalDepthBand.Underworld;
		if (y < surface) return NaturalDepthBand.SurfaceCaves;
		if (y < cavern) return NaturalDepthBand.Underground;
		int deepLine = cavern + (underworld - cavern) / 2;
		return y >= deepLine ? NaturalDepthBand.DeepCavern : NaturalDepthBand.Cavern;
	}
}
