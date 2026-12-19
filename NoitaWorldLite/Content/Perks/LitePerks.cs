using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

internal sealed record PerkRoute(string Id, string Carrier, int Tier, string Ingredient, int Count, string Station, string Enemy = null);

internal static class LitePerks
{
	private static PerkRoute[] _routes;

	internal static bool CanAcquire(string id) => DifficultyAcquisitionScripts.CanAcquirePerk(id, Difficulty.Mode == NoitaDifficultyMode.Nightmare);

	internal static PerkRoute[] AccessoryPool(int tier) => _routes.Where(r => r.Carrier == "accessory" && r.Tier <= tier && CanAcquire(r.Id)).ToArray();

	internal static Item Create(string id) => ModContent.TryFind(NoitaWorldMod.Instance.Name, "Perk_" + id, out ModItem item) ? new Item(item.Type) : null;
	internal static PerkInfo Definition(string id) => ModContent.TryFind(NoitaWorldMod.Instance.Name, "Perk_" + id, out ModItem item)
		? (item as LitePerkItem)?.Definition : null;

	internal static void Register(Mod mod)
	{
		var native = PerkCatalog.Load(NoitaRuntime.Vfs);
		// Keep reflection metadata for these mod types out of the process-wide default cache.
		var json = new JsonSerializerOptions { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
		var routes = mod.GetFileNames()
			.Where(file => file == "Data/LitePerks.json" || file.StartsWith("Data/Perks/", StringComparison.Ordinal) && file.EndsWith(".json", StringComparison.Ordinal))
			.OrderBy(file => file, StringComparer.Ordinal)
			.SelectMany(file => JsonSerializer.Deserialize<PerkRoute[]>(mod.GetFileBytes(file), json)
				?? throw new InvalidDataException($"Empty Lite perk route file: {file}")).ToArray();
		if (routes is not { Length: > 0 } || routes.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != routes.Length)
			throw new InvalidDataException("Lite perk routes must have unique IDs");
		using var spawnDocument = JsonDocument.Parse(mod.GetFileBytes("Data/LiteSpawns.json"));
		var enemyIds = spawnDocument.RootElement.GetProperty("spawns").EnumerateArray()
			.Select(row => row.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);
		_routes = routes;
		foreach (PerkRoute route in routes) {
			if (!native.TryGetValue(route.Id, out PerkInfo perk) || route.Carrier is not ("accessory" or "consumable" or "wand-craft" or "world-use" or "summon") || route.Tier is < 0 or > 8 ||
				(route.Enemy != null ? !enemyIds.Contains(route.Enemy) : route.Count < 1 ||
					!ItemID.Search.TryGetId(route.Ingredient, out _) || !TileID.Search.TryGetId(route.Station, out _)))
				throw new InvalidDataException($"Invalid Lite perk route: {route.Id}");
			mod.AddContent(new LitePerkItem(perk, route));
		}
	}
}
