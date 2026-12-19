using System;
using System.Linq;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

/// <summary>The sky boss's native death marker, delayed effect and apparition Lua sequence in an ordinary world.</summary>
public sealed partial class TWorld : IApparitionHost
{
	internal const string SkyBossFile = "data/entities/animals/boss_sky/boss_sky.xml";
	private const string SkyMarkerFile = "data/entities/animals/boss_sky/boss_sky_phase2_marker.xml";
	internal const string SkyEffectFile = "data/entities/animals/boss_sky/apparition_spawn_fx.xml";
	internal const string SkyApparitionFile = "data/entities/animals/apparition/playerghost.xml";
	private const string ArmedGhostFile = "data/entities/animals/playerghost.xml";
	private const string GhostWandScript = "data/scripts/animals/wand_ghost.lua";
	private static bool _skyApparitionNoted;

	private BossEncounter EnsureSkyEncounter(NpcProxy boss)
	{
		if (_activeEncounter is { } current)
			return current.EncounterId == boss.EncounterId && current.LeaderId == "boss_sky" ? current : null;

		Guid id = BeginGroupEncounter("boss_sky", SkyBossFile, ["boss_sky"]);
		if (id == Guid.Empty) return null;
		boss.SpawnOrigin = NpcSpawnOrigin.BossEncounter;
		boss.EncounterId = id;
		RegisterEncounterMember(id, boss, "boss_sky");
		return _activeEncounter;
	}

	[ThreadStatic] private static int _enemyDeathDepth;

	internal static bool InEnemyDeathCallback => _enemyDeathDepth > 0;

	internal static bool IsEnemyDeathEffect(NoitaEntity entity) => entity != null &&
		(entity.HasTag(EnemyDeathMatterRules.DeathEffectTag) || entity.Root.HasTag(EnemyDeathMatterRules.DeathEffectTag));

	internal static void TagEnemyDeathEffectTree(NoitaEntity entity)
	{
		if (entity == null) return;
		entity.Tags.Add(EnemyDeathMatterRules.DeathEffectTag);
		foreach (NoitaEntity child in entity.Children)
			TagEnemyDeathEffectTree(child);
	}

	private readonly struct EnemyDeathScope : IDisposable
	{
		private readonly bool _active;
		internal EnemyDeathScope(bool active)
		{
			_active = active;
			if (active) _enemyDeathDepth++;
		}
		public void Dispose()
		{
			if (_active) _enemyDeathDepth--;
		}
	}

	public override void SendDeath(NoitaEntity boss)
	{
		// PhysicsAI mass-loss death also dispatches here, before Terraria processes the kill.
		bool isEnemy = Authority.Write() && TerrainProtection.IsNoitaEnemy(boss);
		if (!Authority.Write() || boss is not NpcProxy { Alive: true, Dying: false, DeathSent: false, FilePath: SkyBossFile } sky ||
			EnsureSkyEncounter(sky) is not { } encounter) {
			using var enemyDeath = new EnemyDeathScope(isEnemy);
			base.SendDeath(boss);
			return;
		}
		var existing = Entities.Where(e => e.FilePath == SkyEffectFile).ToHashSet();
		// Native maps provide this marker in the arena. Scope Lite's marker to the original death callback.
		var marker = Spawn(SkyMarkerFile, boss.X, boss.Y);
		try {
			using (new EnemyDeathScope(isEnemy))
				base.SendDeath(boss);
			var effect = Entities.Where(e => e.FilePath == SkyEffectFile && !existing.Contains(e))
				.OrderBy(e => MathF.Abs(e.X - boss.X) + MathF.Abs(e.Y - boss.Y)).FirstOrDefault();
			if (effect != null && _activeEncounter == encounter) {
				encounter.PendingSkyEffect = effect;
				TrackBossSpawn(effect, sky);
			}
			else NoitaWorldMod.Instance?.Logger.Warn("Sky boss death did not create its native apparition effect.");
		}
		finally {
			if (marker is { Alive: true }) Unload(marker);
			if (encounter.PendingSkyEffect == null && _activeEncounter == encounter) _activeEncounter = null;
		}
	}

	(int State, NoitaEntity Entity) IApparitionHost.SpawnApparition(float x, float y, int level, bool spawnNow)
	{
		if (!Authority.Write() || !spawnNow || level != 0 || !float.IsFinite(x) || !float.IsFinite(y) ||
			_activeEncounter is not { PendingSkyEffect: { } effect } encounter || effect != UpdatedEntity) return (0, null);
		encounter.PendingSkyEffect = null;
		bool spawned = false;
		try {
			// Use the native ghost wand initializer when no previous-run wand exists in Lite.
			var equipment = Factory.Xml.Load(ArmedGhostFile)?.Components.FirstOrDefault(c => c.Type == "LuaComponent" &&
				c.Attr("script_source_file") == GhostWandScript);
			if (equipment == null) {
				NoitaWorldMod.Instance?.Logger.Warn("Sky boss apparition requires the installed native ghost equipment script.");
				return (0, null);
			}
			var apparition = SpawnRestored(SkyApparitionFile, x, y, entity => {
				if (entity is not NpcProxy { Host: NoitaCreature creature } proxy) return;
				proxy.SpawnOrigin = NpcSpawnOrigin.BossEncounter;
				proxy.EncounterId = encounter.EncounterId;
				creature.MarkSkyApparition(effect);
				RegisterEncounterMember(encounter.EncounterId, proxy, "boss_sky");
				AddComponent(entity, Factory.CreateComponent(equipment));
			});
			if (apparition is not NpcProxy phase || (!encounter.ActiveMembers.TryGetValue("boss_sky", out var registered) || registered != phase)) {
				if (apparition is NpcProxy proxy) RetireNpcProxy(proxy);
				return (0, null);
			}
			spawned = true;
			if (!_skyApparitionNoted) {
				_skyApparitionNoted = true;
				NoitaWorldMod.Instance?.Logger.Info("Sky boss apparition uses the native level-3 ghost wand initializer; historical Noita player-death wands are unavailable in Lite.");
			}
			return (3, apparition);
		}
		finally {
			if (!spawned) AbortEncounter(encounter.EncounterId);
		}
	}
}
