using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Lite;

[JsonConverter(typeof(LiteSpawnCatalog.RoleConverter))]
public enum LiteSpawnRole { Enemy, Critter, Boss, Summon, Companion }
[JsonConverter(typeof(LiteSpawnCatalog.PlacementConverter))]
public enum LiteSpawnPlacementKind { Auto, Ground, Air, Water, Burrow, WallLeft, WallRight }

public sealed class LiteSpawnRoute
{
	public int MinTier { get; init; }
	public string[] Biomes { get; init; } = Array.Empty<string>();
	public string[] Layers { get; init; } = Array.Empty<string>();
	public string[] Events { get; init; } = new[] { "none" };
	public string Time { get; init; } = "any";
	public string Water { get; init; } = "dry";
	public double Weight { get; init; }
}

public sealed class LiteSpawnEntry
{
	public string Id { get; init; } = "";
	public string Label { get; init; } = "";
	private readonly string _file = "";
	private readonly string[] _aliases = Array.Empty<string>();
	public string File { get => _file; init => _file = value == null ? null : WakArchive.Normalize(value); }
	public string IconId { get; init; } = "";
	public string[] Aliases {
		get => _aliases;
		init => _aliases = value?.Select(path => path == null ? null : WakArchive.Normalize(path)).ToArray();
	}
	public LiteSpawnRole? Role { get; init; }
	public int MaxAlive { get; init; } = 3;
	public LiteSpawnPlacementKind Placement { get; init; } = LiteSpawnPlacementKind.Auto;
	public LiteSpawnRoute[] Routes { get; init; } = Array.Empty<LiteSpawnRoute>();

	[JsonIgnore] public bool Boss => Role == LiteSpawnRole.Boss;
	[JsonIgnore] public bool Critter => Role == LiteSpawnRole.Critter;
	[JsonIgnore] public int EarliestTier => Routes.Length > 0 ? Routes.Min(r => r.MinTier) : 0;
}

public sealed class LiteBossGroup
{
	public string Leader { get; init; } = "";
	public string[] Members { get; init; } = Array.Empty<string>();
}

public sealed record LiteSpawnCandidate(LiteSpawnEntry Entry, double Weight);

/// <summary>One stable Terraria identity per native creature; variants keep their native entity definition.</summary>
public sealed class LiteSpawnCatalog
{
	private sealed class Document
	{
		public int SchemaVersion { get; init; }
		public LiteSpawnEntry[] Spawns { get; init; } = Array.Empty<LiteSpawnEntry>();
		public LiteBossGroup[] BossGroups { get; init; } = Array.Empty<LiteBossGroup>();
	}

	internal sealed class RoleConverter : JsonConverter<LiteSpawnRole>
	{
		public override LiteSpawnRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
			(reader.TokenType == JsonTokenType.String ? reader.GetString() : null) switch {
				"enemy" => LiteSpawnRole.Enemy, "critter" => LiteSpawnRole.Critter, "boss" => LiteSpawnRole.Boss,
				"summon" => LiteSpawnRole.Summon, "companion" => LiteSpawnRole.Companion,
				_ => throw new JsonException("Invalid Lite spawn role."),
			};

		public override void Write(Utf8JsonWriter writer, LiteSpawnRole value, JsonSerializerOptions options) =>
			writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
	}

	internal sealed class PlacementConverter : JsonConverter<LiteSpawnPlacementKind>
	{
		public override LiteSpawnPlacementKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
			(reader.TokenType == JsonTokenType.String ? reader.GetString() : null) switch {
				"auto" => LiteSpawnPlacementKind.Auto, "ground" => LiteSpawnPlacementKind.Ground, "air" => LiteSpawnPlacementKind.Air,
				"water" => LiteSpawnPlacementKind.Water, "burrow" => LiteSpawnPlacementKind.Burrow,
				"wallLeft" => LiteSpawnPlacementKind.WallLeft, "wallRight" => LiteSpawnPlacementKind.WallRight,
				_ => throw new JsonException("Invalid Lite spawn placement."),
			};

		public override void Write(Utf8JsonWriter writer, LiteSpawnPlacementKind value, JsonSerializerOptions options) =>
			writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
	}

	private static readonly HashSet<string> Biomes = new("forest snow jungle desert mushroom corruption crimson hallow dungeon underworld ocean temple any".Split(' '), StringComparer.Ordinal);
	private static readonly HashSet<string> Layers = new("sky surface underground cavern underworld".Split(' '), StringComparer.Ordinal);
	private static readonly HashSet<string> Events = new("none bloodMoon eclipse pumpkinMoon frostMoon goblinArmy frostLegion pirateInvasion martianMadness oldOnesArmy sandstorm lunarSolar lunarVortex lunarNebula lunarStardust".Split(' '), StringComparer.Ordinal);

	public IReadOnlyList<LiteSpawnEntry> Entries { get; }
	public IReadOnlyDictionary<string, LiteSpawnEntry> ByFile { get; }
	public IReadOnlyList<LiteBossGroup> BossGroups { get; }
	public IReadOnlyDictionary<string, LiteBossGroup> GroupByLeader { get; }
	public IReadOnlyDictionary<string, LiteBossGroup> GroupByMember { get; }

	private LiteSpawnCatalog(Document document)
	{
		if (document.SchemaVersion != 3 || document.Spawns is not { Length: > 0 } || document.BossGroups == null)
			throw new InvalidDataException("Invalid Lite natural-spawn catalog.");
		var ids = new Dictionary<string, LiteSpawnEntry>(StringComparer.Ordinal);
		var files = new Dictionary<string, LiteSpawnEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (var spawn in document.Spawns) {
			if (spawn == null || string.IsNullOrEmpty(spawn.Id) || spawn.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')
				|| string.IsNullOrEmpty(spawn.Label) || spawn.Role == null || spawn.MaxAlive is < 1 or > 20 || spawn.Boss && spawn.MaxAlive != 1
				|| spawn.Routes == null || spawn.Aliases == null || !ids.TryAdd(spawn.Id, spawn))
				throw new InvalidDataException($"Invalid or duplicate Lite spawn '{spawn?.Id}'.");

			foreach (string file in spawn.Aliases.Prepend(spawn.File)) {
				if (file == null || !file.StartsWith("data/entities/", StringComparison.OrdinalIgnoreCase) || !file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
					|| file.Contains("..") || !files.TryAdd(file, spawn))
					throw new InvalidDataException($"Invalid or duplicate Lite creature file '{file}'.");
			}
			var routes = new HashSet<(int, string, string, string, string, string, double)>();
			foreach (var route in spawn.Routes) {
				if (route == null || route.MinTier is < 0 or > 8 || !double.IsFinite(route.Weight) || route.Weight is <= 0 or > .25
					|| route.Time is not ("any" or "day" or "night") || route.Water is not ("any" or "dry" or "wet")
					|| !ValidTerms(route.Biomes, Biomes, "any") || !ValidTerms(route.Layers, Layers) || !ValidTerms(route.Events, Events, "none")
					|| !routes.Add((route.MinTier, Ordered(route.Biomes), Ordered(route.Layers), Ordered(route.Events), route.Time, route.Water, route.Weight)))
					throw new InvalidDataException($"Invalid or duplicate Lite route for '{spawn.Id}'.");
			}
		}

		var leaders = new Dictionary<string, LiteBossGroup>(StringComparer.Ordinal);
		var members = new Dictionary<string, LiteBossGroup>(StringComparer.Ordinal);
		foreach (var group in document.BossGroups) {
			if (group == null || string.IsNullOrEmpty(group.Leader) || group.Members is not { Length: > 0 }
				|| !ids.TryGetValue(group.Leader, out var leader) || !leader.Boss || leader.Routes.Length == 0 || !leaders.TryAdd(leader.Id, group))
				throw new InvalidDataException($"Invalid Lite boss group leader '{group?.Leader}'.");
			foreach (string id in group.Members) {
				if (string.IsNullOrEmpty(id) || id == leader.Id || !ids.TryGetValue(id, out var member) || !member.Boss
					|| member.Routes.Length != 0 || !members.TryAdd(id, group))
					throw new InvalidDataException($"Invalid or duplicate Lite boss group member '{id}'.");
			}
		}
		foreach (var spawn in document.Spawns) {
			bool hasRoutes = spawn.Role is not (LiteSpawnRole.Summon or LiteSpawnRole.Companion) && !members.ContainsKey(spawn.Id);
			if (hasRoutes != (spawn.Routes.Length != 0))
				throw new InvalidDataException($"Unexpected route count for Lite spawn '{spawn.Id}'.");
		}
		Entries = document.Spawns;
		ByFile = files;
		BossGroups = document.BossGroups;
		GroupByLeader = leaders;
		GroupByMember = members;
	}

	private static bool ValidTerms(string[] values, HashSet<string> allowed, string exclusive = null) =>
		values is { Length: > 0 } && values.All(allowed.Contains) && values.Distinct(StringComparer.Ordinal).Count() == values.Length
		&& (exclusive == null || values.Length == 1 || !values.Contains(exclusive));

	private static string Ordered(string[] values) => string.Join(',', values.Order(StringComparer.Ordinal));

	public static LiteSpawnCatalog Load(string json) => new(JsonSerializer.Deserialize<Document>(json,
		new JsonSerializerOptions {
			PropertyNameCaseInsensitive = true,
			UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
		}) ?? throw new InvalidDataException("Empty Lite spawn catalog."));

	private static bool Compatible(LiteSpawnRoute route, int tier, string layer, HashSet<string> active, bool day, bool wet) =>
		tier >= route.MinTier && route.Events.Any(active.Contains)
		&& (layer is not ("surface" or "sky") || route.Time == "any" || route.Time == (day ? "day" : "night"))
		&& (route.Water == "any" || (route.Water == "wet") == wet);

	public IReadOnlyList<LiteSpawnCandidate> Match(int tier, IEnumerable<string> biomes, string layer,
		IEnumerable<string> events = null, bool day = false, bool wet = false)
	{
		var known = biomes.ToHashSet(StringComparer.Ordinal);
		var active = (events ?? new[] { "none" }).ToHashSet(StringComparer.Ordinal);
		var matches = new List<LiteSpawnCandidate>();
		foreach (var entry in Entries) {
			double weight = 0;
			foreach (var route in entry.Routes)
				if (route.Layers.Contains(layer) && (route.Biomes.Contains("any") || route.Biomes.Any(known.Contains))
					&& Compatible(route, tier, layer, active, day, wet))
					weight = Math.Max(weight, route.Weight);
			if (weight > 0) matches.Add(new(entry, weight));
		}
		return matches;
	}

	public static LiteSpawnCandidate Select(IReadOnlyList<LiteSpawnCandidate> entries, double roll)
	{
		if (entries.Count == 0) return null;
		double target = Math.Clamp(roll, 0, Math.BitDecrement(1d)) * entries.Sum(entry => entry.Weight);
		foreach (var entry in entries) { target -= entry.Weight; if (target < 0) return entry; }
		return entries[^1];
	}

	/// <summary>Expert's native biome additions retain this catalog's stage, event, water and population constraints.</summary>
	public IReadOnlyList<LiteSpawnCandidate> AddNativeNewGamePlus(IReadOnlyList<LiteSpawnCandidate> ordinary,
		IReadOnlyList<NativeDifficultySpawn> native, int tier, string layer, IEnumerable<string> events, bool day, bool wet)
	{
		var active = (events ?? new[] { "none" }).ToHashSet(StringComparer.Ordinal);
		var additions = new Dictionary<string, (LiteSpawnEntry Entry, double BaseWeight, double RelativeWeight)>(StringComparer.Ordinal);
		foreach (var row in native) {
			if (!double.IsFinite(row.RelativeWeight) || row.RelativeWeight <= 0 || !ByFile.TryGetValue(row.File, out var entry)
				|| entry.Role != LiteSpawnRole.Enemy || entry.Routes.Length == 0) continue;
			// The pyramid crystal is admitted through the T7 temple gate. Its dungeon route starts at T6.
			if (row.Biome == "pyramid" && entry.Id == "hpcrystal" && tier < 7) continue;
			double weight = 0;
			foreach (var route in entry.Routes)
				if (Compatible(route, tier, layer, active, day, wet)) weight = Math.Max(weight, route.Weight);
			if (weight <= 0) continue;
			additions.TryGetValue(entry.Id, out var prior);
			additions[entry.Id] = (entry, weight, prior.RelativeWeight + row.RelativeWeight);
		}
		if (additions.Count == 0) return ordinary;
		double total = additions.Values.Sum(item => item.RelativeWeight);
		double budget = Math.Clamp(0.015 * additions.Count, 0.018, 0.060);
		var combined = ordinary.ToDictionary(candidate => candidate.Entry.Id, StringComparer.Ordinal);
		foreach (var item in additions.Values) {
			double share = budget * item.RelativeWeight / total;
			double cap = Math.Min(0.020, item.BaseWeight * 3.0);
			if (combined.TryGetValue(item.Entry.Id, out var prior)) {
				double boost = Math.Min(item.BaseWeight, share * 0.5);
				combined[item.Entry.Id] = new(item.Entry, prior.Weight + boost);
			}
			else {
				double weight = Math.Min(cap, share);
				if (weight > 0) combined[item.Entry.Id] = new(item.Entry, weight);
			}
		}
		return combined.Values.ToArray();
	}
}
