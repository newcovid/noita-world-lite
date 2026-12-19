using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Full natural potion liquid catalog aligned with Noita's data/scripts/items/potion.lua.</summary>
public static class NaturalPotionCatalog
{
	public sealed record Entry(int Code, string Material, bool IsMagic, bool IsRare, int BaseWeight);

	// Codes 1 and 2 preserve existing world-save compatibility for Acceleratium and Levitatium.
	public static readonly IReadOnlyList<Entry> Entries = [
		// Magic liquids
		new(1,  "magic_liquid_movement_faster",          IsMagic: true,  IsRare: false, BaseWeight: 10),
		new(2,  "magic_liquid_faster_levitation",        IsMagic: true,  IsRare: false, BaseWeight: 10),
		new(14, "magic_liquid_unstable_teleportation",   IsMagic: true,  IsRare: false, BaseWeight: 10),
		new(15, "magic_liquid_polymorph",                IsMagic: true,  IsRare: false, BaseWeight: 9),
		new(16, "magic_liquid_random_polymorph",         IsMagic: true,  IsRare: false, BaseWeight: 7),
		new(17, "magic_liquid_berserk",                  IsMagic: true,  IsRare: false, BaseWeight: 10),
		new(18, "magic_liquid_charm",                    IsMagic: true,  IsRare: false, BaseWeight: 9),
		new(19, "magic_liquid_invisibility",             IsMagic: true,  IsRare: false, BaseWeight: 8),
		new(20, "material_confusion",                    IsMagic: true,  IsRare: false, BaseWeight: 8),
		new(21, "magic_liquid_worm_attractor",           IsMagic: true,  IsRare: false, BaseWeight: 6),
		new(22, "magic_liquid_protection_all",           IsMagic: true,  IsRare: false, BaseWeight: 8),
		new(23, "magic_liquid_mana_regeneration",        IsMagic: true,  IsRare: false, BaseWeight: 11),
		new(24, "magic_liquid_teleportation",            IsMagic: true,  IsRare: false, BaseWeight: 7),

		// Standard liquids from potion.lua
		new(3,  "water",                                 IsMagic: false, IsRare: false, BaseWeight: 11),
		new(4,  "blood",                                 IsMagic: false, IsRare: false, BaseWeight: 9),
		new(5,  "alcohol",                               IsMagic: false, IsRare: false, BaseWeight: 8),
		new(6,  "oil",                                   IsMagic: false, IsRare: false, BaseWeight: 9),
		new(7,  "slime",                                 IsMagic: false, IsRare: false, BaseWeight: 7),
		new(8,  "acid",                                  IsMagic: false, IsRare: false, BaseWeight: 6),
		new(9,  "radioactive_liquid",                    IsMagic: false, IsRare: false, BaseWeight: 7),
		new(10, "gunpowder_unstable",                    IsMagic: false, IsRare: false, BaseWeight: 6),
		new(11, "liquid_fire",                           IsMagic: false, IsRare: false, BaseWeight: 5),
		new(12, "blood_cold",                            IsMagic: false, IsRare: false, BaseWeight: 6),
		new(13, "lava",                                  IsMagic: false, IsRare: false, BaseWeight: 4),

		// Rare potion.lua outcomes
		new(25, "magic_liquid_weakness",                 IsMagic: true,  IsRare: true,  BaseWeight: 3),
		new(26, "purifying_powder",                      IsMagic: true,  IsRare: true,  BaseWeight: 3),
		new(27, "magic_liquid_hp_regeneration",          IsMagic: true,  IsRare: true,  BaseWeight: 1),
	];

	private static readonly Dictionary<int, string> CodeToMaterial = BuildCodeMap();
	private static readonly Dictionary<string, int> MaterialToCode = BuildMaterialMap();

	private static Dictionary<int, string> BuildCodeMap()
	{
		var map = new Dictionary<int, string>(Entries.Count);
		foreach (var e in Entries) map.Add(e.Code, e.Material);
		return map;
	}

	private static Dictionary<string, int> BuildMaterialMap()
	{
		var map = new Dictionary<string, int>(Entries.Count, StringComparer.Ordinal);
		foreach (var e in Entries) map.Add(e.Material, e.Code);
		return map;
	}

	public static string Material(int code) => CodeToMaterial.GetValueOrDefault(code);

	public static bool IsValidCode(int code) => CodeToMaterial.ContainsKey(code);

	public static int CodeOf(string material) =>
		material != null && MaterialToCode.TryGetValue(material, out int code) ? code : 0;

	/// <summary>
	/// Validates a persisted <c>@cave_potion</c> spawn call tuple against this world's catalog and derived identity.
	/// </summary>
	public static bool IsValidSourceCall(Guid world, Guid expectedSource, int x, int y, int dx, int dy, int materialCode) =>
		world != Guid.Empty && expectedSource != Guid.Empty &&
		dx == 0 && dy == 0 && IsValidCode(materialCode) &&
		SpawnIdentity.Derive(world, NaturalPropCatalog.PotionFile, x, y) == expectedSource;

	/// <summary>
	/// Deterministically chooses a natural potion material code mirroring Noita's ~75% magic / ~25% standard split,
	/// stratified by Terraria biome and depth band.
	/// </summary>
	public static int ChooseCode(int seed, int x, int y, NaturalBiome biome, NaturalDepthBand depth, Func<string, bool> isAvailable)
	{
		const int PoolSalt = 0x31dce32f;
		const int PickSalt = 0x52b91a73;
		uint tierRoll = NaturalPropCatalog.Hash(seed, PoolSalt, x, y) % 10000u;
		uint pickRoll = NaturalPropCatalog.Hash(seed, PickSalt, x, y);

		// Rare tier (~0.9% total: Healthium ~0.1%, Purifying Powder ~0.4%, Weakness ~0.4%), slightly rarer in shallow caves.
		bool deepEnoughForRare = (depth & (NaturalDepthBand.Cavern | NaturalDepthBand.DeepCavern | NaturalDepthBand.Underworld)) != 0;
		if (deepEnoughForRare && tierRoll < 90u) {
			int rareCode = tierRoll < 10u ? 27 : tierRoll < 50u ? 26 : 25;
			string mat = Material(rareCode);
			if (mat != null && (isAvailable == null || isAvailable(mat)))
				return rareCode;
		}

		// Mirror potion.lua's ~75% magic / ~25% standard split.
		bool wantMagic = tierRoll < 7500u;
		int code = PickWeighted(wantMagic, biome, depth, pickRoll, isAvailable);
		if (code != 0) return code;
		return PickWeighted(!wantMagic, biome, depth, pickRoll ^ 0x9e3779b9u, isAvailable);
	}

	private static int PickWeighted(bool magic, NaturalBiome biome, NaturalDepthBand depth, uint roll, Func<string, bool> isAvailable)
	{
		int total = 0;
		Span<int> weights = stackalloc int[Entries.Count];
		for (int i = 0; i < Entries.Count; i++) {
			var e = Entries[i];
			if (e.IsRare || e.IsMagic != magic) continue;
			if (isAvailable != null && !isAvailable(e.Material)) continue;
			int w = WeightFor(e, biome, depth);
			if (w <= 0) continue;
			weights[i] = w;
			total += w;
		}
		if (total <= 0) return 0;
		int target = (int)(roll % (uint)total);
		int acc = 0;
		for (int i = 0; i < Entries.Count; i++) {
			int w = weights[i];
			if (w <= 0) continue;
			acc += w;
			if (target < acc) return Entries[i].Code;
		}
		return 0;
	}

	private static int WeightFor(Entry entry, NaturalBiome biome, NaturalDepthBand depth)
	{
		int w = entry.BaseWeight;
		bool shallow = (depth & (NaturalDepthBand.SurfaceCaves | NaturalDepthBand.Underground)) != 0 &&
			(depth & (NaturalDepthBand.Cavern | NaturalDepthBand.DeepCavern | NaturalDepthBand.Underworld)) == 0;
		bool deep = (depth & (NaturalDepthBand.DeepCavern | NaturalDepthBand.Underworld)) != 0;

		// Keep lava and liquid_fire out of shallow forest caves; favor them deeper and in the Underworld.
		if (entry.Material == "lava") {
			if ((biome & NaturalBiome.Underworld) != 0) return w * 5;
			if (shallow) return 0;
			return deep ? w : 1;
		}
		if (entry.Material == "liquid_fire") {
			if ((biome & NaturalBiome.Underworld) != 0) return w * 4;
			if (shallow) return 1;
		}
		if (entry.Material == "acid") {
			if (shallow && (biome & NaturalBiome.Evil) == 0) return 2;
			if ((biome & (NaturalBiome.Evil | NaturalBiome.Jungle)) != 0) w *= 2;
		}

		// Biome affinities
		if ((biome & NaturalBiome.Snow) != 0) {
			if (entry.Material is "blood_cold" or "magic_liquid_movement_faster" or "magic_liquid_mana_regeneration" or "magic_liquid_invisibility")
				w *= 2;
		}
		if ((biome & NaturalBiome.Desert) != 0) {
			if (entry.Material is "water" or "oil" or "alcohol" or "gunpowder_unstable" or "magic_liquid_faster_levitation")
				w *= 2;
		}
		if ((biome & (NaturalBiome.Jungle | NaturalBiome.Mushroom)) != 0) {
			if (entry.Material is "slime" or "radioactive_liquid" or "material_confusion" or "magic_liquid_charm" or "magic_liquid_polymorph" or "magic_liquid_random_polymorph")
				w *= 2;
		}
		if ((biome & NaturalBiome.Evil) != 0) {
			if (entry.Material is "radioactive_liquid" or "blood" or "magic_liquid_berserk" or "magic_liquid_random_polymorph" or "magic_liquid_worm_attractor")
				w *= 2;
		}
		if ((biome & NaturalBiome.Hallow) != 0) {
			if (entry.Material is "magic_liquid_protection_all" or "magic_liquid_teleportation" or "magic_liquid_charm" or "magic_liquid_mana_regeneration")
				w *= 2;
		}
		if ((biome & NaturalBiome.Underworld) != 0) {
			if (entry.Material is "magic_liquid_protection_all" or "magic_liquid_teleportation" or "magic_liquid_berserk" or "blood")
				w *= 2;
		}
		if (deep && entry.Material is "magic_liquid_protection_all" or "magic_liquid_teleportation" or "magic_liquid_mana_regeneration")
			w += 4;

		return w;
	}
}
