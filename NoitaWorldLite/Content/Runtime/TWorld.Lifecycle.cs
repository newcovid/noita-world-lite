using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Perks;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Runtime;

public sealed partial class TWorld
{
	internal bool BeforeLiveEntityBatch { get; private set; }

	private readonly Queue<(NoitaComponent Source, string Bank, string Root)> _completedLocalAudio = new();
	private readonly HashSet<NoitaComponent> _effectsUpdated = new();
	private readonly List<FallingGround> _trackedCorpses = new();

	internal void TrackCorpse(FallingGround corpse)
	{
		if (corpse != null && corpse.IsCorpse)
			_trackedCorpses.Add(corpse);
	}

	internal void QueueLocalAudioCompletion(NoitaComponent source)
	{
		// This playback receipt only exists where playback and authoritative gameplay share the world.
		if (Main.netMode == NetmodeID.SinglePlayer && GetComponent(source.Id) == source)
			_completedLocalAudio.Enqueue((source, source.S("file"), source.S("event_root")));
	}

	public void Tick()
	{
		if (!Authority.Tick()) return;
		FrameCounter = Frame;
		BeginEntityFrame();
		bool profile = Profile;
		long phaseStart = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		long preStart = phaseStart;
		while (_completedLocalAudio.TryDequeue(out var completion))
			NotifyAudioEventDead(completion.Source, completion.Bank, completion.Root);
		MaterialBodyConversions.Flush();
		AdvanceFlightPaths();
		if (profile) {
			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			_phasePreBatchOtherTicks += now - preStart;
			preStart = now;
		}
		SyncProxies();
		if (profile) {
			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			_phasePreBatchSyncProxiesTicks += now - preStart;
			preStart = now;
		}
		NoitaSpawns.RestoreNaturalBlasts(this);
		RetreatAfterPartyWipe();
		UpdateTransientDespawns();
		UpdateCorpseDespawns();
		DropLooseCards();
		DropLooseWands();
		BeforeLiveEntityBatch = true;
		try { Explosion.Tick(this); }
		finally { BeforeLiveEntityBatch = false; }
		foreach (PlayerProxy proxy in _players.Values) {
			if (!proxy.Alive) continue;
			proxy.Player.GetModPlayer<LitePerkDiet>().UpdatePolymorphIngestion(unchecked((uint)FrameCounter));
			proxy.UpdateHeldEvilEye(this);
		}
		try {
			// Ordinary components keep their phase snapshot. projectile pass has its own slots and update pass.
			int n = _live.Count;
			// CameraBound reads the preceding entity cache, including Body1's load
			// image origin, before this frame's physical pose is published to Lua.
			CameraBodies.Update(this);
			PrepareBodiesForScripts(n);
			NaturalFloorProps.ActivatePending(this);
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phasePreBatchOtherTicks += now - preStart;
				preStart = now;
			}
			// game effect pass publishes this frame's effects before DamageModel's fire and rigid-hit delivery. Refresh
			// component-owned one-frame effects before ticking statuses; then damage can pause PhysicsAI before it adds
			// forces.
			foreach (PlayerProxy proxy in _players.Values) {
				var player = proxy.Player;
				if (proxy.Alive && player is { active: true, dead: false, ghost: false } && !PlayerCessation.IsAbsent(player) &&
					player.GetModPlayer<LitePerkPlayer>().Has(BloodGovernor.Effect))
					PublishMoreBlood(proxy);
			}
			_effectsUpdated.Clear();
			RunGameEffects(_effectsUpdated);
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phasePreBatchGameEffectsTicks += now - preStart;
				preStart = now;
			}
			// Material ingestion creates or renews its holders after the current game effect pass update.
			foreach (PlayerProxy proxy in _players.Values) {
				if (!proxy.Alive) continue;
				if (proxy.Player.active)
					proxy.Player.GetModPlayer<LitePerkDiet>().UpdateIngestion(this, proxy, unchecked((uint)FrameCounter));
				proxy.UpdateJetpack(this);
			}
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phasePreBatchOtherTicks += now - preStart;
				preStart = now;
			}
			Cells.MatterContact.UpdateHosted();
			NativeStatuses.Tick();
			UpdateCrackWalkers();
			// The native pass samples the completed DamageModel state before projectile pass consumes the shared stream.
			Cells.Stains.UpdateHosted(this);
			BodyCharacterContacts.Update(this);
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phasePreBatchContactsTicks += now - preStart;
				preStart = now;
			}
			UpdateLifetimes();
			// The worker above reads the preceding marker pass (stamp == this frame).
			// Fresh entity positions now publish herd nodes and player rays for the next worker frame.
			FlightGrid.RefreshMarkers();
			// Native physics systems publish every body before Lua queries other entities as well as its own.
			NoitaSpawns.RestoreNaturalSpills();
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phasePreBatchOtherTicks += now - preStart;
				_phasePreBatchTicks += now - phaseStart;
				phaseStart = now;
			}
			RunEntityBatch(n, _effectsUpdated);
			if (profile) {
				long now = System.Diagnostics.Stopwatch.GetTimestamp();
				_phaseRunBatchAllTicks += now - phaseStart;
				phaseStart = now;
			}
			foreach (var wearer in _players.Values)
				if (wearer.Alive) wearer.Player.GetModPlayer<LitePerkPlayer>().UpdateOrbit(this, wearer);
			RetireMarkedEntities();
		}
		finally {
			_effectsUpdated.Clear();
			ClearProjectileBatch();
			UpdatedEntity = null;
			UpdatedComponent = null;
		}
		_live.RemoveAll(e => !e.Alive);
		PublishHeadEffects();
		if (profile) {
			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			_phaseRetireAndPruneTicks += now - phaseStart;
			long t0 = now;
			Particles.Update();
			Effects.Update();
			_particlesFxProfileTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
			phaseStart = System.Diagnostics.Stopwatch.GetTimestamp();
		}
		else {
			Particles.Update();
			Effects.Update();
		}
		// The original particle worker advances existing particles before the held laser emits this frame's sparks.
		try {
			foreach (var laser in _personalLaserEmitters) {
				if (laser.Entity is not { Alive: true } holder || !laser.Enabled || !holder.Components.Contains(laser)) continue;
				UpdatedEntity = holder;
				UpdateComponent(laser, holder);
			}
		}
		finally {
			_personalLaserEmitters.Clear();
			UpdatedEntity = null;
			UpdatedComponent = null;
		}
		if (Main.netMode == NetmodeID.SinglePlayer) {
			Main.LocalPlayer.GetModPlayer<LitePerkPlayer>().UpdateProjectilePerkVisuals(Particles);
			// The native pass drains the surface jobs before the next ambience sample and grid update.
			MaterialSurfaceParticles.EmitBeforeGrid(MatterSystem.World);
		}
		// The native pass starts the following native update's ambience queries before its grid and entity phases.
		PrepareAmbienceSkyQueries();
		if (profile) {
			_phasePostBatchTicks += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStart;
			FlushProfileTicks();
		}
	}

	internal void RetireReusedNpcSlot(NPC npc)
	{
		// A host can take the slot between native despawn and the next SyncProxies pass.
		if (_npcs.TryGetValue(npc.whoAmI, out var previous) && previous.Npc != npc &&
			previous is { Alive: true, Dying: false, DeathSent: false, SpawnOrigin: NpcSpawnOrigin.Natural or NpcSpawnOrigin.BossEncounter })
			RetireNpcProxy(previous);
	}

	internal void RetireNpcProxy(NpcProxy proxy)
	{
		if (!Authority.Write() || proxy.Retired) return;
		proxy.Retired = true;
		NPC npc = proxy.Npc;
		int slot = npc.whoAmI;
		if ((uint)slot < Main.maxNPCs && ReferenceEquals(Main.npc[slot], npc) && npc.active) {
			npc.active = false;
			if (Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.SyncNPC, number: slot);
		}
		Unload(proxy);
		InvalidateHostActorRegistration();
		OnBossEncounterMemberLost(proxy);
	}

	private void UpdateTransientDespawns()
	{
		// A missing encounter member must release the reservation even with nobody observing the world.
		if (!HasActiveEncounter && !_npcs.Values.Any(IsTransientPhysicsCreature)) return;
		var positions = Main.player.Where(IsLivingPlayer).Select(player => player.Center).ToArray();
		var views = ObserverViewports().ToArray();
		foreach (var proxy in _npcs.Values) {
			if (!IsTransientPhysicsCreature(proxy)) continue;
			proxy.AwayFrames = OutsidePlayerRange(proxy.Npc.Center, proxy.Npc.Hitbox, 160 * 16, positions, views) ? proxy.AwayFrames + 1 : 0;
			if (proxy.AwayFrames >= 300) RetireNpcProxy(proxy);
		}
		UpdateBossEncounterRetreats(positions, views);
	}

	private static bool IsTransientPhysicsCreature(NpcProxy proxy) =>
		proxy is { Alive: true, Dying: false, DeathSent: false, Host: PhysicsCreature, Npc.active: true } &&
		(proxy.SpawnOrigin == NpcSpawnOrigin.Natural ||
		proxy.SpawnOrigin == NpcSpawnOrigin.ScriptSummon && proxy.World is TWorld world && !world.HasBossOwner(proxy));

	private static bool IsActorOrMinionEntity(NoitaEntity entity) =>
		entity is NpcProxy or PlayerProxy ||
		LitePerkCompanions.OwnerOf(entity) != null ||
		LitePerkMatter.CorpseOwner(entity) != null ||
		entity.First<NecromancyCorpseBehaviour>(includeDisabled: true) != null;

	private void UpdateCorpseDespawns()
	{
		if (_trackedCorpses.Count == 0 || !Authority.Write())
			return;
		int despawnSeconds = NoitaWorldConfig.CorpseDespawnSeconds;
		long now = Frame;
		int write = 0;
		List<NoitaEntity> expired = null;
		for (int i = 0; i < _trackedCorpses.Count; i++) {
			FallingGround corpse = _trackedCorpses[i];
			NoitaEntity entity = corpse.Entity;
			if (entity == null || !entity.Alive || entity.World != this)
				continue;
			Body body = corpse.Body;
			var bodyDesc = body != null ? BodyDamage.Describe(body) : default;
			bool isActorOrMinion = IsActorOrMinionEntity(entity) ||
				(entity.Root is { } root && !ReferenceEquals(root, entity) && IsActorOrMinionEntity(root)) ||
				bodyDesc.IsActorOrMinion;
			bool isItem = entity.First("ItemComponent", includeDisabled: true) != null || bodyDesc.IsItem;
			bool heldByTelekinesis = body != null && LitePerkMovement.IsBodyHeldByAnyPlayer(body);
			var descriptor = new CorpseDespawnDescriptor(
				IsAlive: entity.Alive && entity.Host == null,
				IsDying: entity.Dying,
				IsCorpse: EdibleRagdolls.IsCorpse(corpse),
				HasParent: entity.Parent != null,
				IsActorOrMinion: isActorOrMinion,
				IsItem: isItem,
				HeldByTelekinesis: heldByTelekinesis);
			switch (AutoDespawnRules.EvaluateCorpse(descriptor, now, corpse.DespawnAnchorFrame, despawnSeconds)) {
				case CorpseDespawnDecision.RefreshTimer:
					corpse.DespawnAnchorFrame = now;
					_trackedCorpses[write++] = corpse;
					break;
				case CorpseDespawnDecision.Despawn:
					(expired ??= new()).Add(entity);
					break;
				case CorpseDespawnDecision.Keep:
					_trackedCorpses[write++] = corpse;
					break;
			}
		}
		if (write < _trackedCorpses.Count)
			_trackedCorpses.RemoveRange(write, _trackedCorpses.Count - write);
		if (expired == null)
			return;
		foreach (NoitaEntity entity in expired) {
			if (!entity.Alive || entity.Dying)
				continue;
			if (entity.First<FallingGround>() is { Body: { } body })
				Cells.BodyCells.RetireUnstampedBody(body);
			Kill(entity);
		}
	}

	private IEnumerable<Rectangle> ObserverViewports()
	{
		if (Main.netMode != NetmodeID.Server) {
			if (IsLivingPlayer(Main.LocalPlayer) && Main.screenWidth > 0 && Main.screenHeight > 0)
				yield return new((int)Main.screenPosition.X, (int)Main.screenPosition.Y, Main.screenWidth, Main.screenHeight);
			yield break;
		}
		foreach (var peer in NetworkSession.Peers.Values) {
			var player = Main.player[peer.Guard.Sender];
			if (peer.Guard.Ready && IsLivingPlayer(player) && peer.ViewWidth > 0 && peer.ViewHeight > 0)
				yield return CastViewports.Bounds(player.Center, peer.ViewWidth, peer.ViewHeight);
		}
	}

	private static bool OutsidePlayerRange(Vector2 center, Rectangle bounds, int radius, Vector2[] positions, Rectangle[] views) =>
		positions.All(p => Vector2.DistanceSquared(p, center) > radius * radius) && views.All(view => !view.Intersects(bounds));

	private void PublishHeadEffects()
	{
		Span<HeadEffectGlyph> glyphs = stackalloc HeadEffectGlyph[HeadEffectGlyphs.MaxGlyphs];
		foreach (PlayerProxy proxy in _players.Values) {
			if (!proxy.Alive || !proxy.Player.active || proxy.Player.dead) continue;
			StainPlayer visual = proxy.Player.GetModPlayer<StainPlayer>();
			if (!HeadEffectGlyphs.ScanDue(proxy.Id, FrameCounter, !visual.HeadEffects.IsEmpty)) continue;
			visual.UpdateHeadEffects(glyphs[..HeadEffectGlyphs.Collect(proxy, glyphs)]);
		}
		foreach (NpcProxy proxy in _npcs.Values) {
			if (!proxy.Alive || !proxy.Npc.TryGetGlobalNPC(out StainIndicatorNPC visual)) continue;
			int count = proxy.Children.Count != 0 && HeadEffectGlyphs.ScanDue(proxy.Id, FrameCounter, visual.HasHeadEffects) &&
				proxy.First("StatusEffectDataComponent") != null
				? HeadEffectGlyphs.Collect(proxy, glyphs) : 0;
			visual.PublishEffects(proxy, glyphs[..count]);
		}
	}

	private protected override bool HasWaitingComponents => ElectricTerminals.HasWaiting;
	private protected override bool WaitingForComponent(NoitaEntity entity) => ElectricTerminals.IsWaiting(entity);
	private protected override void BeforeActivation(NoitaEntity entity)
	{
		if (entity.Parent is { } parent) TrackBossSpawn(entity, parent);
		_beforeActivation?.Invoke(entity);
	}
}
