using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>
/// Unified PostWorldGen orchestrator for natural Noita micro-nooks, scattered biome props,
/// companion mini-clusters, and natural flasks across ordinary and special-seed Terraria worlds.
/// </summary>
public sealed class NaturalWorldGenerator : ModSystem
{
	private const int SectorCols = 8;
	private const int SectorRows = 4;
	private const int SectorCandidateCap = 24;
	private const int CompanionSalt = 0x7C15A92D;

	private readonly record struct SiteCandidate(Point Anchor, NaturalBiome Biome, NaturalDepthBand Depth, uint Rank);

	private sealed class SectorPool
	{
		private readonly PriorityQueue<SiteCandidate, (uint Rank, int Y, int X)>[] _sectors =
			new PriorityQueue<SiteCandidate, (uint Rank, int Y, int X)>[SectorCols * SectorRows];

		/// <summary>Lossless O(1) pre-filter: rejects points whose rank cannot beat the current top-K in their sector.</summary>
		internal bool CanEnter(int x, int y, uint rank, int maxTilesX, int maxTilesY)
		{
			int s = NaturalPropCatalog.SectorOf(x, y, maxTilesX, maxTilesY, SectorCols, SectorRows);
			var queue = _sectors[s];
			if (queue == null || queue.Count < SectorCandidateCap)
				return true;
			var lowest = queue.Peek();
			return rank > lowest.Rank || rank == lowest.Rank && (y < lowest.Anchor.Y || y == lowest.Anchor.Y && x < lowest.Anchor.X);
		}

		internal void Offer(SiteCandidate item, int maxTilesX, int maxTilesY)
		{
			int s = NaturalPropCatalog.SectorOf(item.Anchor.X, item.Anchor.Y, maxTilesX, maxTilesY, SectorCols, SectorRows);
			var queue = _sectors[s] ??= new PriorityQueue<SiteCandidate, (uint Rank, int Y, int X)>();
			// Min-heap retains the top SectorCandidateCap highest-rank candidates per sector.
			var priority = (item.Rank, -item.Anchor.Y, -item.Anchor.X);
			if (queue.Count < SectorCandidateCap) {
				queue.Enqueue(item, priority);
				return;
			}
			queue.EnqueueDequeue(item, priority);
		}

		internal IEnumerable<SiteCandidate> All()
		{
			foreach (var queue in _sectors) {
				if (queue == null) continue;
				foreach (var entry in queue.UnorderedItems)
					yield return entry.Element;
			}
		}
	}

	public override void PostWorldGen()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !NoitaRuntime.Available)
			return;
		float density = NoitaWorldConfig.NaturalPropDensity;
		if (density <= 0f)
			return;
		if (Main.ActiveWorldFileData is not { } world || world.UniqueId == Guid.Empty)
			return;
		if (AlreadyPopulated())
			return;

		var occupied = new List<(int X, int Y)>();

		// Phase 1: Subtle biome-themed natural cave micro-nooks with clustered props.
		var nooks = NaturalMicroNooks.Generate(world, density, occupied);

		// Phase 2: Single-pass map scan for scattered biome props, traps, hanging lights, water mines, crystals, and flasks.
		int scattered = GenerateScattered(world, density, occupied);

		Mod.Logger.Info(
			$"Natural Noita worldgen complete (density {density:0.00}x, {Main.maxTilesX}x{Main.maxTilesY}): " +
			$"{nooks.NooksBuilt} micro-nooks ({nooks.PropsRegistered} nook props), {scattered} scattered/clustered props.");
	}

	private static bool AlreadyPopulated() => NoitaSpawns.Calls.Any(call =>
		NoitaSpawns.IsSnowTank(call) || NoitaSpawns.IsCaveCrate(call) || NoitaSpawns.IsExplosiveCrateRegistration(call) ||
		NoitaSpawns.IsCaveLamp(call) || NoitaSpawns.IsCavePotion(call) || NoitaSpawns.IsWarmBarrel(call) ||
		NoitaSpawns.IsElectricBoxRegistration(call) || NoitaSpawns.IsNaturalProp(call));

	private static int GenerateScattered(WorldFileData world, float density, List<(int X, int Y)> occupied)
	{
		int surface = Math.Max(MapMargin, (int)Math.Ceiling(Main.worldSurface) + 1);
		int surfaceCavesTop = Math.Max(MapMargin, surface - 50);
		int oceanTop = Math.Max(MapMargin, (int)(Main.worldSurface * 0.55));
		int scanTop = Math.Min(surfaceCavesTop, oceanTop);
		int cavern = Math.Max(surface + 8, (int)Math.Ceiling(Main.rockLayer));
		int underworld = Math.Min(Main.UnderworldLayer, Main.maxTilesY - MapMargin);
		int scanBottom = Math.Min(Main.maxTilesY - 56, Main.UnderworldLayer + 110);
		int minX = MapMargin, maxX = Main.maxTilesX - MapMargin;
		if (scanTop >= scanBottom || minX >= maxX)
			return 0;

		var specs = NaturalPropCatalog.All;
		var pools = new SectorPool[specs.Count];
		var targets = new int[specs.Count];
		for (int i = 0; i < specs.Count; i++) {
			targets[i] = NaturalPropCatalog.ScaledTarget(specs[i].BaseMediumTarget, Main.maxTilesX, Main.maxTilesY, density);
			if (targets[i] > 0)
				pools[i] = new SectorPool();
		}

		Rectangle? desertHive = NaturalWaterBarrelGeneration.CurrentDesertHive;

		// Pre-classify biomes on a coarse 16x16 grid once for O(1) lookup during the tile scan.
		int gridW = (Main.maxTilesX + 15) >> 4, gridH = (Main.maxTilesY + 15) >> 4;
		var biomeCache = new NaturalBiome[gridW * gridH];
		for (int gy = scanTop >> 4; gy <= scanBottom >> 4; gy++) {
			int cy = Math.Clamp((gy << 4) + 8, 8, Main.maxTilesY - 9);
			for (int gx = minX >> 4; gx <= maxX >> 4; gx++) {
				int cx = Math.Clamp((gx << 4) + 8, 8, Main.maxTilesX - 9);
				biomeCache[gy * gridW + gx] = ClassifyPointBiome(cx, cy, underworld, desertHive);
			}
		}
		NaturalBiome BiomeAt(int x, int y) => biomeCache[(y >> 4) * gridW + (x >> 4)];

		// Single fast pass over tile transitions + strided open-cavity/water checks.
		for (int y = scanTop; y < scanBottom; y++) {
			NaturalDepthBand depth = NaturalMicroNooks.ClassifyDepth(y, surface, cavern, underworld);
			bool stridedRow = (y & 3) == 0;
			bool inFloorRange = y >= surfaceCavesTop;
			for (int x = minX; x < maxX; x++) {
				Tile t = Main.tile[x, y];

				// 1. Floor surface transitions (solid tile with empty air or cuttable ambient plant directly above).
				// Above worldSurface, require a natural background wall so props only spawn inside surface caves, not open sky/hills.
				if (inFloorRange && t.HasTile && IsNaturalFloorSupport(t)) {
					Tile above = Main.tile[x, y - 1];
					bool openAbove = above.LiquidAmount == 0 && (!above.HasTile ||
						(!Main.tileSolid[above.TileType] && !Main.tileSolidTop[above.TileType] && Main.tileCut[above.TileType] && !IsProtectedTileOrWall(above)));
					if (openAbove && (y >= surface || above.WallType != WallID.None)) {
						NaturalBiome biome = RefineBiomeFromTile(BiomeAt(x, y), t.TileType, y, underworld);
						OfferFloorCandidates(world.Seed, x, y, biome, depth, specs, pools, t, above.HasTile);
					}
				}

				// 2. Ceiling transitions (solid tile with empty dry air directly below).
				if (inFloorRange && t.HasTile && !Main.tile[x, y + 1].HasTile && Main.tile[x, y + 1].LiquidAmount == 0 &&
					(y >= surface || Main.tile[x, y + 1].WallType != WallID.None) && IsNaturalCeilingSupport(t)) {
					NaturalBiome biome = RefineBiomeFromTile(BiomeAt(x, y), t.TileType, y, underworld);
					OfferCeilingCandidates(world.Seed, x, y, biome, depth, specs, pools);
				}

				// 3. Strided open-air / submerged-water checks for seamines, suspended chain tanks, and hovering crystals.
				if (stridedRow && (x & 3) == 0 && !t.HasTile) {
					if (t.LiquidAmount >= 160 && t.LiquidType == LiquidID.Water) {
						NaturalBiome biome = WorldGen.oceanDepths(x, y) ? NaturalBiome.Ocean : BiomeAt(x, y);
						OfferWaterCandidates(world.Seed, x, y, biome, depth, specs, pools);
					}
					else if (inFloorRange && t.LiquidAmount == 0 && (depth & (NaturalDepthBand.Cavern | NaturalDepthBand.DeepCavern | NaturalDepthBand.Underworld)) != 0) {
						NaturalBiome biome = BiomeAt(x, y);
						OfferMidAirCandidates(world.Seed, x, y, biome, depth, specs, pools);
					}
				}
			}
		}

		// Select balanced sites per species and register into NoitaSpawns.
		int totalRegistered = 0;
		var primaryFloorAnchors = new List<(Point Anchor, NaturalBiome Biome, NaturalDepthBand Depth, NaturalPropSpec Spec)>();

		for (int i = 0; i < specs.Count; i++) {
			var pool = pools[i];
			if (pool == null || targets[i] <= 0)
				continue;
			var spec = specs[i];
			int spacing = NaturalPropCatalog.EffectiveSpacing(spec.MinSpacingTiles, density);

			var chosen = NaturalPropCatalog.SelectBalanced(
				pool.All(),
				c => c.Anchor.X,
				c => c.Anchor.Y,
				c => c.Rank,
				c => TryRegisterSite(world, spec, c),
				targets[i],
				spacing,
				Main.maxTilesX,
				Main.maxTilesY,
				occupied,
				globalMinDistanceTiles: 5,
				cols: SectorCols,
				rows: SectorRows);

			foreach (var site in chosen) {
				occupied.Add((site.Anchor.X, site.Anchor.Y));
				totalRegistered++;
				if (spec.Anchor is NaturalAnchorMode.FloorCaveCrate or NaturalAnchorMode.FloorBody2 or
					NaturalAnchorMode.FloorBody1 or NaturalAnchorMode.FloorSnowTank or NaturalAnchorMode.FloorWaterBarrel)
					primaryFloorAnchors.Add((site.Anchor, site.Biome, site.Depth, spec));
			}
		}

		// Phase 2b: Optional small companion props next to ~18% of scattered floor anchors for organic Noita feel.
		int companionBudget = NaturalPropCatalog.ScaledTarget(22, Main.maxTilesX, Main.maxTilesY, density);
		int companionsPlaced = 0;
		foreach (var (anchor, biome, depth, primarySpec) in primaryFloorAnchors) {
			if (companionsPlaced >= companionBudget)
				break;
			uint roll = NaturalPropCatalog.Hash(world.Seed, CompanionSalt, anchor.X, anchor.Y);
			if ((roll % 100u) >= 18u)
				continue;
			if (TryPlaceCompanion(world, anchor, biome, depth, primarySpec, roll, occupied)) {
				companionsPlaced++;
				totalRegistered++;
			}
		}

		return totalRegistered;
	}

	private static void OfferFloorCandidates(
		int seed, int x, int y, NaturalBiome biome, NaturalDepthBand depth,
		IReadOnlyList<NaturalPropSpec> specs, SectorPool[] pools, Tile floorTile, bool hasCuttablePlantAbove)
	{
		bool isSnowTile = IsSnowSupport(floorTile);
		bool isDesertTile = IsDesertSupport(floorTile);

		for (int i = 0; i < specs.Count; i++) {
			var pool = pools[i];
			if (pool == null) continue;
			var spec = specs[i];
			if (hasCuttablePlantAbove && spec.Anchor != NaturalAnchorMode.FloorFungusRig)
				continue;
			if (spec.Anchor is NaturalAnchorMode.CeilingJoint2 or NaturalAnchorMode.CeilingJoint1 or
				NaturalAnchorMode.CeilingChainTorch or NaturalAnchorMode.SubmergedWater or
				NaturalAnchorMode.SuspendedChainTank or NaturalAnchorMode.HoveringCrystal)
				continue;
			if ((spec.Biomes & biome) == 0 || (spec.Depths & depth) == 0)
				continue;
			if (Near(x, y, Main.spawnTileX, Main.spawnTileY, spec.SpawnAvoidTiles))
				continue;
			uint rank = NaturalPropCatalog.Hash(seed, spec.Salt, x, y);
			if (!pool.CanEnter(x, y, rank, Main.maxTilesX, Main.maxTilesY))
				continue;

			switch (spec.Anchor) {
				case NaturalAnchorMode.FloorSnowTank:
					if (!isSnowTile) continue;
					if (!NaturalSnowTanks.FitsAt(new Point(x, y), out _)) continue;
					break;
				case NaturalAnchorMode.FloorWaterBarrel:
					if (!isDesertTile) continue;
					if (!WarmBarrelSites.FitsAt(new Point(x, y), out _)) continue;
					break;
				case NaturalAnchorMode.FloorElectricBox:
					if (ElectricBoxSites.DescribeLive(new Point(x, y)) is not { } eb || !ElectricBoxSites.FitsLive(eb))
						continue;
					break;
				case NaturalAnchorMode.FloorCaveCrate:
					if (!NaturalCaveCrates.FitsAt(new Point(x, y), explosive: false, out _, out _)) continue;
					break;
				case NaturalAnchorMode.FloorExplosiveCrate:
					if (!NaturalCaveCrates.FitsAt(new Point(x, y), explosive: true, out _, out _)) continue;
					break;
				case NaturalAnchorMode.FloorPotion:
					if (!NaturalCavePotions.FitsAt(new Point(x, y), out _)) continue;
					break;
				case NaturalAnchorMode.FloorBody2:
				case NaturalAnchorMode.FloorBody1:
				case NaturalAnchorMode.FloorFungusRig:
					if (!NaturalWorldProps.FitsAt(spec, new Point(x, y), out _, out _)) continue;
					break;
				default:
					continue;
			}

			pool.Offer(new SiteCandidate(new Point(x, y), biome, depth, rank), Main.maxTilesX, Main.maxTilesY);
		}
	}

	private static void OfferCeilingCandidates(
		int seed, int x, int y, NaturalBiome biome, NaturalDepthBand depth,
		IReadOnlyList<NaturalPropSpec> specs, SectorPool[] pools)
	{
		for (int i = 0; i < specs.Count; i++) {
			var pool = pools[i];
			if (pool == null) continue;
			var spec = specs[i];
			if (spec.Anchor is not (NaturalAnchorMode.CeilingJoint2 or NaturalAnchorMode.CeilingJoint1 or NaturalAnchorMode.CeilingChainTorch))
				continue;
			if ((spec.Biomes & biome) == 0 || (spec.Depths & depth) == 0)
				continue;
			if (Near(x, y, Main.spawnTileX, Main.spawnTileY, spec.SpawnAvoidTiles))
				continue;
			uint rank = NaturalPropCatalog.Hash(seed, spec.Salt, x, y);
			if (!pool.CanEnter(x, y, rank, Main.maxTilesX, Main.maxTilesY))
				continue;

			switch (spec.Anchor) {
				case NaturalAnchorMode.CeilingJoint2:
					if (!NaturalCaveLamps.RoofAndRoom(x, y)) continue;
					break;
				case NaturalAnchorMode.CeilingJoint1:
				case NaturalAnchorMode.CeilingChainTorch:
					if (!NaturalWorldProps.FitsAt(spec, new Point(x, y), out _, out _)) continue;
					break;
				default:
					continue;
			}

			pool.Offer(new SiteCandidate(new Point(x, y), biome, depth, rank), Main.maxTilesX, Main.maxTilesY);
		}
	}

	private static void OfferWaterCandidates(
		int seed, int x, int y, NaturalBiome biome, NaturalDepthBand depth,
		IReadOnlyList<NaturalPropSpec> specs, SectorPool[] pools)
	{
		for (int i = 0; i < specs.Count; i++) {
			var pool = pools[i];
			if (pool == null) continue;
			var spec = specs[i];
			if (spec.Anchor != NaturalAnchorMode.SubmergedWater) continue;
			if ((spec.Biomes & biome) == 0 || (spec.Depths & depth) == 0) continue;
			if (Near(x, y, Main.spawnTileX, Main.spawnTileY, spec.SpawnAvoidTiles)) continue;
			uint rank = NaturalPropCatalog.Hash(seed, spec.Salt, x, y);
			if (!pool.CanEnter(x, y, rank, Main.maxTilesX, Main.maxTilesY)) continue;
			if (!NaturalWorldProps.FitsAt(spec, new Point(x, y), out _, out _)) continue;

			pool.Offer(new SiteCandidate(new Point(x, y), biome, depth, rank), Main.maxTilesX, Main.maxTilesY);
		}
	}

	private static void OfferMidAirCandidates(
		int seed, int x, int y, NaturalBiome biome, NaturalDepthBand depth,
		IReadOnlyList<NaturalPropSpec> specs, SectorPool[] pools)
	{
		for (int i = 0; i < specs.Count; i++) {
			var pool = pools[i];
			if (pool == null) continue;
			var spec = specs[i];
			if (spec.Anchor is not (NaturalAnchorMode.SuspendedChainTank or NaturalAnchorMode.HoveringCrystal))
				continue;
			if ((spec.Biomes & biome) == 0 || (spec.Depths & depth) == 0) continue;
			if (Near(x, y, Main.spawnTileX, Main.spawnTileY, spec.SpawnAvoidTiles)) continue;
			uint rank = NaturalPropCatalog.Hash(seed, spec.Salt, x, y);
			if (!pool.CanEnter(x, y, rank, Main.maxTilesX, Main.maxTilesY)) continue;
			if (!NaturalWorldProps.FitsAt(spec, new Point(x, y), out _, out _)) continue;

			pool.Offer(new SiteCandidate(new Point(x, y), biome, depth, rank), Main.maxTilesX, Main.maxTilesY);
		}
	}

	private static bool TryRegisterSite(WorldFileData world, NaturalPropSpec spec, SiteCandidate site) => spec.Anchor switch {
		NaturalAnchorMode.FloorSnowTank => NaturalSnowTanks.RegisterAt(world.UniqueId, site.Anchor),
		NaturalAnchorMode.FloorElectricBox => ElectricBoxSites.RegisterAt(world.UniqueId, site.Anchor),
		NaturalAnchorMode.FloorWaterBarrel => WarmBarrelSites.RegisterAt(world.UniqueId, site.Anchor),
		NaturalAnchorMode.FloorCaveCrate => NaturalCaveCrates.RegisterAt(world.UniqueId, site.Anchor, explosive: false),
		NaturalAnchorMode.FloorExplosiveCrate => NaturalCaveCrates.RegisterAt(world.UniqueId, site.Anchor, explosive: true),
		NaturalAnchorMode.CeilingJoint2 => NaturalCaveLamps.RegisterAt(world.UniqueId, site.Anchor),
		NaturalAnchorMode.FloorPotion => NaturalCavePotions.RegisterAt(world, site.Anchor, site.Biome, site.Depth),
		_ => NaturalWorldProps.RegisterAt(world.UniqueId, spec, site.Anchor),
	};

	private static bool TryPlaceCompanion(
		WorldFileData world, Point anchor, NaturalBiome biome, NaturalDepthBand depth,
		NaturalPropSpec primarySpec, uint roll, List<(int X, int Y)> occupied)
	{
		// Choose a safe small companion (never placing two explosive hazards right next to each other if primary is already hazardous).
		string companionKey = (roll / 100u % 5u) switch {
			0 => "box_small",
			1 => primarySpec.IsHazardous ? "box_small" : "barrel_oil",
			2 => "sandbag",
			3 => "cave_potion",
			_ => primarySpec.Key == "torch_stand" ? "box_small" : "torch_stand",
		};

		int dir = (roll & 1) == 0 ? 1 : -1;
		for (int step = 0; step < 2; step++) {
			int sign = step == 0 ? dir : -dir;
			for (int dist = 4; dist <= 6; dist++) {
				int cx = anchor.X + sign * dist;
				for (int dy = -1; dy <= 1; dy++) {
					int cy = anchor.Y + dy;
					if (!WorldGen.InWorld(cx, cy, ActivationMargin)) continue;
					if (occupied.Any(p => Math.Abs(p.X - cx) < 4 && Math.Abs(p.Y - cy) < 4))
						continue;
					Point target = new(cx, cy);
					bool ok = companionKey == "cave_potion"
						? NaturalCavePotions.RegisterAt(world, target, biome, depth)
						: NaturalWorldProps.RegisterAt(world.UniqueId, NaturalPropCatalog.FindByKey(companionKey), target);
					if (ok) {
						occupied.Add((cx, cy));
						return true;
					}
				}
			}
		}
		return false;
	}

	private static NaturalBiome RefineBiomeFromTile(NaturalBiome coarse, ushort tileType, int y, int underworld)
	{
		if (y >= underworld)
			return NaturalBiome.Underworld;
		return tileType switch {
			TileID.MushroomGrass => NaturalBiome.Mushroom,
			TileID.JungleGrass => NaturalBiome.Jungle,
			TileID.SnowBlock or TileID.IceBlock or TileID.CorruptIce or TileID.FleshIce or TileID.HallowedIce or TileID.Slush => NaturalBiome.Snow,
			TileID.Sandstone or TileID.HardenedSand or TileID.CorruptSandstone or TileID.CrimsonSandstone or TileID.HallowSandstone or
				TileID.CorruptHardenedSand or TileID.CrimsonHardenedSand or TileID.HallowHardenedSand => NaturalBiome.Desert,
			TileID.Ebonstone or TileID.CorruptGrass => NaturalBiome.Corruption,
			TileID.Crimstone or TileID.CrimsonGrass => NaturalBiome.Crimson,
			TileID.Pearlstone or TileID.HallowedGrass => NaturalBiome.Hallow,
			TileID.Ash or TileID.AshGrass => NaturalBiome.Underworld,
			_ => coarse,
		};
	}

	private static NaturalBiome ClassifyPointBiome(int x, int y, int underworld, Rectangle? desertHive)
	{
		if (y >= underworld)
			return NaturalBiome.Underworld;
		if (desertHive is { } hive && hive.Contains(x, y))
			return NaturalBiome.Desert;
		return NaturalMicroNooks.ClassifyLocalBiome(x, y, underworld);
	}
}
