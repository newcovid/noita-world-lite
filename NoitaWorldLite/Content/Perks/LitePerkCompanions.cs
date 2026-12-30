using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkCompanions : ModPlayer
{
	private const string NativePerks = "data/entities/misc/perks/";
	private const string Rats = "PLAGUE_RATS", Revenge = "REVENGE_RATS", VomitRats = "VOMIT_RATS", Fungus = "CORDYCEPS",
		DeathGhost = "DEATH_GHOST", Homunculus = "HOMUNCULUS";
	private const string RatFile = NativePerks + "plague_rats_rat.xml";
	private sealed record Companion(NoitaEntity Actor, string Perk, long Until);
	private static readonly ConditionalWeakTable<NoitaEntity, Player> Owners = new();
	private readonly List<Companion> _companions = new();
	private readonly Dictionary<string, ulong> _recentRegions = new(StringComparer.Ordinal);
	private string _observedRegion;
	private ulong _revengeAfter, _nextRegionCheck;
	private bool Has(string perk) => LitePerkEcology.Has(Player, perk);
	internal int ActiveCompanions(string perk) => _companions.Count(c => c.Perk == perk && c.Actor.Alive);

	internal static Player OwnerOf(NoitaEntity source)
	{
		if (source == null) return null;
		NoitaEntity root = source.Root;
		if (!Owners.TryGetValue(root, out Player owner) && root.First<ProjectileBehaviour>(true)?.Shooter is { } shooter)
			Owners.TryGetValue(shooter.Root, out owner);
		return owner is { active: true, dead: false } && Main.player[owner.whoAmI] == owner ? owner : null;
	}

	internal static bool IsSummonDamage(NoitaEntity source) => source != null &&
		(source.HasTag("lite_perk_companion") || source.Root.HasTag("lite_perk_companion") ||
			source.Root.First<ProjectileBehaviour>(true)?.Shooter?.Root.HasTag("lite_perk_companion") == true);

	internal static void BindMinion(NoitaEntity actor, Player player)
	{
		actor.Tags.Add("lite_perk_companion");
		Owners.Add(actor, player);
	}

	internal static bool TryGetMinionAttackTarget(Player owner, Vector2 fromWorld, float detectionRangeWorld, out NPC target)
	{
		target = null;
		if (owner is not { active: true, dead: false, HasMinionAttackTargetNPC: true })
			return false;
		int index = owner.MinionAttackTargetNPC;
		if ((uint)index >= (uint)Main.maxNPCs)
			return false;
		NPC designated = Main.npc[index];
		if (!designated.active || designated.life <= 0 || designated.friendly || designated.dontTakeDamage || !designated.CanBeChasedBy())
			return false;
		float distSq = Vector2.DistanceSquared(designated.Center, fromWorld);
		if (!NpcControlPolicy.IsWithinMinionWhipRange(distSq, detectionRangeWorld))
			return false;
		target = designated;
		return true;
	}

	internal static bool RatPacified(NoitaEntity source, Player player)
	{
		if (!HasRatPeace(player) || source == null) return false;
		var actor = source.Root.First<ProjectileBehaviour>(true)?.Shooter?.Root ?? source.Root;
		return actor.HasTag("rat");
	}

	internal static bool HasRatPeace(Player player) => RatPerks(player) != 0;

	private static int RatPerks(Player player) =>
		(LitePerkEcology.Has(player, Rats) ? 1 : 0) + (LitePerkEcology.Has(player, Revenge) ? 1 : 0) +
		(LitePerkEcology.Has(player, VomitRats) ? 1 : 0);

	public override void OnHurt(Player.HurtInfo info)
	{
		if (!Authority.Write() || info.Damage <= 0 || info.PvP || !Has(Revenge) || !HostileHit(info) ||
			Main.GameUpdateCount < _revengeAfter || TWorld.Instance is not { } world) return;
		_revengeAfter = Main.GameUpdateCount + 30;
		for (int i = 0; i < 2; i++)
			if (Main.rand.NextBool(3)) SpawnRat(world, Revenge, Player.Center, 3);
	}

	private static bool HostileHit(Player.HurtInfo hit)
	{
		if (Damage.HurtSource is { } source) return Damage.OwnerOf(source) == null &&
			(TerrainProtection.FromEnemy(source) || source.Root is NpcProxy { Npc.friendly: false });
		var reason = hit.DamageSource;
		int npc = reason.SourceNPCIndex, shot = reason.SourceProjectileLocalIndex;
		return (uint)npc < Main.maxNPCs && Main.npc[npc] is { active: true, friendly: false, townNPC: false } ||
			(uint)shot < Main.maxProjectiles && Main.projectile[shot] is { active: true, hostile: true, friendly: false };
	}

	internal void OnEnemyDeath(NPC npc)
	{
		if (TWorld.Instance is not { } world || Vector2.DistanceSquared(Player.Center, npc.Center) > MathF.Pow(240 * NoitaScale.Px, 2)) return;
		if (Has(Rats) && Main.rand.NextBool()) SpawnRat(world, Rats, npc.Center, 4);
		if (Has(Fungus) && Main.rand.NextBool()) SpawnCreature(world, Fungus, NativePerks + "fungus.xml", npc.Center, 4, 1200);
		if (Has(DeathGhost) && ActiveCompanions(DeathGhost) < 4) SpawnDeathGhost(world, npc.Center);
	}

	private void SpawnRat(TWorld world, string perk, Vector2 at, int limit)
		=> SpawnCreature(world, perk, RatFile, at, limit, 1200);

	internal static NoitaEntity SpawnNativeRat(TWorld world, Player owner, float x, float y)
	{
		// The rat's synchronous on-added Lua subtracts four HP when the pickup counter is zero.
		// Supply only this wearer's active rat effects for that native initializer.
		const string counter = "RAT_PERK_TOTAL_COUNT";
		bool had = world.Globals.TryGetValue(counter, out string previous);
		world.Globals[counter] = Math.Max(1, RatPerks(owner)).ToString(System.Globalization.CultureInfo.InvariantCulture);
		try { return Runtime.Creatures.Spawn(world, RatFile, x, y, charmed: true); }
		finally {
			if (had) world.Globals[counter] = previous;
			else world.Globals.Remove(counter);
		}
	}

	private NoitaEntity SpawnCreature(TWorld world, string perk, string path, Vector2 at, int limit, int lifetime)
	{
		if (ActiveCompanions(perk) >= limit) return null;
		float x = at.X / NoitaScale.Px, y = at.Y / NoitaScale.Px;
		var creature = path == RatFile ? SpawnNativeRat(world, Player, x, y) : Runtime.Creatures.Spawn(world, path, x, y, charmed: true);
		if (creature == null)
			return null;
		if (creature.First("ItemChestComponent", true) is { } loot) loot.Enabled = false;
		Bind(creature, perk, world.Frame + lifetime);
		return creature;
	}

	private void Bind(NoitaEntity actor, string perk, long until)
	{
		BindMinion(actor, Player);
		_companions.Add(new(actor, perk, until));
	}

	private void SpawnDeathGhost(TWorld world, Vector2 at)
	{
		if (world.Factory.Create(world, NativePerks + "death_ghost.xml", at.X / NoitaScale.Px, at.Y / NoitaScale.Px) is not { } spirit) return;
		Bind(spirit, DeathGhost, world.Frame + 1800);
		// The original death script raises base area damage to .09 with one pickup.
		foreach (NoitaEntity actor in spirit.Children.Prepend(spirit))
			if (actor.First<AreaDamageBehaviour>(true) is { } area) {
				area.Set("entities_with_tag", "enemy");
				area.Set("damage_per_frame", .09f);
			}
		world.Activate(spirit);
	}

	public override void PostUpdate()
	{
		if (!Authority.Write() || TWorld.Instance is not { } world) return;
		for (int i = _companions.Count - 1; i >= 0; i--) {
			var summon = _companions[i];
			if (summon.Actor.Alive && !summon.Actor.Dying && (summon.Actor is not NpcProxy np || np.Npc.active) &&
				world.Frame < summon.Until && Has(summon.Perk)) {
				DirectCompanionTarget(world, summon.Actor);
				continue;
			}
			Remove(world, summon.Actor);
			_companions.RemoveAt(i);
		}
		UpdateGhosts(world);
		if (Has(Homunculus) && Main.GameUpdateCount >= _nextRegionCheck) {
			_nextRegionCheck = Main.GameUpdateCount + 60;
			DiscoverHomunculus(world);
		}
	}

	private bool DiscoverHomunculus(TWorld world)
	{
		if (Main.ActiveWorldFileData?.UniqueId is not { } worldId || worldId == Guid.Empty) return false;
		var (biomes, depth) = LiteAcquisition.EnvironmentAt(Player.Center, Player);
		string biome = LiteMovementKeys.BiomePriority.FirstOrDefault(biomes.Contains) ?? "forest";
		string region = $"{biome}/{depth}", worldKey = $"{worldId:N}/{region}";
		if (_observedRegion == worldKey) return false;
		string key = worldKey;
		var regions = _recentRegions;
		int limit = 256;
		if (Main.netMode == NetmodeID.Server) {
			Guid id = NetworkPerkActions.CharacterId(Player);
			if (id == Guid.Empty) return false;
			regions = ModContent.GetInstance<LitePerkCompanionRegions>().Cooldowns;
			key = $"{id:N}/{region}";
			limit = 8192;
		}
		if (regions.TryGetValue(key, out ulong after) && Main.GameUpdateCount < after) {
			_observedRegion = worldKey;
			return false;
		}
		if (SpawnCreature(world, Homunculus, "data/entities/misc/homunculus.xml", Player.Center, 3, 60 * 90) == null) return false;
		Vector2 at = InheritTransformBehaviour.NativePlayerPosition(world.PlayerEntity(Player));
		world.Spawn("data/entities/particles/swarm_poof.xml", at.X, at.Y);
		NetworkStory.Line(Player, "$log_homunculus", Color.White);
		if (regions.Count >= limit) regions.Remove(regions.MinBy(r => r.Value).Key);
		regions[key] = Main.GameUpdateCount + 60 * 120;
		_observedRegion = worldKey;
		return true;
	}

	private void DirectCompanionTarget(TWorld world, NoitaEntity actor)
	{
		if (actor.First("AnimalAIComponent") is not { } animal)
			return;
		float rangeWorld = MathF.Max(animal.F("creature_detection_range_x", 200f), animal.F("creature_detection_range_y", 200f)) * NoitaScale.Px;
		if (!TryGetMinionAttackTarget(Player, NoitaScale.ToWorld(actor), rangeWorld, out NPC designated) ||
			world.NpcEntity(designated) is not { Alive: true, Dying: false } designatedProxy)
			return;
		designatedProxy.HasAnimalReference = true;
		animal.Set("mGreatestPrey", designatedProxy.Id);
		animal.Set("mHasFoundPrey", true);
		animal.Set("mHasStartedAttacking", true);
		animal.Set("mCreatureDetectionNextCheck", unchecked((int)(world.Frame + 5)));
	}

	private static void Remove(TWorld world, NoitaEntity actor)
	{
		Owners.Remove(actor);
		if (actor is NpcProxy { Npc: { active: true } npc }) {
			npc.active = false;
			if (Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, npc.whoAmI);
		}
		if (actor.Alive) world.Unload(actor);
	}

	public override void PlayerDisconnect() => Release();
	public override void UpdateDead() => Release();
	public override void OnEnterWorld() => _observedRegion = null;
	private void Release()
	{
		if (TWorld.Instance is { } world)
			foreach (var companion in _companions) Remove(world, companion.Actor);
		_companions.Clear();
		ClearGhosts();
	}

	public override void SaveData(TagCompound tag) => LitePerkCompanionRegions.Save(tag, _recentRegions);
	public override void LoadData(TagCompound tag) => LitePerkCompanionRegions.Load(tag, _recentRegions, 256);
}

public sealed class LitePerkCompanionRegions : ModSystem
{
	internal readonly Dictionary<string, ulong> Cooldowns = new(StringComparer.Ordinal);
	public override void ClearWorld() => Cooldowns.Clear();
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<LitePerkCompanionRegions>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => Save(tag, Cooldowns));
	}
	public override void LoadWorldData(TagCompound tag) => Load(tag, Cooldowns, 8192);

	internal static void Save(TagCompound tag, Dictionary<string, ulong> cooldowns)
	{
		if (cooldowns.Count > 0) tag["homunculusRegions"] = cooldowns.Where(r => r.Value > Main.GameUpdateCount)
			.Select(r => new TagCompound { ["key"] = r.Key, ["remaining"] = (int)(r.Value - Main.GameUpdateCount) }).ToList();
	}

	internal static void Load(TagCompound tag, Dictionary<string, ulong> cooldowns, int limit)
	{
		cooldowns.Clear();
		foreach (var region in tag.GetList<TagCompound>("homunculusRegions").Take(limit))
			if (region.GetString("key") is { Length: > 32 and <= 80 } key)
				cooldowns[key] = Main.GameUpdateCount + (uint)Math.Clamp(region.GetInt("remaining"), 0, 60 * 120);
	}
}

public sealed class LitePerkCompanionDeaths : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	public override void OnKill(NPC npc)
	{
		if (TWorld.IsTargetProxy(npc) || npc.boss || npc.CountsAsACritter || npc.realLife >= 0 && npc.realLife != npc.whoAmI ||
			PerkKillAttribution.IsSummon(npc)) return;
		if (PerkKillAttribution.Owner(npc) is { } owner) owner.GetModPlayer<LitePerkCompanions>().OnEnemyDeath(npc);
	}
}
