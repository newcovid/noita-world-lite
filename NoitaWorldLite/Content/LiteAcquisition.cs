using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Wand;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.Utilities;

namespace NoitaWorld.Content;

/// <summary>Terraria source matching and item creation for the shared Lite acquisition catalog.</summary>
public sealed class LiteAcquisition : ModSystem
{
	private static LiteAcquisitionCatalog _rules;
	private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);
	private static readonly Dictionary<string, (bool Card, bool Wand)> NativeBossDeliveries = new(StringComparer.Ordinal);
	private static readonly Queue<(long Frame, Action Settle)> NativeBossRewards = new();
	public static LiteAcquisitionCatalog Rules => _rules ??= LiteAcquisitionCatalog.Load(
		Encoding.UTF8.GetString(NoitaWorldMod.Instance.GetFileBytes("Data/LiteAcquisition.json")));
	public override void PostSetupContent()
	{
		Rules.Validate(NoitaRuntime.Catalog.All.Select(a => a.Id));
		foreach (var family in Rules.Families.Values) {
			foreach (string id in family.NpcTypes) if (id != "Any") NPCID.Search.GetId(id);
			foreach (string file in family.NoitaEntities)
				if (LiteEnemyRegistry.ForFile(file) is not { Entry: { Role: LiteSpawnRole.Enemy, Routes.Length: > 0 } })
					throw new InvalidDataException($"Family '{family.Id}' requires a registered ordinary enemy entity: '{file}'.");
		}
		foreach (var source in Rules.Sources.Values) {
			foreach (string file in source.NoitaEntities) {
				var registered = LiteEnemyRegistry.ForFile(file);
				if (registered == null || source.Kind == "boss" && registered.Entry.Role != LiteSpawnRole.Boss)
					throw new InvalidDataException($"Source '{source.Id}' refers to an invalid Noita entity: '{file}'.");
			}
			foreach (string id in source.NpcTypes) if (id != "Any") NPCID.Search.GetId(id);
			foreach (string id in source.ItemTypes) if (id != "Any") ItemID.Search.GetId(id);
			if (source.ShopNpc.Length > 0) NPCID.Search.GetId(source.ShopNpc);
			if (source.Station.Length > 0) TileID.Search.GetId(source.Station);
		}
	}
	public override void Unload() { _rules = null; Noted.Clear(); OnWorldUnload(); }
	public override void OnWorldUnload()
	{
		NativeBossDeliveries.Clear();
		NativeBossRewards.Clear();
	}

	internal static void QueueNativeBossReward(Action settle)
	{
		if (TWorld.Instance is { } world) NativeBossRewards.Enqueue((world.Frame, settle));
	}

	public override void PostUpdateEverything()
	{
		// Native death outputs are converted in TWorld.Tick, including deaths that occur during its entity batch.
		if (TWorld.Instance is not { } world) return;
		while (NativeBossRewards.TryPeek(out var reward) && reward.Frame < world.FrameCounter) {
			NativeBossRewards.Dequeue();
			reward.Settle();
		}
	}

	public static (HashSet<string> Biomes, string Layer) EnvironmentAt(Vector2 position, Player player = null)
	{
		int x = Math.Clamp((int)(position.X / 16), 1, Main.maxTilesX - 2);
		int y = Math.Clamp((int)(position.Y / 16), 1, Main.maxTilesY - 2);
		string layer = y > Main.UnderworldLayer ? "underworld" : y > Main.rockLayer ? "cavern"
			: y > Main.worldSurface ? "underground" : y < Main.worldSurface * 0.35 ? "sky" : "surface";
		var biomes = new HashSet<string>(StringComparer.Ordinal);
		if (player != null) {
			if (player.ZoneSnow) biomes.Add("snow");
			if (player.ZoneJungle) biomes.Add("jungle");
			if (player.ZoneDesert || player.ZoneUndergroundDesert) biomes.Add("desert");
			if (player.ZoneGlowshroom) biomes.Add("mushroom");
			if (player.ZoneCorrupt) biomes.Add("corruption");
			if (player.ZoneCrimson) biomes.Add("crimson");
			if (player.ZoneHallow) biomes.Add("hallow");
		}
		else {
			int snow = 0, jungle = 0, desert = 0, mushroom = 0, corrupt = 0, crimson = 0, hallow = 0;
			void Sample(int tx, int ty)
			{
				if (!WorldGen.InWorld(tx, ty) || !Main.tile[tx, ty].HasTile) return;
				ushort type = Main.tile[tx, ty].TileType;
				snow += TileID.Sets.SnowBiome[type]; jungle += TileID.Sets.JungleBiome[type];
				desert += TileID.Sets.SandBiome[type]; mushroom += TileID.Sets.MushroomBiome[type];
				if (TileID.Sets.Corrupt[type]) corrupt++;
				if (TileID.Sets.Crimson[type]) crimson++;
				if (TileID.Sets.Hallow[type]) hallow++;
			}
			void AddBiomes(int threshold)
			{
				if (snow >= threshold) biomes.Add("snow");
				if (jungle >= threshold) biomes.Add("jungle");
				if (desert >= threshold) biomes.Add("desert");
				if (mushroom >= threshold) biomes.Add("mushroom");
				if (corrupt >= threshold) biomes.Add("corruption");
				if (crimson >= threshold) biomes.Add("crimson");
				if (hallow >= threshold) biomes.Add("hallow");
			}

			for (int dx = -19; dx <= 19; dx += 2) for (int dy = -19; dy <= 19; dy += 2)
				Sample(x + dx, y + dy);
			AddBiomes(8);
			if (biomes.Count == 0 && layer is "surface" or "underground" or "cavern") {
				snow = jungle = desert = mushroom = corrupt = crimson = hallow = 0;
				for (int dx = -8; dx <= 8; dx += 4) {
					int tx = x + dx;
					for (int ty = y; ty < y + 32; ty++) {
						if (!WorldGen.InWorld(tx, ty)) continue;
						Tile tile = Main.tile[tx, ty];
						if (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]) continue;
						for (int depth = 0; depth < 4; depth++) Sample(tx, ty + depth);
						break;
					}
				}
				AddBiomes(6);
			}
		}
		ushort wall = Main.tile[x, y].WallType;
		if (Main.wallDungeon[wall]) biomes.Add("dungeon");
		if (wall == WallID.LihzahrdBrickUnsafe) biomes.Add("temple");
		if (layer == "underworld") biomes.Add("underworld");
		if ((x < 380 || x > Main.maxTilesX - 380) && layer is "surface" or "underground") biomes.Add("ocean");
		if (biomes.Count == 0) biomes.Add("forest");
		return (biomes, layer);
	}

	public static LiteAcquisitionSource Match(string kind, Vector2 position, NPC npc = null, int itemType = 0,
		int shopNpc = 0, Player player = null, int? tier = null, string noitaEntityFile = null)
	{
		int stage = tier ?? Progression.Tier();
		string canonicalBossFile = kind == "boss" ? CanonicalNoitaBossFile(npc, noitaEntityFile) : "";
		bool namedBoss = IsNamedNoitaBoss(canonicalBossFile);
		var candidates = Rules.Sources.Values.Where(source => source.Kind == kind && stage >= source.MinTier &&
			(!namedBoss || source.NoitaEntities.Contains(canonicalBossFile)) &&
			(source.ShopNpc.Length == 0 || NPCID.Search.GetId(source.ShopNpc) == shopNpc) &&
			IdentityMatches(source, npc, itemType, canonicalBossFile) &&
			(source.Family.Length == 0 || npc != null && FamilyMatches(source.Family, npc))).ToArray();
		if (candidates.Length == 0) return null;
		var environment = candidates.Any(source => source.Biomes.Length > 0 || source.Layers.Length > 0)
			? EnvironmentAt(position, player) : (Biomes: new HashSet<string>(), Layer: "");
		var matches = candidates.Where(source => (source.Biomes.Length == 0 || source.Biomes.Any(environment.Biomes.Contains)) &&
			(source.Layers.Length == 0 || source.Layers.Contains(environment.Layer)));
		var ordered = kind == "enemy"
			? matches.OrderByDescending(source => source.Family.Length > 0 ? 1 : 0).ThenByDescending(source => source.Priority)
			: matches.OrderByDescending(source => source.Priority);
		return ordered.ThenBy(source => source.Id, StringComparer.Ordinal)
			.FirstOrDefault(source => Rules.GetPool(source.Id, stage).Count > 0);
	}

	private static bool IdentityMatches(LiteAcquisitionSource source, NPC npc, int itemType, string canonicalBossFile)
	{
		bool hasIdentity = source.NpcTypes.Length > 0 || source.ItemTypes.Length > 0 || source.NoitaEntities.Length > 0;
		return !hasIdentity ||
			npc != null && source.NpcTypes.Any(id => MatchesNpcId(id, npc)) ||
			itemType > 0 && source.ItemTypes.Any(id => id == "Any" || ItemID.Search.GetId(id) == itemType) ||
			canonicalBossFile.Length > 0 && source.NoitaEntities.Contains(canonicalBossFile);
	}

	private static bool MatchesNpcId(string name, NPC npc) =>
		name == "Any" || (NPCID.Search.GetId(name) is int id && (id < 0 ? npc.netID == id : npc.type == id));

	private static string NoitaFile(NPC npc) =>
		(npc?.ModNPC switch { NoitaCreature n => n.File, PhysicsCreature p => p.File, _ => null }) ?? "";

	internal static string CanonicalNoitaBossFile(NPC npc, string explicitFile = null)
	{
		string raw = !string.IsNullOrEmpty(explicitFile) ? explicitFile
			: npc?.ModNPC is NoitaCreature { IsSkyApparition: true } ? TWorld.SkyBossFile : NoitaFile(npc);
		return LiteEnemyRegistry.ForFile(raw)?.Entry.File ?? raw;
	}

	private static bool IsNamedNoitaBoss(string canonicalFile) => canonicalFile.Length > 0 &&
		Rules.Sources.Values.Any(s => s.Kind == "boss" && s.NoitaEntities.Contains(canonicalFile));

	private static bool FamilyMatches(string id, NPC npc)
	{
		var family = Rules.Families[id];
		if (family.NpcTypes.Length == 0 && family.NoitaEntities.Length == 0) return true;
		if (family.NpcTypes.Any(name => MatchesNpcId(name, npc))) return true;
		string raw = NoitaFile(npc);
		if (!raw.StartsWith("data/entities/animals/", StringComparison.Ordinal)) return false;
		return family.NoitaEntities.Contains(LiteEnemyRegistry.ForFile(raw)?.Entry.File ?? raw);
	}

	internal static bool IsEligibleEnemyDrop(NPC npc)
	{
		if (npc == null || TWorld.IsTargetProxy(npc) || npc.friendly || npc.townNPC || npc.CountsAsACritter || NPCID.Sets.CountsAsCritter[npc.type] ||
			npc.lifeMax <= 5 || npc.SpawnedFromStatue || RuntimeTestHooks.IsDummy(npc))
			return false;
		bool eater = npc.type is NPCID.EaterofWorldsHead or NPCID.EaterofWorldsBody or NPCID.EaterofWorldsTail;
		if (!eater && npc.realLife >= 0 && npc.realLife != npc.whoAmI) return false;
		if (npc.boss) return true;
		string raw = NoitaFile(npc);
		if (raw.StartsWith("data/entities/misc/", StringComparison.Ordinal)) return false;
		if (LiteEnemyRegistry.ForFile(raw)?.Entry.Role is LiteSpawnRole.Critter or LiteSpawnRole.Companion or LiteSpawnRole.Summon)
			return false;
		return TWorld.Instance?.NpcEntityIfAny(npc)?.SpawnOrigin != NpcSpawnOrigin.PlayerOwned;
	}

	public static Item Card(LiteAcquisitionSource source, UnifiedRandom random, int? tier = null) => source == null ? null :
		Progression.SpellItemFor(Rules.Select(source.Id, tier ?? Progression.Tier(), random.NextDouble()));
	public static IEnumerable<Item> Rewards(LiteAcquisitionSource source, Vector2 position, UnifiedRandom random,
		bool cards = true, bool wand = true, int? tier = null, bool clientProcedural = false)
	{
		if (source == null) yield break;
		int stage = tier ?? Progression.Tier(), rewardStage = Math.Max(stage, source.RewardTier);
		if (wand && random.NextDouble() < source.WandChance) {
			int level = source.Kind == "boss" ? Progression.BossLevel(rewardStage) : Progression.NoitaLevel(rewardStage, position);
			int sx = random.Next(100_000), sy = random.Next(100_000);
			Item item = clientProcedural
				? Progression.ProceduralWand(sx, sy, level, better: source.Kind == "boss", sourceId: source.Id, tier: stage)
				: Progression.RandomWand(new Vector2(sx, sy), level, better: source.Kind == "boss", exactSeed: true, sourceId: source.Id, rewardTier: stage);
			if (item?.ModItem is NoitaWand found) {
				found.GroundPickupNoticePending = source.Kind is "boss" or "enemy";
				yield return item;
			}
		}
		if (cards && random.NextDouble() < source.Chance)
			for (int i = 0, count = random.Next(source.MinCount, source.MaxCount + 1); i < count; i++)
				if (Card(source, random, stage) is { } item) yield return item;
	}

	public static void AddRecipes(SpellItem item)
	{
		if (!Rules.Spells.TryGetValue(item.Action.Id, out var entry)) return;
		foreach (var route in entry.Routes) {
			var source = Rules.Sources[route.Source];
			if (source.Kind != "craft") continue;
			Recipe recipe = item.CreateRecipe();
			foreach (var ingredient in route.Ingredients) {
				int type = ingredient.Item.StartsWith("Spell_", StringComparison.Ordinal)
					? ModContent.Find<ModItem>(NoitaWorldMod.Instance.Name + "/" + ingredient.Item).Type
					: ItemID.Search.GetId(ingredient.Item);
				recipe.AddIngredient(type, ingredient.Stack);
			}
			if (source.Station.Length > 0) recipe.AddTile(TileID.Search.GetId(source.Station));
			if (entry.DisableDecraft) recipe.DisableDecraft();
			int required = Math.Max(entry.Tier, source.MinTier);
			if (required > 0) {
				string label = Rules.Stages.First(s => s.Rank == required).Label;
				recipe.AddCondition(new Condition(Language.GetOrRegister($"Mods.NoitaWorldLite.Acquisition.Stage{required}", () => label),
					() => Progression.Tier() >= required));
			}
			recipe.Register();
		}
	}

	private const string AcquiredTag = "lite_acquired_inventory", PendingTag = "lite_acquisition_pending", SourcePrefix = "lite_acquisition_source:";
	private const string BlockedTag = "lite_acquisition_blocked", NightmareWandTag = "lite_nightmare_wand", EncounterPrefix = "lite_boss_encounter:";
	internal static void PreserveNative(NoitaEntity entity)
	{
		if (!entity.HasTag(PendingTag) && (Pickups.IsWand(entity) || entity.First("ItemActionComponent", true) != null)) entity.Tags.Add(AcquiredTag);
		foreach (NoitaEntity child in entity.Children) PreserveNative(child);
	}
	private static string TagValue(NoitaEntity entity, string prefix) =>
		entity?.Tags.FirstOrDefault(tag => tag.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];

	internal static string NativeSource(NoitaEntity entity) => entity?.HasTag(NightmareWandTag) == true ? null : TagValue(entity, SourcePrefix);

	internal static Item NativeWand(GeneratedWand native, NoitaEntity entity)
	{
		if (native == null || entity?.HasTag(BlockedTag) == true) return null;
		int stage = Progression.Tier();
		string sourceId = NativeSource(entity);
		if (entity?.HasTag(AcquiredTag) != true &&
			sourceId != null &&
			Rules.Sources.TryGetValue(sourceId, out var source) &&
			source.Kind == "boss") {
			int maxLevel = Progression.BossLevel(Math.Max(stage, source.RewardTier));
			if (native.Level > maxLevel && NoitaRuntime.Available && NoitaRuntime.Catalog != null)
				native = ClampNativeBossWand(native, entity, maxLevel);
		}
		var item = NoitaWand.Create(native, stage, id => NativeAllowed(id, entity));
		((NoitaWand)item.ModItem).LiteSource = sourceId;
		return item;
	}

	private static GeneratedWand ClampNativeBossWand(GeneratedWand native, NoitaEntity entity, int maxLevel)
	{
		uint worldSeed = unchecked((uint)Main.worldID);
		int ngPlus = Difficulty.Mode == NoitaDifficultyMode.NewGamePlus ? 1 : 0;
		double sx = entity.X + entity.Id * 17d;
		double sy = entity.Y + entity.Id * 31d;
		GeneratedWand clamped = ProceduralWandBuilder.Generate(
			Core.Lua.WandSpriteScript.Specs(NoitaRuntime.Vfs),
			NoitaRuntime.Catalog,
			worldSeed,
			maxLevel,
			better: true,
			sx,
			sy,
			ngPlus,
			forceUnshuffle: !native.Stats.Shuffle,
			populateCards: false);
		if (clamped == null) return native;
		clamped.Stats.AlwaysCasts.AddRange(native.Stats.AlwaysCasts);
		for (int i = 0; i < native.Spells.Count && clamped.Spells.Count < clamped.Stats.Capacity; i++) {
			string spellId = native.Spells[i];
			if (!NativeAllowed(spellId, entity)) continue;
			clamped.Spells.Add(spellId);
			if (i < native.SpellUses.Count) clamped.SpellUses.Add(native.SpellUses[i]);
		}
		return clamped;
	}

	internal static void MarkNightmareWand(NoitaEntity wand)
	{
		wand.Tags.Add(PendingTag);
		wand.Tags.Add(NightmareWandTag);
		foreach (NoitaEntity child in wand.Children) MarkNightmareWand(child);
	}

	internal static void TrackNative(NoitaEntity entity, NoitaEntity origin)
	{
		if (entity == null || entity.HasTag(AcquiredTag)) return;
		entity.Tags.Add(PendingTag);
		if (origin == null) return;
		if (origin.HasTag(BlockedTag)) {
			entity.Tags.Add(BlockedTag);
			return;
		}
		if (entity.HasTag(BlockedTag)) return;
		if (origin.HasTag(NightmareWandTag) || entity.HasTag(NightmareWandTag)) {
			entity.Tags.Add(NightmareWandTag);
			return;
		}
		string encounter = TagValue(entity, EncounterPrefix);
		if (encounter == null && TagValue(origin, EncounterPrefix) is { } inheritedEncounter) {
			encounter = inheritedEncounter;
			entity.Tags.Add(EncounterPrefix + encounter);
		}
		string source = NativeSource(entity);
		if (source == null && NativeSource(origin) is { } inheritedSource) {
			source = inheritedSource;
			entity.Tags.Add(SourcePrefix + source);
		}

		origin = origin.First<ProjectileBehaviour>()?.Shooter ?? origin;
		if (origin.Root is not NpcProxy proxy) return;
		NPC npc = proxy.Npc;
		if (!npc.boss) {
			if (!IsEligibleEnemyDrop(npc)) entity.Tags.Add(BlockedTag);
			else if (source == null && Match("enemy", npc.Center, npc: npc) is { } enemySource)
				entity.Tags.Add(SourcePrefix + enemySource.Id);
			return;
		}

		string canonical = CanonicalNoitaBossFile(npc);
		var bossSource = Match("boss", npc.Center, npc: npc, noitaEntityFile: canonical);
		if (bossSource == null) {
			if (IsNamedNoitaBoss(canonical)) entity.Tags.Add(BlockedTag);
			return;
		}
		if (source == null) entity.Tags.Add(SourcePrefix + bossSource.Id);
		if (encounter == null) entity.Tags.Add(EncounterPrefix + EncounterKey(proxy));
	}

	private static string EncounterKey(NpcProxy proxy) =>
		proxy is { EncounterId: var encounter } && encounter != Guid.Empty ? encounter.ToString("N")
			: proxy is { PersistentId: var id } && id != Guid.Empty ? id.ToString("N") : proxy?.Id.ToString() ?? "";

	internal static bool TryResolveNoitaBossCompletion(NPC npc, out string encounterKey, out string canonicalFile)
	{
		encounterKey = canonicalFile = "";
		if (!TWorld.TryGetNoitaBossDeathReceipt(npc, out var receipt) || receipt.State != NoitaBossDeathState.Completed)
			return false;
		encounterKey = receipt.EncounterId != Guid.Empty ? receipt.EncounterId.ToString("N") : "";
		canonicalFile = receipt.CanonicalFile;
		return true;
	}

	internal static void RecordNativeBossDelivery(NoitaEntity entity, bool card = false, bool wand = false)
	{
		if (TagValue(entity, EncounterPrefix) is not { } key) return;
		var previous = NativeBossDeliveries.GetValueOrDefault(key);
		NativeBossDeliveries[key] = (previous.Card || card, previous.Wand || wand);
	}

	internal static (bool Card, bool Wand) TakeNativeBossDelivery(string encounterKey) =>
		NativeBossDeliveries.Remove(encounterKey, out var delivered) ? delivered : default;

	internal static void TrackInventory(NoitaEntity owner)
	{
		foreach (NoitaEntity child in owner.Children) { TrackNative(child, owner); TrackInventory(child); }
	}
	internal static void PreservePlayerCopy(NoitaEntity card, string id, NoitaEntity actor)
	{
		actor = actor?.First<ProjectileBehaviour>()?.Shooter ?? actor;
		if (actor?.Root is PlayerProxy owner && Owns(owner.Player, id)) card.Tags.Add(AcquiredTag);
	}
	internal static bool NativeAllowed(string id, NoitaEntity entity = null)
	{
		if (entity?.HasTag(AcquiredTag) == true) return true;
		if (entity?.HasTag(BlockedTag) == true) return false;
		int stage = Progression.Tier();
		if (entity?.HasTag(NightmareWandTag) == true) return Rules.CanAcquireOnNightmareWand(id, stage);
		if (NativeSource(entity) is { } source) {
			bool allowed = Rules.CanAcquireFrom(id, source, stage, includeNativeDeath: true);
			if (!allowed && Noted.Add(source + ":" + id))
				NoitaWorldMod.Instance.Logger.Info($"Lite acquisition: native item {id} is outside source {source} at world stage {stage}.");
			return allowed;
		}
		if (Rules.CanAcquire(id, stage)) {
			if (Noted.Add("native:" + id)) NoitaWorldMod.Instance.Logger.Info($"Lite acquisition: native script item {id} uses the world-stage route at stage {stage}.");
			return true;
		}
		if (Noted.Add(id)) NoitaWorldMod.Instance.Logger.Info($"Lite acquisition: newly generated native spell {id} is unavailable at world stage {stage}.");
		return false;
	}

	private static bool Owns(Player player, string id) => player.inventory.Concat(player.bank.item).Concat(player.bank2.item)
		.Concat(player.bank3.item).Concat(player.bank4.item).Concat(player.whoAmI == Main.myPlayer ? new[] { Main.mouseItem } : Array.Empty<Item>())
		.Any(item => item.ModItem is SpellItem card && card.Action.Id == id || item.ModItem is NoitaWand wand &&
			(wand.State.Slots.Any(slot => slot?.ActionId == id) || wand.State.Stats.AlwaysCasts.Contains(id)));
}
