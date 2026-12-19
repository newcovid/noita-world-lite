using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoitaWorld.Core.Wand;

namespace NoitaWorld.Core.Lite;

public sealed class LiteItemRecipe
{
	public string Station { get; init; } = "";
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public string[] Stations { get; init; }
	public LiteAcquisitionIngredient[] Ingredients { get; init; } = Array.Empty<LiteAcquisitionIngredient>();
}

public sealed class LiteItemEntry
{
	public string Id { get; init; } = "";
	public string EntityFile { get; init; } = "";
	public string ModItem { get; init; } = "";
	public string Category { get; init; } = "";
	public string BossEncounter { get; init; } = "";
	public int MinTier { get; init; }
	public string NameZh { get; init; } = "";
	public string NameEn { get; init; } = "";
	public string NoteZh { get; init; } = "";
	public string NoteEn { get; init; } = "";
	public string SourceZh { get; init; } = "";
	public string SourceEn { get; init; } = "";
	public LiteItemRecipe Recipe { get; init; }
}

/// <summary>Authored ordinary-world item routes shared by native item registration, recipes, and the Wiki.</summary>
public sealed class LiteItemAcquisitionCatalog
{
	private sealed class Document
	{
		public int SchemaVersion { get; init; }
		public LiteItemEntry[] Items { get; init; } = Array.Empty<LiteItemEntry>();
	}
	public IReadOnlyDictionary<string, LiteItemEntry> Items { get; }
	public IEnumerable<string> EntityFiles => Items.Values.Where(e => e.EntityFile.Length > 0).Select(e => e.EntityFile);
	private LiteItemAcquisitionCatalog(Document data)
	{
		if (data.SchemaVersion != 1 || data.Items.Length == 0) throw new InvalidDataException("Invalid Lite item acquisition schema.");
		var items = new Dictionary<string, LiteItemEntry>(StringComparer.Ordinal);
		var outputs = new HashSet<string>(StringComparer.Ordinal);
		var encounters = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in data.Items) {
			if (string.IsNullOrWhiteSpace(item.Id) || !items.TryAdd(item.Id, item) ||
				(item.EntityFile.Length == 0) == (item.ModItem.Length == 0) ||
				!outputs.Add(item.EntityFile.Length > 0 ? item.EntityFile : item.ModItem) ||
				string.IsNullOrWhiteSpace(item.Category) || string.IsNullOrWhiteSpace(item.NoteZh) || string.IsNullOrWhiteSpace(item.NoteEn) ||
				(item.EntityFile.Length > 0 && (!item.EntityFile.StartsWith("data/entities/items/", StringComparison.Ordinal) ||
					!item.EntityFile.EndsWith(".xml", StringComparison.Ordinal) || item.EntityFile.Contains("..") || item.EntityFile.Contains('\\'))) ||
				(item.ModItem.Length > 0 && (item.NameZh.Length == 0 || item.NameEn.Length == 0)) ||
				(item.Recipe == null && (item.SourceZh.Length == 0 || item.SourceEn.Length == 0)))
				throw new InvalidDataException("Invalid Lite item acquisition entry: " + item.Id);
			if (item.Category == "boss_summon"
				? item.ModItem.Length == 0 || item.EntityFile.Length != 0 || string.IsNullOrWhiteSpace(item.BossEncounter) ||
					item.MinTier is < 3 or > 8 || item.Recipe == null || item.NameZh.Length == 0 || item.NameEn.Length == 0 ||
					!encounters.Add(item.BossEncounter)
				: item.BossEncounter != "" || item.MinTier != 0)
				throw new InvalidDataException("Invalid Lite boss summon entry: " + item.Id);
			if (item.Recipe is { } recipe && (recipe.Ingredients.Length == 0 ||
				recipe.Ingredients.Any(i => string.IsNullOrWhiteSpace(i.Item) || i.Stack <= 0) ||
				recipe.Ingredients.Any(i => i.Alternatives != null && (i.Alternatives.Length == 0 ||
					i.Alternatives.Any(string.IsNullOrWhiteSpace) ||
					i.Alternatives.Distinct(StringComparer.Ordinal).Count() != i.Alternatives.Length ||
					!i.Alternatives.Contains(i.Item, StringComparer.Ordinal))) ||
				(recipe.Stations != null && (recipe.Stations.Length == 0 ||
					recipe.Stations.Any(string.IsNullOrWhiteSpace) ||
					recipe.Stations.Distinct(StringComparer.Ordinal).Count() != recipe.Stations.Length ||
					(recipe.Station.Length > 0 && !recipe.Stations.Contains(recipe.Station, StringComparer.Ordinal)))) ||
				recipe.Ingredients.Select(i => i.Item).Distinct(StringComparer.Ordinal).Count() != recipe.Ingredients.Length))
				throw new InvalidDataException("Invalid Lite item recipe: " + item.Id);
		}
		Items = items;
	}
	public static LiteItemAcquisitionCatalog Load(string json) => new(JsonSerializer.Deserialize<Document>(json,
		new JsonSerializerOptions { PropertyNameCaseInsensitive = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
		?? throw new InvalidDataException("Empty Lite item acquisition document."));
}
