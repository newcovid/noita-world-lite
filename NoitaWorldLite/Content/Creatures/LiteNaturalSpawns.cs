using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.Audio;
using Terraria.Chat;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

/// <summary>Extend Terraria's ordinary spawn pool using the shared encounter catalog.</summary>
public sealed class LiteNaturalSpawns : GlobalNPC
{
	private const ushort LegacyRoarSound = 15; // Terraria's PlayLegacySound message uses this index for SoundID.Roar.
	private static LiteSpawnCatalog _rules;
	private static readonly ConditionalWeakTable<NoitaVfs, Dictionary<string, IReadOnlyList<NativeDifficultySpawn>>> NativeSpawns = new();
	public static LiteSpawnCatalog Rules => _rules ??= LiteSpawnCatalog.Load(Encoding.UTF8.GetString(
		NoitaWorldMod.Instance.GetFileBytes("Data/LiteSpawns.json")));
	public override void Unload() => _rules = null;

	public static (IReadOnlyList<string> Events, bool PauseLite, bool ReplaceOrdinary) EvaluateEvents(
		Player player, string layer, bool inDesert, bool nearInvasion)
	{
		var environment = LiteAcquisition.EnvironmentAt(player.Center, player);
		return EvaluateEvents(player, layer, inDesert, nearInvasion, Progression.Tier(), environment.Biomes, player.wet);
	}

	private static (IReadOnlyList<string> Events, bool PauseLite, bool ReplaceOrdinary) EvaluateEvents(
		Player player, string layer, bool inDesert, bool nearInvasion, int tier, IEnumerable<string> biomes, bool wet)
	{
		string primary = PrimaryEvent(player, layer, nearInvasion);
		if (primary is "oldOnesArmy" or "pirateInvasion") return ([primary], true, false);
		bool sandstorm = layer == "surface" && inDesert && player.ZoneSandstorm;
		bool replace = primary != null && Rules.Match(tier, biomes, layer, [primary], Main.dayTime, wet)
			.Any(candidate => !candidate.Entry.Boss);
		var active = new List<string>();
		if (!replace) active.Add("none");
		if (primary != null) active.Add(primary);
		if (sandstorm && !replace) active.Add("sandstorm");
		return (active, false, replace);
	}

	private static string PrimaryEvent(Player player, string layer, bool nearInvasion)
	{
		bool surface = layer == "surface";
		if (surface && player.ZoneOldOneArmy) return "oldOnesArmy";
		if (surface && nearInvasion && Main.invasionType == InvasionID.PirateInvasion) return "pirateInvasion";
		if (surface || layer == "sky") {
			if (player.ZoneTowerSolar) return "lunarSolar";
			if (player.ZoneTowerVortex) return "lunarVortex";
			if (player.ZoneTowerNebula) return "lunarNebula";
			if (player.ZoneTowerStardust) return "lunarStardust";
		}
		if (!surface) return null;
		if (nearInvasion) {
			if (Main.invasionType == InvasionID.GoblinArmy) return "goblinArmy";
			if (Main.invasionType == InvasionID.SnowLegion) return "frostLegion";
			if (Main.invasionType == InvasionID.MartianMadness) return "martianMadness";
		}
		if (Main.dayTime) return Main.eclipse ? "eclipse" : null;
		if (Main.pumpkinMoon) return "pumpkinMoon";
		if (Main.snowMoon) return "frostMoon";
		return Main.bloodMoon ? "bloodMoon" : null;
	}

	public static IReadOnlyList<string> ActiveEvents(Player player, bool nearInvasion = false)
	{
		var environment = LiteAcquisition.EnvironmentAt(player.Center, player);
		return EvaluateEvents(player, environment.Layer, environment.Biomes.Contains("desert"),
			nearInvasion, Progression.Tier(), environment.Biomes, player.wet).Events;
	}

	public static IReadOnlyList<LiteSpawnCandidate> Candidates(int x, int y, Player player, bool wet,
		bool nearInvasion = false, bool lihzahrd = false) => Candidates(x, y, player, wet, nearInvasion, lihzahrd, out _);

	private static IReadOnlyList<LiteSpawnCandidate> Candidates(int x, int y, Player player, bool wet,
		bool nearInvasion, bool lihzahrd, out bool replaceOrdinary)
	{
		replaceOrdinary = false;
		if (!WorldGen.InWorld(x, y)) return [];
		var position = new Vector2(x * 16, y * 16);
		var environment = LiteAcquisition.EnvironmentAt(position, player);
		int tier = Progression.Tier();
		var (events, pauseLite, replace) = EvaluateEvents(player, environment.Layer, environment.Biomes.Contains("desert"),
			nearInvasion, tier, environment.Biomes, wet);
		replaceOrdinary = replace;
		if (pauseLite) return [];
		bool inTempleTile = Main.tile[x, y].WallType == WallID.LihzahrdBrickUnsafe;
		if ((lihzahrd || inTempleTile) && !(inTempleTile && tier >= 7 && events.Contains("none"))) return [];
		IEnumerable<string> biomes = inTempleTile ? ["temple"] : environment.Biomes;
		var ordinary = Rules.Match(tier, biomes, environment.Layer, events, Main.dayTime, wet);
		if (Difficulty.Mode != NoitaDifficultyMode.NewGamePlus || NoitaRuntime.Vfs is not { } vfs) return ordinary;
		string biome = inTempleTile ? "pyramid" : Difficulty.NightmareBiomeAt(position);
		if (biome == null) return ordinary;
		var cache = NativeSpawns.GetValue(vfs, _ => new(StringComparer.Ordinal));
		if (!cache.TryGetValue(biome, out var native)) cache[biome] = native = NativeNewGamePlusSpawns.Load(vfs, biome);
		return Rules.AddNativeNewGamePlus(ordinary, native, tier, environment.Layer, events, Main.dayTime, wet);
	}

	private static bool BossBusy(TWorld world, NPC spawning = null)
	{
		if (world.HasActiveEncounter) return true;
		foreach (var npc in Main.ActiveNPCs) if (npc != spawning && npc.boss) return true;
		return false;
	}

	private static int FreeSlots() => Main.npc.Take(Main.maxNPCs).Count(npc => !npc.active);

	public override void EditSpawnPool(IDictionary<int, float> pool, NPCSpawnInfo spawnInfo)
	{
		if (!Authority.Write() || !NoitaRuntime.Available || TWorld.Instance is not { } world || spawnInfo.Player == null
			|| Difficulty.CreatureSpawnsOff(spawnInfo.Player.Center)) return;
		bool bossBusy = BossBusy(world);
		bool allowHostiles = !spawnInfo.PlayerSafe && !spawnInfo.PlayerInTown;
		bool allowCritters = !bossBusy && (!spawnInfo.PlayerSafe || spawnInfo.PlayerInTown)
			&& WorldGen.InWorld(spawnInfo.SpawnTileX, spawnInfo.SpawnTileY)
			&& !Main.wallHouse[Main.tile[spawnInfo.SpawnTileX, spawnInfo.SpawnTileY].WallType];
		if (!allowHostiles && !allowCritters) return;
		var candidates = Candidates(spawnInfo.SpawnTileX, spawnInfo.SpawnTileY, spawnInfo.Player, spawnInfo.Water,
			spawnInfo.Invasion, spawnInfo.Lihzahrd, out bool replaceOrdinary);
		if (allowHostiles)
			AddToPool(candidates.Where(candidate => !candidate.Entry.Critter &&
				(!candidate.Entry.Boss || !bossBusy && (!Rules.GroupByLeader.TryGetValue(candidate.Entry.Id, out var group) ||
					FreeSlots() > group.Members.Length))), 0.25);
		if (allowCritters && !replaceOrdinary)
			AddToPool(candidates.Where(candidate => candidate.Entry.Critter), 0.08);

		void AddToPool(IEnumerable<LiteSpawnCandidate> entries, double budget)
		{
			var available = entries.Where(candidate => LiteEnemyRegistry.ForFile(candidate.Entry.File) is { } enemy &&
				NPC.CountNPCS(enemy.NpcType) < candidate.Entry.MaxAlive).ToArray();
			double scale = budget / Math.Max(budget, available.Sum(candidate => candidate.Weight));
			foreach (var candidate in available) {
				int type = LiteEnemyRegistry.ForFile(candidate.Entry.File).NpcType;
				pool[type] = (pool.TryGetValue(type, out float previous) ? previous : 0) + (float)(candidate.Weight * scale);
			}
		}
	}

	public override void SpawnNPC(int npc, int tileX, int tileY)
	{
		if (!Authority.Write() || TWorld.Instance is not { } world || (uint)npc >= Main.maxNPCs) return;
		NPC host = Main.npc[npc];
		if (!host.active || LiteEnemyRegistry.ForType(host.type) is not { } enemy) return;
		if (world.NpcEntityIfAny(host) is { SpawnOrigin: NpcSpawnOrigin.Natural or NpcSpawnOrigin.BossEncounter }) return;
		if (enemy.Entry.Routes.Length == 0) {
			host.active = false;
			return;
		}
		bool wet = WorldGen.InWorld(tileX, tileY) &&
			(Main.tile[tileX, tileY].LiquidAmount >= 128 || (tileY > 0 && Main.tile[tileX, tileY - 1].LiquidAmount >= 128));
		if (!LiteSpawnPlacement.TryResolvePlacement(enemy.Entry, enemy.Definition, tileX, tileY, wet, out var origin)) {
			host.active = false;
			return;
		}
		if (!enemy.Entry.Boss) {
			if (Initialize(host, enemy, origin, NpcSpawnOrigin.Natural)) {
				if (world.NpcEntityIfAny(host) is { } entity)
					GhostBehaviour.AttachNaturalCrystal(world, entity, origin);
				if (!enemy.Entry.Critter) LiteNightmareEncounters.OnNaturalSpawn(host, tileX, tileY);
			}
			else host.active = false;
			return;
		}
		if (BossBusy(world, host)) {
			host.active = false;
			return;
		}

		var members = EncounterMembers(enemy);
		Vector2[] origins = [origin];
		if (members.Length > 1) {
			if (FreeSlots() < members.Length - 1 || !LiteSpawnPlacement.TryResolveBossGroupPlacements(
				members.Select(member => member.Entry).ToArray(), members.Select(member => member.Definition).ToArray(), tileX, tileY, out origins)) {
				host.active = false;
				return;
			}
		}
		if (!TryStartEncounter(world, members, origins, host))
			host.active = false;
	}

	internal static bool TrySummonBossEncounter(Player player, string leaderId, out string failKey)
	{
		failKey = "Unavailable";
		if (!Authority.Write() || !NoitaRuntime.Available || TWorld.Instance is not { } world ||
			player is not { active: true, dead: false, ghost: false }) return false;
		if (LiteEnemyRegistry.All.FirstOrDefault(enemy => enemy.Entry.Id == leaderId) is not { Entry: { Boss: true, Routes.Length: > 0 } entry } boss)
			return false;
		failKey = "StageLocked";
		if (Progression.Tier() < entry.EarliestTier) return false;
		failKey = "BossActive";
		if (BossBusy(world)) return false;

		var (biomes, layer) = LiteAcquisition.EnvironmentAt(player.Center, player);
		var local = entry.Routes.Where(route => route.Layers.Contains(layer) &&
			(route.Biomes.Contains("any") || route.Biomes.Any(biomes.Contains))).ToArray();
		failKey = "WrongLocation";
		if (local.Length == 0) return false;
		string time = Main.dayTime ? "day" : "night";
		var timely = local.Where(route => layer is not ("surface" or "sky") || route.Time == "any" || route.Time == time).ToArray();
		failKey = "WrongTime";
		if (timely.Length == 0) return false;
		failKey = "WrongWater";
		if (!timely.Any(route => route.Water != "wet") && !player.wet && !LiteSpawnPlacement.HasNearbyWater(player.Center))
			return false;

		failKey = "NoSpace";
		var members = EncounterMembers(boss);
		if (FreeSlots() < members.Length || !LiteSpawnPlacement.TryResolveSummonPlacements(
			members.Select(member => member.Entry).ToArray(), members.Select(member => member.Definition).ToArray(), player.Center, out var origins))
			return false;
		failKey = "Unavailable";
		if (!TryStartEncounter(world, members, origins)) return false;

		failKey = "";
		if (Main.netMode == NetmodeID.Server) {
			NetMessage.PlayNetSound(new NetMessage.NetSoundInfo(player.Center, LegacyRoarSound, style: 0));
			ChatHelper.BroadcastChatMessage(NetworkText.FromKey(LiteBossSummons.TextPrefix + "Summoned", boss.DisplayName.ToNetworkText()),
				new Color(255, 190, 120));
		}
		else {
			SoundEngine.PlaySound(SoundID.Roar, player.Center);
			Main.NewText(Language.GetTextValue(LiteBossSummons.TextPrefix + "Summoned", boss.Name), 255, 190, 120);
		}
		return true;
	}

	private static LiteEnemyRegistry.Enemy[] EncounterMembers(LiteEnemyRegistry.Enemy leader) =>
		Rules.GroupByLeader.TryGetValue(leader.Entry.Id, out var group)
			? group.Members.Select(id => LiteEnemyRegistry.All.Single(member => member.Entry.Id == id)).Prepend(leader).ToArray()
			: [leader];

	private static bool TryStartEncounter(TWorld world, LiteEnemyRegistry.Enemy[] members, Vector2[] origins, NPC host = null)
	{
		var reserved = new List<NPC>(members?.Length ?? 0);
		if (host != null) reserved.Add(host);
		Guid encounter = Guid.Empty;
		bool initialized = false;
		try {
			if (world == null || members is not { Length: > 0 } || origins == null || origins.Length != members.Length)
				return false;
			int needed = host == null ? members.Length : members.Length - 1;
			if (FreeSlots() < needed) return false;
			for (int i = 0; i < members.Length; i++) {
				EntityDef def = world.Factory.Xml.Load(members[i].Entry.File);
				if (def == null || (members[i].Physics && !PhysicsCreature.Accepts(def))) return false;
			}
			var leader = members[0].Entry;
			encounter = world.BeginGroupEncounter(leader.Id, leader.File, members.Select(member => member.Entry.Id).ToArray());
			if (encounter == Guid.Empty) return false;
			for (int i = 0; i < members.Length; i++) {
				if (i != 0 || host == null) {
					int slot = NPC.NewNPC(new EntitySource_Misc("NoitaWorld"), (int)origins[i].X, (int)origins[i].Y, members[i].NpcType);
					if ((uint)slot >= Main.maxNPCs) return false;
					reserved.Add(Main.npc[slot]);
				}
				if (!Initialize(reserved[i], members[i], origins[i], NpcSpawnOrigin.BossEncounter, encounter)) return false;
			}
			initialized = true;
			return true;
		}
		finally {
			if (!initialized) {
				if (encounter != Guid.Empty) world?.AbortEncounter(encounter);
				foreach (var npcHost in reserved) npcHost.active = false;
			}
		}
	}

	private static bool Initialize(NPC host, LiteEnemyRegistry.Enemy enemy, Vector2 origin, NpcSpawnOrigin spawnOrigin, Guid encounter = default)
	{
		bool initialized;
		try {
			initialized = host.ModNPC switch {
				NoitaCreature creature => creature.SpawnNatural(enemy.Entry.File, origin, spawnOrigin, encounter, forceBoss: enemy.Entry.Boss),
				PhysicsCreature creature => creature.SpawnNatural(enemy.Entry.File, origin, spawnOrigin, encounter, forceBoss: enemy.Entry.Boss),
				_ => false,
			};
		}
		catch (Exception error) when (error is not OutOfMemoryException) {
			NoitaWorldMod.Instance?.Logger.Error($"Failed to initialize Noita creature '{enemy.Entry.Id}'.", error);
			return false;
		}
		if (!initialized || !host.active) return false;
		host.netUpdate = true;
		return true;
	}
}
