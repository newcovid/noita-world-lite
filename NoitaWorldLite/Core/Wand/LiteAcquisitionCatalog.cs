using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NoitaWorld.Core.Wand;

public sealed class LiteAcquisitionStage
{
	public string Id { get; init; } = "";
	public int Rank { get; init; }
	public string Label { get; init; } = "";
	public string LabelEn { get; init; } = "";
}

public sealed class LiteAcquisitionFamily
{
	public string Id { get; init; } = "";
	public string Label { get; init; } = "";
	public string[] NpcTypes { get; init; } = Array.Empty<string>();
	public string[] NoitaEntities { get; init; } = Array.Empty<string>();
}

public sealed class LiteAcquisitionSource
{
	public string Id { get; init; } = "";
	public string Kind { get; init; } = "";
	public string Label { get; init; } = "";
	public string LabelEn { get; init; } = "";
	public string Description { get; init; } = "";
	public string Family { get; init; } = "";
	public string[] Biomes { get; init; } = Array.Empty<string>();
	public string[] Layers { get; init; } = Array.Empty<string>();
	public string[] NpcTypes { get; init; } = Array.Empty<string>();
	public string[] ItemTypes { get; init; } = Array.Empty<string>();
	public string[] NoitaEntities { get; init; } = Array.Empty<string>();
	public string WandStarter { get; init; } = "";
	public string ShopNpc { get; init; } = "";
	public string Station { get; init; } = "";
	public double Chance { get; init; }
	public int MinCount { get; init; }
	public int MaxCount { get; init; }
	public double WandChance { get; init; }
	public int MinTier { get; init; }
	/// <summary>A defeated boss rewards its own stage even before the host updates its downed flag.</summary>
	public int RewardTier { get; init; }
	public int Priority { get; init; }
}

public sealed class LiteAcquisitionIngredient
{
	/// <summary>Terraria ItemID name or Spell_ACTION_ID for another Lite spell card.</summary>
	public string Item { get; init; } = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[] Alternatives { get; init; }
	public int Stack { get; init; }
}

public sealed class LiteAcquisitionRoute
{
	public string Source { get; init; } = "";
	public string Delivery { get; init; } = "pool";
	public int Weight { get; init; } = 1;
	/// <summary>Actual purchase price, in copper; zero for a non-shop route.</summary>
	public int PriceCopper { get; init; }
	public LiteAcquisitionIngredient[] Ingredients { get; init; } = Array.Empty<LiteAcquisitionIngredient>();
}

public sealed class LiteSpellEntry
{
	public string Id { get; init; } = "";
	public string Theme { get; init; } = "";
	public int Tier { get; init; }
	/// <summary>Shimmer chooses a recipe by output type, so this applies to all recipes for this card.</summary>
	public bool DisableDecraft { get; init; }
	public LiteAcquisitionRoute[] Routes { get; init; } = Array.Empty<LiteAcquisitionRoute>();
}

/// <summary>
/// The original Lite acquisition decisions shared by the host and the wiki. This catalog contains no Noita text,
/// images, Lua or spawn weights. The host translates symbolic Terraria IDs and decides when a source has occurred.
/// Existing inventories and save restoration do not pass through acquisition selection.
/// </summary>
public sealed class LiteAcquisitionCatalog
{
	public const int ShopPhaseCount = 8;

	private sealed class Document
	{
		public int SchemaVersion { get; init; }
		public LiteAcquisitionStage[] Stages { get; init; } = Array.Empty<LiteAcquisitionStage>();
		public LiteAcquisitionFamily[] Families { get; init; } = Array.Empty<LiteAcquisitionFamily>();
		public LiteAcquisitionSource[] Sources { get; init; } = Array.Empty<LiteAcquisitionSource>();
		public LiteSpellEntry[] Spells { get; init; } = Array.Empty<LiteSpellEntry>();
	}

	public int SchemaVersion => 1;
	public IReadOnlyList<LiteAcquisitionStage> Stages { get; }
	public IReadOnlyDictionary<string, LiteAcquisitionFamily> Families { get; }
	public IReadOnlyDictionary<string, LiteAcquisitionSource> Sources { get; }
	public IReadOnlyDictionary<string, LiteSpellEntry> Spells { get; }

	private LiteAcquisitionCatalog(Document data)
	{
		if (data.SchemaVersion != SchemaVersion) throw new InvalidDataException($"Unsupported Lite acquisition schema {data.SchemaVersion}.");
		Stages = data.Stages;
		Families = Unique(data.Families, f => f.Id, "family");
		Sources = Unique(data.Sources, s => s.Id, "source");
		Spells = Unique(data.Spells, s => s.Id, "spell");
		ValidateStructure();
	}

	public static LiteAcquisitionCatalog Load(string json)
	{
		var data = JsonSerializer.Deserialize<Document>(json, new JsonSerializerOptions {
			PropertyNameCaseInsensitive = true,
			UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
		}) ?? throw new InvalidDataException("The Lite acquisition document is empty.");
		return new LiteAcquisitionCatalog(data);
	}

	private static IReadOnlyDictionary<string, T> Unique<T>(IEnumerable<T> items, Func<T, string> key, string kind)
	{
		var result = new Dictionary<string, T>(StringComparer.Ordinal);
		foreach (T item in items) {
			string id = key(item);
			if (string.IsNullOrWhiteSpace(id) || !result.TryAdd(id, item))
				throw new InvalidDataException($"Empty or duplicate Lite acquisition {kind}: '{id}'.");
		}
		return result;
	}

	private void ValidateStructure()
	{
		if (Stages.Count != 9 || !Stages.Select(s => s.Rank).OrderBy(s => s).SequenceEqual(Enumerable.Range(0, 9)) ||
			Stages.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() != 9 ||
			Stages.Any(s => string.IsNullOrWhiteSpace(s.Label) || string.IsNullOrWhiteSpace(s.LabelEn)))
			throw new InvalidDataException("Lite acquisition stages must uniquely cover ranks 0 through 8.");
		var kinds = new HashSet<string>(new[] { "enemy", "boss", "chest", "crate", "shop", "craft" }, StringComparer.Ordinal);
		foreach (var source in Sources.Values) {
			if (!kinds.Contains(source.Kind) || string.IsNullOrWhiteSpace(source.Label) || string.IsNullOrWhiteSpace(source.LabelEn) ||
				string.IsNullOrWhiteSpace(source.Description) ||
				!double.IsFinite(source.Chance) || source.Chance < 0 || source.Chance > 1 ||
				!double.IsFinite(source.WandChance) || source.WandChance < 0 || source.WandChance > 1 ||
				source.MinCount < 0 || source.MaxCount < source.MinCount || source.MinTier is < 0 or > 8 || source.RewardTier is < 0 or > 8 ||
				(source.Family.Length > 0 && !Families.ContainsKey(source.Family)))
				throw new InvalidDataException($"Invalid Lite acquisition source '{source.Id}'.");
			if (source.Kind == "enemy" && source.Family.Length == 0 && source.Biomes.Length == 0 && source.Layers.Length == 0)
				throw new InvalidDataException($"Enemy source '{source.Id}' needs a family, biome or depth layer.");
			if (source.Kind == "shop" && (source.ShopNpc.Length == 0 || source.Chance != 1 || source.WandChance != 0 || source.MaxCount == 0))
				throw new InvalidDataException($"Shop source '{source.Id}' needs an NPC and a fixed card schedule.");
			if (source.NoitaEntities == null || source.NoitaEntities.Any(file => string.IsNullOrWhiteSpace(file) ||
				!file.StartsWith("data/entities/", StringComparison.Ordinal) || !file.EndsWith(".xml", StringComparison.Ordinal) ||
				file.Contains("..", StringComparison.Ordinal)) ||
				source.NoitaEntities.Distinct(StringComparer.Ordinal).Count() != source.NoitaEntities.Length)
				throw new InvalidDataException($"Invalid Noita entity paths for source '{source.Id}'.");
		}
		foreach (var spell in Spells.Values) {
			if (spell.Tier is < 0 or > 8 || string.IsNullOrWhiteSpace(spell.Theme) || spell.Routes.Length == 0 ||
				spell.Routes.Select(r => r.Source).Distinct(StringComparer.Ordinal).Count() != spell.Routes.Length)
				throw new InvalidDataException($"Invalid Lite acquisition spell '{spell.Id}'.");
			foreach (var route in spell.Routes) {
				if (!Sources.TryGetValue(route.Source, out var source) || route.Weight <= 0 || route.PriceCopper < 0 ||
					route.Delivery is not ("pool" or "nativeDeath") || route.Ingredients == null ||
					(route.Delivery == "nativeDeath" && (source.Kind != "boss" || route.PriceCopper != 0 || route.Ingredients.Length != 0)) ||
					(source.Kind == "shop" && (route.PriceCopper <= 0 || route.Weight != 1)) ||
					(source.Kind == "craft" && route.Ingredients.Length == 0) ||
					route.Ingredients.Any(i => string.IsNullOrWhiteSpace(i.Item) || i.Stack <= 0))
					throw new InvalidDataException($"Invalid route '{route.Source}' for Lite spell '{spell.Id}'.");
				foreach (var ingredient in route.Ingredients.Where(i => i.Item.StartsWith("Spell_", StringComparison.Ordinal)))
					if (!Spells.TryGetValue(ingredient.Item[6..], out var input) || input.Tier > spell.Tier)
						throw new InvalidDataException($"Spell '{spell.Id}' requires an unknown or later spell '{ingredient.Item}'.");
			}
			if (!spell.DisableDecraft && spell.Routes.Any(r => Sources[r.Source].Kind == "craft") &&
				spell.Routes.Any(r => Sources[r.Source].Kind != "craft"))
				throw new InvalidDataException($"Lite spell '{spell.Id}' with crafting and other routes must disable decrafting.");
		}
		foreach (var source in Sources.Values) {
			if (source.WandStarter == null || (source.WandStarter.Length > 0 &&
				!CanAcquireFrom(source.WandStarter, source.Id, Math.Max(source.MinTier, source.RewardTier))))
				throw new InvalidDataException($"Invalid wand starter '{source.WandStarter}' for source '{source.Id}'.");
			int poolSize = GetPool(source.Id, 8).Count;
			if (poolSize == 0)
				throw new InvalidDataException($"Lite source '{source.Id}' has no pool cards at stage 8.");
			if (source.Kind == "shop" && poolSize > (long)source.MaxCount * ShopPhaseCount)
				throw new InvalidDataException($"Shop source '{source.Id}' cannot offer every card in one moon cycle.");
		}
	}

	/// <summary>Fail visibly on a changed Noita catalog, rather than silently placing new spells in an unrestricted pool.</summary>
	public void Validate(IEnumerable<string> runtimeIds)
	{
		var actual = new HashSet<string>(runtimeIds, StringComparer.Ordinal);
		string[] missing = actual.Except(Spells.Keys).OrderBy(id => id, StringComparer.Ordinal).ToArray();
		string[] stale = Spells.Keys.Except(actual).OrderBy(id => id, StringComparer.Ordinal).ToArray();
		if (missing.Length > 0 || stale.Length > 0)
			throw new InvalidDataException($"Lite acquisition catalog mismatch. Missing routes: {string.Join(", ", missing)}. Unknown spells: {string.Join(", ", stale)}.");
	}

	public bool CanAcquire(string id, int tier) => Spells.TryGetValue(id ?? "", out var spell) && spell.Tier <= tier;

	public bool CanAcquireFrom(string id, string sourceId, int tier, bool includeNativeDeath = false) =>
		Sources.TryGetValue(sourceId, out var source) && tier >= source.MinTier &&
		Spells.TryGetValue(id ?? "", out var spell) && spell.Tier <= Math.Max(tier, source.RewardTier) &&
		spell.Routes.Any(r => r.Source == sourceId && (r.Delivery == "pool" || includeNativeDeath && r.Delivery == "nativeDeath"));

	public IReadOnlyList<LiteSpellEntry> GetPool(string sourceId, int tier) =>
		Spells.Values.Where(s => CanAcquireFrom(s.Id, sourceId, tier, includeNativeDeath: false)).ToArray();

	public bool CanAcquireOnNightmareWand(string id, int tier) => CanAcquire(id, tier) &&
		Spells[id].Routes.Any(r => r.Delivery == "pool" &&
			Sources[r.Source] is { Kind: "enemy" or "chest" or "crate" } source && tier >= source.MinTier);

	/// <summary>Split the ordered stock across eight phases; fill short groups to the usual size from the next group.</summary>
	public IReadOnlyList<LiteSpellEntry> GetShopStock(string sourceId, int tier, int moonPhase)
	{
		if (moonPhase is < 0 or >= ShopPhaseCount) throw new ArgumentOutOfRangeException(nameof(moonPhase));
		if (!Sources.TryGetValue(sourceId, out var source) || source.Kind != "shop") return Array.Empty<LiteSpellEntry>();
		var pool = GetPool(sourceId, tier);
		if (pool.Count == 0) return Array.Empty<LiteSpellEntry>();
		int start = moonPhase * pool.Count / ShopPhaseCount;
		int end = (moonPhase + 1) * pool.Count / ShopPhaseCount;
		int count = Math.Min(pool.Count, Math.Max(source.MinCount, end - start));
		return Enumerable.Range(start, count).Select(i => pool[i % pool.Count]).ToArray();
	}

	/// <summary>Draw from eligible cards matching the preference, or the whole source if none match. The roll is in [0,1).</summary>
	public string Select(string sourceId, int tier, double roll, Func<string, bool> prefer = null) =>
		Select(new[] { sourceId }, tier, roll, prefer);

	/// <summary>Union selection counts each spell once; overlapping routes use their maximum weight.</summary>
	public string Select(IEnumerable<string> sourceIds, int tier, double roll, Func<string, bool> prefer = null)
	{
		if (!double.IsFinite(roll) || roll < 0 || roll >= 1) throw new ArgumentOutOfRangeException(nameof(roll));
		var ids = new HashSet<string>(sourceIds, StringComparer.Ordinal);
		var choices = Spells.Values.Select(s => (Spell: s, Weight: s.Routes
			.Where(r => ids.Contains(r.Source) && r.Delivery == "pool" && CanAcquireFrom(s.Id, r.Source, tier, includeNativeDeath: false))
			.Select(r => r.Weight).DefaultIfEmpty(0).Max()))
			.Where(c => c.Weight > 0).ToArray();
		if (choices.Length == 0) return "";
		if (prefer != null) {
			var preferred = choices.Where(choice => prefer(choice.Spell.Id)).ToArray();
			if (preferred.Length > 0) choices = preferred;
		}
		double remaining = roll * choices.Sum(c => (double)c.Weight);
		foreach (var choice in choices) {
			remaining -= choice.Weight;
			if (remaining < 0) return choice.Spell.Id;
		}
		return choices[^1].Spell.Id;
	}
}
