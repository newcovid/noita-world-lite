using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Runtime;

public enum NoitaBossDeathState : byte { NotNoitaBoss, InProgress, Completed }

public sealed record NoitaBossDeathReceipt(NoitaBossDeathState State, Guid EncounterId, string CanonicalFile, string[] ChecklistIds);

public sealed partial class TWorld
{
	private const string BossRetreated = "lite_boss_retreated";
	private readonly ConditionalWeakTable<NoitaEntity, NoitaEntity> _bossOwners = new();
	internal bool HasBossOwner(NoitaEntity entity) => _bossOwners.TryGetValue(entity.Root, out _);

	private sealed class BossEncounter(Guid id, string leader, string file, string[] expected)
	{
		internal Guid EncounterId { get; } = id;
		internal string LeaderId { get; } = leader;
		internal string CanonicalFile { get; } = file;
		internal string[] ExpectedMemberIds { get; } = expected;
		internal Dictionary<string, NpcProxy> ActiveMembers { get; } = new(StringComparer.Ordinal);
		internal HashSet<string> DefeatedMembers { get; } = new(StringComparer.Ordinal);
		internal HashSet<NpcProxy> Participants { get; } = new();
		internal NoitaEntity PendingSkyEffect { get; set; }
		internal int AwayFrames { get; set; }
		internal bool IsKolmi => LeaderId == "boss_centipede";
	}

	private static readonly ConditionalWeakTable<NPC, NoitaBossDeathReceipt> BossDeathReceipts = new();
	private BossEncounter _activeEncounter;
	internal bool HasActiveEncounter => _activeEncounter != null;

	public static bool TryGetNoitaBossDeathReceipt(NPC npc, out NoitaBossDeathReceipt receipt)
	{
		NpcProxy proxy = npc.ModNPC switch {
			NoitaCreature creature => creature.Proxy,
			PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		if (proxy != null && BossDeathReceipts.TryGetValue(npc, out var recorded) && recorded.EncounterId == proxy.EncounterId) {
			receipt = recorded.ChecklistIds.Length == 0 ? recorded : recorded with { ChecklistIds = (string[])recorded.ChecklistIds.Clone() };
			return true;
		}
		receipt = null;
		return false;
	}

	internal static void ClearNoitaBossDeathReceipt(NPC npc) => BossDeathReceipts.Remove(npc);

	internal static NpcSpawnOrigin ResolveNpcSpawnOrigin(NpcSpawnOrigin origin, string file, bool playerOwned, NoitaEntity source)
	{
		if (origin != NpcSpawnOrigin.Unspecified) return origin;
		var role = LiteEnemyRegistry.ForFile(file)?.Entry.Role;
		if (playerOwned || role == LiteSpawnRole.Companion) return NpcSpawnOrigin.PlayerOwned;
		return role == LiteSpawnRole.Summon || source != null && source == TerrainProtection.Source
			? NpcSpawnOrigin.ScriptSummon : NpcSpawnOrigin.Unspecified;
	}

	internal Guid BeginGroupEncounter(string leaderId, string canonicalFile, string[] expectedIds)
	{
		if (!Authority.Write() || HasActiveEncounter) return Guid.Empty;
		_activeEncounter = new(Guid.NewGuid(), leaderId, canonicalFile, expectedIds);
		return _activeEncounter.EncounterId;
	}

	internal bool RegisterEncounterMember(Guid encounterId, NpcProxy proxy, string memberId)
	{
		if (_activeEncounter is not { } encounter || encounter.EncounterId != encounterId ||
			!encounter.ExpectedMemberIds.Contains(memberId) || !encounter.ActiveMembers.TryAdd(memberId, proxy)) return false;
		encounter.Participants.Add(proxy);
		return true;
	}

	internal void AbortEncounter(Guid encounterId)
	{
		if (!Authority.Write() || _activeEncounter is not { } encounter || encounter.EncounterId != encounterId) return;
		_activeEncounter = null;
		foreach (var proxy in encounter.Participants) proxy.Tags.Add(BossRetreated);
		if (encounter.PendingSkyEffect is { } effect) effect.Tags.Add(BossRetreated);
		RetreatEncounterEntities();
	}

	internal void OnBossEncounterMemberLost(NpcProxy proxy)
	{
		if (_activeEncounter is { } encounter && encounter.EncounterId == proxy.EncounterId &&
			encounter.ActiveMembers.ContainsValue(proxy))
			AbortEncounter(encounter.EncounterId);
	}

	internal override void RequestLuaRemoval(NoitaEntity entity)
	{
		if (entity is NpcProxy { Retired: false, Host: null } hostNpc &&
			HostBossClassifier.IsProtectedFromLuaKill(hostNpc.Npc))
			return;
		if (entity is NpcProxy { SpawnOrigin: NpcSpawnOrigin.BossEncounter, Alive: true, Dying: false, DeathSent: false } proxy &&
			proxy.Host is not PhysicsCreature { HasCombatDeathPending: true }) {
			RetireNpcProxy(proxy);
			return;
		}
		base.RequestLuaRemoval(entity);
	}

	internal void RecordNoitaBossCombatDeath(NPC npc, NpcProxy proxy)
	{
		if (!Authority.Write() || proxy is not { Alive: true, Retired: false } || npc.friendly ||
			npc.ModNPC is NoitaCreature { PuppetOf: >= 0 } ||
			proxy.Dying && !proxy.DeathSent && proxy.Host is not PhysicsCreature { HasCombatDeathPending: true } ||
			TryGetNoitaBossDeathReceipt(npc, out _)) return;
		bool skyApparition = npc.ModNPC is NoitaCreature { IsSkyApparition: true };
		string file = skyApparition ? SkyBossFile : proxy.FilePath;
		if (LiteEnemyRegistry.ForFile(file)?.Entry is not { Boss: true } entry) return;

		if (file == SkyBossFile && !skyApparition) EnsureSkyEncounter(proxy);
		if (proxy.EncounterId == Guid.Empty) proxy.EncounterId = Guid.NewGuid();

		var state = NoitaBossDeathState.InProgress;
		string[] ids = [];
		string canonical = entry.File;
		if (_activeEncounter is { } encounter && encounter.EncounterId == proxy.EncounterId &&
			encounter.ActiveMembers.TryGetValue(entry.Id, out var member) && member == proxy) {
			canonical = encounter.CanonicalFile;
			encounter.ActiveMembers.Remove(entry.Id);
			if (file != SkyBossFile || skyApparition) {
				encounter.DefeatedMembers.Add(entry.Id);
				if (encounter.ExpectedMemberIds.All(encounter.DefeatedMembers.Contains)) {
					state = NoitaBossDeathState.Completed;
					ids = (string[])encounter.ExpectedMemberIds.Clone();
					_activeEncounter = null;
				}
			}
		}
		else if ((file != SkyBossFile || skyApparition) && !LiteNaturalSpawns.Rules.GroupByLeader.ContainsKey(entry.Id)
			&& !LiteNaturalSpawns.Rules.GroupByMember.ContainsKey(entry.Id)) {
			state = NoitaBossDeathState.Completed;
			ids = [entry.Id];
		}
		BossDeathReceipts.AddOrUpdate(npc, new(state, proxy.EncounterId, canonical, ids));
	}

	private void UpdateBossEncounterRetreats(Vector2[] positions, Rectangle[] views)
	{
		if (_activeEncounter is not { } encounter) return;
		if (encounter.ActiveMembers.Values.Any(proxy => !proxy.Alive || !proxy.Npc.active) ||
			encounter.PendingSkyEffect is { Alive: false }) {
			AbortEncounter(encounter.EncounterId);
			return;
		}
		int range = (encounter.IsKolmi ? 800 : 320) * 16;
		bool away = encounter.ActiveMembers.Values.All(proxy => OutsidePlayerRange(proxy.Npc.Center, proxy.Npc.Hitbox, range, positions, views));
		if (encounter.PendingSkyEffect is { } effect) {
			Vector2 center = NoitaScale.ToWorld(effect.X, effect.Y);
			away &= OutsidePlayerRange(center, new((int)center.X, (int)center.Y, 1, 1), range, positions, views);
		}
		encounter.AwayFrames = away ? encounter.AwayFrames + 1 : 0;
		if (encounter.AwayFrames >= (encounter.IsKolmi ? 1800 : 900)) AbortEncounter(encounter.EncounterId);
	}

	private static bool IsLivingPlayer(Player player) => player.active && !player.dead && !player.ghost;

	public override IEnumerable<NoitaEntity> WithTag(string tag)
	{
		bool hunting = tag == "player_unit" && UpdatedEntity?.Root is NpcProxy { Npc: { friendly: false, boss: false } } hunter && !IsBoss(hunter);
		var matches = base.WithTag(tag).Where(e => e is not PlayerProxy p || IsLivingPlayer(p.Player) &&
			(!hunting || !p.Player.GetModPlayer<global::NoitaWorld.Content.Perks.LitePerkTactics>().Hidden));
		// Native Kolmi Lua expects its first player to be the only player. Give it the same
		// nearest live target as LimbBoss when several Terraria players are present.
		return tag == "player_unit" && UpdatedEntity is { Host: PhysicsCreature { IsKolmi: true } } boss ?
			matches.OrderBy(e => DistanceSquared(boss, e)) : matches;
	}

	private static float DistanceSquared(NoitaEntity a, NoitaEntity b)
	{
		float x = a.X - b.X, y = a.Y - b.Y;
		return x * x + y * y;
	}

	internal static bool IsBoss(NoitaEntity entity) =>
		entity is NpcProxy { Npc: { friendly: false, ModNPC: PhysicsCreature or NoitaCreature { PuppetOf: < 0 } } } proxy &&
		(proxy.Npc.boss || proxy.HasTag("boss") || LiteEnemyRegistry.ForFile(proxy.FilePath)?.Entry.Boss == true);

	internal void TrackBossSpawn(NoitaEntity entity, NoitaEntity source)
	{
		if (source == null || entity == source) return;
		NoitaEntity root = source.Root;
		if (!IsBoss(root) && !_bossOwners.TryGetValue(root, out root)) return;
		if (root != entity) _bossOwners.TryAdd(entity, root);
	}

	private bool InRetreatedEncounter(NoitaEntity entity)
	{
		if (entity == null) return false;
		NoitaEntity root = entity.Root;
		return root.HasTag(BossRetreated) ||
			(_bossOwners.TryGetValue(root, out var boss) && boss.HasTag(BossRetreated));
	}

	internal void RetreatAfterPartyWipe()
	{
		if (!Authority.Write()) return;
		foreach (var player in Main.ActivePlayers) if (IsLivingPlayer(player)) return;
		if (_activeEncounter is { } encounter) AbortEncounter(encounter.EncounterId);

		bool retreat = false;
		foreach (NoitaEntity entity in _live) {
			if (entity is not NpcProxy { Alive: true, Dying: false, DeathSent: false, Npc: { active: true, life: > 0 } } proxy ||
				!IsBoss(proxy) || proxy.Npc.ModNPC is PhysicsCreature { Health.Dead: true }) continue;
			proxy.Tags.Add(BossRetreated);
			retreat = true;
		}
		if (retreat) RetreatEncounterEntities();
	}

	private void RetreatEncounterEntities()
	{
		Explosion.Cancel(this, InRetreatedEncounter);
		foreach (NoitaEntity entity in _live.ToArray()) {
			if (!entity.Alive || !InRetreatedEncounter(entity)) continue;
			if (entity is NpcProxy proxy) RetireNpcProxy(proxy);
			else Unload(entity);
		}
	}

	internal void RemoveReviewEncounter(NoitaEntity root)
	{
		if (root == null || !Authority.Write() || !root.Alive) return;
		bool Owned(NoitaEntity entity) => entity == root ||
			(_bossOwners.TryGetValue(entity.Root, out NoitaEntity owner) && owner == root);
		Explosion.Cancel(this, Owned);
		foreach (NoitaEntity entity in _live) {
			if (!entity.Alive || !Owned(entity)) continue;
			if (entity is NpcProxy proxy) RetireNpcProxy(proxy);
			else Unload(entity);
		}
	}
}
