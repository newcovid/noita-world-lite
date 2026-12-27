using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Content.Runtime;

/// <summary>One component lifecycle and projectile sweep for the authoritative and local cast hosts.
/// Storage, actor adapters, material transactions and externally visible effects belong to each host.</summary>
public abstract partial class SpellWorld : EntityWorld
{
	public new EntityFactory Factory { get; }
	public Particles Particles { get; } = new();
	internal Cracks.Target CrackTarget { get; } = new();
	internal List<PixelSpriteBehaviour> PixelSprites { get; } = new();
	public Effects Effects { get; }
	internal long? HeldShotFrame { get; set; }
	internal List<PhysicsBodyBehaviour> PendingGunBodies { get; } = new();
	private protected readonly List<NoitaEntity> _live = new();
	private long _nextLiveSerial;
	private readonly List<NoitaEntity> _physicsEntities = new();
	private readonly HashSet<NoitaEntity> _physicsEntitySet = new();
	private bool _prunePhysicsEntities;
	private readonly List<NoitaComponent> _pathMarkers = new();
	private readonly HashSet<NoitaComponent> _pathMarkerSet = new();
	private readonly List<NoitaComponent> _normalGlowComponents = new();
	private readonly Dictionary<NoitaComponent, int> _normalGlowIndices = new(ReferenceEqualityComparer.Instance);
	internal ReadOnlySpan<NoitaComponent> NormalGlowComponents => CollectionsMarshal.AsSpan(_normalGlowComponents);
	private readonly List<NoitaEntity> _itemEntities = new();
	private readonly HashSet<NoitaEntity> _itemEntitySet = new();
	private bool _pruneItemEntities;
	private readonly List<NoitaEntity> _bodyContactEntities = new();
	private readonly HashSet<NoitaEntity> _bodyContactEntitySet = new();
	private bool _pruneBodyContactEntities;
	internal bool HasPendingBodyContactDamage { get; set; } = true;
	internal IReadOnlyList<NoitaComponent> PathMarkers => _pathMarkers;

	internal IReadOnlyList<NoitaEntity> ItemEntities
	{
		get {
			if (_pruneItemEntities) {
				_pruneItemEntities = false;
				for (int i = _itemEntities.Count - 1; i >= 0; i--) {
					var e = _itemEntities[i];
					if (!e.Alive || e.First("ItemComponent", includeDisabled: true) == null) {
						_itemEntitySet.Remove(e);
						_itemEntities.RemoveAt(i);
					}
				}
			}
			return _itemEntities;
		}
	}

	internal IReadOnlyList<NoitaEntity> BodyContactEntities
	{
		get {
			if (_pruneBodyContactEntities) {
				_pruneBodyContactEntities = false;
				for (int i = _bodyContactEntities.Count - 1; i >= 0; i--) {
					var e = _bodyContactEntities[i];
					if (!e.Alive || (e is not NpcProxy && e.First("DamageModelComponent", includeDisabled: true) == null)) {
						_bodyContactEntitySet.Remove(e);
						_bodyContactEntities.RemoveAt(i);
					}
				}
			}
			return _bodyContactEntities;
		}
	}

	private void TrackBodyContactEntity(NoitaEntity entity)
	{
		if (entity != null && _bodyContactEntitySet.Add(entity))
			_bodyContactEntities.Add(entity);
	}
	internal readonly List<PhysicsBodyBehaviour> PhysicsBodyScratch = new();
	internal IReadOnlyList<NoitaEntity> PhysicsEntities => _physicsEntities;
	internal HitboxSpatialIndex HitboxIndex { get; } = new();
	internal readonly List<int> HitboxCandidateScratch = new();
	private readonly HashSet<NoitaEntity> _dirtyHitboxes = new();
	private bool _hitboxesStructuralDirty;

	protected internal override void OnHitboxDirtied(NoitaEntity entity)
	{
		if (entity != null) _dirtyHitboxes.Add(entity);
	}

	protected internal override void OnHitboxesChanged()
	{
		_hitboxesStructuralDirty = true;
	}

	internal bool ConsumeHitboxDirty(out HashSet<NoitaEntity> dirtyEntities)
	{
		bool structural = _hitboxesStructuralDirty;
		_hitboxesStructuralDirty = false;
		dirtyEntities = _dirtyHitboxes;
		return structural;
	}
	public int LiveCount => _live.Count;

	private protected void AddLive(NoitaEntity entity)
	{
		entity.LiveSerial = ++_nextLiveSerial;
		_live.Add(entity);
		if (entity.First<PhysicsBodyBehaviour>(true) != null)
			TrackPhysicsEntity(entity);
	}

	private void TrackPhysicsEntity(NoitaEntity entity)
	{
		if (entity == null || entity.LiveSerial <= 0 || !_physicsEntitySet.Add(entity))
			return;
		long serial = entity.LiveSerial;
		if (_physicsEntities.Count == 0 || _physicsEntities[^1].LiveSerial < serial) {
			_physicsEntities.Add(entity);
			return;
		}
		int lo = 0, hi = _physicsEntities.Count;
		while (lo < hi) {
			int mid = (lo + hi) >>> 1;
			if (_physicsEntities[mid].LiveSerial < serial) lo = mid + 1;
			else hi = mid;
		}
		_physicsEntities.Insert(lo, entity);
	}

	internal void PrunePhysicsEntitiesIfNeeded()
	{
		if (!_prunePhysicsEntities) return;
		_prunePhysicsEntities = false;
		for (int i = _physicsEntities.Count - 1; i >= 0; i--) {
			var e = _physicsEntities[i];
			if (!e.Alive || e.First<PhysicsBodyBehaviour>(true) == null) {
				_physicsEntitySet.Remove(e);
				_physicsEntities.RemoveAt(i);
			}
		}
	}
	public IReadOnlyList<NoitaEntity> Live => _live;
	private readonly HashSet<NoitaEntity> _playerProjectileFields = new();
	private protected readonly List<LaserEmitterBehaviour> _personalLaserEmitters = new();
	internal VerletWeaponTargets VerletTargets { get; } = new();
	private readonly List<ProjectileBehaviour> _launchedVerlets = new();
	private readonly List<VerletImpulse> _verletImpulses = new();
	private readonly record struct VerletImpulse(Vector2 Origin, float RadiusSquared, float Strength);
	private readonly List<(LuaScriptComponent Script, ProjectileBehaviour Carrier)> _projectileScripts = new();
	private readonly List<(NoitaEntity Owner, GameAreaEffectBehaviour Component)> _gameAreaEffects = new();
	private readonly List<(NoitaEntity Owner, CellEaterBehaviour Component)> _cellEaters = new();
	private readonly List<(NoitaEntity Owner, NoitaComponent Component)> _afterProjectileMotion = new();
	private readonly List<(EnergyShieldBehaviour Shield, NoitaEntity Parent)> _installedShieldReflections = new();
	private readonly List<EnergyShieldBehaviour> _spellShieldReflections = new();
	private readonly ComponentSlots _spriteParticleEmitterSlots = new();
	private readonly ComponentSlots _particleEmitterSlots = new();
	private long _preLuaOriginEpoch = 1;
	internal long PreLuaOriginEpoch => _preLuaOriginEpoch;
	private Core.Data.HerdRelations _playerHerdSource;
	private int _playerHerdId = -1;
	internal int PlayerHerdId
	{
		get {
			var relations = HerdRelations;
			if (!ReferenceEquals(_playerHerdSource, relations)) {
				_playerHerdSource = relations;
				_playerHerdId = relations?.IdOf("player") ?? -1;
			}
			return _playerHerdId;
		}
	}
	private readonly List<NoitaEntity> _componentPassRetirements = new();
	private bool _updatingProjectiles;
	private long _bounceEffectFrame = long.MinValue;
	private int _bounceEffects;

	internal void TrackLaunchedVerlet(ProjectileBehaviour shot)
	{
		if (!_launchedVerlets.Contains(shot)) _launchedVerlets.Add(shot);
	}

	internal bool AdmitBounceEffect()
	{
		// The native pass limits births independently of the bounce sound's request count.
		if (_bounceEffectFrame != Frame) {
			_bounceEffectFrame = Frame;
			_bounceEffects = 0;
		}
		return _bounceEffects++ < 10;
	}

	internal void AddVerletImpulse(Vector2 origin, float radius, float strength) =>
		_verletImpulses.Add(new(origin, radius * radius, strength));

	internal void AddVerletBlast(Vector2 origin, float radius, float stainRadius)
	{
		if (radius <= 3f) return;
		if (stainRadius == 0f) {
			const string key = "EXPLOSION_FACTORY_STAIN_PERCENTAGE";
			string authored = MagicNumberOverride(key) ??
				(NoitaRuntime.Vfs is { } vfs ? NoitaApi.MagicNumber(vfs, key) : null);
			float fraction = float.TryParse(authored, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : .4f;
			stainRadius = radius * fraction;
		}
		// The native pass publishes an impulse independently of rigid-body throw.
		AddVerletImpulse(origin, (radius + stainRadius) * 1.75f, Math.Min(15f, radius * .5f));
	}

	internal Vector2 VerletForceAt(Vector2 point)
	{
		Vector2 force = Vector2.Zero;
		foreach (var impulse in _verletImpulses) {
			Vector2 delta = point - impulse.Origin;
			float distanceSquared = delta.LengthSquared();
			if (distanceSquared <= 0f || distanceSquared >= impulse.RadiusSquared) continue;
			float scale = (1f - distanceSquared / impulse.RadiusSquared) * impulse.Strength;
			float distance = MathF.Sqrt(distanceSquared);
			// The native pass applies the distance falloff to a normalized vector, then multiplies by 2000.
			force += new Vector2(delta.X / distance, delta.Y / distance) * scale * 2000f;
		}
		return force;
	}

	internal void DeferProjectileFieldUntilAfterMotion(NoitaEntity field) => _playerProjectileFields.Add(field);
	internal void DeferInstalledShieldReflection(EnergyShieldBehaviour shield) => _installedShieldReflections.Add((shield, shield.Entity.Parent));
	internal void DeferSpellShieldReflection(EnergyShieldBehaviour shield) => _spellShieldReflections.Add(shield);
	private readonly ComponentLifecycle _lifecycle = new(ComponentLifecyclePolicy.Gameplay, static c => SafeCallAdded(c));
	private protected readonly HashSet<NoitaEntity> _firstUpdateNextFrame = new();
	private readonly Action<NoitaComponent, NoitaEntity> _updateComponentCached;
	private readonly HashSet<NoitaEntity> _multiProjectileEntities = new();
	private byte[] _parallelEntityFlags = Array.Empty<byte>();
	private ParallelMotionCommit[] _parallelMotionCommits = Array.Empty<ParallelMotionCommit>();
	private byte[] _parallelProjNeedsSerial = Array.Empty<byte>();
	private float[] _parallelProjDeferredX = Array.Empty<float>();
	private float[] _parallelProjDeferredY = Array.Empty<float>();
	private int[] _parallelScriptGroupResume = Array.Empty<int>();
	private int[] _parallelScriptGroupCommitEnd = Array.Empty<int>();
	private LuaScriptComponent.ParallelStepResult[] _parallelScriptResults = Array.Empty<LuaScriptComponent.ParallelStepResult>();
	private ProjectionSpellScripts.PureTransformState[] _parallelScriptGroupTransforms = Array.Empty<ProjectionSpellScripts.PureTransformState>();
	private readonly List<(int Start, int Count)> _projectileScriptGroups = new();
	private readonly object _profileLock = new();

	private bool CanRunParallelLiveBatch =>
		((!Terraria.Main.dedServ && Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer) ||
		 (Terraria.Main.dedServ && Terraria.Main.netMode == Terraria.ID.NetmodeID.Server)) &&
		this is not OwnerSpellWorld &&
		!Multiplayer.TerrainPrediction.Simulating &&
		!HasWaitingComponents &&
		Diagnostics.RuntimeDiagnostics.Observer == null &&
		Diagnostics.RuntimeTestHooks.CastFlightVelocity == null &&
		Diagnostics.RuntimeTestHooks.CastFlightStep == null;

	private sealed class HostTerrainScope : IDisposable
	{
		[ThreadStatic] private static HostTerrainScope _pool;
		private HostTerrainScope _next;
		private TerrainProtection.Scope _inner;

		internal static HostTerrainScope Acquire(NoitaEntity entity)
		{
			HostTerrainScope scope = _pool;
			if (scope != null) {
				_pool = scope._next;
				scope._next = null;
			}
			else {
				scope = new HostTerrainScope();
			}
			scope._inner = TerrainProtection.Enter(entity);
			return scope;
		}

		public void Dispose()
		{
			_inner.Dispose();
			_inner = default;
			_next = _pool;
			_pool = this;
		}
	}

	private protected SpellWorld(EntityFactory factory, bool privateCast) : base(privateCast)
	{
		EngineDraw = RollEngine15;
		EngineUnitDraw = RollEngineUnit;
		_updateComponentCached = UpdateComponent;
		Effects = new(LateSprites);
		Factory = factory;
		base.Factory = factory;
		Materials = NoitaRuntime.Materials;
		HerdRelations = NoitaRuntime.HerdRelations;
		Actions = NoitaRuntime.Catalog;
		Translate = NoitaRuntime.T;
		Scripts = privateCast
			? new EntityScripts(NoitaRuntime.Vfs, this) { EnterHostScope = static entity => entity == null ? null : HostTerrainScope.Acquire(entity), ConfigureHost = ConfigureCursorHoming }
			: new EntityScripts(NoitaRuntime.Vfs, () => this) { EnterHostScope = static entity => entity == null ? null : HostTerrainScope.Acquire(entity), ConfigureHost = ConfigureCursorHoming };
	}
	public NoitaEntity Spawn(string file, float x, float y) => Spawn(file, x, y, null);
	internal abstract NoitaEntity Spawn(string file, float x, float y, Action<NoitaEntity> beforeActivation);
	// The native engine uses the 15-bit LCG stream. Independent network events have independent cursors.
	private uint _privateEngineRandom = unchecked((uint)Terraria.Main.worldID);
	internal ref uint EngineRandomState => ref (IsPrivateCast ? ref _privateEngineRandom : ref NoitaRuntime.EngineRandomState);
	internal ref uint MaterialEffectRandom => ref CastEvents.EngineStream(ref EngineRandomState);
	internal int RollEngine15() => CastEvents.EngineRoll15(ref EngineRandomState);
	internal float RollEngineUnit() => RollEngine15() / 32767f;
	internal int RollEngineRange(int first, int second) => NoitaRandom.EngineRange(ref MaterialEffectRandom, first, second);
	internal Func<int> EngineDraw { get; }
	internal Func<float> EngineUnitDraw { get; }
	internal long LastCharmFrame = long.MinValue;
	[ThreadStatic] private static Stack<List<NoitaComponent>> t_componentListPool;
	[ThreadStatic] private static Stack<List<NoitaEntity>> t_entityListPool;
	[ThreadStatic] private static Stack<List<string>> t_stringListPool;

	internal static List<NoitaComponent> AcquireComponentList() =>
		t_componentListPool is { Count: > 0 } pool ? pool.Pop() : new List<NoitaComponent>(4);

	internal static void ReleaseComponentList(List<NoitaComponent> list)
	{
		list.Clear();
		(t_componentListPool ??= new()).Push(list);
	}

	private static List<NoitaEntity> AcquireEntityList() =>
		t_entityListPool is { Count: > 0 } pool ? pool.Pop() : new List<NoitaEntity>(4);

	private static void ReleaseEntityList(List<NoitaEntity> list)
	{
		list.Clear();
		(t_entityListPool ??= new()).Push(list);
	}

	private static List<string> AcquireStringList() =>
		t_stringListPool is { Count: > 0 } pool ? pool.Pop() : new List<string>(8);

	private static void ReleaseStringList(List<string> list)
	{
		list.Clear();
		(t_stringListPool ??= new()).Push(list);
	}
	internal void SetLaunchSeed(uint seed) => CastEvents.SeedEngine(seed, ref EngineRandomState);
	private readonly List<LifetimeBehaviour> _lifetimes = new();
	private readonly List<ElectricityBehaviour> _crackWalkers = new();
	private readonly Queue<NoitaEntity> _pendingRemovals = new();
	private readonly HashSet<NoitaEntity> _markedForRemoval = new();

	internal bool IsMarkedForRemoval(NoitaEntity entity) => _markedForRemoval.Contains(entity);

	internal void RetireMaterialShot(NoitaEntity entity)
	{
		_firstUpdateNextFrame.Add(entity);
		RequestLuaRemoval(entity);
	}

	internal void RetireProjectile(NoitaEntity entity)
	{
		if (_updatingProjectiles) RequestLuaRemoval(entity);
		else Kill(entity);
	}

	internal override void RequestLuaRemoval(NoitaEntity entity)
	{
		// The native passes mark through. This frame's entity lookups still see the graph.
		CheckRegistry(entity?.World);
		if (entity is not { Alive: true, Dying: false } || !_markedForRemoval.Add(entity)) return;
		_pendingRemovals.Enqueue(entity);
		foreach (var child in entity.Children) RequestLuaRemoval(child);
	}

	internal void RetireComponentOwner(NoitaEntity holder, NoitaEntity family)
	{
		RequestLuaRemoval(family);
		// Lifetime and DieIfSpeedBelow remove their owner before later systems. The other
		// marked family members remain visible until the removal sweep.
		RetireMarkedEntity(holder);
	}

	private protected void RetireMarkedEntities()
	{
		for (int count = _pendingRemovals.Count; count > 0; count--) {
			var entity = _pendingRemovals.Dequeue();
			RetireMarkedEntity(entity);
			_markedForRemoval.Remove(entity);
			_firstUpdateNextFrame.Remove(entity);
		}
	}

	private protected void BeginEntityFrame()
	{
		if (Profile) {
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			foreach (NoitaEntity entity in Entities)
				if (entity.Alive) entity.SnapshotPose();
			long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
			_phaseBeginSnapshotTicks += t1 - t0;
			Particles.UpdateAuthoredSlots();
			if (_firstUpdateNextFrame.Count != 0)
				_firstUpdateNextFrame.RemoveWhere(static e => !e.Alive || e.First<ProjectileBehaviour>(true)?.RetiringAfterMaterialLaunch != true);
			_phaseBeginAuthoredTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t1;
			return;
		}
		foreach (NoitaEntity entity in Entities)
			if (entity.Alive) entity.SnapshotPose();
		// The native pass advances existing slots before particle emitter pass creates this update's slots.
		Particles.UpdateAuthoredSlots();
		if (_firstUpdateNextFrame.Count != 0)
			_firstUpdateNextFrame.RemoveWhere(static e => !e.Alive || e.First<ProjectileBehaviour>(true)?.RetiringAfterMaterialLaunch != true);
	}
	public override void CutThroughWorldVertical(float x, float fromY, float toY, int durability, float halfWidth) =>
		Perks.PerkArtifact.CutVertical(UpdatedEntity, x, fromY, toY, durability, halfWidth);
	public override void LooseChunk(float x, float y, string imageFile, int maxDurability = int.MaxValue)
	{
		if (this is TWorld world)
			LooseGroundBehaviour.LooseChunk(world, x, y, imageFile, maxDurability, UpdatedEntity);
	}
	private protected virtual bool HasWaitingComponents => false;
	private protected virtual bool WaitingForComponent(NoitaEntity entity) => false;
	private protected virtual void BeforeActivation(NoitaEntity entity) { }
	private readonly HashSet<GameEffectBehaviour> _gameEffectMembers = new();
	private readonly List<NoitaEntity> _effectPhaseEntities = new();
	private readonly HashSet<NoitaEntity> _effectPhaseEntitySet = new();
	private protected bool HasRunningGameEffects => _gameEffectMembers.Count!=0;

	// Freeze the entity roster at the same native phase in both domains. An earlier effect may attach a component
	// to a later, already registered character. Check that character's component list when its turn arrives.
	private protected void RunGameEffects(HashSet<NoitaComponent> updated)
	{
		if (!HasRunningGameEffects) return;
		_effectPhaseEntities.Clear();
		_effectPhaseEntitySet.Clear();
		foreach (var effect in _gameEffectMembers) {
			if (effect.Entity is { Alive: true } e && e.World == this && _effectPhaseEntitySet.Add(e))
				_effectPhaseEntities.Add(e);
		}
		if (_effectPhaseEntities.Count > 1)
			_effectPhaseEntities.Sort(static (a, b) => a.Id.CompareTo(b.Id));
		foreach (var entity in _effectPhaseEntities) {
			if (!entity.Alive || (_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(entity)) ||
				entity.First<GameEffectBehaviour>() == null) continue;
			UpdatedEntity = entity;
			using var components = entity.ReadComponents();
			foreach (var component in components) {
				if (!entity.Alive) break;
				if (component is not GameEffectBehaviour { Enabled: true } effect || effect.Entity != entity) continue;
				UpdateComponent(effect, entity);
				updated.Add(effect);
			}
		}
		_effectPhaseEntities.Clear();
		_effectPhaseEntitySet.Clear();
	}
	protected override void OnComponentRegistered(NoitaComponent component)
	{
		CastEvents.Registered(component);
		RegisterDirect(component);
		if (component is GameEffectBehaviour effect) _gameEffectMembers.Add(effect);
		if (component is CollisionTriggerBehaviour) _collisionTriggerCount++;
		if (component is ParticleEmitterBehaviour) _particleEmitterSlots.Add(component);
		else if (component is SpriteParticleEmitterBehaviour) _spriteParticleEmitterSlots.Add(component);
		if (component is ProjectileBehaviour projectile) {
			if (projectile.Entity is { } projOwner && projOwner.First<ProjectileBehaviour>(true) != projectile)
				_multiProjectileEntities.Add(projOwner);
			// Native autoplay loops and then create voices draw before the native pass samples lifetime.
			if (projectile.I("lifetime_randomness") > 0) {
				foreach (var sibling in projectile.Entity.Components)
					if (sibling is AudioLoopComponent loop && loop.AccountAutoplay())
						AccountVoiceStart(loop.S("event_name"), projectile.Entity);
				foreach (var sibling in projectile.Entity.Components)
					if (sibling is AudioBehaviour audio) audio.AccountCreateBeforeRegistration(this, projectile.Entity);
			}
			projectile.RegisterLifetime(this);
		}
		else if (component is LifetimeBehaviour lifetime) _lifetimes.Add(lifetime);
		else if (component is VerletPhysicsBehaviour verlet) verlet.RegisterMasses(this);
		if (component is PhysicsBodyBehaviour && component.Entity is { LiveSerial: > 0 } physOwner)
			TrackPhysicsEntity(physOwner);
		if ((component is PhysicsImageShapeBehaviour or FallingGround) && _normalGlowIndices.TryAdd(component, _normalGlowComponents.Count))
			_normalGlowComponents.Add(component);
		if (component.TypeName == "PathFindingGridMarkerComponent" && _pathMarkerSet.Add(component))
			_pathMarkers.Add(component);
		else if (component.TypeName == "ItemComponent" && component.Entity is { Alive: true } itemOwner &&
			itemOwner is not PlayerProxy and not NpcProxy and not CastSampleNode && _itemEntitySet.Add(itemOwner))
			_itemEntities.Add(itemOwner);
		else if (component.TypeName == "DamageModelComponent" && component.Entity is { Alive: true } bodyOwner)
			TrackBodyContactEntity(bodyOwner);
	}
	protected override void OnRegistered(NoitaEntity entity)
	{
		if (entity is not PlayerProxy and not NpcProxy and not CastSampleNode) AddLive(entity);
		if (entity is NpcProxy || entity.HasDamageModel) TrackBodyContactEntity(entity);
	}
	protected override void OnKilled(NoitaEntity entity)
	{
		_multiProjectileEntities.Remove(entity);
		if (_physicsEntitySet.Contains(entity)) _prunePhysicsEntities = true;
		if (_itemEntitySet.Contains(entity)) _pruneItemEntities = true;
		if (_bodyContactEntitySet.Contains(entity)) _pruneBodyContactEntities = true;
		if (_boundGuns.Count != 0) {
			List<int> deadGuns = null;
			foreach (var p in _boundGuns)
				if (p.Value.Item == entity) (deadGuns ??= new()).Add(p.Key);
			if (deadGuns != null)
				foreach (int gun in deadGuns) _boundGuns.Remove(gun);
		}
		CameraBodies.PublishedPosition(entity);
		Multiplayer.CastPredictionBridge.EndEntity(entity);
		base.OnKilled(entity);
	}
	private static bool HasNoDeathWork(NoitaComponent component) =>
		component.GetType() == typeof(NoitaComponent) ||
		component is VelocityBehaviour or HomingBehaviour or LifetimeBehaviour or SineWaveMotion or
			ParticleEmitterBehaviour or SpriteBehaviour or AudioLoopComponent;

	protected override void OnDying(NoitaEntity entity)
	{
		bool canSkipEmptyDeath = this is not OwnerSpellWorld && CastEvents.Current == null && !Multiplayer.TerrainPrediction.Simulating;
		using var components = entity.ReadComponents();
		foreach (NoitaComponent component in components) {
			if (IsHookRemoval(entity, component))
				SafeCall(component, (world: this, entity, script: (LuaScriptComponent)component), static s => s.world.RunHookRemoval(s.entity, s.script), CastEventSite.Death);
			else if (this is TWorld host && host.IsPlayerPebbleRemoval(entity, component))
				SafeCall(component, (host, script: (LuaScriptComponent)component), static s => s.host.RunPlayerPebbleRemoval(s.script), CastEventSite.Death);
			else if (canSkipEmptyDeath && component.CastInvocation == null && HasNoDeathWork(component))
				continue;
			else SafeCall(component, component, static c => c.OnEntityDeath(), CastEventSite.Death);
		}
	}
	internal bool PrepareAuthoredShotScripts(NoitaEntity entity, NoitaEntity shooter)
	{
		if (!IsPrivateCast && !Authority.Write()) return false;
		List<NoitaComponent> scripts = null;
		var comps = entity.Components;
		for (int i = 0; i < comps.Count; i++) {
			if (comps[i] is LuaScriptComponent { Enabled: true } script && script.B("execute_on_added"))
				(scripts ??= AcquireComponentList()).Add(script);
		}
		if (scripts == null) return false;

		try {
			// Authored immediate Lua sees the new entity before the wand applies its modifiers.
			BindUnaddressedRegistration(entity);
			LiteSpellAdaptations.Apply(entity, shooter);
			CameraBodies.CacheLoadTransform(entity);
			_lifecycle.Initialize(entity, scripts);
			return true;
		}
		finally {
			ReleaseComponentList(scripts);
		}
	}

	public void Activate(NoitaEntity e) => ActivateEntity(e, spellAdaptationsApplied: false);

	internal void ActivateEntity(NoitaEntity e, bool spellAdaptationsApplied)
	{
		if (!IsPrivateCast && !Authority.Write()) return;
		BindUnaddressedRegistration(e);
		if (e.Parent is { } parent) TerrainProtection.Inherit(e, parent);
		BeforeActivation(e);
		if (!spellAdaptationsApplied) LiteSpellAdaptations.Apply(e);
		CameraBodies.CacheLoadTransform(e);
		ComponentLifecycle.Sort(e);
		_lifecycle.Initialize(e);
		if (e.HasChildren) {
			var children = e.Children;
			if (children.Count == 1) {
				Activate(children[0]);
			}
			else {
				var snapshot = AcquireEntityList();
				try {
					for (int i = 0; i < children.Count; i++)
						snapshot.Add(children[i]);
					for (int i = 0; i < snapshot.Count; i++)
						Activate(snapshot[i]);
				}
				finally {
					ReleaseEntityList(snapshot);
				}
			}
		}
	}

	/// <summary>EntityLoadToEntity on a live entity: merge and activate only the new components.</summary>
	public void LoadInto(string file, NoitaEntity target)
	{
		if ((!IsPrivateCast && !Authority.Write()) || !LiteRuntimePolicy.AllowsEntity(file)) return;
		var added = AcquireComponentList();
		try {
			if (!Factory.LoadInto(this, file, target, added))
				return;
			ComponentLifecycle.Sort(target);
			_lifecycle.Initialize(target, added);
		}
		finally {
			ReleaseComponentList(added);
		}
	}

	internal void LoadIntoBatch(IReadOnlyList<string> files, NoitaEntity target)
	{
		if ((!IsPrivateCast && !Authority.Write()) || files == null || files.Count == 0) return;
		bool allAllowed = true;
		int allowedCount = 0;
		for (int i = 0; i < files.Count; i++) {
			if (LiteRuntimePolicy.AllowsEntity(files[i])) allowedCount++;
			else allAllowed = false;
		}
		if (allowedCount == 0) return;
		List<string> filtered = allAllowed ? null : AcquireStringList();
		var added = AcquireComponentList();
		try {
			IReadOnlyList<string> batch = files;
			if (filtered != null) {
				for (int i = 0; i < files.Count; i++)
					if (LiteRuntimePolicy.AllowsEntity(files[i])) filtered.Add(files[i]);
				batch = filtered;
			}
			if (!Factory.LoadIntoBatch(this, batch, target, added))
				return;
			ComponentLifecycle.Sort(target);
			_lifecycle.Initialize(target, added);
		}
		finally {
			if (filtered != null) ReleaseStringList(filtered);
			ReleaseComponentList(added);
		}
	}

	/// <summary>When set, Tick accumulates milliseconds per component type into <see cref="ProfileMs"/> (perf tests).</summary>
	public static bool Profile;
	public static readonly Dictionary<string, double> ProfileMs = new();
	public static readonly Dictionary<string, double> TickPhaseMs = new();
	private static readonly Dictionary<string, int> ProfileSlotByName = new(StringComparer.Ordinal);
	private static readonly List<string> ProfileSlotNames = new();
	private static long[] _profileTicks = new long[32];
	private protected static long _particlesFxProfileTicks;
	private protected static long _phaseBeginSnapshotTicks, _phaseBeginAuthoredTicks, _phasePreBatchTicks,
		_phasePreBatchSyncProxiesTicks, _phasePreBatchGameEffectsTicks, _phasePreBatchContactsTicks, _phasePreBatchOtherTicks,
		_phaseRunBatchAllTicks, _phaseRunBatchProjectilesTicks, _phaseRunBatchEmittersTicks,
		_phaseRetireAndPruneTicks, _phasePostBatchTicks;
	private static readonly double ProfileTicksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static void AddProfileTicks(NoitaComponent component, long ticks)
	{
		int slot = EnsureProfileSlot(component);
		_profileTicks[slot] += ticks;
	}

	private static int EnsureProfileSlot(NoitaComponent component)
	{
		int slot = component.ProfileSlot;
		if (slot >= 0) return slot;
		string name = component.TypeName ?? "";
		if (!ProfileSlotByName.TryGetValue(name, out slot)) {
			slot = ProfileSlotNames.Count;
			ProfileSlotByName.Add(name, slot);
			ProfileSlotNames.Add(name);
			if (slot >= _profileTicks.Length)
				Array.Resize(ref _profileTicks, _profileTicks.Length * 2);
		}
		component.ProfileSlot = slot;
		return slot;
	}

	private static void FlushPhase(string name, ref long ticks)
	{
		if (ticks == 0) return;
		long t = ticks;
		ticks = 0;
		TickPhaseMs.TryGetValue(name, out double ms);
		TickPhaseMs[name] = ms + t * ProfileTicksToMs;
	}

	internal static void FlushProfileTicks()
	{
		int count = ProfileSlotNames.Count;
		for (int i = 0; i < count; i++) {
			long ticks = _profileTicks[i];
			if (ticks == 0) continue;
			_profileTicks[i] = 0;
			string name = ProfileSlotNames[i];
			ProfileMs.TryGetValue(name, out double ms);
			ProfileMs[name] = ms + ticks * ProfileTicksToMs;
		}
		if (_particlesFxProfileTicks != 0) {
			long ticks = _particlesFxProfileTicks;
			_particlesFxProfileTicks = 0;
			ProfileMs.TryGetValue("(particles+fx)", out double pm);
			ProfileMs["(particles+fx)"] = pm + ticks * ProfileTicksToMs;
			TickPhaseMs.TryGetValue("ParticlesAndFx", out double phasePm);
			TickPhaseMs["ParticlesAndFx"] = phasePm + ticks * ProfileTicksToMs;
		}
		FlushPhase("BeginFrame.SnapshotPose", ref _phaseBeginSnapshotTicks);
		FlushPhase("BeginFrame.AuthoredSlots", ref _phaseBeginAuthoredTicks);
		FlushPhase("PreBatch", ref _phasePreBatchTicks);
		FlushPhase("PreBatch.SyncProxies", ref _phasePreBatchSyncProxiesTicks);
		FlushPhase("PreBatch.GameEffects", ref _phasePreBatchGameEffectsTicks);
		FlushPhase("PreBatch.ContactsAndStatuses", ref _phasePreBatchContactsTicks);
		FlushPhase("PreBatch.Other", ref _phasePreBatchOtherTicks);
		FlushPhase("RunBatch.All", ref _phaseRunBatchAllTicks);
		FlushPhase("RunBatch.Projectiles", ref _phaseRunBatchProjectilesTicks);
		FlushPhase("RunBatch.Emitters", ref _phaseRunBatchEmittersTicks);
		FlushPhase("RetireAndPrune", ref _phaseRetireAndPruneTicks);
		FlushPhase("PostBatch", ref _phasePostBatchTicks);
	}

	private bool _pruneLifetimes;
	protected override void OnComponentRemoved(NoitaComponent component)
	{
		base.OnComponentRemoved(component);
		ForgetDirect(component);
		if (component is GameEffectBehaviour effect) _gameEffectMembers.Remove(effect);
		if (component is CollisionTriggerBehaviour && _collisionTriggerCount > 0) _collisionTriggerCount--;
		if (component is LifetimeBehaviour) _pruneLifetimes = true;
		else if (component is SpriteBehaviour sprite) sprite.ReleaseLateResource();
		else if (component is ParticleEmitterBehaviour) _particleEmitterSlots.Remove(component);
		else if (component is SpriteParticleEmitterBehaviour) _spriteParticleEmitterSlots.Remove(component);
		if (component is PhysicsBodyBehaviour) _prunePhysicsEntities = true;
		if ((component is PhysicsImageShapeBehaviour or FallingGround) && _normalGlowIndices.Remove(component, out int glowIndex)) {
			int last = _normalGlowComponents.Count - 1;
			if (glowIndex < last) {
				NoitaComponent moved = _normalGlowComponents[last];
				_normalGlowComponents[glowIndex] = moved;
				_normalGlowIndices[moved] = glowIndex;
			}
			_normalGlowComponents.RemoveAt(last);
		}
		if (component.TypeName == "PathFindingGridMarkerComponent" && _pathMarkerSet.Remove(component))
			_pathMarkers.Remove(component);
		else if (component.TypeName == "ItemComponent" && component.Entity is { } itemOwner && _itemEntitySet.Contains(itemOwner))
			_pruneItemEntities = true;
		else if (component.TypeName == "DamageModelComponent" && component.Entity is { } bodyOwner && _bodyContactEntitySet.Contains(bodyOwner))
			_pruneBodyContactEntities = true;
		if (component is ProjectileBehaviour && component.Entity is { } projOwner && _multiProjectileEntities.Contains(projOwner)) {
			int count = 0;
			foreach (NoitaComponent c in projOwner.Components)
				if (c is ProjectileBehaviour && ++count >= 2) break;
			if (count < 2) _multiProjectileEntities.Remove(projOwner);
		}
	}

	private readonly List<CollisionTriggerBehaviour> _characterTriggers = new();
	private int _collisionTriggerCount;

	private void UpdateCharacterTriggers(int count)
	{
		if (_collisionTriggerCount == 0) return;
		// CharacterData's temporary position is visible to CollisionTrigger before Body1 publishes its pose.
		for (int i = 0; i < count && i < _live.Count; i++) {
			NoitaEntity entity = _live[i];
			if (!entity.Alive || _firstUpdateNextFrame.Contains(entity) || entity.First<CollisionTriggerBehaviour>() == null ||
				entity.First<PhysicsAIBehaviour>() is not { } ai) continue;
			UpdatedEntity = entity;
			bool prepared = SafeCall(ai, ai, static a => a.PrepareCharacterTrigger());
			if (!prepared) continue;
			foreach (var component in entity.Components)
				if (component is CollisionTriggerBehaviour { Enabled: true } trigger)
					_characterTriggers.Add(trigger);
		}
		foreach (var trigger in _characterTriggers) {
			if (!trigger.Enabled || trigger.Entity is not { Alive: true } entity || IsMarkedForRemoval(entity)) continue;
			UpdatedEntity = entity;
			UpdateComponent(trigger, entity);
		}
	}

	private bool CharacterTriggerRetired(NoitaEntity entity) =>
		_markedForRemoval.Count != 0 && IsMarkedForRemoval(entity) && entity.First<PhysicsAIBehaviour>()?.CharacterTriggerPrepared == true;

	private protected void PrepareBodiesForScripts(int n)
	{
		UpdateCharacterTriggers(n);
		if (n <= 0 || _live.Count == 0 || _physicsEntities.Count == 0) {
			PrunePhysicsEntitiesIfNeeded();
			return;
		}
		long maxSerial = _live[Math.Min(n, _live.Count) - 1].LiveSerial;
		for (int i = 0, count = _physicsEntities.Count; i < count; i++) {
			NoitaEntity e = _physicsEntities[i];
			if (e.LiveSerial > maxSerial) break;
			if (!e.Alive || _firstUpdateNextFrame.Contains(e) || CharacterTriggerRetired(e))
				continue;
			PhysicsBodyScratch.Clear();
			foreach (var body in e.ComponentsOf<PhysicsBodyBehaviour>())
				PhysicsBodyScratch.Add(body);
			if (PhysicsBodyScratch.Count == 0) continue;
			UpdatedEntity = e;
			for (int bi = 0; bi < PhysicsBodyScratch.Count; bi++) {
				if (!e.Alive) break;
				var body = PhysicsBodyScratch[bi];
				if (body.Entity == e) SafeCall(body, body, static b => b.PrepareForScripts());
			}
		}
		PhysicsBodyScratch.Clear();
		PrunePhysicsEntitiesIfNeeded();
	}

	private protected void UpdateLifetimes()
	{
		if (_lifetimes.Count == 0) return;
		bool canFastSkip = this is not OwnerSpellWorld && Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer && !HasWaitingComponents;
		bool profile = Profile;
		long skipStart = profile && canFastSkip ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		long expiredUpdateTicks = 0;
		LifetimeBehaviour skippedSample = null;
		for (int i = 0, count = _lifetimes.Count; i < count; i++) {
			var lifetime = _lifetimes[i];
			if (!lifetime.Enabled || !IsRegistered(lifetime) ||
				(_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(lifetime.Entity))) continue;
			if (canFastSkip && lifetime.Entity is { Alive: true } owner && lifetime.Entity == owner && lifetime.TryFastSkipExpired(Frame)) {
				skippedSample ??= lifetime;
				continue;
			}
			long compStart = profile && canFastSkip ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			UpdatedEntity = lifetime.Entity;
			UpdateComponent(lifetime, lifetime.Entity);
			if (profile && canFastSkip)
				expiredUpdateTicks += System.Diagnostics.Stopwatch.GetTimestamp() - compStart;
		}
		if (profile && skippedSample != null) {
			long net = (System.Diagnostics.Stopwatch.GetTimestamp() - skipStart) - expiredUpdateTicks;
			if (net > 0) AddProfileTicks(skippedSample, net);
		}
		if (!_pruneLifetimes) return;
		_lifetimes.RemoveAll(lifetime => !IsRegistered(lifetime));
		_pruneLifetimes = false;
	}

	internal void RegisterCrack(ElectricityBehaviour walker) => _crackWalkers.Add(walker);

	private protected void UpdateCrackWalkers()
	{
		// The native pass visits material cracks before SpriteStains, including registrations born later in the same pass.
		if (_crackWalkers.Count == 0) return;
		CrackTarget.BeginPass();
		try {
			for (int i = 0; i < _crackWalkers.Count; i++) {
				var walker = _crackWalkers[i];
				if (!walker.Enabled || !IsRegistered(walker) || !CanUpdateSlottedComponent(walker.Entity)) continue;
				UpdatedEntity = walker.Entity;
				UpdateComponent(walker, walker.Entity);
			}
		}
		finally {
			CrackTarget.EndPass();
		}
		_crackWalkers.RemoveAll(walker => !IsRegistered(walker));
	}

	private struct ParallelMotionStats
	{
		internal long HomingTicks, VelocityTicks, SineTicks;
		internal NoitaComponent HomingSample, VelocitySample, SineSample;
	}

	private struct ParallelMotionCommit
	{
		internal VelocityBehaviour Velocity;
		internal float Vx, Vy;
		internal bool WriteVelocity;
		internal bool WriteAirStep;
		internal int PrevX, PrevY;
		internal SineWaveMotion Sine;
		internal int SineLifetime;
		internal List<(SineWaveMotion Sine, int Lifetime)> ExtraSines;
	}

	private byte TryParallelEntityMotion(NoitaEntity e, long frame, bool hasFirst, bool hasMarked, bool hasPlayerFields,
		bool hasEffects, HashSet<NoitaComponent> effectsUpdated, bool profile, ref ParallelMotionStats stats, ref ParallelMotionCommit commit)
	{
		commit = default;
		if (!e.Alive || (hasFirst && _firstUpdateNextFrame.Contains(e)) || (hasMarked && CharacterTriggerRetired(e)) ||
			(hasPlayerFields && _playerProjectileFields.Contains(e)) || !e.HasFrameUpdateComponents)
			return 1;
		if (e.GetType() != typeof(NoitaEntity))
			return 0;

		bool afterProjectile = false;
		bool hasMotionToRun = false;
		bool hasProjScript = false;
		bool hasAfterProjectile = false;
		bool hasCharTriggers = _characterTriggers.Count != 0;
		using var components = e.ReadFrameUpdateComponents();
		foreach (NoitaComponent c in components) {
			if (!c.Enabled || c.Entity != e || (hasEffects && effectsUpdated.Contains(c)))
				continue;
			if (hasCharTriggers && c is CollisionTriggerBehaviour trigger && _characterTriggers.Contains(trigger))
				continue;
			if (c is LifetimeBehaviour or SpriteParticleEmitterBehaviour or ParticleEmitterBehaviour or
				ElectricityBehaviour { Crack: not null } or VerletPhysicsBehaviour { Launched: true } ||
				(c is VerletWeaponBehaviour && (e.First("ProjectileComponent", true) as ProjectileBehaviour)?.VerletChain != null))
				continue;
			if (c is ProjectileBehaviour) {
				afterProjectile = true;
				continue;
			}
			if (c is LaserEmitterBehaviour && e.HasTag("personal_laser"))
				return 0;
			if (c is LuaScriptComponent && e.FastProjectileComponent != null) {
				hasProjScript = true;
				continue;
			}
			if (afterProjectile) {
				if (c is GameAreaEffectBehaviour or CellEaterBehaviour)
					return 0;
				hasAfterProjectile = true;
				continue;
			}
			if (c is MortalBehaviour mortal) {
				if (!mortal.TryFastSkipUpdate()) return 0;
				continue;
			}
			if (c is HomingBehaviour homing) {
				if (!homing.CanRunParallel(this)) return 0;
				hasMotionToRun = true;
				continue;
			}
			if (c is VelocityBehaviour vel) {
				if (!vel.CanParallelAirStep(frame)) return 0;
				hasMotionToRun = true;
				continue;
			}
			if (c is SineWaveMotion sine) {
				if (e.HitboxCount != 0 || !sine.LifecycleAdded || sine.HasDirectFieldBagAccess) return 0;
				hasMotionToRun = true;
				continue;
			}
			return 0;
		}

		if (hasMotionToRun) {
			float curVx = 0f, curVy = 0f;
			VelocityBehaviour primaryVel = e.CachedVelocity as VelocityBehaviour;
			bool hasVel = primaryVel != null && !primaryVel.HasDirectFieldBagAccess && primaryVel.TryGetFastVelocity(out curVx, out curVy);
			if (!hasVel) {
				curVx = 0f;
				curVy = 0f;
			}
			bool velModified = false;
			foreach (NoitaComponent c in components) {
				if (!c.Enabled || c.Entity != e || (hasEffects && effectsUpdated.Contains(c)))
					continue;
				if (c is ProjectileBehaviour)
					break;
				if (c is HomingBehaviour homing) {
					if (!hasVel) {
						commit = default;
						return 0;
					}
					bool ok;
					float nextVx, nextVy;
					bool mod;
					if (profile) {
						long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
						ok = homing.TryComputeParallelVelocity(this, curVx, curVy, out nextVx, out nextVy, out mod);
						stats.HomingTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
						stats.HomingSample ??= homing;
					}
					else ok = homing.TryComputeParallelVelocity(this, curVx, curVy, out nextVx, out nextVy, out mod);
					if (!ok) {
						commit = default;
						return 0;
					}
					if (mod) {
						curVx = nextVx;
						curVy = nextVy;
						velModified = true;
					}
				}
				else if (c is VelocityBehaviour vel) {
					if (!hasVel) {
						if (vel.HasDirectFieldBagAccess || !vel.TryGetFastVelocity(out curVx, out curVy)) {
							commit = default;
							return 0;
						}
						primaryVel = vel;
						hasVel = true;
					}
					bool ok;
					float nextVx, nextVy;
					int nextPrevX, nextPrevY;
					bool commitAir;
					if (profile) {
						long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
						ok = vel.TryComputeParallelAirStep(frame, curVx, curVy, out nextVx, out nextVy, out nextPrevX, out nextPrevY, out commitAir);
						stats.VelocityTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
						stats.VelocitySample ??= vel;
					}
					else ok = vel.TryComputeParallelAirStep(frame, curVx, curVy, out nextVx, out nextVy, out nextPrevX, out nextPrevY, out commitAir);
					if (!ok) {
						commit = default;
						return 0;
					}
					if (commitAir) {
						curVx = nextVx;
						curVy = nextVy;
						velModified = true;
						commit.Velocity = vel;
						commit.WriteAirStep = true;
						commit.PrevX = nextPrevX;
						commit.PrevY = nextPrevY;
					}
				}
				else if (c is SineWaveMotion sine) {
					if (!hasVel)
						continue;
					bool ok;
					float nextVx, nextVy;
					int nextLifetime;
					if (profile) {
						long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
						ok = sine.TryComputeParallelStep(curVx, curVy, out nextVx, out nextVy, out nextLifetime);
						stats.SineTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
						stats.SineSample ??= sine;
					}
					else ok = sine.TryComputeParallelStep(curVx, curVy, out nextVx, out nextVy, out nextLifetime);
					if (!ok) {
						commit = default;
						return 0;
					}
					curVx = nextVx;
					curVy = nextVy;
					velModified = true;
					if (commit.Sine == null) {
						commit.Sine = sine;
						commit.SineLifetime = nextLifetime;
					}
					else {
						(commit.ExtraSines ??= new()).Add((sine, nextLifetime));
					}
				}
			}
			if (velModified && primaryVel != null) {
				commit.Velocity = primaryVel;
				commit.Vx = curVx;
				commit.Vy = curVy;
				commit.WriteVelocity = true;
			}
		}
		return (byte)(1 | (hasProjScript ? 2 : 0) | (hasAfterProjectile ? 4 : 0));
	}

	private protected void RunEntityBatch(int n, HashSet<NoitaComponent> effectsUpdated)
	{
		bool hasPlayerFields = _playerProjectileFields.Count != 0;
		bool hasEffects = effectsUpdated.Count != 0;
		bool hasFirst = _firstUpdateNextFrame.Count != 0;
		bool hasMarked = _markedForRemoval.Count != 0;
		int liveCount = Math.Min(n, _live.Count);
		bool allowParallel = liveCount >= 128 && CanRunParallelLiveBatch;
		if (allowParallel) {
			if (_parallelEntityFlags.Length < liveCount) {
				int cap = Math.Max(liveCount, _parallelEntityFlags.Length * 2);
				_parallelEntityFlags = new byte[cap];
				_parallelMotionCommits = new ParallelMotionCommit[cap];
			}
			else if (_parallelMotionCommits.Length < liveCount) {
				_parallelMotionCommits = new ParallelMotionCommit[_parallelEntityFlags.Length];
			}
			long frame = Frame;
			PrepareHomingFrameSnapshot();
			for (int i = 0; i < liveCount; i++) {
				NoitaEntity e = _live[i];
				e.EnsureComponentCache();
				if (!e.Alive || e.GetType() != typeof(NoitaEntity) ||
					(hasFirst && _firstUpdateNextFrame.Contains(e)) ||
					(hasMarked && CharacterTriggerRetired(e)) ||
					(hasPlayerFields && _playerProjectileFields.Contains(e)) ||
					!e.HasFrameUpdateComponents)
					continue;
				using var preComps = e.ReadFrameUpdateComponents();
				foreach (NoitaComponent c in preComps) {
					if (!c.Enabled || c.Entity != e || (hasEffects && effectsUpdated.Contains(c)))
						continue;
					if (c is HomingBehaviour homing)
						homing.PrepareForParallel(this, frame);
					else if (c is VelocityBehaviour vel)
						vel.PrepareForParallel(frame);
					else if (c is SineWaveMotion sine)
						sine.PrepareForParallel();
				}
			}
			Cells.BodyCells.AnyInBoxFast(0, 0, -1, -1);
			Content.World.NoitaBiomeModifiers.AtNoita(0, 0);
			bool profile = Profile;
			long tParallel0 = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			long homingTotal = 0, velTotal = 0, sineTotal = 0;
			NoitaComponent homingSample = null, velSample = null, sineSample = null;
			System.Threading.Tasks.Parallel.For(0, liveCount,
				Core.ParallelismPolicy.ForServer(Terraria.Main.dedServ),
				static () => default(ParallelMotionStats),
				(i, _, stats) => {
					_parallelEntityFlags[i] = TryParallelEntityMotion(_live[i], frame, hasFirst, hasMarked, hasPlayerFields,
						hasEffects, effectsUpdated, profile, ref stats, ref _parallelMotionCommits[i]);
					return stats;
				},
				stats => {
					if (!profile) return;
					lock (_profileLock) {
						homingTotal += stats.HomingTicks;
						velTotal += stats.VelocityTicks;
						sineTotal += stats.SineTicks;
						homingSample ??= stats.HomingSample;
						velSample ??= stats.VelocitySample;
						sineSample ??= stats.SineSample;
					}
				});
			if (profile) {
				long wallTicks = System.Diagnostics.Stopwatch.GetTimestamp() - tParallel0;
				long cpuTotal = homingTotal + velTotal + sineTotal;
				if (wallTicks > 0 && cpuTotal > 0) {
					if (homingSample != null && homingTotal > 0)
						AddProfileTicks(homingSample, (long)(wallTicks * ((double)homingTotal / cpuTotal)));
					if (velSample != null && velTotal > 0)
						AddProfileTicks(velSample, (long)(wallTicks * ((double)velTotal / cpuTotal)));
					if (sineSample != null && sineTotal > 0)
						AddProfileTicks(sineSample, (long)(wallTicks * ((double)sineTotal / cpuTotal)));
				}
			}
		}

		for (int i = 0; i < liveCount; i++) {
			NoitaEntity e = _live[i];
			if (allowParallel) {
				byte flag = _parallelEntityFlags[i];
				if ((flag & 1) != 0) {
					ref var commit = ref _parallelMotionCommits[i];
					if (commit.WriteAirStep && commit.Velocity != null)
						commit.Velocity.CommitParallelAirStep(commit.PrevX, commit.PrevY);
					if (commit.WriteVelocity && commit.Velocity != null)
						commit.Velocity.TrySetFastVelocity(commit.Vx, commit.Vy);
					commit.Sine?.CommitParallelStep(commit.SineLifetime);
					if (commit.ExtraSines != null) {
						for (int s = 0; s < commit.ExtraSines.Count; s++)
							commit.ExtraSines[s].Sine.CommitParallelStep(commit.ExtraSines[s].Lifetime);
					}
					commit = default;
					if (flag == 1) continue;
					ProjectileBehaviour carrier = (flag & 2) != 0 ? e.FastProjectileComponent as ProjectileBehaviour : null;
					bool collectAfter = (flag & 4) != 0;
					bool seenProj = false;
					using var projComps = e.ReadFrameUpdateComponents();
					foreach (NoitaComponent c in projComps) {
						if (!c.Enabled || c.Entity != e || (hasEffects && effectsUpdated.Contains(c))) continue;
						if (carrier != null && c is LuaScriptComponent script) {
							_projectileScripts.Add((script, carrier));
							continue;
						}
						if (c is ProjectileBehaviour) {
							seenProj = true;
							continue;
						}
						if (collectAfter && seenProj &&
							c is not (LifetimeBehaviour or SpriteParticleEmitterBehaviour or ParticleEmitterBehaviour or
								ElectricityBehaviour { Crack: not null } or VerletPhysicsBehaviour { Launched: true } or
								LuaScriptComponent) &&
							!(c is VerletWeaponBehaviour && (e.First("ProjectileComponent", true) as ProjectileBehaviour)?.VerletChain != null))
							_afterProjectileMotion.Add((e, c));
					}
					continue;
				}
			}
			if (!e.Alive || (hasFirst && _firstUpdateNextFrame.Contains(e)) || (hasMarked && CharacterTriggerRetired(e)) ||
				hasPlayerFields && _playerProjectileFields.Contains(e) || !e.HasFrameUpdateComponents) continue;
			UpdatedEntity = e;
			using var components = e.ReadFrameUpdateComponents();
			bool afterProjectile = false;
			foreach (NoitaComponent c in components) {
				if (!e.Alive)
					break;
				if (!c.Enabled || c.Entity != e || hasEffects && effectsUpdated.Contains(c))
					continue;
				if (c is CollisionTriggerBehaviour trigger && _characterTriggers.Contains(trigger)) continue;
				if (c is LifetimeBehaviour or SpriteParticleEmitterBehaviour or ParticleEmitterBehaviour or
					ElectricityBehaviour { Crack: not null } or VerletPhysicsBehaviour { Launched: true } ||
					c is VerletWeaponBehaviour && (e.First("ProjectileComponent", true) as ProjectileBehaviour)?.VerletChain != null)
					continue;
				if (c is ProjectileBehaviour) {
					afterProjectile = true;
					continue;
				}
				if (c is LaserEmitterBehaviour laser && e.HasTag("personal_laser")) {
					_personalLaserEmitters.Add(laser);
					continue;
				}
				if (c is LuaScriptComponent script && e.FastProjectileComponent is ProjectileBehaviour carrier) {
					_projectileScripts.Add((script, carrier));
					continue;
				}
				if (c is GameAreaEffectBehaviour area) _gameAreaEffects.Add((e, area));
				else if (c is CellEaterBehaviour eater) _cellEaters.Add((e, eater));
				else if (afterProjectile) _afterProjectileMotion.Add((e, c));
				else if (c is MortalBehaviour mortal && mortal.TryFastSkipUpdate()) continue;
				else UpdateComponent(c, e);
			}
		}
		UpdateNewProjectileMotion(n, hasPlayerFields);
		// Native area contact may retire a carrier before this frame's projectile slot visit.
		foreach (var (e, area) in _gameAreaEffects) {
			if (!e.Alive || area.Entity != e || !area.Enabled) continue;
			UpdatedEntity = e;
			UpdateComponent(area, e);
		}
		// The native pass cuts the live grid after area damage and black hole pass, before the projectile's terrain ray.
		foreach (var (e, eater) in _cellEaters) {
			if (!e.Alive || eater.Entity != e || !eater.Enabled) continue;
			UpdatedEntity = e;
			UpdateComponent(eater, e);
		}
		if (Profile) {
			long tProj = System.Diagnostics.Stopwatch.GetTimestamp();
			UpdateProjectiles(hasPlayerFields);
			_phaseRunBatchProjectilesTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tProj;
		}
		else UpdateProjectiles(hasPlayerFields);
		foreach (var (shield, parent) in _installedShieldReflections) {
			if (!shield.Enabled || shield.Entity is not { Alive: true } entity || parent is not { Alive: true } ||
				entity.Parent != parent || !IsRegistered(shield)) continue;
			UpdatedEntity = entity;
			UpdatedComponent = shield;
			SafeCall(shield, shield, static s => s.ReflectInstalledProjectiles());
		}
		foreach (var (e, c) in _afterProjectileMotion) {
			if (!e.Alive || c.Entity != e || !c.Enabled) continue;
			UpdatedEntity = e;
			UpdateComponent(c, e);
		}
		for (int i = n; i < _live.Count; i++) {
			var e = _live[i];
			if (!e.Alive || (_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(e)) ||
				e.FastProjectileComponent is not ProjectileBehaviour { Age: > 0 } shot)
				continue;
			foreach (NoitaComponent component in e.Components)
				if (component is LuaScriptComponent { Enabled: true } script) _projectileScripts.Add((script, shot));
		}
		UpdateVerletWeapons();
		UpdateProjectileScripts(hasEffects, effectsUpdated);
		// The spell shield samples the centre after the installed positional Lua.
		foreach (var shield in _spellShieldReflections) {
			if (!shield.Enabled || shield.Entity is not { Alive: true } entity || !IsRegistered(shield)) continue;
			UpdatedEntity = entity;
			UpdatedComponent = shield;
			SafeCall(shield, shield, static s => s.ReflectSpellProjectiles());
		}
		SolveLaunchedVerlets();
		_verletImpulses.Clear();
		// Noita's projectile-field callbacks read the positions left by this update's projectile motion.
		if (hasPlayerFields) {
			_playerProjectileFields.RemoveWhere(field => !field.Alive);
			foreach (var field in _playerProjectileFields.ToArray()) {
				if (!field.Alive || _firstUpdateNextFrame.Contains(field)) continue;
				UpdatedEntity = field;
				using var components = field.ReadComponents();
				foreach (var component in components) {
					if (field.Alive && component is not (LifetimeBehaviour or SpriteParticleEmitterBehaviour or ParticleEmitterBehaviour) &&
						component.Enabled && component.Entity == field)
						UpdateComponent(component, field);
				}
			}
		}
		// The native pass visits sprites after projectiles. The material pass then sees the same births.
		if (Profile) {
			long tEmit = System.Diagnostics.Stopwatch.GetTimestamp();
			UpdateEmitterSlots(_spriteParticleEmitterSlots, retireOwners: true);
			RetireComponentPass();
			UpdateEmitterSlots(_particleEmitterSlots, retireOwners: false);
			_phaseRunBatchEmittersTicks += System.Diagnostics.Stopwatch.GetTimestamp() - tEmit;
		}
		else {
			UpdateEmitterSlots(_spriteParticleEmitterSlots, retireOwners: true);
			RetireComponentPass();
			UpdateEmitterSlots(_particleEmitterSlots, retireOwners: false);
		}
	}

	private void UpdateNewProjectileMotion(int start, bool hasPlayerFields)
	{
		// Lua births receive and the native pass before their first step.
		int end = _live.Count;
		for (int i = start; i < end; i++) {
			var entity = _live[i];
			if (!entity.Alive || (_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(entity)) || CharacterTriggerRetired(entity) ||
				entity.FastProjectileComponent == null || hasPlayerFields && _playerProjectileFields.Contains(entity) ||
				!entity.HasFrameUpdateComponents)
				continue;
			UpdatedEntity = entity;
			using var components = entity.ReadFrameUpdateComponents();
			foreach (var component in components) {
				if (!entity.Alive) break;
				if (component is (HomingBehaviour or VelocityBehaviour) && component.Enabled && component.Entity == entity)
					UpdateComponent(component, entity);
			}
		}
	}

	private void UpdateProjectiles(bool hasPlayerFields)
	{
		HitboxVersion++;
		_updatingProjectiles = true;
		try {
			int initialCount = ProjectileSlots.Count;
			bool hasFirst = _firstUpdateNextFrame.Count != 0;
			bool hasMarked = _markedForRemoval.Count != 0;
			bool canParallel = initialCount >= 128 && CanRunParallelLiveBatch && _multiProjectileEntities.Count == 0;
			if (canParallel) {
				if (_parallelProjNeedsSerial.Length < initialCount) {
					int cap = Math.Max(initialCount, _parallelProjNeedsSerial.Length * 2);
					_parallelProjNeedsSerial = new byte[cap];
					_parallelProjDeferredX = new float[cap];
					_parallelProjDeferredY = new float[cap];
				}
				HitboxIndex.EnsureCurrent(this);
				for (int i = 0; i < initialCount; i++)
					ProjectileSlots[i]?.Entity?.EnsureComponentCache();
				for (int i = 0; i < HitboxIndex.Count; i++) {
					ref readonly var entry = ref HitboxIndex[i];
					if (entry.Active) entry.Target?.EnsureComponentCache();
				}
				Cells.BodyCells.AnyInBoxFast(0, 0, -1, -1);
				BodyDamage.PrepareOwnedBodyBounds(Frame);
				if (this is TWorld tw) {
					_ = tw.OrdinaryHostNpcs;
					_ = tw.ActiveHostPlayers;
					_ = tw.AllActivePlayersPurePlayerHerd;
				}
				Content.World.NoitaBiomeModifiers.AtNoita(0, 0);
				long tParallel0 = Profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
				System.Threading.Tasks.Parallel.For(0, initialCount, Core.ParallelismPolicy.ForServer(Terraria.Main.dedServ), i => {
					if (ProjectileSlots[i] is not ProjectileBehaviour shot || shot.Entity is not { Alive: true } e ||
						e is (PlayerProxy or CastSampleNode) || (e is NpcProxy && !AdvancesHostedProjectileCreature(e)) ||
						(hasFirst && _firstUpdateNextFrame.Contains(e)) ||
						(hasPlayerFields && _playerProjectileFields.Contains(e))) {
						_parallelProjNeedsSerial[i] = 0;
						return;
					}
					if (!shot.Enabled) {
						_parallelProjNeedsSerial[i] = (byte)(hasMarked && IsMarkedForRemoval(e) ? 4 : 0);
						return;
					}
					if (!shot.LifecycleAdded || !shot.TryParallelFreeFlightStep(this, out bool needsDeferredPos, out float dx, out float dy)) {
						_parallelProjNeedsSerial[i] = 1;
						return;
					}
					if (needsDeferredPos) {
						_parallelProjDeferredX[i] = dx;
						_parallelProjDeferredY[i] = dy;
						_parallelProjNeedsSerial[i] = (byte)(hasMarked && IsMarkedForRemoval(e) ? 3 : 2);
					}
					else {
						_parallelProjNeedsSerial[i] = (byte)(hasMarked && IsMarkedForRemoval(e) ? 4 : 0);
					}
				});
				if (Profile) {
					long dt = System.Diagnostics.Stopwatch.GetTimestamp() - tParallel0;
					NoitaComponent sample = null;
					for (int i = 0; i < initialCount; i++) {
						if (ProjectileSlots[i] is ProjectileBehaviour p) { sample = p; break; }
					}
					if (sample != null && dt > 0) AddProfileTicks(sample, dt);
				}
			}

			int nextDeferredApply = 0;
			// The native pass rereads the end after each slot. A birth before the cursor moves next update.
			for (int i = 0; i < ProjectileSlots.Count; i++) {
				if (canParallel && i < initialCount) {
					byte state = _parallelProjNeedsSerial[i];
					if (state == 0 || state == 2)
						continue;
					if (state is 3 or 4) {
						if (ProjectileSlots[i] is ProjectileBehaviour retiredShot && retiredShot.Entity is { Alive: true } retiredOwner)
							_componentPassRetirements.Add(retiredOwner);
						continue;
					}
				}
				if (canParallel) {
					int flushEnd = Math.Min(i, initialCount);
					while (nextDeferredApply < flushEnd) {
						byte flushState = _parallelProjNeedsSerial[nextDeferredApply];
						if ((flushState & 2) != 0 && ProjectileSlots[nextDeferredApply] is ProjectileBehaviour deferredShot && deferredShot.Entity is { Alive: true } deferredEntity) {
							deferredEntity.X = _parallelProjDeferredX[nextDeferredApply];
							deferredEntity.Y = _parallelProjDeferredY[nextDeferredApply];
						}
						nextDeferredApply++;
					}
				}
				if (ProjectileSlots[i] is not ProjectileBehaviour shot || shot.Entity is not { Alive: true } e ||
					e is (PlayerProxy or CastSampleNode) || (e is NpcProxy && !AdvancesHostedProjectileCreature(e)) ||
					(_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(e)) ||
					(hasPlayerFields && _playerProjectileFields.Contains(e)))
					continue;
				if (shot.Enabled) {
					UpdatedEntity = e;
					UpdateComponent(shot, e);
				}
				if (_markedForRemoval.Count != 0 && IsMarkedForRemoval(e)) _componentPassRetirements.Add(e);
			}
			if (canParallel) {
				while (nextDeferredApply < initialCount) {
					byte flushState = _parallelProjNeedsSerial[nextDeferredApply];
					if ((flushState & 2) != 0 && ProjectileSlots[nextDeferredApply] is ProjectileBehaviour deferredShot && deferredShot.Entity is { Alive: true } deferredEntity) {
						deferredEntity.X = _parallelProjDeferredX[nextDeferredApply];
						deferredEntity.Y = _parallelProjDeferredY[nextDeferredApply];
					}
					nextDeferredApply++;
				}
			}
			// A later-slot carrier retiring a child that reused an earlier FIFO projectile slot must still retire that child
			// before verlet weapon pass runs and before the native pass solves FinishingLaunch.
			if (_markedForRemoval.Count != 0) {
				for (int i = 0; i < ProjectileSlots.Count; i++) {
					if (ProjectileSlots[i] is not ProjectileBehaviour s || s.Entity is not { Alive: true } e ||
						!IsMarkedForRemoval(e) ||
						e is (PlayerProxy or CastSampleNode) || (e is NpcProxy && !AdvancesHostedProjectileCreature(e)) ||
						(_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(e)) ||
						(hasPlayerFields && _playerProjectileFields.Contains(e)) ||
						_componentPassRetirements.Contains(e))
						continue;
					_componentPassRetirements.Add(e);
				}
			}
		}
		finally { _updatingProjectiles = false; }
		// The native pass frees owners in visit order after the last possible same-frame birth.
		RetireComponentPass();
	}

	// The ProjectileComponent drives the installed Polyp and FishGiga while their host NPCs remain hittable.
	private bool AdvancesHostedProjectileCreature(NoitaEntity entity) => entity is CreatureProxy {
		FilePath: "data/entities/animals/boss_ghost/boss_ghost_polyp.xml" or "data/entities/animals/boss_fish/fish_giga.xml",
		Retired: false, Dying: false, DeathSent: false,
		Npc: { active: true, life: > 0, ModNPC: NoitaCreature { Movement: NoitaCreature.Kind.Native, PuppetOf: < 0 } host }
	} proxy && host.Proxy == proxy && !IsMarkedForRemoval(proxy) && !Polymorph.IsMorphed(proxy.Npc);

	private bool IsParallelSafePureProjectileScript(LuaScriptComponent script, ProjectileBehaviour carrier, NoitaEntity e,
		bool hasEffects, HashSet<NoitaComponent> effectsUpdated)
	{
		if (!script.LifecycleAdded || (hasEffects && effectsUpdated.Contains(script)))
			return false;
		if (!script.HasPreResolvedPureTransform(Scripts, this))
			return false;
		if (BodyLoadTransforms.ContainsKey(e.Id))
			return false;
		string file = script.CachedFile;
		if (file == "data/scripts/projectiles/orbit_shot.lua")
			return e.HitboxCount == 0;
		if (file == "data/scripts/projectiles/spiraling_shot.lua") {
			if (e.HitboxCount != 0) return false;
			int who = carrier.WhoShotIdCached;
			return who == 0 || (Get(who) is { Alive: true, RegisteredInWorld: true } && !BodyLoadTransforms.ContainsKey(who));
		}
		if (file is "data/scripts/projectiles/accelerating_shot.lua" or
			"data/scripts/projectiles/decelerating_shot.lua" or
			"data/scripts/projectiles/clipping_shot.lua")
			return e.Parent == null;
		return false;
	}

	private void UpdateProjectileScripts(bool hasEffects, HashSet<NoitaComponent> effectsUpdated)
	{
		int count = _projectileScripts.Count;
		if (count == 0) return;
		if (count >= 64 && CanRunParallelLiveBatch && Scripts is { ObserveExecution: null }) {
			long frame = Frame;
			for (int j = 0; j < count; j++) {
				var (script, carrier) = _projectileScripts[j];
				if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld)
					continue;
				e.EnsureComponentCache();
				_ = carrier.WhoShotIdCached;
				script.ScheduleAfterProjectile(frame - Math.Max(0, carrier.Age - 1));
				script.PreResolveFastBinding();
				if (script.IsVerifiedPureTransform)
					ProjectionSpellScripts.PreWarmPureScriptCache(this, script);
			}
			_projectileScriptGroups.Clear();
			int idx = 0;
			while (idx < count) {
				NoitaEntity groupEntity = _projectileScripts[idx].Carrier.Entity;
				int start = idx++;
				while (idx < count && ReferenceEquals(_projectileScripts[idx].Carrier.Entity, groupEntity))
					idx++;
				_projectileScriptGroups.Add((start, idx - start));
			}
			int groupCount = _projectileScriptGroups.Count;
			if (_parallelScriptGroupResume.Length < groupCount) {
				int gCap = Math.Max(groupCount, _parallelScriptGroupResume.Length * 2);
				_parallelScriptGroupResume = new int[gCap];
				_parallelScriptGroupCommitEnd = new int[gCap];
				_parallelScriptGroupTransforms = new ProjectionSpellScripts.PureTransformState[gCap];
			}
			else if (_parallelScriptGroupCommitEnd.Length < groupCount || _parallelScriptGroupTransforms.Length < groupCount) {
				_parallelScriptGroupCommitEnd = new int[_parallelScriptGroupResume.Length];
				_parallelScriptGroupTransforms = new ProjectionSpellScripts.PureTransformState[_parallelScriptGroupResume.Length];
			}
			if (_parallelScriptResults.Length < count)
				_parallelScriptResults = new LuaScriptComponent.ParallelStepResult[Math.Max(count, _parallelScriptResults.Length * 2)];
			bool profile = Profile;
			long tLua0 = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			System.Threading.Tasks.Parallel.For(0, groupCount, Core.ParallelismPolicy.ForServer(Terraria.Main.dedServ), g => {
				var (start, len) = _projectileScriptGroups[g];
				int end = start + len;
				for (int j = start; j < end; j++) {
					var (script, carrier) = _projectileScripts[j];
					if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld)
						continue;
					if (!IsParallelSafePureProjectileScript(script, carrier, e, hasEffects, effectsUpdated)) {
						_parallelScriptGroupResume[g] = start;
						_parallelScriptGroupCommitEnd[g] = start;
						_parallelScriptGroupTransforms[g] = default;
						return;
					}
				}
				ProjectionSpellScripts.PureTransformState state = default;
				for (int j = start; j < end; j++) {
					var (script, carrier) = _projectileScripts[j];
					if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld) {
						_parallelScriptResults[j] = default;
						continue;
					}
					LuaScriptComponent.ParallelStepResult res;
					try {
						res = script.TryComputeParallelFast(ref state);
					}
					catch (Exception ex) {
						ComponentErrors.Report(script, ex);
						res = new LuaScriptComponent.ParallelStepResult(Handled: true, false, false, false, 0, 0, 0, false, false);
					}
					_parallelScriptResults[j] = res;
					if (!res.Handled) {
						_parallelScriptGroupResume[g] = j;
						_parallelScriptGroupCommitEnd[g] = j;
						_parallelScriptGroupTransforms[g] = state;
						return;
					}
				}
				_parallelScriptGroupResume[g] = -1;
				_parallelScriptGroupCommitEnd[g] = end;
				_parallelScriptGroupTransforms[g] = state;
			});
			if (profile) {
				long dt = System.Diagnostics.Stopwatch.GetTimestamp() - tLua0;
				NoitaComponent sample = _projectileScripts[0].Script;
				if (dt > 0) AddProfileTicks(sample, dt);
			}
			for (int g = 0; g < groupCount; g++) {
				var (start, len) = _projectileScriptGroups[g];
				int end = start + len;
				int commitEnd = _parallelScriptGroupCommitEnd[g];
				for (int j = start; j < commitEnd; j++) {
					var (script, carrier) = _projectileScripts[j];
					if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld)
						continue;
					script.CommitParallelFast(in _parallelScriptResults[j]);
					_parallelScriptResults[j] = default;
				}
				if (commitEnd > start) {
					ProjectionSpellScripts.CommitPureTransformState(this, in _parallelScriptGroupTransforms[g]);
					_parallelScriptGroupTransforms[g] = default;
				}
				int resume = _parallelScriptGroupResume[g];
				if (resume < 0) continue;
				for (int j = resume; j < end; j++) {
					var (script, carrier) = _projectileScripts[j];
					if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld) continue;
					UpdatedEntity = e;
					script.ScheduleAfterProjectile(frame - Math.Max(0, carrier.Age - 1));
					UpdateComponent(script, e);
				}
			}
			return;
		}
		foreach (var (script, carrier) in _projectileScripts) {
			if (carrier.Entity is not { Alive: true } e || script.Entity != e || !script.Enabled || !script.IsRegisteredInWorld) continue;
			UpdatedEntity = e;
			script.ScheduleAfterProjectile(Frame - Math.Max(0, carrier.Age - 1));
			UpdateComponent(script, e);
		}
	}

	private protected void ClearProjectileBatch()
	{
		_gameAreaEffects.Clear();
		_cellEaters.Clear();
		_afterProjectileMotion.Clear();
		_installedShieldReflections.Clear();
		_spellShieldReflections.Clear();
		_componentPassRetirements.Clear();
		_characterTriggers.Clear();
		_projectileScripts.Clear();
		_preLuaOriginEpoch++;
		if (Profile) FlushProfileTicks();
	}

	private bool CanUpdateSlottedComponent(NoitaEntity entity)
	{
		if (entity is not { Alive: true } || entity is PlayerProxy or CastSampleNode) return false;
		// TWorld.Host adds authored creature proxies to the live component simulation.
		if (entity is NpcProxy npc && (npc.Retired || !npc.Npc.active || npc is not (CreatureProxy or PhysicsCreatureProxy)))
			return false;
		return (_firstUpdateNextFrame.Count == 0 || !_firstUpdateNextFrame.Contains(entity)) && !CharacterTriggerRetired(entity);
	}

	private void UpdateEmitterSlots(ComponentSlots slots, bool retireOwners)
	{
		bool hasWaiting = HasWaitingComponents;
		if (!retireOwners) {
			if (!Terraria.Main.dedServ &&
				Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer &&
				!IsPrivateCast &&
				Particles.Forward == null &&
				ParticleEmitterBehaviour.Emitted == null &&
				!CastEvents.Current.HasValue &&
				!hasWaiting &&
				slots.Count >= 128) {
				if (Profile) {
					long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
					ParticleEmitterBehaviour.UpdateParticleEmitterSlotsParallel(this, slots, slots.Count, _updateComponentCached, out long serialFallbackTicks, measureSerialFallback: true);
					long dt = System.Diagnostics.Stopwatch.GetTimestamp() - t0 - serialFallbackTicks;
					NoitaComponent sample = null;
					for (int i = 0; i < slots.Count; i++) {
						if (slots[i] is ParticleEmitterBehaviour pe) { sample = pe; break; }
					}
					if (sample != null && dt > 0) AddProfileTicks(sample, dt);
				}
				else {
					ParticleEmitterBehaviour.UpdateParticleEmitterSlotsParallel(this, slots, slots.Count, _updateComponentCached, out _);
				}
				return;
			}
			bool allowFast = (Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer ||
				(Terraria.Main.netMode == Terraria.ID.NetmodeID.Server && Terraria.Main.dedServ)) &&
				!IsPrivateCast &&
				Particles.Forward == null &&
				ParticleEmitterBehaviour.Emitted == null &&
				!CastEvents.Current.HasValue;
			bool matterActive = Cells.Matter.Active;
			bool enemyDeathMatter = NoitaWorldConfig.EnemyDeathMatter;
			Core.Cells.CellWorld cells = Cells.MatterSystem.World;
			Core.Cells.NoitaMaterials rules = Cells.MatterSystem.Rules;
			byte satMask = allowFast ? Particles.GetAuthoredSaturatedPoolMask(cells) : (byte)0;
			bool profile = Profile;
			long fastStart = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			long fallbackTicks = 0;
			ParticleEmitterBehaviour fastSample = null;
			for (int i = 0; i < slots.Count; i++) {
				if (slots[i] is not { } emitter)
					continue;
				if (emitter is ParticleEmitterBehaviour pe) {
					if (!pe.Enabled)
						continue;
					NoitaEntity entity = pe.Entity;
					if (entity is not { Alive: true } || entity is PlayerProxy or CastSampleNode ||
						(entity is NpcProxy npc && (npc.Retired || !npc.Npc.active || npc is not (CreatureProxy or PhysicsCreatureProxy))) ||
						(_firstUpdateNextFrame.Count != 0 && _firstUpdateNextFrame.Contains(entity)) ||
						CharacterTriggerRetired(entity) ||
						(hasWaiting && WaitingForComponent(entity)))
						continue;
					if (pe.LifecycleAdded) {
						UpdatedEntity = entity;
						UpdatedComponent = pe;
						if (pe.TryFastCosmeticSaturatedStep(this, allowFast, satMask, matterActive, enemyDeathMatter, cells, rules)) {
							fastSample ??= pe;
							continue;
						}
						long fb0 = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
						SafeCallUpdate(pe);
						if (allowFast) satMask = Particles.GetAuthoredSaturatedPoolMask(cells);
						if (profile) {
							long dt = System.Diagnostics.Stopwatch.GetTimestamp() - fb0;
							AddProfileTicks(pe, dt);
							fallbackTicks += dt;
						}
						continue;
					}
					long init0 = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
					UpdatedEntity = entity;
					UpdateComponent(pe, entity);
					if (allowFast) satMask = Particles.GetAuthoredSaturatedPoolMask(cells);
					if (profile)
						fallbackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - init0;
					continue;
				}
				if (emitter.Entity is not { } nonPeOwner || !CanUpdateSlottedComponent(nonPeOwner))
					continue;
				if (emitter.Enabled) {
					long other0 = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
					UpdatedEntity = nonPeOwner;
					UpdateComponent(emitter, nonPeOwner);
					if (profile)
						fallbackTicks += System.Diagnostics.Stopwatch.GetTimestamp() - other0;
				}
			}
			if (profile && fastSample != null) {
				long net = (System.Diagnostics.Stopwatch.GetTimestamp() - fastStart) - fallbackTicks;
				if (net > 0) AddProfileTicks(fastSample, net);
			}
			return;
		}
		for (int i = 0; i < slots.Count; i++) {
			if (slots[i] is not { } emitter)
				continue;
			if (!emitter.Enabled) {
				if (retireOwners && _markedForRemoval.Count != 0 && emitter.Entity is { } deadOwner &&
					IsMarkedForRemoval(deadOwner) && CanUpdateSlottedComponent(deadOwner))
					_componentPassRetirements.Add(deadOwner);
				continue;
			}
			if (emitter.Entity is not { } emitterOwner || !CanUpdateSlottedComponent(emitterOwner))
				continue;
			UpdatedEntity = emitterOwner;
			UpdateComponent(emitter, emitterOwner);
			if (retireOwners && _markedForRemoval.Count != 0 && IsMarkedForRemoval(emitterOwner)) _componentPassRetirements.Add(emitterOwner);
		}
	}

	private void RetireComponentPass()
	{
		foreach (var entity in _componentPassRetirements) RetireMarkedEntity(entity);
		_componentPassRetirements.Clear();
	}

	private void UpdateVerletWeapons()
	{
		_launchedVerlets.RemoveAll(shot => shot.VerletChain is not { Entity: { Alive: true } child } chain || !child.Components.Contains(chain) ||
			!chain.FinishingLaunch && (shot.Entity is not { Alive: true } || child.Parent != shot.Entity || !shot.Entity.Components.Contains(shot)));
		// The native pass consumes every weapon's previous points before the native pass advances the visible chains.
		for (int i = 0; i < _launchedVerlets.Count; i++) {
			var root = _launchedVerlets[i].Entity;
			if (root is not { Alive: true } || _firstUpdateNextFrame.Contains(root) || root.First<VerletWeaponBehaviour>() is not { } weapon) continue;
			UpdatedEntity = root;
			UpdateComponent(weapon, root);
		}
	}

	private void SolveLaunchedVerlets()
	{
		// A chain born in projectile Lua can already take part in the same update's solver pass.
		for (int i = 0; i < _launchedVerlets.Count; i++) {
			var shot = _launchedVerlets[i];
			if (shot.VerletChain is not { Enabled: true, Entity: { Alive: true } child } chain || _firstUpdateNextFrame.Contains(child)) continue;
			// The native pass visits the detached, marked holder after its weapon has left the projectile slots.
			if (!chain.FinishingLaunch && (shot.Entity is not { Alive: true } root || child.Parent != root)) continue;
			UpdatedEntity = child;
			UpdateComponent(chain, child);
		}
	}

	private protected void UpdateComponent(NoitaComponent component, NoitaEntity entity)
	{
		if (HasWaitingComponents && WaitingForComponent(entity)) return;
		if (!component.Enabled || !entity.Alive || component.Entity != entity) return;
		if (!component.LifecycleAdded && !_lifecycle.PrepareUpdate(entity, component)) return;
		if (!component.HasFrameUpdate) return;
		UpdatedComponent = component;
		if (Profile) {
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			SafeCallUpdate(component);
			AddProfileTicks(component, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
		}
		else SafeCallUpdate(component);
	}

	private void SafeCallUpdate(NoitaComponent c)
	{
		if (this is not OwnerSpellWorld &&
			(Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer ||
			(Terraria.Main.netMode == Terraria.ID.NetmodeID.Server && c.CastInvocation == null && CastEvents.Current == null && !Multiplayer.TerrainPrediction.Simulating))) {
			if (c.UsesTerrainScope) {
				using var spTerrain = TerrainProtection.Enter(c.Entity);
				try {
					c.Update();
				}
				catch (Exception ex) {
					ComponentErrors.Report(c, ex);
				}
			}
			else {
				try {
					c.Update();
				}
				catch (Exception ex) {
					ComponentErrors.Report(c, ex);
				}
			}
			return;
		}
		SafeCall(c, c, static comp => comp.Update(), CastEventSite.Update);
	}


	public static void SafeCall(NoitaComponent c, Action a) => SafeCall(c, a, static cb => cb(), CastEventSite.Update);

	private static void SafeCall(NoitaComponent c, Action a, CastEventSite site) => SafeCall(c, a, static cb => cb(), site);

	public static void SafeCall<TState>(NoitaComponent c, TState state, Action<TState> a) => SafeCall(c, state, a, CastEventSite.Update);

	internal static void SafeCall<TState>(NoitaComponent c, TState state, Action<TState> a, CastEventSite site)
	{
		var owner = c.World as OwnerSpellWorld;
		if (owner == null &&
			(Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer ||
			(Terraria.Main.netMode == Terraria.ID.NetmodeID.Server && c.CastInvocation == null && CastEvents.Current == null && !Multiplayer.TerrainPrediction.Simulating))) {
			if (c.UsesTerrainScope) {
				using var spTerrain = TerrainProtection.Enter(c.Entity);
				try {
					a(state);
				}
				catch (Exception ex) {
					ComponentErrors.Report(c, ex);
				}
			}
			else {
				try {
					a(state);
				}
				catch (Exception ex) {
					ComponentErrors.Report(c, ex);
				}
			}
			return;
		}
		// Nested activation and death unwind to the outer callback before removing the affected tree.
		bool entry = owner != null && !owner.InCallback && !owner.InLaunch;
		if (entry) owner.InCallback = true;
		using var callback = CastEvents.Enter(c, site);
		using var terrainSource = TerrainProtection.Enter(c.Entity);
		try {
			a(state);
		}
		catch (Exception ex) {
			if (owner != null) {
				if (ex is PredictionTerrainUnavailableException missing) missing.Phase ??= c.TypeName;
				if (c is LuaScriptComponent && OwnerSpellWorld.MissingActorRead(ex)?.LaunchedProjectile is { } child) {
					OwnerCastReconciliation.Suspend(child, ex);
					return;
				}
				if (!entry || CastEvents.Current is not { } key) throw;
				if (owner.DirectKey(c,out var directlyAttached)) OwnerCastReconciliation.Suspend(directlyAttached,ex);
				else if (CastPredictionBridge.TryKey(c.Entity, out var entityKey)) OwnerCastReconciliation.Suspend(entityKey, ex);
				else owner.Defer(key.Cast, ex);
				return;
			}
			ComponentErrors.Report(c, ex);
		}
		finally { if (entry) owner.InCallback = false; }
	}

	internal static TResult SafeCall<TState, TResult>(NoitaComponent c, TState state, Func<TState, TResult> fn, CastEventSite site = CastEventSite.Update)
	{
		var owner = c.World as OwnerSpellWorld;
		if (owner == null && Terraria.Main.netMode == Terraria.ID.NetmodeID.SinglePlayer) {
			using var spTerrain = TerrainProtection.Enter(c.Entity);
			try {
				return fn(state);
			}
			catch (Exception ex) {
				ComponentErrors.Report(c, ex);
				return default;
			}
		}
		bool entry = owner != null && !owner.InCallback && !owner.InLaunch;
		if (entry) owner.InCallback = true;
		using var callback = CastEvents.Enter(c, site);
		using var terrainSource = TerrainProtection.Enter(c.Entity);
		try {
			return fn(state);
		}
		catch (Exception ex) {
			if (owner != null) {
				if (ex is PredictionTerrainUnavailableException missing) missing.Phase ??= c.TypeName;
				if (c is LuaScriptComponent && OwnerSpellWorld.MissingActorRead(ex)?.LaunchedProjectile is { } child) {
					OwnerCastReconciliation.Suspend(child, ex);
					return default;
				}
				if (!entry || CastEvents.Current is not { } key) throw;
				if (owner.DirectKey(c, out var directlyAttached)) OwnerCastReconciliation.Suspend(directlyAttached, ex);
				else if (CastPredictionBridge.TryKey(c.Entity, out var entityKey)) OwnerCastReconciliation.Suspend(entityKey, ex);
				else owner.Defer(key.Cast, ex);
				return default;
			}
			ComponentErrors.Report(c, ex);
			return default;
		}
		finally { if (entry) owner.InCallback = false; }
	}


	private static void SafeCallAdded(NoitaComponent component) =>
		SafeCall(component, component, static c => c.EnsureAdded(), CastEventSite.Added);

	public override void OnComponentAddedLive(NoitaComponent component)
	{
		if (component.Entity != null)
			ComponentLifecycle.Sort(component.Entity);
		SafeCallAdded(component);
	}
}
