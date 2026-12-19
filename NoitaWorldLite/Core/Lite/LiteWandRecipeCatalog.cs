using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Lite;

public sealed class LiteWandRecipeEntry
{
	public string Id { get; init; } = "";
	public int MinTier { get; init; }
	public int Level { get; init; }
	public int ActionsPerRound { get; init; } = 1;
	public bool Shuffle { get; init; }
	public int Capacity { get; init; }
	public int FireRateWait { get; init; }
	public int ReloadTime { get; init; }
	public float ManaMax { get; init; }
	public float ManaChargeSpeed { get; init; }
	public float SpreadDegrees { get; init; }
	public float SpeedMultiplier { get; init; } = 1f;
	public int ValueCopper { get; init; }
	public string[] Spells { get; init; } = Array.Empty<string>();
	public string NoteZh { get; init; } = "";
	public string NoteEn { get; init; } = "";
	public LiteItemRecipe Recipe { get; init; }

	public WandStats ToStats() => new() {
		ActionsPerRound = ActionsPerRound,
		Shuffle = Shuffle,
		Capacity = Capacity,
		FireRateWait = FireRateWait,
		ReloadTime = ReloadTime,
		ManaMax = ManaMax,
		ManaChargeSpeed = ManaChargeSpeed,
		SpreadDegrees = SpreadDegrees,
		SpeedMultiplier = SpeedMultiplier,
	};
}

public sealed class LiteWandShopTier
{
	public int MinTier { get; init; }
	public int Level { get; init; }
	public bool Better { get; init; }
	public int PriceCopper { get; init; }
	public string[] Spells { get; init; } = Array.Empty<string>();
}

public sealed class LiteWandShopCatalog
{
	public string ShopNpc { get; init; } = "";
	public string SourceId { get; init; } = "";
	public LiteWandShopTier[] Tiers { get; init; } = Array.Empty<LiteWandShopTier>();
}

public readonly record struct LiteWandShopOffer(string ShopNpc, string SourceId, int Level, bool Better, int PriceCopper, string[] Spells);

/// <summary>Shared catalog of tiered craftable wands and deterministic moon-phase NPC wand offers.</summary>
public sealed class LiteWandRecipeCatalog
{
	private sealed class Document
	{
		public int SchemaVersion { get; init; }
		public LiteWandRecipeEntry[] Recipes { get; init; } = Array.Empty<LiteWandRecipeEntry>();
		public LiteWandShopCatalog[] Shops { get; init; } = Array.Empty<LiteWandShopCatalog>();
	}

	public IReadOnlyList<LiteWandRecipeEntry> Recipes { get; }
	public IReadOnlyDictionary<string, LiteWandShopCatalog> Shops { get; }

	private LiteWandRecipeCatalog(Document data)
	{
		if (data.SchemaVersion != 1 || data.Recipes.Length == 0 || data.Shops.Length == 0)
			throw new InvalidDataException("Invalid Lite wand recipe catalog schema.");

		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var entry in data.Recipes) {
			if (string.IsNullOrWhiteSpace(entry.Id) || !ids.Add(entry.Id) ||
				entry.MinTier is < 0 or > 8 ||
				entry.Level is < 1 or > 10 || (entry.Level is > 6 and < 10) ||
				entry.ActionsPerRound <= 0 ||
				entry.Capacity is < 1 or > 26 ||
				entry.ActionsPerRound > entry.Capacity ||
				entry.ManaMax < 50f ||
				entry.ManaChargeSpeed < 10f ||
				entry.SpeedMultiplier <= 0f ||
				entry.ValueCopper <= 0 ||
				entry.Spells == null || entry.Spells.Length > entry.Capacity ||
				entry.Spells.Any(string.IsNullOrWhiteSpace) ||
				(entry.Level == 1 ? !entry.Spells.SequenceEqual(["LIGHT_BULLET"]) : entry.Spells.Length != 0) ||
				string.IsNullOrWhiteSpace(entry.NoteZh) ||
				string.IsNullOrWhiteSpace(entry.NoteEn))
				throw new InvalidDataException("Invalid Lite wand recipe entry: " + entry.Id);
			ValidateRecipe(entry.Id, entry.Recipe);
		}

		var shops = new Dictionary<string, LiteWandShopCatalog>(StringComparer.Ordinal);
		foreach (var shop in data.Shops) {
			if (string.IsNullOrWhiteSpace(shop.ShopNpc) ||
				string.IsNullOrWhiteSpace(shop.SourceId) ||
				shop.Tiers == null || shop.Tiers.Length == 0 ||
				!shops.TryAdd(shop.ShopNpc, shop))
				throw new InvalidDataException("Invalid Lite wand shop entry: " + shop.ShopNpc);
			int previousMinTier = -1;
			foreach (var row in shop.Tiers) {
				if (row.MinTier is < 0 or > 8 || row.MinTier <= previousMinTier ||
					row.Level is < 1 or > 10 || (row.Level is > 6 and < 10) ||
					row.PriceCopper <= 0 ||
					row.Spells == null || row.Spells.Any(string.IsNullOrWhiteSpace) ||
					(row.Level == 1 ? !row.Spells.SequenceEqual(["LIGHT_BULLET"]) : row.Spells.Length != 0))
					throw new InvalidDataException($"Invalid Lite wand shop tier on '{shop.ShopNpc}' at stage {row.MinTier}.");
				previousMinTier = row.MinTier;
			}
		}

		Recipes = data.Recipes;
		Shops = shops;
	}

	private static void ValidateRecipe(string id, LiteItemRecipe recipe)
	{
		if (recipe == null || string.IsNullOrWhiteSpace(recipe.Station) || recipe.Ingredients.Length == 0 ||
			recipe.Ingredients.Any(i => string.IsNullOrWhiteSpace(i.Item) || i.Stack <= 0) ||
			recipe.Ingredients.Select(i => i.Item).Distinct(StringComparer.Ordinal).Count() != recipe.Ingredients.Length)
			throw new InvalidDataException("Invalid Lite wand recipe ingredients: " + id);
	}

	public void Validate(LiteAcquisitionCatalog acquisition, ActionCatalog actions = null)
	{
		if (acquisition == null) throw new ArgumentNullException(nameof(acquisition));
		foreach (var recipe in Recipes) {
			foreach (string spellId in recipe.Spells) {
				if (!acquisition.Spells.TryGetValue(spellId, out var spell) || spell.Tier > recipe.MinTier)
					throw new InvalidDataException($"Wand recipe '{recipe.Id}' preloads unavailable spell '{spellId}' at stage {recipe.MinTier}.");
				if (actions != null && actions[spellId] == null)
					throw new InvalidDataException($"Wand recipe '{recipe.Id}' preloads unknown runtime spell '{spellId}'.");
			}
		}
		foreach (var shop in Shops.Values) {
			if (!acquisition.Sources.TryGetValue(shop.SourceId, out var source) || source.Kind != "shop" || source.ShopNpc != shop.ShopNpc)
				throw new InvalidDataException($"Wand shop '{shop.ShopNpc}' must reference its matching shop source ('{shop.SourceId}').");
			int earliest = shop.Tiers[0].MinTier;
			if (earliest < source.MinTier)
				throw new InvalidDataException($"Wand shop '{shop.ShopNpc}' opens before source '{shop.SourceId}'.");
			foreach (var row in shop.Tiers) {
				foreach (string spellId in row.Spells) {
					if (!acquisition.CanAcquireFrom(spellId, shop.SourceId, row.MinTier))
						throw new InvalidDataException($"Wand shop '{shop.ShopNpc}' spell '{spellId}' is not in '{shop.SourceId}' at stage {row.MinTier}.");
					if (actions != null && actions[spellId] == null)
						throw new InvalidDataException($"Wand shop '{shop.ShopNpc}' preloads unknown runtime spell '{spellId}'.");
				}
			}
		}
	}

	public bool TryGetShopOffer(string shopNpc, int tier, out LiteWandShopOffer offer)
	{
		offer = default;
		if (string.IsNullOrEmpty(shopNpc) || !Shops.TryGetValue(shopNpc, out var shop))
			return false;
		LiteWandShopTier matched = null;
		foreach (var row in shop.Tiers)
			if (tier >= row.MinTier) matched = row;
		if (matched == null)
			return false;
		offer = new LiteWandShopOffer(shop.ShopNpc, shop.SourceId, matched.Level, matched.Better, matched.PriceCopper, matched.Spells);
		return true;
	}

	public static LiteWandRecipeCatalog Load(string json) => new(JsonSerializer.Deserialize<Document>(json,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
		?? throw new InvalidDataException("Empty Lite wand recipe catalog."));
}
