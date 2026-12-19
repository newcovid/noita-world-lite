using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NoitaWorld.Core.Lite;

public sealed class LiteContainerRecipeEntry
{
	public string Id { get; init; } = "";
	public string EntityFile { get; init; } = "";
	public int MinTier { get; init; }
	public string NoteZh { get; init; } = "";
	public string NoteEn { get; init; } = "";
	public LiteItemRecipe Recipe { get; init; }
}

public sealed class LiteFlaskRecipeEntry
{
	public string Id { get; init; } = "";
	public string Material { get; init; } = "";
	public int Amount { get; init; }
	public int MinTier { get; init; }
	public bool OutsideNightmare { get; init; }
	public string NoteZh { get; init; } = "";
	public string NoteEn { get; init; } = "";
	public LiteItemRecipe Recipe { get; init; }
}

public sealed class LiteFlaskShopEntry
{
	public string Id { get; init; } = "";
	public string Material { get; init; } = "";
	public int Amount { get; init; }
	public int MinTier { get; init; }
	public int PriceCopper { get; init; }
	public bool OutsideNightmare { get; init; }
}

public sealed class LiteFlaskShopCatalog
{
	public string ShopNpc { get; init; } = "";
	public int MaxStock { get; init; }
	public LiteFlaskShopEntry[] Entries { get; init; } = Array.Empty<LiteFlaskShopEntry>();
}

/// <summary>
/// Shared catalog of empty container crafts, tiered Noita liquid flask recipes, and moon-phase NPC flask stock.
/// Keeps forbidden economy/alchemy materials strictly uncraftable and enforces Master/Nightmare restrictions.
/// </summary>
public sealed class LiteFlaskRecipeCatalog
{
	public const int ShopPhaseCount = 8;
	public const int MaxFlaskCapacity = 1000;

	public static readonly HashSet<string> ForbiddenMaterials = new(StringComparer.Ordinal) {
		"midas",
		"midas_precursor",
		"gold",
		"gold_radioactive",
		"magic_liquid_hp_regeneration_unstable",
		"fusion_shimmer",
		"fusion_honey",
		"mimic_liquid",
		"just_death",
		"creepy_liquid",
	};

	private sealed class Document
	{
		public int SchemaVersion { get; init; }
		public LiteContainerRecipeEntry[] Containers { get; init; } = Array.Empty<LiteContainerRecipeEntry>();
		public LiteFlaskRecipeEntry[] Flasks { get; init; } = Array.Empty<LiteFlaskRecipeEntry>();
		public LiteFlaskShopCatalog[] Shops { get; init; } = Array.Empty<LiteFlaskShopCatalog>();
	}

	public IReadOnlyList<LiteContainerRecipeEntry> Containers { get; }
	public IReadOnlyList<LiteFlaskRecipeEntry> Flasks { get; }
	public IReadOnlyDictionary<string, LiteFlaskShopCatalog> Shops { get; }

	private LiteFlaskRecipeCatalog(Document data)
	{
		if (data.SchemaVersion != 1 || data.Containers.Length == 0 || data.Flasks.Length == 0)
			throw new InvalidDataException("Invalid Lite flask recipe catalog schema.");

		var ids = new HashSet<string>(StringComparer.Ordinal);
		var containerFiles = new HashSet<string>(StringComparer.Ordinal);
		foreach (var container in data.Containers) {
			if (string.IsNullOrWhiteSpace(container.Id) || !ids.Add(container.Id) ||
				string.IsNullOrWhiteSpace(container.EntityFile) ||
				!container.EntityFile.StartsWith("data/entities/items/", StringComparison.Ordinal) ||
				!container.EntityFile.EndsWith(".xml", StringComparison.Ordinal) ||
				container.EntityFile.Contains("..", StringComparison.Ordinal) ||
				container.EntityFile.Contains('\\') ||
				!containerFiles.Add(container.EntityFile) ||
				container.MinTier is < 0 or > 8 ||
				string.IsNullOrWhiteSpace(container.NoteZh) ||
				string.IsNullOrWhiteSpace(container.NoteEn))
				throw new InvalidDataException("Invalid Lite container recipe entry: " + container.Id);
			ValidateRecipe(container.Id, container.Recipe);
		}

		var materials = new HashSet<string>(StringComparer.Ordinal);
		foreach (var flask in data.Flasks) {
			if (string.IsNullOrWhiteSpace(flask.Id) || !ids.Add(flask.Id) ||
				string.IsNullOrWhiteSpace(flask.Material) || !materials.Add(flask.Material) ||
				ForbiddenMaterials.Contains(flask.Material) ||
				flask.Amount is <= 0 or > MaxFlaskCapacity ||
				flask.MinTier is < 0 or > 8 ||
				string.IsNullOrWhiteSpace(flask.NoteZh) ||
				string.IsNullOrWhiteSpace(flask.NoteEn) ||
				!DifficultyAcquisitionScripts.CanAcquireFlaskMaterial(flask.Material, nightmare: true) && !flask.OutsideNightmare)
				throw new InvalidDataException("Invalid Lite flask recipe entry: " + flask.Id);
			ValidateRecipe(flask.Id, flask.Recipe);
		}

		var shops = new Dictionary<string, LiteFlaskShopCatalog>(StringComparer.Ordinal);
		foreach (var shop in data.Shops) {
			if (string.IsNullOrWhiteSpace(shop.ShopNpc) || shop.MaxStock <= 0 || shop.Entries.Length == 0 ||
				!shops.TryAdd(shop.ShopNpc, shop))
				throw new InvalidDataException("Invalid Lite flask shop entry: " + shop.ShopNpc);
			var shopMaterials = new HashSet<string>(StringComparer.Ordinal);
			foreach (var entry in shop.Entries) {
				bool empty = string.IsNullOrEmpty(entry.Material);
				if (string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id) ||
					!shopMaterials.Add(entry.Material) ||
					(!empty && ForbiddenMaterials.Contains(entry.Material)) ||
					(empty ? entry.Amount != 0 : entry.Amount is <= 0 or > MaxFlaskCapacity) ||
					entry.MinTier is < 0 or > 8 ||
					entry.PriceCopper <= 0 ||
					(!empty && !DifficultyAcquisitionScripts.CanAcquireFlaskMaterial(entry.Material, nightmare: true) && !entry.OutsideNightmare))
					throw new InvalidDataException("Invalid Lite flask shop stock entry: " + entry.Id);
			}
		}

		Containers = data.Containers;
		Flasks = data.Flasks;
		Shops = shops;
	}

	private static void ValidateRecipe(string id, LiteItemRecipe recipe)
	{
		if (recipe == null || recipe.Ingredients.Length == 0 ||
			recipe.Ingredients.Any(i => string.IsNullOrWhiteSpace(i.Item) || i.Stack <= 0) ||
			recipe.Ingredients.Select(i => i.Item).Distinct(StringComparer.Ordinal).Count() != recipe.Ingredients.Length)
			throw new InvalidDataException("Invalid Lite flask recipe ingredients: " + id);
	}

	public IReadOnlyList<LiteFlaskShopEntry> GetShopStock(string shopNpc, int tier, int moonPhase, bool nightmare)
	{
		if (string.IsNullOrEmpty(shopNpc) || !Shops.TryGetValue(shopNpc, out var shop))
			return Array.Empty<LiteFlaskShopEntry>();
		var pool = shop.Entries.Where(entry =>
			tier >= entry.MinTier &&
			(!nightmare || (!entry.OutsideNightmare && (string.IsNullOrEmpty(entry.Material) ||
				DifficultyAcquisitionScripts.CanAcquireFlaskMaterial(entry.Material, nightmare: true)))))
			.ToArray();
		if (pool.Length == 0)
			return Array.Empty<LiteFlaskShopEntry>();
		int phase = ((moonPhase % ShopPhaseCount) + ShopPhaseCount) % ShopPhaseCount;
		int count = Math.Min(shop.MaxStock, pool.Length);
		var picked = new List<LiteFlaskShopEntry>(count);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		// Primary phase buckets guarantee every unlocked flask appears at least once per 8-phase cycle.
		for (int i = 0; i < pool.Length && picked.Count < count; i++) {
			if (i % ShopPhaseCount == phase && seen.Add(pool[i].Id))
				picked.Add(pool[i]);
		}
		// Fill remaining shelf slots deterministically so each phase stocks up to MaxStock distinct bottles.
		int stride = Math.Max(1, count);
		int start = (phase * stride) % pool.Length;
		for (int offset = 0; offset < pool.Length && picked.Count < count; offset++) {
			var candidate = pool[(start + offset) % pool.Length];
			if (seen.Add(candidate.Id))
				picked.Add(candidate);
		}
		return picked;
	}

	public static LiteFlaskRecipeCatalog Load(string json) => new(JsonSerializer.Deserialize<Document>(json,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
		?? throw new InvalidDataException("Empty Lite flask recipe catalog."));
}
