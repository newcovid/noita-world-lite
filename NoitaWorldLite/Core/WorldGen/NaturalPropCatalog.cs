using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Biomes targeted by ordinary-world natural Noita prop and micro-nook generation.</summary>
[Flags]
public enum NaturalBiome
{
	None = 0,
	ForestCaves = 1 << 0,
	Caverns = 1 << 1,
	Snow = 1 << 2,
	Desert = 1 << 3,
	Jungle = 1 << 4,
	Mushroom = 1 << 5,
	Corruption = 1 << 6,
	Crimson = 1 << 7,
	Hallow = 1 << 8,
	Ocean = 1 << 9,
	Underworld = 1 << 10,
	Evil = Corruption | Crimson,
	AllDryUnderground = ForestCaves | Caverns | Snow | Desert | Jungle | Mushroom | Evil | Hallow,
	AllCaves = AllDryUnderground | Underworld,
}

/// <summary>Depth bands used to weight prop species, potion liquids, and micro-nooks.</summary>
[Flags]
public enum NaturalDepthBand
{
	None = 0,
	SurfaceCaves = 1 << 0,
	Underground = 1 << 1,
	Cavern = 1 << 2,
	DeepCavern = 1 << 3,
	Underworld = 1 << 4,
	BelowSurface = Underground | Cavern | DeepCavern,
	Deep = Cavern | DeepCavern,
	AllUnderground = SurfaceCaves | Underground | Cavern | DeepCavern | Underworld,
}

/// <summary>Placement and activation archetype stored with a natural prop registration.</summary>
public enum NaturalAnchorMode
{
	None = 0,
	FloorBody2 = 1,
	FloorBody1 = 2,
	CeilingJoint2 = 3,
	CeilingJoint1 = 4,
	CeilingChainTorch = 5,
	FloorFungusRig = 6,
	SuspendedChainTank = 7,
	SubmergedWater = 8,
	HoveringCrystal = 9,
	FloorSnowTank = 10,
	FloorCaveCrate = 11,
	FloorExplosiveCrate = 12,
	FloorWaterBarrel = 13,
	FloorElectricBox = 14,
	FloorPotion = 15,
}

/// <summary>Static specification for one natural environmental prop species.</summary>
public sealed record NaturalPropSpec(
	string Key,
	string File,
	NaturalAnchorMode Anchor,
	NaturalBiome Biomes,
	NaturalDepthBand Depths,
	int BaseMediumTarget,
	int MinSpacingTiles,
	int DryMarginTiles,
	int StructureClearanceTiles,
	int SpawnAvoidTiles,
	bool IsHazardous,
	bool HpOnlyState,
	int Salt);

/// <summary>Single source of truth for natural world props, world-size scaling, and sector selection.</summary>
public static class NaturalPropCatalog
{
	public const double MediumWorldArea = 6400.0 * 1800.0;
	public const int BaseMediumNooks = 9;
	public const float MinDensity = 0f;
	public const float MaxDensity = 3f;

	public const string PropaneTankFile = "data/entities/props/physics_propane_tank.xml";
	public const string BoxHarmlessFile = "data/entities/props/physics_box_harmless.xml";
	public const string BoxHarmlessSmallFile = "data/entities/props/physics_box_harmless_small.xml";
	public const string BoxExplosiveFile = "data/entities/props/physics_box_explosive.xml";
	public const string CaveLampFile = "data/entities/props/physics/lantern_small.xml";
	public const string WaterBarrelFile = "data/entities/props/physics_barrel_water.xml";
	public const string ElectricBoxFile = "data/entities/props/physics_trap_electricity_enabled.xml";
	public const string PotionFile = "data/entities/items/pickup/potion.xml";

	public const string OilBarrelFile = "data/entities/props/physics_barrel_oil.xml";
	public const string RadioactiveBarrelFile = "data/entities/props/physics_barrel_radioactive.xml";
	public const string FlammableCrateFile = "data/entities/props/physics_crate.xml";
	public const string VaseFile = "data/entities/props/physics_vase.xml";
	public const string SandbagFile = "data/entities/props/physics_sandbag.xml";
	public const string TorchStandFile = "data/entities/props/physics_torch_stand.xml";
	public const string HangingLanternFile = "data/entities/props/physics_lantern.xml";
	public const string ChainTorchFile = "data/entities/props/physics/chain_torch.xml";
	public const string SeamineFile = "data/entities/props/physics_seamine.xml";
	public const string PressureTankFile = "data/entities/props/physics_pressure_tank.xml";
	public const string FungusFile = "data/entities/props/physics_fungus.xml";
	public const string FungusAcidFile = "data/entities/props/physics_fungus_acid.xml";
	public const string IgniteTrapFile = "data/entities/props/physics_trap_ignite_enabled.xml";
	public const string SuspendedAcidTankFile = "data/entities/props/suspended_tank_acid.xml";
	public const string SuspendedToxicTankFile = "data/entities/props/suspended_tank_radioactive.xml";
	public const string CrystalGreenFile = "data/entities/props/crystal_green.xml";
	public const string CrystalRedFile = "data/entities/props/crystal_red.xml";
	public const string CrystalPinkFile = "data/entities/props/crystal_pink.xml";

	public static readonly IReadOnlyList<NaturalPropSpec> All = [
		// Existing 7 types (now multi-instance, scaled, and broadened across biomes)
		new("propane_tank", PropaneTankFile, NaturalAnchorMode.FloorSnowTank,
			NaturalBiome.Snow, NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 10, MinSpacingTiles: 24, DryMarginTiles: 2, StructureClearanceTiles: 16, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x10101),
		new("electric_box", ElectricBoxFile, NaturalAnchorMode.FloorElectricBox,
			NaturalBiome.Snow | NaturalBiome.Caverns | NaturalBiome.Evil | NaturalBiome.Hallow, NaturalDepthBand.Deep,
			BaseMediumTarget: 6, MinSpacingTiles: 36, DryMarginTiles: 2, StructureClearanceTiles: 8, SpawnAvoidTiles: 80,
			IsHazardous: true, HpOnlyState: true, Salt: 0x10202),
		new("water_barrel", WaterBarrelFile, NaturalAnchorMode.FloorWaterBarrel,
			NaturalBiome.Desert, NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 8, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 4, SpawnAvoidTiles: 48,
			IsHazardous: false, HpOnlyState: false, Salt: 0x10303),
		new("box_harmless", BoxHarmlessFile, NaturalAnchorMode.FloorCaveCrate,
			NaturalBiome.AllDryUnderground, NaturalDepthBand.SurfaceCaves | NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 14, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 3, SpawnAvoidTiles: 40,
			IsHazardous: false, HpOnlyState: true, Salt: 0x10404),
		new("box_explosive", BoxExplosiveFile, NaturalAnchorMode.FloorExplosiveCrate,
			NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Evil | NaturalBiome.Desert | NaturalBiome.Underworld,
			NaturalDepthBand.BelowSurface | NaturalDepthBand.Underworld,
			BaseMediumTarget: 12, MinSpacingTiles: 26, DryMarginTiles: 2, StructureClearanceTiles: 12, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: true, Salt: 0x10505),
		new("lantern_small", CaveLampFile, NaturalAnchorMode.CeilingJoint2,
			NaturalBiome.AllCaves, NaturalDepthBand.BelowSurface | NaturalDepthBand.Underworld,
			BaseMediumTarget: 14, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 4, SpawnAvoidTiles: 40,
			IsHazardous: false, HpOnlyState: false, Salt: 0x10606),
		new("cave_potion", PotionFile, NaturalAnchorMode.FloorPotion,
			NaturalBiome.AllCaves, NaturalDepthBand.AllUnderground,
			BaseMediumTarget: 20, MinSpacingTiles: 26, DryMarginTiles: 1, StructureClearanceTiles: 3, SpawnAvoidTiles: 40,
			IsHazardous: false, HpOnlyState: false, Salt: 0x10707),

		// New classic high-recognition physics props
		new("barrel_oil", OilBarrelFile, NaturalAnchorMode.FloorBody2,
			NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Desert | NaturalBiome.Evil | NaturalBiome.Underworld,
			NaturalDepthBand.BelowSurface | NaturalDepthBand.Underworld,
			BaseMediumTarget: 15, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 13, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x20101),
		new("barrel_radioactive", RadioactiveBarrelFile, NaturalAnchorMode.FloorBody2,
			NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Mushroom | NaturalBiome.Evil,
			NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 12, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 12, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x20202),
		new("flammable_crate", FlammableCrateFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Desert,
			NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 9, MinSpacingTiles: 28, DryMarginTiles: 2, StructureClearanceTiles: 13, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x20303),
		new("box_small", BoxHarmlessSmallFile, NaturalAnchorMode.FloorBody2,
			NaturalBiome.AllDryUnderground, NaturalDepthBand.SurfaceCaves | NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 16, MinSpacingTiles: 20, DryMarginTiles: 1, StructureClearanceTiles: 3, SpawnAvoidTiles: 36,
			IsHazardous: false, HpOnlyState: true, Salt: 0x20404),
		new("vase", VaseFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.Desert | NaturalBiome.Caverns | NaturalBiome.Evil | NaturalBiome.Hallow | NaturalBiome.Underworld,
			NaturalDepthBand.BelowSurface | NaturalDepthBand.Underworld,
			BaseMediumTarget: 10, MinSpacingTiles: 26, DryMarginTiles: 1, StructureClearanceTiles: 5, SpawnAvoidTiles: 56,
			IsHazardous: true, HpOnlyState: false, Salt: 0x20505),
		new("sandbag", SandbagFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Snow | NaturalBiome.Desert,
			NaturalDepthBand.SurfaceCaves | NaturalDepthBand.Underground | NaturalDepthBand.Cavern,
			BaseMediumTarget: 9, MinSpacingTiles: 24, DryMarginTiles: 1, StructureClearanceTiles: 3, SpawnAvoidTiles: 36,
			IsHazardous: false, HpOnlyState: false, Salt: 0x20606),
		new("torch_stand", TorchStandFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.AllCaves, NaturalDepthBand.BelowSurface | NaturalDepthBand.Underworld,
			BaseMediumTarget: 12, MinSpacingTiles: 26, DryMarginTiles: 1, StructureClearanceTiles: 3, SpawnAvoidTiles: 40,
			IsHazardous: false, HpOnlyState: true, Salt: 0x20707),
		new("lantern_hanging", HangingLanternFile, NaturalAnchorMode.CeilingJoint1,
			NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Snow | NaturalBiome.Desert | NaturalBiome.Jungle,
			NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 10, MinSpacingTiles: 26, DryMarginTiles: 1, StructureClearanceTiles: 5, SpawnAvoidTiles: 44,
			IsHazardous: false, HpOnlyState: false, Salt: 0x20808),
		new("chain_torch", ChainTorchFile, NaturalAnchorMode.CeilingChainTorch,
			NaturalBiome.Caverns | NaturalBiome.Evil | NaturalBiome.Hallow | NaturalBiome.Underworld,
			NaturalDepthBand.Deep | NaturalDepthBand.Underworld,
			BaseMediumTarget: 10, MinSpacingTiles: 28, DryMarginTiles: 1, StructureClearanceTiles: 4, SpawnAvoidTiles: 48,
			IsHazardous: false, HpOnlyState: false, Salt: 0x20909),

		// Biome-signature & high-hazard traps / ecological props
		new("seamine", SeamineFile, NaturalAnchorMode.SubmergedWater,
			NaturalBiome.Ocean | NaturalBiome.ForestCaves | NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Snow | NaturalBiome.Mushroom,
			NaturalDepthBand.AllUnderground,
			BaseMediumTarget: 9, MinSpacingTiles: 26, DryMarginTiles: 0, StructureClearanceTiles: 14, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30101),
		new("pressure_tank", PressureTankFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.Caverns | NaturalBiome.Evil | NaturalBiome.Hallow,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 5, MinSpacingTiles: 38, DryMarginTiles: 2, StructureClearanceTiles: 24, SpawnAvoidTiles: 88,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30202),
		new("fungus", FungusFile, NaturalAnchorMode.FloorFungusRig,
			NaturalBiome.Mushroom | NaturalBiome.Jungle,
			NaturalDepthBand.BelowSurface,
			BaseMediumTarget: 8, MinSpacingTiles: 22, DryMarginTiles: 0, StructureClearanceTiles: 9, SpawnAvoidTiles: 64,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30303),
		new("fungus_acid", FungusAcidFile, NaturalAnchorMode.FloorFungusRig,
			NaturalBiome.Jungle | NaturalBiome.Mushroom | NaturalBiome.Evil,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 6, MinSpacingTiles: 24, DryMarginTiles: 0, StructureClearanceTiles: 9, SpawnAvoidTiles: 72,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30404),
		new("trap_ignite", IgniteTrapFile, NaturalAnchorMode.FloorBody1,
			NaturalBiome.Underworld | NaturalBiome.Caverns | NaturalBiome.Desert,
			NaturalDepthBand.DeepCavern | NaturalDepthBand.Underworld,
			BaseMediumTarget: 5, MinSpacingTiles: 34, DryMarginTiles: 1, StructureClearanceTiles: 10, SpawnAvoidTiles: 80,
			IsHazardous: true, HpOnlyState: true, Salt: 0x30505),
		new("suspended_acid", SuspendedAcidTankFile, NaturalAnchorMode.SuspendedChainTank,
			NaturalBiome.Caverns | NaturalBiome.Evil,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 4, MinSpacingTiles: 38, DryMarginTiles: 1, StructureClearanceTiles: 12, SpawnAvoidTiles: 80,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30606),
		new("suspended_toxic", SuspendedToxicTankFile, NaturalAnchorMode.SuspendedChainTank,
			NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Mushroom,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 5, MinSpacingTiles: 34, DryMarginTiles: 1, StructureClearanceTiles: 12, SpawnAvoidTiles: 76,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30707),
		new("crystal_green", CrystalGreenFile, NaturalAnchorMode.HoveringCrystal,
			NaturalBiome.Caverns | NaturalBiome.Jungle | NaturalBiome.Evil | NaturalBiome.Hallow,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 3, MinSpacingTiles: 50, DryMarginTiles: 1, StructureClearanceTiles: 28, SpawnAvoidTiles: 96,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30808),
		new("crystal_red", CrystalRedFile, NaturalAnchorMode.HoveringCrystal,
			NaturalBiome.Caverns | NaturalBiome.Underworld,
			NaturalDepthBand.Deep | NaturalDepthBand.Underworld,
			BaseMediumTarget: 3, MinSpacingTiles: 50, DryMarginTiles: 1, StructureClearanceTiles: 28, SpawnAvoidTiles: 96,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30909),
		new("crystal_pink", CrystalPinkFile, NaturalAnchorMode.HoveringCrystal,
			NaturalBiome.Caverns | NaturalBiome.Mushroom | NaturalBiome.Evil | NaturalBiome.Hallow,
			NaturalDepthBand.Deep,
			BaseMediumTarget: 4, MinSpacingTiles: 44, DryMarginTiles: 1, StructureClearanceTiles: 16, SpawnAvoidTiles: 88,
			IsHazardous: true, HpOnlyState: false, Salt: 0x30A0A),
	];

	private static readonly Dictionary<string, NaturalPropSpec> ByFile = BuildByFile();
	private static readonly Dictionary<string, NaturalPropSpec> ByKey = BuildByKey();

	private static Dictionary<string, NaturalPropSpec> BuildByFile()
	{
		var map = new Dictionary<string, NaturalPropSpec>(StringComparer.Ordinal);
		foreach (var spec in All) map.Add(spec.File, spec);
		return map;
	}

	private static Dictionary<string, NaturalPropSpec> BuildByKey()
	{
		var map = new Dictionary<string, NaturalPropSpec>(StringComparer.Ordinal);
		foreach (var spec in All) map.Add(spec.Key, spec);
		return map;
	}

	public static NaturalPropSpec FindByFile(string file) =>
		file != null && ByFile.TryGetValue(file, out var spec) ? spec : null;

	public static NaturalPropSpec FindByKey(string key) =>
		key != null && ByKey.TryGetValue(key, out var spec) ? spec : null;

	public static bool IsNaturalPropFile(string file) =>
		file != null && file != PotionFile && ByFile.ContainsKey(file);

	public static bool IsHpOnlyStateFile(string file) =>
		file != null && ByFile.TryGetValue(file, out var spec) && spec.HpOnlyState;

	/// <summary>Area ratio relative to a Medium Terraria world (6400 x 1800).</summary>
	public static double AreaScale(int maxTilesX, int maxTilesY)
	{
		if (maxTilesX <= 0 || maxTilesY <= 0) return 0;
		return Math.Clamp((double)maxTilesX * maxTilesY / MediumWorldArea, 0.20, 3.0);
	}

	/// <summary>Target prop count for one species given world size and configured density multiplier.</summary>
	public static int ScaledTarget(int baseMediumTarget, int maxTilesX, int maxTilesY, float density)
	{
		float d = Math.Clamp(density, MinDensity, MaxDensity);
		if (d <= 0f || baseMediumTarget <= 0) return 0;
		double raw = baseMediumTarget * AreaScale(maxTilesX, maxTilesY) * d;
		return Math.Max(1, (int)Math.Round(raw, MidpointRounding.AwayFromZero));
	}

	/// <summary>Target micro-nook count for the world size and configured density multiplier.</summary>
	public static int ScaledNookCount(int maxTilesX, int maxTilesY, float density) =>
		ScaledTarget(BaseMediumNooks, maxTilesX, maxTilesY, density);

	/// <summary>Adjusts minimum tile spacing slightly when players crank density above 1x.</summary>
	public static int EffectiveSpacing(int baseSpacingTiles, float density)
	{
		float d = Math.Clamp(density, MinDensity, MaxDensity);
		if (d <= 1f) return baseSpacingTiles;
		return Math.Max(12, (int)Math.Round(baseSpacingTiles / MathF.Sqrt(d)));
	}

	/// <summary>Deterministic 32-bit coordinate hash independent of Main.rand / WorldGen.genRand.</summary>
	public static uint Hash(int seed, int salt, int x, int y)
	{
		uint value = unchecked((uint)(seed ^ salt) * 0x9e3779b9u ^ (uint)x * 0x85ebca6bu ^ (uint)y * 0xc2b2ae35u);
		value ^= value >> 16;
		value = unchecked(value * 0x7feb352du);
		value ^= value >> 15;
		value = unchecked(value * 0x846ca68bu);
		value ^= value >> 16;
		return value;
	}

	/// <summary>Computes a sector index to distribute natural props evenly across horizontal and vertical map bands.</summary>
	public static int SectorOf(int x, int y, int maxTilesX, int maxTilesY, int cols = 8, int rows = 4)
	{
		int col = Math.Clamp(x * cols / Math.Max(1, maxTilesX), 0, cols - 1);
		int row = Math.Clamp(y * rows / Math.Max(1, maxTilesY), 0, rows - 1);
		return row * cols + col;
	}

	/// <summary>
	/// Selects up to <paramref name="target"/> candidates with round-robin sector fairness and Chebyshev spacing.
	/// </summary>
	public static List<T> SelectBalanced<T>(
		IEnumerable<T> candidates,
		Func<T, int> getX,
		Func<T, int> getY,
		Func<T, uint> getRank,
		Func<T, bool> accept,
		int target,
		int minSpacingTiles,
		int maxTilesX,
		int maxTilesY,
		IReadOnlyList<(int X, int Y)> existingOccupied = null,
		int globalMinDistanceTiles = 6,
		int cols = 8,
		int rows = 4)
	{
		var chosen = new List<T>(Math.Max(0, target));
		if (target <= 0) return chosen;

		int sectorCount = Math.Max(1, cols * rows);
		var buckets = new List<(T Item, int X, int Y, uint Rank)>[sectorCount];
		foreach (T item in candidates) {
			int x = getX(item), y = getY(item);
			int s = SectorOf(x, y, maxTilesX, maxTilesY, cols, rows);
			buckets[s] ??= new List<(T, int, int, uint)>();
			buckets[s].Add((item, x, y, getRank(item)));
		}

		var activeSectors = new List<int>(sectorCount);
		for (int s = 0; s < sectorCount; s++) {
			if (buckets[s] == null || buckets[s].Count == 0) continue;
			buckets[s].Sort((a, b) => {
				int cmp = b.Rank.CompareTo(a.Rank);
				if (cmp != 0) return cmp;
				cmp = a.Y.CompareTo(b.Y);
				return cmp != 0 ? cmp : a.X.CompareTo(b.X);
			});
			activeSectors.Add(s);
		}
		if (activeSectors.Count == 0) return chosen;

		// Order active sectors by their top candidate's deterministic rank so traversal order is seed-driven.
		activeSectors.Sort((a, b) => buckets[b][0].Rank.CompareTo(buckets[a][0].Rank));

		var cursors = new int[sectorCount];
		var pickedCoords = new List<(int X, int Y)>(target);
		bool progressed = true;
		while (chosen.Count < target && progressed) {
			progressed = false;
			for (int i = 0; i < activeSectors.Count && chosen.Count < target; i++) {
				int s = activeSectors[i];
				var list = buckets[s];
				while (cursors[s] < list.Count) {
					var entry = list[cursors[s]++];
					if (TooClose(entry.X, entry.Y, pickedCoords, minSpacingTiles))
						continue;
					if (existingOccupied != null && TooClose(entry.X, entry.Y, existingOccupied, globalMinDistanceTiles))
						continue;
					if (accept != null && !accept(entry.Item))
						continue;
					chosen.Add(entry.Item);
					pickedCoords.Add((entry.X, entry.Y));
					progressed = true;
					break;
				}
			}
		}
		return chosen;
	}

	private static bool TooClose(int x, int y, IReadOnlyList<(int X, int Y)> points, int minDistance)
	{
		if (minDistance <= 0) return false;
		for (int i = 0; i < points.Count; i++) {
			var p = points[i];
			if (Math.Abs(x - p.X) < minDistance && Math.Abs(y - p.Y) < minDistance)
				return true;
		}
		return false;
	}
}
