using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using NoitaWorld.Content.Perks;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.Wand;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// ProjectileComponent: lifetime, movement with tile collision and bounces, entity hits with Noita damage types,
/// explosions, and the wand's trigger payloads (timer / hit / death).
/// </summary>
public sealed partial class ProjectileBehaviour() : NoitaComponent("ProjectileComponent"), IOrdered
{
	internal const string CriticalImpact = "data/entities/particles/critical_hit.xml";
	public int Order => 40;
	public override bool UsesTerrainScope => false;

	public NoitaEntity Shooter { get; set; }
	internal bool GameplayRetirement { get; private set; }
	private NoitaEntity _directShooter;
	internal NoitaEntity DamageSource => _directShooter ?? Shooter;
	public float DamageScale { get; set; } = 1f;
	/// <summary>The game-mode strength of the creature that shot it (1 for players and the world): on its blows to players.</summary>
	public float HostileStrength { get; set; } = 1f;
	public int DurabilityBonus { get; set; }
	/// <summary>The wand shot node this projectile came from (trigger kind + payload), if any.</summary>
	public ShotProjectile Shot { get; set; }
	internal bool HasPendingContactPayload =>
		Shot != null && ProjectileRules.ReleasesPayloadOnEntityHit(Shot.Trigger, _triggered, Shot.Payload != null);
	public float ChildSpeedMultiplier { get; set; } = 1f;
	public bool Initialized { get; set; }
	internal int BerserkCopies { get; set; }

	public int Age { get; private set; }
	public int HitCount { get; private set; }
	private int _life = -1;
	private bool _triggered, _dying;
	private Vector2 _lastVel;
	internal Vector2 LastVelocity => _lastVel;
	private int _firstHitKey = int.MinValue;
	private long _firstHitFrame;
	private Dictionary<int, long> _hitFrames;
	private HashSet<int> _penetrated;
	private readonly record struct Contact(NoitaEntity Target, float Entry, Vector2 Point, NoitaComponent Box = null)
	{
		internal float Multiplier => Box?.F("damage_multiplier", 1) ?? 1;
		internal bool Deflects => Multiplier < .0001f;
	}
	private List<Contact> _passThrough;
	private struct HotConfig
	{
		internal uint Version;
		internal bool DoMoveToUpdate, CollideWithEntities, CollideWithWorld, PenetrateWorld, PenetrateEntities;
		internal bool LowSpeedDeath, NeverHitPlayer, VelocitySetsScale, DieOnLiquidCollision, VelocitySetsRotation, FriendlyFire;
		internal bool OnCollisionDie, OnCollisionRemoveProjectile, OnCollisionSpawnEntity;
		internal bool OnLifetimeOutExplode, OnDeathExplode, ExplosionDontDamageShooter, OnDeathGfxLeaveSprite, OnDeathEmitParticle;
		internal float PenetrateWorldVelocityCoeff, LowSpeedLimit, GroundPenetrationCoeff, VelocityUpdatesAnimation, AngularVelocity;
		internal float VelocitySetsScaleCoeff, InitialSpeed, Damage;
		internal int ShooterFrames, BouncesLeft, LastFrameDamaged, DamageEveryFrames, WhoShotId, ShooterHerdId, EntityThatShotId;
		internal string CollideWithTag, ExcludedTag, SpawnEntity;
	}
	private HotConfig _hot = new() { Version = uint.MaxValue };
	private uint _nonHotConfigWrites;

	private ref readonly HotConfig Hot()
	{
		uint stamp = unchecked(FieldVersion - _nonHotConfigWrites);
		if (!HasDirectFieldBagAccess && _hot.Version == stamp)
			return ref _hot;
		_hot.DoMoveToUpdate = B("do_moveto_update", true);
		_hot.CollideWithEntities = B("collide_with_entities", true);
		_hot.CollideWithWorld = B("collide_with_world", true);
		_hot.PenetrateWorld = B("penetrate_world");
		_hot.PenetrateEntities = B("penetrate_entities");
		_hot.LowSpeedDeath = B("die_on_low_velocity");
		_hot.NeverHitPlayer = B("never_hit_player");
		_hot.VelocitySetsScale = B("velocity_sets_scale");
		_hot.DieOnLiquidCollision = B("die_on_liquid_collision");
		_hot.VelocitySetsRotation = B("velocity_sets_rotation", true);
		_hot.FriendlyFire = B("friendly_fire");
		_hot.OnCollisionDie = B("on_collision_die", true);
		_hot.OnCollisionRemoveProjectile = B("on_collision_remove_projectile");
		_hot.OnCollisionSpawnEntity = B("on_collision_spawn_entity", true);
		_hot.OnLifetimeOutExplode = B("on_lifetime_out_explode");
		_hot.OnDeathExplode = B("on_death_explode");
		_hot.ExplosionDontDamageShooter = B("explosion_dont_damage_shooter");
		_hot.OnDeathGfxLeaveSprite = B("on_death_gfx_leave_sprite");
		_hot.OnDeathEmitParticle = B("on_death_emit_particle");
		_hot.PenetrateWorldVelocityCoeff = F("penetrate_world_velocity_coeff", .6f);
		_hot.LowSpeedLimit = F("die_on_low_velocity_limit", 50);
		_hot.GroundPenetrationCoeff = F("ground_penetration_coeff");
		_hot.VelocityUpdatesAnimation = F("velocity_updates_animation");
		_hot.AngularVelocity = F("angular_velocity");
		_hot.VelocitySetsScaleCoeff = F("velocity_sets_scale_coeff", 1f);
		_hot.InitialSpeed = F("mInitialSpeed", -1f);
		_hot.Damage = F("damage", 1f);
		_hot.ShooterFrames = I("collide_with_shooter_frames", -1);
		_hot.BouncesLeft = I("bounces_left");
		_hot.LastFrameDamaged = I("mLastFrameDamaged");
		_hot.DamageEveryFrames = I("damage_every_x_frames", -1);
		_hot.WhoShotId = I("mWhoShot");
		_hot.ShooterHerdId = I("mShooterHerdId", -1);
		_hot.EntityThatShotId = I("mEntityThatShot");
		_hot.CollideWithTag = S("collide_with_tag", "hittable");
		_hot.ExcludedTag = S("dont_collide_with_tag");
		_hot.SpawnEntity = S("spawn_entity");
		if (!HasDirectFieldBagAccess)
			System.Threading.Volatile.Write(ref _hot.Version, stamp);
		return ref _hot;
	}
	private bool DefaultHitTag => Hot().CollideWithTag == "hittable";
	internal float VelocityUpdatesAnimationCached => Hot().VelocityUpdatesAnimation;
	internal int WhoShotIdCached => Hot().WhoShotId;
	internal bool TryGetShooterHerdIdSafe(out int herdId)
	{
		if (!HasDirectFieldBagAccess && System.Threading.Volatile.Read(ref _hot.Version) == unchecked(FieldVersion - _nonHotConfigWrites)) {
			herdId = _hot.ShooterHerdId;
			return true;
		}
		herdId = 0;
		return false;
	}
	internal float DamageCached => Hot().Damage;
	internal bool OnDeathExplodeCached => Hot().OnDeathExplode;
	internal bool CollideWithEntitiesCached => Hot().CollideWithEntities;
	internal string ExcludedTagCached => Hot().ExcludedTag;

	private const ushort DirtyInitialSpeed = 1, DirtyShooterFrames = 2, DirtyLastFrameDamaged = 4, DirtyBouncesLeft = 8,
		DirtyOnDeathExplode = 16, DirtyWhoShot = 32, DirtyShooterHerdId = 64, DirtyEntityThatShot = 128,
		DirtyFriendlyFire = 256, DirtyDamage = 512, DirtyLifetime = 1024;
	private ushort _dirtyBagMask;
	private static readonly object BoxedTrue = true, BoxedFalse = false, BoxedMinusOneFloat = -1f, BoxedZeroFloat = 0f, BoxedOneFloat = 1f;
	private static readonly object[] BoxedSmallInts = CreateBoxedSmallInts();

	private static object[] CreateBoxedSmallInts()
	{
		var arr = new object[66];
		for (int i = 0; i < arr.Length; i++) arr[i] = i - 1;
		return arr;
	}

	private static object BoxInt(int v) => (uint)(v + 1) < (uint)BoxedSmallInts.Length ? BoxedSmallInts[v + 1] : v;
	private static object BoxCommonFloat(float v) => v == -1f ? BoxedMinusOneFloat : v == 0f ? BoxedZeroFloat : v == 1f ? BoxedOneFloat : v;

	private void FlushDirtyFields()
	{
		ushort mask = _dirtyBagMask;
		if (mask == 0) return;
		_dirtyBagMask = 0;
		if ((mask & DirtyInitialSpeed) != 0) {
			_nonHotConfigWrites++;
			base.Set("mInitialSpeed", BoxCommonFloat(_hot.InitialSpeed));
		}
		if ((mask & DirtyShooterFrames) != 0) {
			_nonHotConfigWrites++;
			base.Set("collide_with_shooter_frames", BoxInt(_hot.ShooterFrames));
		}
		if ((mask & DirtyLastFrameDamaged) != 0) {
			_nonHotConfigWrites++;
			base.Set("mLastFrameDamaged", BoxInt(_hot.LastFrameDamaged));
		}
		if ((mask & DirtyBouncesLeft) != 0) {
			_nonHotConfigWrites++;
			base.Set("bounces_left", BoxInt(_hot.BouncesLeft));
		}
		if ((mask & DirtyOnDeathExplode) != 0) {
			_nonHotConfigWrites++;
			base.Set("on_death_explode", _hot.OnDeathExplode ? BoxedTrue : BoxedFalse);
		}
		if ((mask & DirtyWhoShot) != 0) {
			_nonHotConfigWrites++;
			base.Set("mWhoShot", BoxInt(_hot.WhoShotId));
		}
		if ((mask & DirtyShooterHerdId) != 0) {
			_nonHotConfigWrites++;
			base.Set("mShooterHerdId", BoxInt(_hot.ShooterHerdId));
		}
		if ((mask & DirtyEntityThatShot) != 0) {
			_nonHotConfigWrites++;
			base.Set("mEntityThatShot", BoxInt(_hot.EntityThatShotId));
		}
		if ((mask & DirtyFriendlyFire) != 0) {
			_nonHotConfigWrites++;
			base.Set("friendly_fire", _hot.FriendlyFire ? BoxedTrue : BoxedFalse);
		}
		if ((mask & DirtyDamage) != 0) {
			_nonHotConfigWrites++;
			base.Set("damage", BoxCommonFloat(_hot.Damage));
		}
		if ((mask & DirtyLifetime) != 0) {
			_nonHotConfigWrites++;
			base.Set("lifetime", BoxInt(_life));
		}
	}

	protected override void OnBeforeFieldBagRead() => FlushDirtyFields();

	public override void OnUnloaded()
	{
		FlushDirtyFields();
		base.OnUnloaded();
	}

	public override object Get(string field)
	{
		ushort mask = _dirtyBagMask;
		if (mask != 0) {
			switch (field) {
				case "mInitialSpeed" when (mask & DirtyInitialSpeed) != 0: return BoxCommonFloat(_hot.InitialSpeed);
				case "collide_with_shooter_frames" when (mask & DirtyShooterFrames) != 0: return BoxInt(_hot.ShooterFrames);
				case "mLastFrameDamaged" when (mask & DirtyLastFrameDamaged) != 0: return BoxInt(_hot.LastFrameDamaged);
				case "bounces_left" when (mask & DirtyBouncesLeft) != 0: return BoxInt(_hot.BouncesLeft);
				case "on_death_explode" when (mask & DirtyOnDeathExplode) != 0: return _hot.OnDeathExplode ? BoxedTrue : BoxedFalse;
				case "mWhoShot" when (mask & DirtyWhoShot) != 0: return BoxInt(_hot.WhoShotId);
				case "mShooterHerdId" when (mask & DirtyShooterHerdId) != 0: return BoxInt(_hot.ShooterHerdId);
				case "mEntityThatShot" when (mask & DirtyEntityThatShot) != 0: return BoxInt(_hot.EntityThatShotId);
				case "friendly_fire" when (mask & DirtyFriendlyFire) != 0: return _hot.FriendlyFire ? BoxedTrue : BoxedFalse;
				case "damage" when (mask & DirtyDamage) != 0: return BoxCommonFloat(_hot.Damage);
				case "lifetime" when (mask & DirtyLifetime) != 0: return BoxInt(_life);
			}
		}
		return base.Get(field);
	}

	private void SetInitialSpeed(float value)
	{
		if (HasDirectFieldBagAccess) {
			Set("mInitialSpeed", BoxCommonFloat(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.InitialSpeed = value;
		_dirtyBagMask |= DirtyInitialSpeed;
	}

	internal void SetShooterFrames(int value)
	{
		if (HasDirectFieldBagAccess) {
			Set("collide_with_shooter_frames", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.ShooterFrames = value;
		_dirtyBagMask |= DirtyShooterFrames;
	}

	private void SetLastFrameDamaged(int value)
	{
		if (HasDirectFieldBagAccess) {
			Set("mLastFrameDamaged", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.LastFrameDamaged = value;
		_dirtyBagMask |= DirtyLastFrameDamaged;
	}

	private void SetBouncesLeft(int value)
	{
		if (HasDirectFieldBagAccess) {
			Set("bounces_left", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.BouncesLeft = value;
		_dirtyBagMask |= DirtyBouncesLeft;
	}

	private void SetOnDeathExplode(bool value)
	{
		if (HasDirectFieldBagAccess) {
			Set("on_death_explode", value ? BoxedTrue : BoxedFalse);
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.OnDeathExplode = value;
		_dirtyBagMask |= DirtyOnDeathExplode;
	}

	internal void SetWhoShot(int value, NoitaEntity directShooter = null)
	{
		if (HasDirectFieldBagAccess) {
			Set("mWhoShot", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.WhoShotId = value;
		_dirtyBagMask |= DirtyWhoShot;
		ApplyDirectShooter(value, directShooter);
	}

	internal void SetShooterHerdId(int value)
	{
		if (HasDirectFieldBagAccess) {
			Set("mShooterHerdId", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.ShooterHerdId = value;
		_dirtyBagMask |= DirtyShooterHerdId;
	}

	internal void SetEntityThatShot(int value)
	{
		if (HasDirectFieldBagAccess) {
			Set("mEntityThatShot", BoxInt(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.EntityThatShotId = value;
		_dirtyBagMask |= DirtyEntityThatShot;
	}

	internal void SetFriendlyFire(bool value)
	{
		if (HasDirectFieldBagAccess) {
			Set("friendly_fire", value ? BoxedTrue : BoxedFalse);
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.FriendlyFire = value;
		_dirtyBagMask |= DirtyFriendlyFire;
	}

	internal void SetDamage(float value)
	{
		if (HasDirectFieldBagAccess) {
			Set("damage", BoxCommonFloat(value));
			return;
		}
		if (_hot.Version == uint.MaxValue) Hot();
		_hot.Damage = value;
		_dirtyBagMask |= DirtyDamage;
	}

	private void SetLifetime(int value)
	{
		_life = value;
		if (HasDirectFieldBagAccess) {
			Set("lifetime", BoxInt(value));
			return;
		}
		_dirtyBagMask |= DirtyLifetime;
	}

	private void ApplyDirectShooter(int id, NoitaEntity known = null)
	{
		_directShooter = known ?? World?.Get(id);
		if (_directShooter is { } shooter) {
			Shooter = shooter.Root is PlayerProxy or CastActor { PlayerActor: true }
				? shooter.Root
				: shooter.Root.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter ?? shooter;
			Damage.InheritDpsOwner(Entity, shooter);
			if (!Initialized && Age == 0 && Damage.StrengthOfHost(Shooter.Host) is var strength && strength != 1) HostileStrength = strength;
		}
	}
	internal bool HitBatchReady {
		get {
			ref readonly var hot = ref Hot();
			return unchecked((int)World.Frame - hot.LastFrameDamaged) >= hot.DamageEveryFrames;
		}
	}

	private VelocityBehaviour Vel => Entity.CachedVelocity as VelocityBehaviour;
	private PhysicsBodyBehaviour PhysicsBody => (Entity.First("PhysicsBodyComponent") ?? Entity.First("PhysicsBody2Component")) as PhysicsBodyBehaviour;
	private static long _observedStep;
	private int _resolvedDirectId;
	private long _resolvedDirectFrame = long.MinValue;
	private NoitaEntity _resolvedDirectTarget;

	internal NoitaEntity ResolveDirectTarget(EntityWorld world, int id)
	{
		if (id == 0) return null;
		long frame = world.Frame;
		if (_resolvedDirectFrame == frame && _resolvedDirectId == id) {
			if (_resolvedDirectTarget is { Alive: true } cached && (world is not SpellWorld sw || !sw.IsMarkedForRemoval(cached)))
				return cached;
			if (_resolvedDirectTarget == null)
				return null;
		}
		NoitaEntity resolved = world.Get(id) is { Alive: true } target && (world is not SpellWorld spells || !spells.IsMarkedForRemoval(target))
			? target : null;
		_resolvedDirectId = id;
		_resolvedDirectFrame = frame;
		_resolvedDirectTarget = resolved;
		return resolved;
	}

	public override void Set(string field, object value)
	{
		if (!HasDirectFieldBagAccess) {
			switch (field) {
				case "lifetime":
					_life = value is int lv ? lv : ToInt(value, -1);
					_dirtyBagMask |= DirtyLifetime;
					return;
				case "mInitialSpeed":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.InitialSpeed = ToFloat(value, -1f);
					_dirtyBagMask |= DirtyInitialSpeed;
					return;
				case "collide_with_shooter_frames":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.ShooterFrames = value is int sf ? sf : ToInt(value, -1);
					_dirtyBagMask |= DirtyShooterFrames;
					return;
				case "mLastFrameDamaged":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.LastFrameDamaged = value is int lf ? lf : ToInt(value, 0);
					_dirtyBagMask |= DirtyLastFrameDamaged;
					return;
				case "bounces_left":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.BouncesLeft = value is int bl ? bl : ToInt(value, 0);
					_dirtyBagMask |= DirtyBouncesLeft;
					return;
				case "on_death_explode":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.OnDeathExplode = ToBool(value);
					_dirtyBagMask |= DirtyOnDeathExplode;
					return;
				case "mWhoShot":
					if (_hot.Version == uint.MaxValue) Hot();
					int who = value is int ws ? ws : ToInt(value, 0);
					_hot.WhoShotId = who;
					_dirtyBagMask |= DirtyWhoShot;
					ApplyDirectShooter(who);
					return;
				case "mShooterHerdId":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.ShooterHerdId = value is int sh ? sh : ToInt(value, -1);
					_dirtyBagMask |= DirtyShooterHerdId;
					return;
				case "mEntityThatShot":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.EntityThatShotId = value is int es ? es : ToInt(value, 0);
					_dirtyBagMask |= DirtyEntityThatShot;
					return;
				case "friendly_fire":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.FriendlyFire = ToBool(value);
					_dirtyBagMask |= DirtyFriendlyFire;
					return;
				case "damage":
					if (_hot.Version == uint.MaxValue) Hot();
					_hot.Damage = ToFloat(value, 1f);
					_dirtyBagMask |= DirtyDamage;
					return;
			}
		}
		if (field is "mInitialSpeed" or "collide_with_shooter_frames" or "mLastFrameDamaged" or "bounces_left"
			or "on_death_explode" or "lifetime" or "mWhoShot" or "mShooterHerdId" or "mEntityThatShot"
			or "friendly_fire" or "damage")
			_nonHotConfigWrites++;
		base.Set(field, value);
		if (field == "lifetime") {
			_life = I("lifetime", -1);
			return;
		}
		if (field == "mWhoShot")
			ApplyDirectShooter(I("mWhoShot"));
	}

	private static int ToInt(object value, int fallback) => value switch {
		null => fallback,
		int i => i,
		long l => unchecked((int)l),
		float f => (int)Math.Round(f),
		double d => (int)Math.Round(d),
		_ => (int)Math.Round(ToFloat(value, fallback)),
	};

	internal void RegisterLifetime(SpellWorld world)
	{
		// The native pass registers the XML component and its initial lifetime before gun modifiers.
		Func<uint, int, int, uint> sample = Diagnostics.RuntimeTestHooks.BirthRandomState is { } hook
			? (before, min, max) => hook(Entity, Diagnostics.RuntimeTestHooks.CreatingShot, min, max, before)
			: null;
		ProjectileRules.RegisterLifetime(this, ref world.MaterialEffectRandom, sample);
	}

	public override void OnAdded()
	{
		if (Shooter != null) {
			SetWhoShot(Shooter.Id, Shooter);
			if (base.Get("mShooterHerdId") == null)
				SetShooterHerdId(World.HerdRelations?.IdOf(FastHerd(Shooter.Root)) ?? -1);
		}
		if (base.Get("mInitialSpeed") == null) SetInitialSpeed(-1f);
	}

	[ThreadStatic] private static int[] t_seenStamp;
	[ThreadStatic] private static int t_queryStamp;
	[ThreadStatic] private static List<int> t_candidates;

	internal bool TryParallelFreeFlightStep(SpellWorld spellWorld, out bool needsDeferredPos, out float deferredX, out float deferredY)
	{
		needsDeferredPos = false;
		deferredX = 0f;
		deferredY = 0f;
		if (!Enabled || !Entity.Alive || _dying || Entity.GetType() != typeof(NoitaEntity)) return false;
		if (RetiringAfterMaterialLaunch) return true;
		if (HasDirectFieldBagAccess) return false;
		if (_life != -1 && _life <= 1) return false;
		if (Shot != null && ProjectileRules.ShouldFireTimer(Shot.Trigger, _triggered, Age + 1, Shot.TriggerDelayFrames))
			return false;
		bool hasHitbox = Entity.HitboxCount != 0;
		var velocity = Vel;
		if (velocity == null || velocity.HasDirectFieldBagAccess) return false;
		ref readonly var hot = ref Hot();
		if (!hot.DoMoveToUpdate || hot.VelocitySetsScale || hot.VelocityUpdatesAnimation > 0f)
			return false;
		if (PhysicsBody != null || Shooter is NpcProxy) return false;
		bool collideWithWorld = hot.CollideWithWorld, penetratesWorld = hot.PenetrateWorld;
		if (collideWithWorld && penetratesWorld) return false;
		bool solidWorld = collideWithWorld && !penetratesWorld;
		bool checkLiquid = hot.DieOnLiquidCollision &&
			(hot.OnCollisionDie || hot.OnCollisionRemoveProjectile || hot.OnCollisionSpawnEntity && hot.SpawnEntity.Length > 0);

		velocity.TryGetFastVelocity(out float vx, out float vy);
		Vector2 v = new(vx, vy);
		float limit = velocity.ApplyTerminalVelocityCached ? velocity.TerminalVelocityCached :
			velocity.LimitToMaxVelocityCached ? EntityVelocity.MaxSpeed : float.PositiveInfinity;
		float lengthSquared = v.LengthSquared();
		bool clamped = false;
		if (lengthSquared > limit * limit) {
			v = v / MathF.Sqrt(lengthSquared) * limit;
			clamped = true;
		}
		if (hot.LowSpeedDeath && v.LengthSquared() <= hot.LowSpeedLimit * hot.LowSpeedLimit)
			return false;

		Vector2 from = NoitaScale.ToWorld(Entity);
		Vector2 to = from + v * (NoitaScale.Px * NoitaScale.EntityDelta);
		if ((solidWorld && from != to) || checkLiquid) {
			if (solidWorld && (TerrainCut.Spared != null || OwnerBodies.Current != null)) return false;
			bool requireNoAxe = solidWorld && hot.GroundPenetrationCoeff > 0f && (velocity.MassCached > 0f) && NoitaWorldConfig.TerrainDestruction;
			if (!CanPruneAirSegment(from.X / NoitaScale.Px, from.Y / NoitaScale.Px, to.X / NoitaScale.Px, to.Y / NoitaScale.Px,
				requireNoLiquid: checkLiquid, requireNoAxe: requireNoAxe))
				return false;
			if (solidWorld && BodyDamage.AnyOwnedBodyInBoxFast(spellWorld.Frame, from, to)) return false;
		}
		bool shortRay = solidWorld && Vector2.DistanceSquared(from, to) < .5f * NoitaScale.Px * NoitaScale.Px;
		Vector2 contactEnd = shortRay ? from : to;
		if (hot.CollideWithEntities && unchecked((int)spellWorld.Frame - hot.LastFrameDamaged) >= hot.DamageEveryFrames &&
			HasAnyEntityHitThreadSafe(spellWorld, from, contactEnd, in hot))
			return false;

		Age++;
		if (clamped) velocity.TrySetFastVelocity(v.X, v.Y);
		if (hot.InitialSpeed < 0) {
			_lastVel = v;
			SetInitialSpeed(v.Length());
		}
		if (_life != -1) SetLifetime(_life - 1);
		if (hot.ShooterFrames > 0 && hot.CollideWithEntities)
			SetShooterFrames(hot.ShooterFrames - 1);
		float nextX = to.X / NoitaScale.Px;
		float nextY = to.Y / NoitaScale.Px;
		if (Content.World.NoitaBiomeModifiers.AtNoita(nextX, nextY).ProjectileDrag is var drag and not 1f)
			v *= drag;
		velocity.TrySetFastVelocity(v.X, v.Y);
		if (v != Vector2.Zero) {
			_lastVel = v;
			if (hot.VelocitySetsRotation)
				Entity.Rotation = MathF.Atan2(v.Y, v.X);
		}
		else if (!hot.VelocitySetsRotation) {
			Entity.Rotation += hot.AngularVelocity;
		}
		if (hasHitbox) {
			needsDeferredPos = true;
			deferredX = nextX;
			deferredY = nextY;
		}
		else {
			Entity.X = nextX;
			Entity.Y = nextY;
		}
		return true;
	}

	private static bool IsThreadSafeNativeBoxTarget(NoitaEntity target) =>
		target.FastProjectileComponent is not ProjectileBehaviour other || other.TryGetShooterHerdIdSafe(out _);

	private bool HasAnyEntityHitThreadSafe(SpellWorld spellWorld, Vector2 from, Vector2 to, in HotConfig hot)
	{
		string tag = hot.CollideWithTag, excluded = hot.ExcludedTag;
		if (tag.Length == 0) return false;
		var ray = new TileRay.HitboxRay(NoitaScale.FromWorld(from), NoitaScale.FromWorld(to));
		bool hasExcluded = excluded.Length > 0;
		bool firstRegistered = tag == "hittable";
		bool playerHerdFastPath = !hot.FriendlyFire && firstRegistered &&
			spellWorld.PlayerHerdId >= 0 && hot.ShooterHerdId == spellWorld.PlayerHerdId &&
			(NativeActor(Shooter) || Shooter == null && hot.WhoShotId == 0);
		var index = spellWorld.HitboxIndex;
		if (index.ActiveCount > 0) {
			if (playerHerdFastPath && index.NonPlayerHerdCount == 0) {
				// All active hitboxes are confirmed player-herd entities.
			}
			else if (playerHerdFastPath && index.NonPlayerHerdCount <= 32) {
				int count = index.NonPlayerHerdCount;
				for (int i = 0; i < count; i++) {
					ref readonly var entry = ref index.NonPlayerHerdEntry(i);
					if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
						entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
					NoitaEntity target = entry.Target;
					if (target == Entity) continue;
					if (ray.ClipBounds(entry.Min, entry.Max, out _) < 0) continue;
					if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
					if (spellWorld.IsMarkedForRemoval(target)) continue;
					if (target is NpcProxy or PlayerProxy) return true;
					if (!IsThreadSafeNativeBoxTarget(target)) return true;
					if (CanHitNativeBox(target, in hot)) return true;
				}
			}
			else {
				var candidates = t_candidates ??= new(32);
				if (index.QueryThreadSafe(ray.Low, ray.High, ref t_seenStamp, ref t_queryStamp, candidates, sort: false)) {
					for (int i = 0; i < candidates.Count; i++) {
						ref readonly var entry = ref index[candidates[i]];
						if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
							entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
						NoitaEntity target = entry.Target;
						if (target == Entity) continue;
						if (ray.ClipBounds(entry.Min, entry.Max, out _) < 0) continue;
						if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
						if (spellWorld.IsMarkedForRemoval(target)) continue;
						if (target is NpcProxy or PlayerProxy) return true;
						if (!IsThreadSafeNativeBoxTarget(target)) return true;
						if (CanHitNativeBox(target, in hot)) return true;
					}
				}
				else {
					int count = index.Count;
					for (int i = 0; i < count; i++) {
						ref readonly var entry = ref index[i];
						if (!entry.Active) continue;
						if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
							entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
						NoitaEntity target = entry.Target;
						if (target == Entity) continue;
						if (ray.ClipBounds(entry.Min, entry.Max, out _) < 0) continue;
						if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
						if (spellWorld.IsMarkedForRemoval(target)) continue;
						if (target is NpcProxy or PlayerProxy) return true;
						if (!IsThreadSafeNativeBoxTarget(target)) return true;
						if (CanHitNativeBox(target, in hot)) return true;
					}
				}
			}
		}
		if (spellWorld is TWorld tw) {
			Point fromPt = from.ToPoint();
			int inflate = (int)(2 * NoitaScale.Px);
			float segMinX = Math.Min(from.X, to.X), segMaxX = Math.Max(from.X, to.X);
			float segMinY = Math.Min(from.Y, to.Y), segMaxY = Math.Max(from.Y, to.Y);
			var npcs = tw.OrdinaryHostNpcs;
			for (int i = 0; i < npcs.Count; i++) {
				NPC npc = npcs[i];
				if (!npc.active) continue;
				Rectangle box = npc.Hitbox;
				if (segMaxX < box.X - inflate || segMinX > box.Right + inflate ||
					segMaxY < box.Y - inflate || segMinY > box.Bottom + inflate)
					continue;
				box.Inflate(inflate, inflate);
				if (box.Contains(fromPt) || TileRay.SegmentBox(from, to, box) >= 0)
					return true;
			}
			if (!hot.NeverHitPlayer && !(playerHerdFastPath && BerserkCopies == 0 && tw.AllActivePlayersPurePlayerHerd)) {
				var players = tw.ActiveHostPlayers;
				for (int i = 0; i < players.Count; i++) {
					Player p = players[i];
					if (!p.active) continue;
					Rectangle pbox = p.Hitbox;
					if (segMaxX < pbox.X || segMinX > pbox.Right || segMaxY < pbox.Y || segMinY > pbox.Bottom)
						continue;
					if (pbox.Contains(fromPt) || TileRay.SegmentBox(from, to, pbox) >= 0)
						return true;
				}
			}
		}
		return false;
	}

	public override void Update()
	{
		if (RetiringAfterMaterialLaunch) return;
		if (_dying) {
			if (World is TWorld waitingWorld && waitingWorld.ElectricTerminals.IsWaiting(Entity))
				return;
			if (Entity.Alive && (World is not SpellWorld spellHost || !spellHost.IsMarkedForRemoval(Entity)))
				RetireAfterDeath(null);
			return;
		}
		Age++;
		using var observed = new OwnerCastReconciliation.Step(this);
		// The native pass clamps even velocity written after velocity pass, then captures the first published speed.
		var velocity = Vel;
		if (velocity != null) {
			velocity.TryGetFastVelocity(out float vx, out float vy);
			Vector2 v = new(vx, vy);
			float limit = velocity.ApplyTerminalVelocityCached ? velocity.TerminalVelocityCached :
				velocity.LimitToMaxVelocityCached ? EntityVelocity.MaxSpeed : float.PositiveInfinity;
			float lengthSquared = v.LengthSquared();
			if (lengthSquared > limit * limit) {
				v = v / MathF.Sqrt(lengthSquared) * limit;
				velocity.TrySetFastVelocity(v.X, v.Y);
			}
			if (Hot().InitialSpeed < 0) {
				_lastVel = v;
				SetInitialSpeed(v.Length());
			}
		}
		if (Shot != null && ProjectileRules.ShouldFireTimer(Shot.Trigger, _triggered, Age, Shot.TriggerDelayFrames)) {
			// The native pass aims with the velocity after this update's clamp, before the projectile moves.
			Vector2 direction = velocity?.Velocity ?? Vector2.Zero;
			FireTrigger(direction == Vector2.Zero ? _lastVel : direction);
		}
		// the last frame of a lifetime is still flown, as in Noita: a shot with one frame to live (reduce lifetime, nolla)
		// moves once and dies where it got to, so a teleport bolt cut that short still hops
		bool expiring;
		if (!HasDirectFieldBagAccess) {
			if (_life != -1) {
				if (_life > 0) _life--;
				expiring = _life <= 0;
				if (!expiring) SetLifetime(_life);
			}
			else {
				expiring = false;
			}
		}
		else if (_life != -1 && _life <= 0) {
			expiring = true;
		}
		else {
			expiring = ProjectileRules.StepLifetime(this, ref _life);
		}
		// The native pass only enters with a VelocityComponent. A stationary shot with that component can still touch a
		// target. A growing spore without the component still runs its timer and expiry.
		ref readonly var preMove = ref Hot();
		if (velocity != null && preMove.DoMoveToUpdate) {
			if (preMove.ShooterFrames > 0 && preMove.CollideWithEntities)
				SetShooterFrames(preMove.ShooterFrames - 1);
			var body = PhysicsBody;
			// The native pass checks for Body1. Body2 supplies the launch pose and velocity of this move.
			if (World is OwnerSpellWorld) {
				if (body is { Stamped: false, Driven: true, TypeName: "PhysicsBodyComponent" })
					BodyHits();
				else if (body is not { Stamped: true })
					Move();
			}
			else {
				try {
					if (body is { Stamped: false, Driven: true, TypeName: "PhysicsBodyComponent" })
						BodyHits();
					else if (body is not { Stamped: true })
						Move();
				}
				catch (Exception ex) {
					ComponentErrors.Report(this, ex);
				}
			}
		}
		if (expiring && Entity.Alive && !_dying) {
			// The native pass flushes pending timers after the final move. External EntityKill skips this path.
			if (Shot?.Trigger == TriggerKind.Timer) {
				if (World is OwnerSpellWorld) FireTrigger();
				else {
					try { FireTrigger(); }
					catch (Exception ex) { ComponentErrors.Report(this, ex); }
				}
			}
			Die(Hot().OnLifetimeOutExplode, null, naturalExpiry: true);
		}
	}

	/// <summary>The native pass checks a driven Body1 projectile at its published position.</summary>
	private void BodyHits()
	{
		if (_dying || !Entity.Alive) return;
		Vector2 v = Vel?.Velocity ?? Vector2.Zero;
		Vector2 to = NoitaScale.ToWorld(Entity);
		if (Shooter is NpcProxy) CheckDodge(to);
		if (!B("collide_with_entities", true))
			return;
		var contact = FindEntityHit(to, to);
		if (contact.Target == null) return;
		using var terrain = TerrainProtection.Enter(Entity);
		Vector2 origin = new(Entity.X, Entity.Y);
		if (B("penetrate_entities")) HitPenetrated(contact, v, float.PositiveInfinity, origin);
		else if (contact.Deflects) {
			OwnerCastReconciliation.Hit(contact.Target, contact.Box, deflected: true);
			v = DeflectedVelocity(contact, v);
			if (Vel is { } velocity) velocity.Velocity = v;
			SetPos(to + NoitaScale.VelToWorld(v));
			return;
		}
		else if (World is OwnerSpellWorld)
			OnHitEntity(contact.Target, v, hitPoint: NoitaScale.FromWorld(contact.Point), hitbox: contact.Box);
		else {
			try { OnHitEntity(contact.Target, v, hitPoint: NoitaScale.FromWorld(contact.Point), hitbox: contact.Box); }
			catch (Exception ex) { ComponentErrors.Report(this, ex); }
		}
		if (!B("penetrate_entities") && B("on_collision_die", true))
			Die(B("on_death_explode"));
	}

	private void Move()
	{
		if (_dying || !Entity.Alive) return;
		VelocityBehaviour vel = Vel;
		Vector2 v = Vector2.Zero;
		if (vel != null) {
			vel.TryGetFastVelocity(out float vx, out float vy);
			v = new Vector2(vx, vy);
		}

		Vector2 from = NoitaScale.ToWorld(Entity);
		Vector2 to = from + v * (NoitaScale.Px * NoitaScale.EntityDelta);
		if (Shooter is NpcProxy) CheckDodge(to);
		ref readonly var hot = ref Hot();
		bool collideWithWorld = hot.CollideWithWorld;
		bool penetratesWorld = hot.PenetrateWorld;
		bool solidWorld = collideWithWorld && !penetratesWorld;
		// penetrating projectiles use the ray only to scale this step, before the character query.
		if (collideWithWorld && penetratesWorld && from != to &&
			TileRay.ProjectileContact(from, to, out _, out _, out _, out _))
			to = from + (to - from) * hot.PenetrateWorldVelocityCoeff;
		// The native passes publish the start for a step whose rounded squared length is zero. The native pass uses that
		// point for the hitbox query. A surviving shot can still finish the full step.
		bool shortRay = solidWorld && Vector2.DistanceSquared(from, to) < .5f * NoitaScale.Px * NoitaScale.Px;
		Vector2 contactEnd = shortRay ? from : to;
		// entities along the path (or around a static projectile)
		bool lowSpeedDeath = hot.LowSpeedDeath;
		float speedLimit = hot.LowSpeedLimit;
		// The terrain bore can reduce the speed before the native pass tests it.
		var contact = hot.CollideWithEntities && !(lowSpeedDeath && v.LengthSquared() <= speedLimit * speedLimit)
			? FindEntityHit(from, contactEnd) : default;
		NoitaEntity entityHit = contact.Target;
		float entityT = entityHit == null ? float.PositiveInfinity : contact.Entry;

		int bounces = hot.BouncesLeft;
		bool worldHit = false, terrainStop = false;
		float terrainT = float.PositiveInfinity;
		Vector2 hit = to, normal = Vector2.Zero;
		Point? forceCell = null;
		Point? impactTile = null;
		Body struckBody = null;
		bool struckBodyCell = false;
		float coeffMass = hot.GroundPenetrationCoeff * (vel?.MassCached ?? 0);
		bool airSegmentPruned = false;
		if (solidWorld && from != to && coeffMass > 0 && NoitaWorldConfig.TerrainDestruction &&
			(World.IsPrivateCast || Core.Multiplayer.Authority.Write())) {
			// ground penetration (lance, luminous drill): the path spends the shot's energy on the ground it meets, which
			// slows it (Noita's dig raycast)
			if (Bore(from, to, coeffMass, ref v, out hit)) {
				terrainStop = true;
				normal = Math.Abs(to.X - from.X) > Math.Abs(to.Y - from.Y) ? new Vector2(-Math.Sign(to.X - from.X), 0) : new Vector2(0, -Math.Sign(to.Y - from.Y));
				terrainT = (hit - from).Length() / Math.Max(1e-4f, (to - from).Length());
				worldHit = terrainT <= entityT;
			}
		}
		else if (solidWorld && from != to) {
			airSegmentPruned = CanPruneAirSegment(from.X / NoitaScale.Px, from.Y / NoitaScale.Px, to.X / NoitaScale.Px, to.Y / NoitaScale.Px);
			if (!airSegmentPruned && TileRay.ProjectileContactWithBodyCell(from, to, out hit, out normal,
				out Point tile, out struckBody, out forceCell)) {
				terrainStop = true;
				struckBodyCell = struckBody != null;
				if (!struckBodyCell) impactTile = tile;
				terrainT = (hit - from).Length() / Math.Max(1e-4f, (to - from).Length());
				worldHit = terrainT <= entityT || struckBodyCell && B("penetrate_entities");
			}
		}
		// rigid bodies (crates, lanterns, carts) stop it like the ground and take its push; its explosion where it hits
		// breaks what it can of them (BodyDamage)
		bool bodySweepClipped = terrainStop;
		Vector2 bodySweepEnd = bodySweepClipped ? hit : to;
		if (solidWorld && from != to && BodyDamage.AnyOwnedBodyInBoxFast(World.Frame, from, bodySweepEnd) &&
			BodyDamage.Ray(Entity, hot.CollideWithTag, Shooter is PlayerProxy or CastActor { PlayerActor: true }, from, bodySweepEnd,
			out Vector2 bodyAt, out Vector2 bodyNormal, out var struck)) {
			float bodyT = (bodyAt - from).Length() / Math.Max(1e-4f, (to - from).Length());
			if (bodyT <= entityT || B("penetrate_entities")) {
				terrainT = bodyT;
				terrainStop = worldHit = true;
				impactTile = null;
				struckBody = struck;
				struckBodyCell = false;
				forceCell = null;
				hit = bodyAt;
				normal = bodyNormal;
			}
		}
		if (worldHit && struckBody != null) {
			using var bodyHitTerrain = TerrainProtection.Enter(Entity);
			Vector2 forcePoint = hit;
			if (forceCell is { } cell)
				forcePoint = NoitaScale.ToWorld(cell.X, cell.Y);
			else if (BodyDamage.HasShotForce(v, F("physics_impulse_coeff", 300), ShotMass))
				forcePoint = BodyDamage.ProjectileForcePoint(struckBody, from, bodySweepEnd, hit, bodySweepClipped);
			// An impact on a body can also hit its active damage model when collision, tag, and native herd rules allow it.
			if (CanHitStruckBodyOwner(struckBody, in hot, out NoitaEntity bodyOwner)) {
				Vector2 impactNoita = NoitaScale.FromWorld(hit);
				if (World is OwnerSpellWorld)
					OnHitEntity(bodyOwner, v, push: false, payloadOrigin: impactNoita, hitPoint: impactNoita);
				else {
					try { OnHitEntity(bodyOwner, v, push: false, payloadOrigin: impactNoita, hitPoint: impactNoita); }
					catch (Exception ex) { ComponentErrors.Report(this, ex); }
				}
			}
			BodyDamage.PushProjectile(struckBody, forcePoint, v, F("physics_impulse_coeff", 300), ShotMass);
		}

		if (Diagnostics.RuntimeDiagnostics.Observer != null) {
			Multiplayer.CastPredictionBridge.TryKey(Entity, out var key);
			NoitaEntity stoppedBy = worldHit ? null : entityHit;
			Vector2 at = worldHit ? hit : stoppedBy != null ? contact.Point : to;
			int tx = impactTile?.X ?? (int)MathF.Floor(at.X / 16), ty = impactTile?.Y ?? (int)MathF.Floor(at.Y / 16);
			ulong mask = 0;
			if (WorldGen.InWorld(tx, ty)) {
				if (World.IsPrivateCast && Multiplayer.TerrainPrediction.TryRead(tx, ty, out var view)) mask = view.Pixels;
				else if (Main.tile[tx, ty].HasTile) mask = Cells.GroundBites.MaskOf(tx, ty, Main.tile[tx, ty]);
			}
			Diagnostics.RuntimeDiagnostics.Observer.Event("cast_chain_projectile_step", new {
				mode = World.IsPrivateCast ? "owner" : "authority", cast = key.Cast.Input, entity = Entity.Id, eventId = key.PathLow,
				parent = I("mEntityThatShot"), file = Entity.FilePath,
				fromX = from.X / NoitaScale.Px, fromY = from.Y / NoitaScale.Px, toX = to.X / NoitaScale.Px, toY = to.Y / NoitaScale.Px,
				atX = at.X / NoitaScale.Px, atY = at.Y / NoitaScale.Px, hit = worldHit || entityHit != null, worldHit,
				target = stoppedBy == null ? null : new { stoppedBy.Id, stoppedBy.FilePath, stoppedBy.PersistentId,
					kind = stoppedBy.GetType().Name, npcSlot = (stoppedBy as NpcProxy)?.Npc.whoAmI,
					npcType = (stoppedBy as NpcProxy)?.Npc.type, playerSlot = (stoppedBy as PlayerProxy)?.Player.whoAmI },
				cellX = (int)MathF.Floor(at.X / NoitaScale.Px), cellY = (int)MathF.Floor(at.Y / NoitaScale.Px),
				mask, tick = World.Frame, sequence = ++_observedStep });
		}
		if (lowSpeedDeath && v.LengthSquared() <= speedLimit * speedLimit) {
			// The native pass consumes the world ray's output before character contact, bounce or biome drag.
			SetPos(terrainStop ? hit : contactEnd);
			if (vel != null) vel.Velocity = v;
			_lastVel = v;
			// The native pass can launch a child and retain the installed modified carrier.
			if (World is SpellWorld world && RandomExplosionCollisionChild(world) is { } child) {
				using var launchTerrain = TerrainProtection.Enter(Entity);
				LaunchRandomExplosionChild(world, child, v);
			}
			else if (B("on_collision_die", true) || B("on_collision_remove_projectile") ||
				(B("on_collision_spawn_entity", true) && S("spawn_entity").Length > 0))
				Die(Hot().OnDeathExplode);
			return;
		}

		if (solidWorld && from != to && !airSegmentPruned) {
			if (entityHit != null && !contact.Deflects && !worldHit && !hot.PenetrateEntities && hot.OnCollisionDie)
				NativeSpellTileCuts.Along(this, from, Vector2.Lerp(from, to, Math.Clamp(entityT, 0, 1)), null);
			else
				NativeSpellTileCuts.Along(this, from, terrainStop ? hit : to, impactTile);
		}

		if (entityHit != null && hot.PenetrateEntities) {
			HitPenetrated(contact, v, terrainT, NoitaScale.FromWorld(terrainStop ? hit : contactEnd));
			if (!Entity.Alive) return;
			worldHit = terrainStop;
		}
		else if (entityHit != null && !worldHit && contact.Deflects) {
			OwnerCastReconciliation.Hit(contact.Target, contact.Box, deflected: true);
			// The native pass reflects from the box entry normal and advances from the proposed endpoint.
			v = DeflectedVelocity(contact, v);
			SetPos(to + NoitaScale.VelToWorld(v));
		}
		else if (entityHit != null && !worldHit) {
			SetPos(contact.Point);
			if (World is OwnerSpellWorld)
				OnHitEntity(entityHit, v, payloadOrigin: NoitaScale.FromWorld(terrainStop ? hit : contactEnd), hitbox: contact.Box);
			else {
				try { OnHitEntity(entityHit, v, payloadOrigin: NoitaScale.FromWorld(terrainStop ? hit : contactEnd), hitbox: contact.Box); }
				catch (Exception ex) { ComponentErrors.Report(this, ex); }
			}
			ref readonly var postHit = ref Hot();
			if (!postHit.PenetrateEntities && postHit.OnCollisionDie) {
				// The terminal blast uses the flight endpoint. The native pass publishes the ray entry before removal scripts.
				if (from != to) SetPos(terrainStop ? hit : contactEnd);
				Die(postHit.OnDeathExplode, contact.Point);
				return;
			}
			// A surviving moving shot finishes its step. A stationary overlap retains the ray entry written.
			if (from != to) SetPos(to);
		}

		if (worldHit) {
			if (ContactTerrain(hit, normal, v, bounces, impactTile, struckBodyCell, struckBody) is not { } outgoing) return;
			v = outgoing;
		}
		else if (entityHit == null || Hot().PenetrateEntities) {
			SetPos(to);
		}

		ref readonly var post = ref Hot();
		if (post.VelocitySetsScale) {
			// The native pass uses displacement over the first enabled sprite's frame width.
			float width = Entity.First<SpriteBehaviour>()?.MotionWidth ?? 1f;
			float distance = Vector2.Distance(from, NoitaScale.ToWorld(Entity)) / NoitaScale.Px;
			Entity.ScaleX = Math.Max(1f, distance / width * post.VelocitySetsScaleCoeff);
		}
		if (post.DieOnLiquidCollision &&
			(post.OnCollisionDie || post.OnCollisionRemoveProjectile ||
				post.OnCollisionSpawnEntity && post.SpawnEntity.Length > 0) &&
			TileRay.LiquidAt(NoitaScale.ToWorld(Entity))) {
			Die(post.OnDeathExplode);
			return;
		}
		if (post.VelocityUpdatesAnimation is > 0f and var animationRate &&
			vel?.AverageLiquidHitCountCached is not > 0) {
			// The native pass uses the integer endpoints of the accepted step, including a surviving terrain bounce.
			int dx = (int)Entity.X - (int)(from.X / NoitaScale.Px);
			int dy = (int)Entity.Y - (int)(from.Y / NoitaScale.Px);
			if (MathF.Sqrt((float)dx * dx + (float)dy * dy) * animationRate >= 1f)
				Entity.First<SpriteBehaviour>()?.AdvanceMotionFrame(dx > 0);
		}
		// projectile_drag_coeff of the biome where it got to, every frame of a do_moveto_update move (MOIST 0.965)
		if (vel != null && post.DoMoveToUpdate && Content.World.NoitaBiomeModifiers.AtNoita(Entity.X, Entity.Y).ProjectileDrag is var drag and not 1f)
			v *= drag;
		if (vel != null)
			vel.TrySetFastVelocity(v.X, v.Y);
		if (v != Vector2.Zero) {
			_lastVel = v;
			if (post.VelocitySetsRotation)
				Entity.Rotation = MathF.Atan2(v.Y, v.X);
		}
		else if (!post.VelocitySetsRotation) {
			Entity.Rotation += post.AngularVelocity;
		}
	}

	private Vector2? ContactTerrain(Vector2 hit, Vector2 rayNormal, Vector2 incoming, int bounces, Point? impactTile, bool struckBodyCell, Body struckBody)
	{
		using var terrain = TerrainProtection.Enter(Entity);
		var world = (SpellWorld)World;
		bool gridHit = impactTile.HasValue || struckBodyCell;
		Vector2 origin = NoitaScale.FromWorld(hit);
		var surface = gridHit ? world.SurfaceNormal(origin.X, origin.Y, 5f, 16) : default;
		Vector2 inward = surface.found ? new(surface.nx, surface.ny) : -rayNormal;
		Vector2 reflected = Vector2.Reflect(incoming, inward);

		// The native pass samples the terrain normal before the native pass releases the pending payload.
		if ((!gridHit || surface.found) && HasPendingContactPayload) {
			_triggered = true;
			SpawnPayload(origin, reflected, terrainReflection: gridHit);
		}

		// The native pass spawns the installed crack at a random offset along the incoming direction.
		Vector2 direction = incoming == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(incoming);
		Vector2 crackAt = origin + direction * (2 * world.RollEngineUnit());
		if (world.Spawn(Cracks.File, crackAt.X, crackAt.Y) is { } crack && crack.First<ElectricityBehaviour>()?.Crack is { } walker)
			(walker.DirX, walker.DirY) = (direction.X * 5, direction.Y * 5);

		SetBouncesLeft(bounces - 1);
		bool bounced = ProjectileRules.EvaluateBounce(new(incoming.X, incoming.Y), new(reflected.X, reflected.Y),
			gridHit, surface.found, bounces, B("bounce_at_any_angle"), B("bounce_always"), out bool reflectedBounce);
		OwnerCastReconciliation.WorldHit(hit, impactTile, bounced);
		if (bounced) {
			var (bounceOut, nextNoita) = ProjectileRules.BounceStep(new(origin.X, origin.Y), new(incoming.X, incoming.Y),
				new(reflected.X, reflected.Y), reflectedBounce, F("bounce_energy", .5f), NoitaScale.EntityDelta, world.EngineUnitDraw);
			Vector2 outgoing = new(bounceOut.X, bounceOut.Y);
			EmitGroundCollisionDebris(world, origin);
			Entity.X = nextNoita.X;
			Entity.Y = nextNoita.Y;
			float initial = F("mInitialSpeed");
			float intensity = initial > 0 ? incoming.Length() / initial : 0;
			if (float.IsFinite(intensity)) world.PlayProjectileBounce(Entity, intensity);
			Vector2 effectDirection = reflectedBounce ? inward : outgoing;
			SpawnBounceEffect(world, origin, MathF.Atan2(effectDirection.Y, effectDirection.X));
			world.PlayProjectileMaterial(hit, -inward, bounced: true, struckBody);
			return outgoing;
		}

		SetPos(hit);
		if (World is OwnerSpellWorld)
			world.PlayProjectileMaterial(hit, -inward, bounced: false, struckBody);
		else {
			try { world.PlayProjectileMaterial(hit, -inward, bounced: false, struckBody); }
			catch (Exception ex) { ComponentErrors.Report(this, ex); }
		}
		// The native pass turns a stopped projectile using its incoming heading and one shared draw; the native pass
		// zeroes velocity; the native pass skips the remainder of the free-flight move.
		Entity.Rotation = ProjectileRules.StoppedRotation(B("velocity_sets_rotation", true), Entity.Rotation,
			new(direction.X, direction.Y), world.EngineUnitDraw);
		if (incoming != Vector2.Zero) _lastVel = incoming;
		if (Vel is { } velocity) velocity.Velocity = Vector2.Zero;
		if (B("ground_collision_fx", true)) {
			if (World is OwnerSpellWorld) EmitGroundCollisionDebris(world, origin);
			else {
				try { EmitGroundCollisionDebris(world, origin); }
				catch (Exception ex) { ComponentErrors.Report(this, ex); }
			}
		}
		if (RandomExplosionCollisionChild(world) is { } child) {
			if (World is OwnerSpellWorld) LaunchRandomExplosionChild(world, child, Vector2.Zero);
			else {
				try { LaunchRandomExplosionChild(world, child, Vector2.Zero); }
				catch (Exception ex) { ComponentErrors.Report(this, ex); }
			}
		}
		if (B("on_collision_die", true)) {
			Die(Hot().OnDeathExplode);
		}
		return null;
	}

	internal VerletPhysicsBehaviour VerletChain { get; private set; }
	internal bool RetiringAfterMaterialLaunch { get; private set; }

	/// <summary>The native pass samples the three projectile inputs before publishing velocity or dispatching Message_Shot.</summary>
	internal void Launch(Vector2 origin, Vector2 aim, NoitaEntity physicalParent, int index, bool ballistic,
		Vector2? targetVelocity = null, OwnerCastMotion? ownerMotion = null)
	{
		var world = (SpellWorld)World;
		if (Diagnostics.RuntimeTestHooks.LaunchSeed?.Invoke(Entity, index, ballistic) is uint seed) world.SetLaunchSeed(seed);
		SpawnShotLight(world, origin);
		if (index == 0 && B("create_shell_casing")) EjectShellCasing(world, origin, aim);
		// The native pass publishes a radial impulse at every projectile launch, before its velocity draws.
		world.AddVerletImpulse(origin, 32f, 1f);
		float speedDraw = world.RollEngineUnit();
		float lobDraw = world.RollEngineUnit();
		float spreadDraw = world.RollEngineUnit();
		float min = F("speed_min", 60), max = F("speed_max", 60);
		float speed = min + (max - min) * (ownerMotion?.Speed ?? speedDraw);
		float width = F("direction_random_rad");
		float spread = (ownerMotion is { } motion ? motion.Spread * (width * .5f) : spreadDraw * width - width * .5f) +
			index * F("direction_nonrandom_rad");
		BerserkShots.FinalizeCritical(this);
		if (Entity.First("VelocityComponent", includeDisabled: true) is not VelocityBehaviour velocity) return;
		string type = S("projectile_type");
		bool verlet = type is "VERLET" or "2", lightning = type is "LIGHTNING" or "1";
		Vector2 launch;
		Vector2 dir = aim == Vector2.Zero ? Vector2.Zero : aim / aim.Length();
		if (ballistic && !verlet && !lightning) {
			float lobMin = F("lob_min", .5f);
			float lob = lobMin + (F("lob_max", .8f) - lobMin) * lobDraw;
			System.Numerics.Vector2? predicted = targetVelocity is { } moving ? new(moving.X, moving.Y) : null;
			var v = AnimalProjectileVelocity.Solve(new(aim.X, aim.Y), speed, lob,
				new(velocity.F("gravity_x"), velocity.F("gravity_y", 400)), predicted, spread);
			launch = new(v.X, v.Y);
		}
		else {
			Vector2 baseVelocity = dir * (lightning ? 5400 : speed);
			float cos = (float)Math.Cos(spread), sin = (float)Math.Sin(spread);
			launch = new(baseVelocity.X * cos - baseVelocity.Y * sin, baseVelocity.Y * cos + baseVelocity.X * sin);
		}
		if (type is "MATERIAL_PARTICLE" or "3") {
			LaunchMaterial(world, origin, launch, velocity);
			return;
		}
		velocity.Velocity = launch;
		if (launch != Vector2.Zero) _lastVel = launch;
		if (verlet) LaunchVerlet(physicalParent, launch);
	}

	private void SpawnShotLight(SpellWorld world, Vector2 origin)
	{
		float radius = F("shoot_light_flash_radius");
		if (!(radius > 0f)) return;
		// The native pass retires the installed light entity and leaves its two-update fade.
		LightBehaviour.CreateFlash(world, origin, radius, I("shoot_light_flash_r", 255), I("shoot_light_flash_g", 180),
			I("shoot_light_flash_b", 150), 2f * NoitaScale.Dt);
	}

	private void EjectShellCasing(SpellWorld world, Vector2 origin, Vector2 aim)
	{
		// The native pass samples the casing before the radial impulse and projectile velocity.
		float facing = aim.X > 0f ? 1f : -1f;
		float up = (world.RollEngineUnit() * 5f - 60f) * facing;
		float back = world.RollEngineUnit() * 5f - 30f;
		ushort material = Cells.Matter.Id(S("shell_casing_material", "brass"));
		if (material == 0 || !Cells.Matter.Active) return;

		float length = aim.Length();
		float angle = length == 0f ? 0f : (float)Math.Atan2(aim.Y / length, aim.X / length);
		float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
		Vec2 offset = V("shell_casing_offset");
		float lateral = offset.Y * facing;
		Vector2 at = origin + new Vector2(offset.X * cos - lateral * sin, offset.X * sin + lateral * cos);
		var velocity = new Vector2(back * cos - up * sin, back * sin + up * cos);
		NoitaEntity caster = World.Get(I("mWhoShot")) ?? Shooter;
		Vec2 motion = caster?.First(caster is PlayerProxy or CastActor { PlayerActor: true } ? "CharacterDataComponent" : "VelocityComponent")?.V("mVelocity") ?? default;
		velocity += new Vector2(motion.X, motion.Y) * 5f;

		using var terrain = TerrainProtection.Enter(Entity);
		var appearance = new CellParticles.EmitterAppearance(0, false, false, false, -1, false, UseConstructorGrid: true);
		Cells.Matter.EmitOne((at + new Vector2(.5f)) * NoitaScale.Px, NoitaScale.VelToWorld(velocity), material,
			useMaterialAlpha: true, bounces: true, thrown: true, emitter: appearance);
	}

	private void LaunchMaterial(SpellWorld world, Vector2 origin, Vector2 launch, VelocityBehaviour velocity)
	{
		// The native pass emits carrying cells at the supplied muzzle, using the unsnapped position and launch velocity.
		// The backing entity remains readable during Message_Shot. The native pass only marks it for removal.
		if (!RetiringAfterMaterialLaunch) {
			RetiringAfterMaterialLaunch = true;
			world.RetireMaterialShot(Entity);
		}

		if (!NoitaWorldConfig.TerrainDestruction || !Cells.Matter.Active) return;
		ushort material = Cells.Matter.Id(S("on_death_emit_particle_type"));
		int count = I("on_death_emit_particle_count", 1);
		if (material == 0 || count <= 0) return;
		using var terrain = TerrainProtection.Enter(Entity);
		var start = (origin + new Vector2(.5f)) * NoitaScale.Px;
		var step = NoitaScale.VelToWorld(launch);
		float gravityScale = NoitaScale.Px * NoitaScale.Dt * NoitaScale.Dt;
		var appearance = new CellParticles.EmitterAppearance(0, false, false, false, -1, false, UseConstructorGrid: true);
		for (int i = 0; i < count; i++)
			Cells.Matter.EmitOne(start, step, material, useMaterialAlpha: false,
				gravityPx: velocity.F("gravity_y", 400) * gravityScale, gravityXPx: velocity.F("gravity_x") * gravityScale,
				bounces: true, drawLong: true, thrown: true, renderBack: false, emitter: appearance);
	}

	internal void LaunchVerlet(NoitaEntity parent, Vector2 launch)
	{
		foreach (var child in Entity.Children) {
			if (child.First<VerletPhysicsBehaviour>() is not { } chain) continue;
			VerletChain = chain;
			if (parent != null && Entity.Parent != parent) {
				var ancestor = parent;
				while (ancestor != null && ancestor != Entity) ancestor = ancestor.Parent;
				if (ancestor == null) parent.AddChild(Entity);
			}
			chain.Launch(launch);
			if (Vel != null) Vel.Velocity = Vector2.Zero;
			((SpellWorld)World).TrackLaunchedVerlet(this);
			break;
		}
	}

	private void SetPos(Vector2 world)
	{
		Entity.X = world.X / NoitaScale.Px;
		Entity.Y = world.Y / NoitaScale.Px;
	}

	private bool ShooterHittable => Hot().ShooterFrames is var frames && frames != -1 && frames < 1;
	private bool IsDirectShooter(NoitaEntity target) => target.Id == Hot().WhoShotId;
	private Vector2 DeflectedVelocity(Contact contact, Vector2 incoming)
	{
		Vector2 normal = NoitaScale.FromWorld(contact.Point) - new Vector2(contact.Target.X, contact.Target.Y);
		if (normal != Vector2.Zero) normal /= normal.Length();
		// The native pass reads the same native state used by the launch samples.
		float jitter = ((SpellWorld)World).RollEngineUnit() * .2f - .1f;
		float cos = (float)Math.Cos(jitter), sin = (float)Math.Sin(jitter);
		normal = new Vector2(normal.X * cos - normal.Y * sin, normal.X * sin + normal.Y * cos);
		return Vector2.Reflect(incoming, normal) * .75f;
	}

	internal static bool NativeActor(NoitaEntity entity) => entity is PlayerProxy or CastActor { PlayerActor: true } or CastActor { NativeNpc: true } || entity is NpcProxy { Npc.ModNPC:
		global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature };
	internal static bool HasAnyGameEffect(NoitaEntity entity)
	{
		if (!entity.Alive || entity.Dying) return false;
		var comps = entity.Components;
		for (int i = 0; i < comps.Count; i++) {
			var c = comps[i];
			if (c.Enabled && c.TypeName == "GameEffectComponent") return true;
		}
		if (!entity.HasChildren) return false;
		var children = entity.Children;
		for (int i = 0; i < children.Count; i++)
			if (HasAnyGameEffect(children[i])) return true;
		return false;
	}

	private string FastHerd(NoitaEntity entity)
	{
		if (entity == null)
			return "-1";
		string raw = entity.FastGenomeDataComponent?.S("herd_id", "-1") ?? "-1";
		string resolved = World.HerdRelations?.Resolve(raw) ?? raw;
		if ((World is SpellWorld sw && sw.LastCharmFrame == sw.Frame) || HasAnyGameEffect(entity))
			return Core.Physics.CreatureAllegiance.Herd(entity);
		return resolved;
	}

	// The native pass also checks the saved herd of immediate Lua children (mWhoShot is still zero).
	private bool UsesNativePlayerHerd => NativeActor(Shooter) || Shooter == null && Hot().WhoShotId == 0;
	private bool NativeHerdBlocks(NoitaEntity target)
	{
		ref readonly var hot = ref Hot();
		var relations = World.HerdRelations;
		string shooterHerd = relations != null ? relations.NameOf(hot.ShooterHerdId) : "-1";
		if (target is CastActor { GeometryReady: false } actor && actor.Collider.Herd != null)
			return RecoveryAndBerserk.SameHerdBlocks(shooterHerd, actor.Collider.Herd, actor.Collider.BaseHerd, hot.FriendlyFire);
		string targetHerd = target.FastGenomeDataComponent?.S("herd_id", "-1") ?? "-1";
		if (relations != null) targetHerd = relations.Resolve(targetHerd);
		string effectiveHerd = (World is SpellWorld sw && sw.LastCharmFrame == sw.Frame) || HasAnyGameEffect(target)
			? Core.Physics.CreatureAllegiance.Herd(target)
			: targetHerd;
		return RecoveryAndBerserk.SameHerdBlocks(shooterHerd, effectiveHerd, targetHerd, hot.FriendlyFire);
	}

	internal bool CanHitNpc(NPC npc)
	{
		if (TWorld.IsTargetProxy(npc)) return false;
		if (Entity.HasTag("lite_thrown_tablet") && BodyCharacterContacts.IsBossNpc(npc)) return false;
		if (!Perks.LitePerkMovement.TrailHitAllowed(Entity, Shooter, npc)) return false;
		if (Entity is NpcProxy self && npc == self.Npc || npc.life <= 0 || npc.dontTakeDamage ||
			DamageSource is NpcProxy sender && npc == sender.Npc && IsDirectShooter(sender) && !ShooterHittable) return false;
		if (NativeActor(Shooter) && npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature)
			return !NativeHerdBlocks(((TWorld)World).NpcEntity(npc));
		// Ordinary Terraria NPCs keep their host team mapping; their "monster" herd is a Lite adapter.
		bool charmed = npc.friendly && npc.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature;
		return BerserkCopies > 0 || (Shooter is NpcProxy { Npc.friendly: false }
			? charmed || B("friendly_fire") : !npc.friendly || npc.CountsAsACritter || B("friendly_fire") && charmed);
	}

	internal bool CanHitPlayer(Player player)
	{
		if (!Perks.LitePerkMovement.TrailHitAllowed(Entity, Shooter, player)) return false;
		if (player.dead || PlayerCessation.IsAbsent(player) || B("never_hit_player") ||
			DamageSource is PlayerProxy sender && sender.Player == player && IsDirectShooter(sender) && !ShooterHittable) return false;
		if (UsesNativePlayerHerd) return !NativeHerdBlocks(((TWorld)World).PlayerEntity(player));
		return BerserkCopies > 0 || B("friendly_fire") || Shooter is NpcProxy { Npc.friendly: false } || Shooter is not (PlayerProxy or NpcProxy);
	}

	private void CheckDodge(Vector2 to)
	{
		// Movement and the spent dodge charge belong to the formal player.
		if (World.IsPrivateCast || !Perks.LitePerkPlayer.CanIntercept(this) || !Core.Multiplayer.Authority.Write()) return;
		ref readonly var hot = ref Hot();
		if (!hot.CollideWithEntities) return;
		string tag = hot.CollideWithTag, excluded = hot.ExcludedTag;
		if (tag.Length == 0) return;
		bool hasExcluded = excluded.Length > 0;
		var tw = World as TWorld;
		foreach (Player player in Main.ActivePlayers) {
			if (player.GetModPlayer<LitePerkTactics>() is not { DodgeReady: true } tactics || !CanHitPlayer(player))
				continue;
			if (tw != null) {
				var proxy = tw.PlayerEntity(player);
				if (!proxy.HasTag(tag) || hasExcluded && proxy.HasTag(excluded))
					continue;
			}
			tactics.TryDodge(to);
		}
	}

	// The native pass gates the whole overlap batch by mLastFrameDamaged. Only penetrate_entities keeps a lifetime set
	// of target entities; an ordinary surviving shot can hit again next frame.
	private void HitPenetrated(Contact first, Vector2 velocity, float terrainEntry, Vector2 payloadOrigin)
	{
		if (DefaultHitTag) {
			HitOnce(first);
			return;
		}
		foreach (var contact in _passThrough) {
			if (!Entity.Alive) break;
			HitOnce(contact);
		}
		_passThrough.Clear();
		void HitOnce(Contact contact) {
			if (contact.Entry >= terrainEntry || contact.Deflects || !contact.Target.Alive || !(_penetrated ??= new()).Add(contact.Target.Id)) return;
			OnHitEntity(contact.Target, velocity, payloadOrigin: payloadOrigin, hitPoint: NoitaScale.FromWorld(contact.Point),
				hitbox: contact.Box);
		}
	}

	internal static void NotifyHitboxRetired(EntityWorld world)
	{
		if (world != null && _swapPopOrders.TryGetValue(world, out var table))
			table.MarkDirty();
	}

	private sealed class SwapPopHitboxOrder
	{
		private readonly List<NoitaComponent> _order = new();
		private readonly Dictionary<NoitaComponent, int> _index = new(ReferenceEqualityComparer.Instance);
		private readonly HashSet<NoitaComponent> _live = new(ReferenceEqualityComparer.Instance);
		private uint _version = uint.MaxValue;
		private volatile bool _dirty;

		internal void MarkDirty() => _dirty = true;

		internal int Compare(EntityWorld world, NoitaComponent a, NoitaComponent b)
		{
			lock (this) {
				if (_dirty || _version != world.HitboxVersion)
					Sync(world);
				int ia = _index.TryGetValue(a, out int va) ? va : int.MaxValue;
				int ib = _index.TryGetValue(b, out int vb) ? vb : int.MaxValue;
				return ia.CompareTo(ib);
			}
		}

		private void Sync(EntityWorld world)
		{
			var hitboxes = world.Hitboxes;
			_live.Clear();
			long cutoff = world.Frame - 1;
			for (int i = 0; i < _order.Count; i++) {
				var existing = _order[i];
				if (existing.Entity?.FastDamageModelComponent is MortalBehaviour { Dead: true } dm && dm.DeathFrame > cutoff)
					cutoff = dm.DeathFrame;
			}
			for (int i = 0; i < hitboxes.Count; i++) {
				var hb = hitboxes[i];
				_live.Add(hb);
				if (!_index.ContainsKey(hb) && !IsDeadHitbox(hb) && HitboxBornFrame(hb, world) <= cutoff) {
					_index[hb] = _order.Count;
					_order.Add(hb);
				}
			}
			int n = _order.Count;
			for (int i = 0; i < n;) {
				var hb = _order[i];
				if (_live.Contains(hb) && !IsDeadHitbox(hb)) {
					i++;
					continue;
				}
				_index.Remove(hb);
				int last = --n;
				if (i < last) {
					var moved = _order[last];
					_order[i] = moved;
					_index[moved] = i;
				}
				_order.RemoveAt(last);
			}
			for (int i = 0; i < hitboxes.Count; i++) {
				var hb = hitboxes[i];
				if (!_index.ContainsKey(hb) && !IsDeadHitbox(hb)) {
					_index[hb] = _order.Count;
					_order.Add(hb);
				}
			}
			_live.Clear();
			_version = world.HitboxVersion;
			_dirty = false;
		}

		private static bool IsDeadHitbox(NoitaComponent hb) =>
			hb.Entity is not { Alive: true } || hb.Entity.Dying ||
			hb.Entity.FastDamageModelComponent is MortalBehaviour { Dead: true };

		private static long HitboxBornFrame(NoitaComponent hb, EntityWorld world) =>
			hb.Entity?.FastDamageModelComponent is MortalBehaviour m ? m.BornFrame : world.Frame;
	}
	private static readonly ConditionalWeakTable<EntityWorld, SwapPopHitboxOrder> _swapPopOrders = new();

	private void ConsiderContact(Contact candidate, bool firstRegistered, bool penetrating, ref Contact best)
	{
		// The hittable index returns one registered box before projectile pass checks the lifetime hit set. The native
		// pass collects a list for other tags. Terraria NPCs retain their host geometry.
		if (penetrating && !firstRegistered) _passThrough.Add(candidate);
		if (best.Target == null || (firstRegistered && candidate.Box != null && best.Box != null
			? (World.IsPrivateCast
				? HitboxRegistration.Compare(candidate.Box, best.Box, true) < 0
				: _swapPopOrders.GetOrCreateValue(World).Compare(World, candidate.Box, best.Box) < 0)
			: candidate.Entry < best.Entry)) best = candidate;
	}

	private Contact FindEntityHit(Vector2 from, Vector2 to)
	{
		Contact best = default;
		ref readonly var hot = ref Hot();
		string tag = hot.CollideWithTag, excluded = hot.ExcludedTag;
		bool penetrating = hot.PenetrateEntities, firstRegistered = tag == "hittable";
		if (penetrating && !firstRegistered) (_passThrough ??= new()).Clear();
		if (tag.Length == 0 || unchecked((int)World.Frame - hot.LastFrameDamaged) < hot.DamageEveryFrames) return best;
		var ray = new TileRay.HitboxRay(NoitaScale.FromWorld(from), NoitaScale.FromWorld(to));
		bool hasExcluded = excluded.Length > 0;
		var spellWorld = World as SpellWorld;
		bool playerHerdFastPath = spellWorld != null && !hot.FriendlyFire && firstRegistered &&
			spellWorld.PlayerHerdId >= 0 && hot.ShooterHerdId == spellWorld.PlayerHerdId &&
			(NativeActor(Shooter) || Shooter == null && hot.WhoShotId == 0);
		if (spellWorld != null) {
			var index = spellWorld.HitboxIndex;
			index.EnsureCurrent(spellWorld);
			if (index.ActiveCount > 0) {
				if (playerHerdFastPath && index.NonPlayerHerdCount == 0) {
					// All active hitboxes are confirmed player-herd entities, which !friendly_fire player-herd projectiles cannot hit.
				}
				else if (playerHerdFastPath && index.NonPlayerHerdCount <= 32) {
					int count = index.NonPlayerHerdCount;
					for (int i = 0; i < count; i++) {
						ref readonly var entry = ref index.NonPlayerHerdEntry(i);
						if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
							entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
						NoitaEntity target = entry.Target;
						if (target == Entity) continue;
						float clipEntry = ray.ClipBounds(entry.Min, entry.Max, out Vector2 point);
						if (clipEntry < 0) continue;
						if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
						if (spellWorld.IsMarkedForRemoval(target)) continue;
						if (target is CastSampleNode && target.Root is CastActor { PendingCollisionStatus: true } unsettledPart)
							throw OwnerSpellWorld.MissingCollider(unsettledPart);
						if (!CanHitNativeBox(target, in hot)) continue;
						ConsiderContact(new(target, clipEntry, point * NoitaScale.Px, entry.Box), firstRegistered, penetrating, ref best);
					}
				}
				else {
					var candidates = spellWorld.HitboxCandidateScratch;
					if (index.Query(ray.Low, ray.High, candidates, sort: !firstRegistered)) {
						for (int i = 0; i < candidates.Count; i++) {
							ref readonly var entry = ref index[candidates[i]];
							if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
								entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
							NoitaEntity target = entry.Target;
							if (target == Entity) continue;
							float clipEntry = ray.ClipBounds(entry.Min, entry.Max, out Vector2 point);
							if (clipEntry < 0) continue;
							if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
							// The native passes exclude marked entities before accepting their hitboxes.
							if (spellWorld.IsMarkedForRemoval(target)) continue;
							if (target is CastSampleNode && target.Root is CastActor { PendingCollisionStatus: true } unsettledPart)
								throw OwnerSpellWorld.MissingCollider(unsettledPart);
							if (!CanHitNativeBox(target, in hot)) continue;
							ConsiderContact(new(target, clipEntry, point * NoitaScale.Px, entry.Box), firstRegistered, penetrating, ref best);
						}
					}
					else {
						for (int i = 0; i < index.Count; i++) {
							ref readonly var entry = ref index[i];
							if (!entry.Active) continue;
							if (entry.Max.X < ray.Low.X || entry.Min.X > ray.High.X ||
								entry.Max.Y < ray.Low.Y || entry.Min.Y > ray.High.Y) continue;
							NoitaEntity target = entry.Target;
							if (target == Entity) continue;
							float clipEntry = ray.ClipBounds(entry.Min, entry.Max, out Vector2 point);
							if (clipEntry < 0) continue;
							if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
							if (spellWorld.IsMarkedForRemoval(target)) continue;
							if (target is CastSampleNode && target.Root is CastActor { PendingCollisionStatus: true } unsettledPart)
								throw OwnerSpellWorld.MissingCollider(unsettledPart);
							if (!CanHitNativeBox(target, in hot)) continue;
							ConsiderContact(new(target, clipEntry, point * NoitaScale.Px, entry.Box), firstRegistered, penetrating, ref best);
						}
					}
				}
			}
		}
		else {
			var hitboxes = World.Hitboxes;
			for (int i = 0; i < hitboxes.Count; i++) {
				var box = hitboxes[i];
				if (!box.Enabled) continue;
				NoitaEntity target = box.Entity;
				if (!target.Alive || target.Dying || target == Entity || target is PlayerProxy ||
					target is CastActor { NativeNpc: false }) continue;
				if (target is CastSampleNode && target.Root is CastActor { ProjectilePartsReady: false }) continue;
				if (target is NpcProxy && !NativeActor(target)) continue;
				float entry = ray.Clip(box, out Vector2 point);
				if (entry < 0) continue;
				if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
				if (!CanHitNativeBox(target)) continue;
				ConsiderContact(new(target, entry, point * NoitaScale.Px, box), firstRegistered, penetrating, ref best);
			}
		}
		// The native pass compares mWhoShot for the shooter countdown. The native pass then checks friendly fire and the
		// stored herd. Point hits and GameAreaEffect share these gates; native herds retain neutral and charm exceptions.
		var local = World as OwnerSpellWorld;
		Point fromPt = from.ToPoint();
		int inflate = (int)(2 * NoitaScale.Px);
		float segMinX = Math.Min(from.X, to.X), segMaxX = Math.Max(from.X, to.X);
		float segMinY = Math.Min(from.Y, to.Y), segMaxY = Math.Max(from.Y, to.Y);
		if (local != null) {
			foreach (var actor in local.Actors) {
				bool tagMatches = !actor.ProjectilePartsReady ||
					actor.HasTag(tag) && (!hasExcluded || !actor.HasTag(excluded));
				bool candidate = !actor.NativeNpc && tagMatches && CanHitSample(actor);
				// Independent Noita hitboxes on a transformed actor may still be hittable even when its host rejects this shot.
				bool unknownParts = !actor.ProjectilePartsReady && actor.Collider.HasParts;
				bool unsettled = actor.PendingCollisionStatus;
				if (!candidate && !unknownParts && !unsettled) continue;
				OwnerSpellWorld.RequireActorGeometry(actor, from, to, candidate || unsettled);
				if (!candidate) continue;
				var box = actor.Bounds;
				if (!actor.PlayerActor) box.Inflate(inflate, inflate);
				float entry = box.Contains(fromPt) ? 0 : TileRay.SegmentBox(from, to, box);
				if (entry >= 0) ConsiderContact(new(actor, entry, Vector2.Lerp(from, to, entry)), firstRegistered, penetrating, ref best);
			}
		}
		else if (World is TWorld hostWorld) {
			var npcs = hostWorld.OrdinaryHostNpcs;
			for (int i = 0; i < npcs.Count; i++) {
				NPC npc = npcs[i];
				if (!npc.active) continue;
				Rectangle box = npc.Hitbox;
				if (segMaxX < box.X - inflate || segMinX > box.Right + inflate ||
					segMaxY < box.Y - inflate || segMinY > box.Bottom + inflate)
					continue;
				box.Inflate(inflate, inflate);
				float t = box.Contains(fromPt) ? 0 : TileRay.SegmentBox(from, to, box);
				if (t < 0 || !CanHitNpc(npc)) continue;
				var target = hostWorld.NpcEntity(npc);
				if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
				ConsiderContact(new(target, t, Vector2.Lerp(from, to, t)), firstRegistered, penetrating, ref best);
			}
		}
		if (local == null && World is TWorld tw && !hot.NeverHitPlayer && !(playerHerdFastPath && BerserkCopies == 0 && tw.AllActivePlayersPurePlayerHerd)) {
			var players = tw.ActiveHostPlayers;
			for (int i = 0; i < players.Count; i++) {
				Player p = players[i];
				if (!p.active) continue;
				Rectangle pbox = p.Hitbox;
				if (segMaxX < pbox.X || segMinX > pbox.Right || segMaxY < pbox.Y || segMinY > pbox.Bottom)
					continue;
				float t = pbox.Contains(fromPt) ? 0 : TileRay.SegmentBox(from, to, pbox);
				if (t < 0 || !CanHitPlayer(p)) continue;
				var target = tw.PlayerEntity(p);
				if (!target.HasTag(tag) || hasExcluded && target.HasTag(excluded)) continue;
				ConsiderContact(new(target, t, Vector2.Lerp(from, to, t)), firstRegistered, penetrating, ref best);
			}
		}
		return best;
	}

	private bool CanHitNativeBox(NoitaEntity target) => CanHitNativeBox(target, in Hot());

	private bool CanHitNativeBox(NoitaEntity target, in HotConfig hot)
	{
		if (target.Dying || target.FastDamageModelComponent is MortalBehaviour { Dead: true }) return false;
		if (target is CastActor sample && !CanHitSample(sample)) return false;
		if (target is NpcProxy npc) return CanHitNpc(npc.Npc);
		if (target.Id == hot.WhoShotId && !(hot.ShooterFrames != -1 && hot.ShooterFrames < 1)) return false;
		if (target.FastProjectileComponent is ProjectileBehaviour other &&
			(target.FilePath == Entity.FilePath &&
			 (other.TryGetShooterHerdIdSafe(out int otherHerd) ? otherHerd : other.Hot().ShooterHerdId) == hot.ShooterHerdId ||
			!target.HasDamageModel)) return false;
		return !target.HasGenomeData || !NativeHerdBlocks(target);
	}

	internal bool CanHitSample(CastActor actor)
	{
		if (!actor.Alive || actor.Invulnerable || actor.Combat.Has(CastCombatProfile.Traits.Absent) || IsDirectShooter(actor) && !ShooterHittable) return false;
		if (actor.PlayerActor) {
			if (B("never_hit_player")) return false;
			return UsesNativePlayerHerd ? !NativeHerdBlocks(actor) :
				BerserkCopies > 0 || B("friendly_fire") || Shooter is CastActor { PlayerActor:false, HostSlot:>=0, Friendly:false } ||
				Shooter is not CastActor { HostSlot:>=0 };
		}
		if (actor.NativeNpc && NativeActor(Shooter)) return !NativeHerdBlocks(actor);
		return BerserkCopies > 0 || (Shooter is CastActor { PlayerActor: false, Friendly: false }
			? actor.Friendly && actor.NativeNpc || B("friendly_fire") : !actor.Friendly || actor.Critter);
	}

	private float PrimaryDamage()
	{
		float typed = OF("damage_by_type", "projectile");
		float authored = Hot().Damage;
		return authored > 0f ? Math.Max(authored, typed) : typed;
	}

	public float TotalDamage() => TotalDamage(PrimaryDamage());

	[ThreadStatic] private static (string Type, float Amount)[] t_channelBuffer;

	private float TotalDamage(float primary)
	{
		float d = primary;
		foreach (string t in DamageModelRules.Types)
			if (t is not ("projectile" or "healing")) d += OF("damage_by_type", t);
		return d;
	}

	private float WeightedChannelPenetration(float primary)
	{
		if (!TryPeekObject("damage_by_type", out var values) || values.Count == 0)
			return SpellDefenseRules.ChannelPenetration("projectile");
		var buffer = t_channelBuffer ??= new (string Type, float Amount)[DamageModelRules.Types.Length];
		int count = 0;
		foreach (string t in DamageModelRules.Types) {
			if (t is "projectile" or "healing") continue;
			float amount = OF("damage_by_type", t);
			if (amount > 0f) buffer[count++] = (t, amount);
		}
		return count == 0
			? SpellDefenseRules.ChannelPenetration("projectile")
			: SpellDefenseRules.WeightedChannelPenetration(primary, "projectile", buffer.AsSpan(0, count));
	}

	private bool OnHitEntity(NoitaEntity target, Vector2 v, bool push = true, Vector2? payloadOrigin = null, Vector2? hitPoint = null,
		NoitaComponent hitbox = null)
	{
		if (_dying || !Entity.Alive) return false;
		if (Entity.HasTag("lite_thrown_tablet") && target is NpcProxy bossNpc && BodyCharacterContacts.IsBossNpc(bossNpc.Npc)) return false;
		if ((target is NpcProxy npcHit && !Perks.LitePerkMovement.TrailHitAllowed(Entity, Shooter, npcHit.Npc, consume: true)) ||
			(target is PlayerProxy playerHit && !Perks.LitePerkMovement.TrailHitAllowed(Entity, Shooter, playerHit.Player, consume: true))) return false;
		using var terrain = TerrainProtection.Enter(Entity);
		OwnerCastReconciliation.Hit(target, hitbox);
		float hitboxScale = hitbox?.F("damage_multiplier", 1) ?? 1;
		HitCount++;
		// The native pass visits both pending contact and timer shots before damage. The timer stays armed on a piercing hit.
		if (HasPendingContactPayload) {
			if (!B("penetrate_entities")) _triggered = true;
			SpawnPayload(payloadOrigin ?? new Vector2(Entity.X, Entity.Y), v == Vector2.Zero ? _lastVel : v);
		}
		int key = target is NpcProxy np ? np.Npc.whoAmI + 1000 : target is PlayerProxy pp ? pp.Player.whoAmI : target.Id;
		if (_hitFrames != null) {
			_hitFrames[key] = World.Frame;
		}
		else if (_firstHitKey == int.MinValue || _firstHitKey == key) {
			_firstHitKey = key;
			_firstHitFrame = World.Frame;
		}
		else {
			_hitFrames = new() { [_firstHitKey] = _firstHitFrame, [key] = World.Frame };
		}
		SetLastFrameDamaged(unchecked((int)World.Frame));

		// The native pass looks up collision damage on the projectile itself, then sends its body velocity back to that
		// projectile with the contacted entity as responsible.
		if (Entity.First("PhysicsBodyCollisionDamageComponent") != null &&
			Entity.First<PhysicsBodyBehaviour>()?.OwnedBody is { } body) {
			var velocity = body.GetLinearVelocityPrecise();
			float vx = (float)(velocity.X * PhysicsWorld.PxPerMeter);
			float vy = (float)(velocity.Y * PhysicsWorld.PxPerMeter);
			MortalBehaviour.Impact(Entity, 0, MathF.Sqrt(vx * vx + vy * vy), responsible: target);
			return true;
		}

		float primary = PrimaryDamage();
		if (B("damage_scaled_by_speed")) {
			// The native pass scales projectile damage after assembling the typed channels.
			float maximum = F("damage_scale_max_speed");
			float speed = v.Length();
			primary *= maximum > 0f ? Math.Min(1f, speed / maximum) : speed / Math.Max(1f, F("mInitialSpeed"));
		}
		Player owner = Damage.OwnerOf(Entity);
		int hostChance = Entity.FilePath == VerletPhysicsBehaviour.RevengeTentacle ? 0 :
			Shooter is CastActor { PlayerActor: true } localShooter ? localShooter.Authoritative.MagicCrit :
			owner == null ? 0 : (int)owner.GetTotalCritChance(Terraria.ModLoader.DamageClass.Magic);
		Vector2 dir = v == Vector2.Zero ? Vector2.UnitX : Vector2.Normalize(v);
		var blow = Damage.Blow.Of(this, v, hitPoint ?? new Vector2(Entity.X, Entity.Y));
		// Lua may shoot from a carrier that retires before this projectile's first contact.
		NoitaEntity responsible = DamageSource;
		// The native pass loads damage-game effects before dispatching HitEffectComponent and paying damage.
		string gameEffects = S("damage_game_effect_entities");
		if (gameEffects.Length != 0) {
			if (gameEffects.IndexOf(',') < 0) {
				string singleEffect = gameEffects.Trim();
				if (singleEffect.Length > 0) GameEffects.ApplyFile(target, singleEffect, Entity);
			}
			else {
				foreach (string file in gameEffects.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
					GameEffects.ApplyFile(target, file, Entity);
			}
		}
		int criticalChance = (int)OF("damage_critical", "chance") + HitEffects.ApplyProjectileHit(Entity, target);
		var critical = new Damage.Critical(criticalChance, OF("damage_critical", "damage_multiplier", 1));
		// The native pass checks the projectile's own gate once before delivering its assembled channels.
		bool damageAllowed = NullDamageRules.AllowsDamage(Entity, ((SpellWorld)World).EngineDraw);
		if (damageAllowed && Damage.HasNativeDamageModel(target)) {
			bool hasChannels = TryPeekObject("damage_by_type", out var values) && values.Count != 0;
			foreach (var (type, message) in DamageModelRules.ProjectileChannels) {
				float amount = type == "projectile" ? primary : OF("damage_by_type", type);
				if (type == "healing") {
					if (amount < 0) Damage.Apply(target, -amount * hitboxScale * Balance.NoitaDamageUnit, Entity, dir, false, healing: true,
						damageType: type, projectile: this, blow: blow with { Message = message, Responsible = responsible, Recipient = target, IncludesExplosion = false }, cause: message);
				}
				else if (amount > 0) DeliverHit(target, dir, blow, hitboxScale, responsible, hostChance, in critical, amount, type, message);
				if (!hasChannels || !target.Alive || target.Dying || target.DeathSent || target is NpcProxy npc && (!npc.Npc.active || npc.Npc.life <= 0)) break;
			}
		}
		else if (damageAllowed) {
			float damage = TotalDamage(primary), healing = OF("damage_by_type", "healing");
			if (damage > 0) {
				var mergedBlow = blow with { ChannelPenetration = WeightedChannelPenetration(primary) };
				DeliverHit(target, dir, mergedBlow, hitboxScale, responsible, hostChance, in critical, damage, "projectile", null);
			}
			if (healing < 0 || damage < 0)
				Damage.Apply(target, -Math.Min(healing, damage) * Balance.NoitaDamageUnit, Entity, dir, false, healing: true);
		}

		if (push)
			BodyDamage.PushProjectile(target, NoitaScale.ToWorld(Entity), v, F("physics_impulse_coeff", 300), ShotMass);
		return true;
	}

	private void DeliverHit(NoitaEntity target, Vector2 dir, in Damage.Blow blow, float hitboxScale, NoitaEntity responsible,
		int hostChance, in Damage.Critical critical, float amount, string type, string message)
	{
		float factor = critical.Roll(target, hostChance, blow);
		bool crit = factor > 1;
		if (crit && target is NpcProxy or CastActor { HostSlot: >= 0, PlayerActor: false }) factor /= 2;
		var delivery = message == null ? blow : blow with { IncludesExplosion = type == "explosion", Message = message, Responsible = responsible, Recipient = target };
		Damage.Apply(target, amount * hitboxScale * Balance.NoitaDamageUnit * DamageScale * factor, Entity, dir, crit,
			knockback: Math.Min(12, F("knockback_force") * 2), scaled: true, damageType: type, projectile: this, blow: delivery, cause: message);
	}

	private bool CanHitStruckBodyOwner(Body struckBody, in HotConfig hot, out NoitaEntity owner)
	{
		owner = null;
		if (!hot.CollideWithEntities || hot.CollideWithTag.Length == 0 ||
			unchecked((int)World.Frame - hot.LastFrameDamaged) < hot.DamageEveryFrames)
			return false;
		NoitaEntity candidate = BodyDamage.OwnerOf(struckBody);
		if (candidate == null || !candidate.Alive || candidate == Entity || candidate.Root == Entity.Root)
			return false;
		if (candidate is OwnerBodies.Mirror mirror) {
			if (mirror.Mortal || OwnerBodies.Current?.TryBody(struckBody, out var m) == true && m.Mortal)
				throw new Multiplayer.PredictionTerrainUnavailableException((int)(mirror.X / 4), (int)(mirror.Y / 4));
			return false;
		}
		if (candidate is CastActor actor) {
			bool bodyIsMortal = actor.Combat?.Has(CastCombatProfile.Traits.NativeMortal) == true ||
				actor.First("DamageModelComponent") != null ||
				OwnerBodies.Current?.TryBody(struckBody, out var rigid) == true && rigid.Mortal;
			if (!bodyIsMortal || actor.Combat?.Has(CastCombatProfile.Traits.Dead) == true)
				return false;
			if (actor.PendingCollisionStatus)
				throw OwnerSpellWorld.MissingCollider(actor);
			if (!actor.ProjectilePartsReady) {
				if (CanHitNativeBox(actor, in hot))
					throw OwnerSpellWorld.MissingCollider(actor);
				return false;
			}
			if (actor.First("DamageModelComponent") == null)
				return false;
		}
		else if (candidate.First<MortalBehaviour>() is not { Armed: true, Dead: false })
			return false;
		string tag = hot.CollideWithTag, excluded = hot.ExcludedTag;
		// Hitboxless mortal props such as lantern_small.xml omit "hittable" in data.wak and take body-cell hits from
		// default "hittable" projectiles, while explicit non-default tags and hitbox entities require a tag match.
		bool hasHitbox = candidate.First("HitboxComponent") != null;
		if (tag == "hittable" ? hasHitbox && !candidate.HasTag("hittable") : !candidate.HasTag(tag))
			return false;
		if (excluded.Length > 0 && candidate.HasTag(excluded))
			return false;
		if (!CanHitNativeBox(candidate, in hot))
			return false;
		if (hot.PenetrateEntities && !(_penetrated ??= new()).Add(candidate.Id))
			return false;
		owner = candidate;
		return true;
	}

	/// <summary>Dispatches the area contact and reports a hit that retires the projectile.</summary>
	internal bool AreaHit(NoitaEntity target, NoitaComponent hitbox = null)
	{
		if (_dying || !Entity.Alive || target == null || !target.Alive || target.Dying || target == Entity ||
			hitbox?.F("damage_multiplier", 1) < .0001f)
			return false;
		if (target is CastSampleNode && target.Root is CastActor { PendingCollisionStatus: true } unsettled)
			throw OwnerSpellWorld.MissingCollider(unsettled);
		ref readonly var hot = ref Hot();
		bool allowed = target switch {
			PlayerProxy player => CanHitPlayer(player.Player),
			CastActor sample => CanHitSample(sample),
			_ => CanHitNativeBox(target, in hot),
		};
		if (!allowed) return false;
		if (target is CastSampleNode && target.Root is CastActor { ProjectilePartsReady: false } unhydrated)
			throw OwnerSpellWorld.MissingCollider(unhydrated);
		// The native pass feeds area overlaps into, which enforces dont_collide_with_tag.
		if (hot.ExcludedTag.Length > 0 && target.HasTag(hot.ExcludedTag))
			return false;
		int key = target is NpcProxy np ? np.Npc.whoAmI + 1000 : target is PlayerProxy pp ? pp.Player.whoAmI : target.Id;
		int every = hot.DamageEveryFrames;
		if (_hitFrames != null) {
			if (_hitFrames.TryGetValue(key, out long last) && (every <= 0 || World.Frame - last < every)) return false;
		}
		else if (_firstHitKey == key && (every <= 0 || World.Frame - _firstHitFrame < every)) {
			return false;
		}
		if (!OnHitEntity(target, Vector2.Zero, push: false, hitbox: hitbox) || hot.PenetrateEntities || !hot.OnCollisionDie) return false;
		Die(hot.OnDeathExplode);
		return true;
	}

	/// <summary>The shot's VelocityComponent mass (Noita's default 0.05).</summary>
	internal float ShotMass => Vel?.MassCached ?? 0.05f;

	public void FireTrigger() => FireTrigger(_lastVel);

	private void FireTrigger(Vector2 direction)
	{
		if (_triggered || Shot?.Payload == null)
			return;
		using var terrain = TerrainProtection.Enter(Entity);
		_triggered = true;
		SpawnPayload(new Vector2(Entity.X, Entity.Y), direction);
	}

	private void SpawnPayload(Vector2 origin, Vector2 direction, bool terrainReflection = false)
	{
		OwnerCastReconciliation.Trigger();
		float angle = direction == Vector2.Zero ? Entity.Rotation : MathF.Atan2(direction.Y, direction.X);
		var payload = Shot.Payload;
		float speedMultiplier = ChildSpeedMultiplier;
		if (terrainReflection) {
			// The native pass multiplies the speed of each reflected payload by its own child speed field.
			var config = payload.Config;
			speedMultiplier = config?["child_speed_multiplier"] is null ? 1f : config.F("child_speed_multiplier");
		}
		ShotSpawner.SpawnShot(payload, Shooter, origin.X, origin.Y, angle, DamageScale, DurabilityBonus,
			speedMultiplier, Entity, rigidAim: direction);
	}

	/// <summary>
	/// ground_penetration_coeff: the frame's path from <paramref name="from"/> to <paramref name="to"/> walked cell by cell
	/// (<see cref="CellRay"/>), every cell of ground or solid matter taking the energy coeff × mass × ½ |v|²
	/// (<see cref="GroundPenetration"/>, <see cref="TerrainCut.Bore"/>), which slows <paramref name="v"/>. Nothing harder
	/// than ground_penetration_max_durability_to_destroy (12 when unset, as Terraria's gate) plus the wand tier breaks.
	/// Whether something stopped it, and where (the last free point).
	/// </summary>
	private struct BoreState
	{
		internal TerrainCut Cut;
		internal float Vx, Vy, CoeffMass;
		internal int Max, NoitaMax;
	}

	private static readonly CellRay.RayStep<BoreState> BoreStep = static (ref BoreState s, int x, int y) =>
		s.Cut.Bore(x, y, ref s.Vx, ref s.Vy, s.CoeffMass, s.Max, s.NoitaMax);

	private bool Bore(Vector2 from, Vector2 to, float coeffMass, ref Vector2 v, out Vector2 hit)
	{
		float nx0 = from.X / NoitaScale.Px, ny0 = from.Y / NoitaScale.Px;
		float nx1 = to.X / NoitaScale.Px, ny1 = to.Y / NoitaScale.Px;
		if (CanPruneAirBore(nx0, ny0, nx1, ny1)) {
			hit = to;
			return false;
		}
		using var terrain = TerrainProtection.Enter(Entity);
		int noitaMax = I("ground_penetration_max_durability_to_destroy");
		using var operation = SpellTerrain.Begin();
		int max = (noitaMax > 0 ? noitaMax : 12) + DurabilityBonus;
		var cut = TerrainCut.Acquire(Entity);
		bool stopped;
		try {
			cut.Near(nx0, ny0, nx1, ny1);
			var state = new BoreState { Cut = cut, Vx = v.X, Vy = v.Y, CoeffMass = coeffMass, Max = max, NoitaMax = noitaMax };
			stopped = CellRay.Walk(nx0, ny0, nx1, ny1, ref state, BoreStep, out float hx, out float hy);
			cut.Finish();
			v = new Vector2(state.Vx, state.Vy);
			hit = new Vector2(hx, hy) * NoitaScale.Px;
		}
		finally {
			TerrainCut.Release(cut);
		}
		return stopped;
	}

	private struct EmptyTileCacheSlot
	{
		internal long Frame;
		internal EntityWorld World;
		internal int Tx, Ty;
		internal byte Flags;
	}

	[ThreadStatic] private static EmptyTileCacheSlot[] t_emptyTileCache;

	private bool IsBoxEmptyAirCached(int minTx, int minTy, int maxTx, int maxTy, bool requireNonCuttable, bool requireNoLiquid = false, bool requireNoAxe = false)
	{
		EntityWorld world = World;
		if (world == null || world.IsPrivateCast || Multiplayer.TerrainPrediction.Simulating)
			return !requireNonCuttable && !requireNoLiquid && TileRay.IsBoxEmptySolidAir(minTx, minTy, maxTx, maxTy, includeAxe: requireNoAxe);
		if (Main.tile.Width == 0 || Main.tile.Height == 0 ||
			!WorldGen.InWorld(minTx, minTy, 2) || !WorldGen.InWorld(maxTx, maxTy, 2))
			return false;
		long frame = world.Frame;
		byte mask = (byte)((requireNonCuttable ? 3 : 1) | (requireNoLiquid ? 4 : 0) | (requireNoAxe ? 8 : 0));
		var cache = t_emptyTileCache ??= new EmptyTileCacheSlot[1024];
		for (int ty = minTy; ty <= maxTy; ty++) {
			for (int tx = minTx; tx <= maxTx; tx++) {
				int idx = ((tx * 73856093) ^ (ty * 19349663)) & 1023;
				ref var slot = ref cache[idx];
				byte flags;
				if (slot.Frame == frame && ReferenceEquals(slot.World, world) && slot.Tx == tx && slot.Ty == ty) {
					flags = slot.Flags;
				}
				else {
					Tile t = Main.tile[tx, ty];
					flags = 0;
					if (t.HasUnactuatedTile) {
						if (Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]) flags |= 1;
						if (Main.tileCut[t.TileType]) flags |= 2;
						if (TerrainCut.IsCuttableTreeOrStalk(t.TileType)) flags |= 8;
					}
					if (t.LiquidAmount > 0) flags |= 4;
					slot.Frame = frame;
					slot.World = world;
					slot.Tx = tx;
					slot.Ty = ty;
					slot.Flags = flags;
				}
				if ((flags & mask) != 0)
					return false;
			}
		}
		return true;
	}

	private bool CanPruneAirBore(float nx0, float ny0, float nx1, float ny1)
	{
		if (TerrainCut.Spared != null || OwnerBodies.Current != null)
			return false;
		if (!float.IsFinite(nx0) || !float.IsFinite(ny0) || !float.IsFinite(nx1) || !float.IsFinite(ny1))
			return false;
		int minCx = (int)MathF.Floor(MathF.Min(nx0, nx1)) - 1;
		int maxCx = (int)MathF.Floor(MathF.Max(nx0, nx1)) + 1;
		int minCy = (int)MathF.Floor(MathF.Min(ny0, ny1)) - 1;
		int maxCy = (int)MathF.Floor(MathF.Max(ny0, ny1)) + 1;
		if (Cells.BodyCells.AnyInBoxFast(minCx, minCy, maxCx, maxCy))
			return false;
		int minTx = minCx >> WorldScale.TileBits, maxTx = maxCx >> WorldScale.TileBits;
		int minTy = minCy >> WorldScale.TileBits, maxTy = maxCy >> WorldScale.TileBits;
		if (maxTx - minTx > 32 || maxTy - minTy > 32)
			return false;
		if (!IsBoxEmptyAirCached(minTx, minTy, maxTx, maxTy, requireNonCuttable: false, requireNoAxe: true))
			return false;
		return Cells.MatterSystem.World is not { } cells || !cells.HasSolidOrLiquidInCellBounds(minCx, minCy, maxCx, maxCy);
	}

	private bool CanPruneAirSegment(float nx0, float ny0, float nx1, float ny1, bool requireNoLiquid = false, bool requireNoAxe = false)
	{
		if (OwnerCastReconciliation.ReadingTerrain)
			return false;
		if (!float.IsFinite(nx0) || !float.IsFinite(ny0) || !float.IsFinite(nx1) || !float.IsFinite(ny1))
			return false;
		int minCx = (int)MathF.Floor(MathF.Min(nx0, nx1)) - 1;
		int maxCx = (int)MathF.Floor(MathF.Max(nx0, nx1)) + 1;
		int minCy = (int)MathF.Floor(MathF.Min(ny0, ny1)) - 1;
		int maxCy = (int)MathF.Floor(MathF.Max(ny0, ny1)) + 1;
		if (Cells.BodyCells.AnyInBoxFast(minCx, minCy, maxCx, maxCy))
			return false;
		int minTx = minCx >> WorldScale.TileBits, maxTx = maxCx >> WorldScale.TileBits;
		int minTy = minCy >> WorldScale.TileBits, maxTy = maxCy >> WorldScale.TileBits;
		if (maxTx - minTx > 32 || maxTy - minTy > 32)
			return false;
		if (!IsBoxEmptyAirCached(minTx, minTy, maxTx, maxTy, requireNonCuttable: true, requireNoLiquid: requireNoLiquid, requireNoAxe: requireNoAxe))
			return false;
		return Cells.MatterSystem.World is not { } cells || !cells.HasSolidOrLiquidInCellBounds(minCx, minCy, maxCx, maxCy);
	}

	/// <summary>Projectile death through the projectile system (collision, lifetime): explosion + kill.</summary>
	public void Die(bool explode) => Die(explode, null);

	private void Die(bool explode, Vector2? retirementPosition, bool naturalExpiry = false)
	{
		if (_dying || !Entity.Alive)
			return;
		using var terrain = TerrainProtection.Enter(Entity);
		_dying = true;
		if (Entity.FastHitboxComponent != null || Entity.First("HitboxComponent", includeDisabled: true) != null)
			World.HitboxVersion++;
		float x = Entity.X, y = Entity.Y;
		if (World is TWorld world && world.ElectricTerminals.CanHold(Entity)) {
			bool held;
			try {
				held = world.ElectricTerminals.TryHold(this, () => {
					Action blast = explode ? Explosion.PrepareTerminal(World, x, y, this, Entity, DamageScale, DurabilityBonus,
						Hot().ExplosionDontDamageShooter) : null;
					return () => {
						using var deferredTerrain = TerrainProtection.Enter(Entity);
						try {
							Entity.X = x;
							Entity.Y = y;
							blast?.Invoke();
						}
						catch (Exception ex) {
							ComponentErrors.Report(this, ex);
						}
						finally {
							CommitDeathGuaranteed(retirementPosition, naturalExpiry);
						}
					};
				});
			}
			catch (Exception ex) {
				ComponentErrors.Report(this, ex);
				CommitDeathGuaranteed(retirementPosition, naturalExpiry);
				return;
			}
			if (held) return;
		}
		if (World is OwnerSpellWorld) {
			if (explode)
				Explosion.Do(World, x, y, this, "config_explosion", Entity, DamageScale, durabilityBonus: DurabilityBonus,
					dontDamageShooter: Hot().ExplosionDontDamageShooter);
			CommitDeathSideEffects(naturalExpiry);
			RetireAfterDeath(retirementPosition);
			return;
		}
		try {
			if (explode)
				Explosion.Do(World, x, y, this, "config_explosion", Entity, DamageScale, durabilityBonus: DurabilityBonus,
					dontDamageShooter: Hot().ExplosionDontDamageShooter);
		}
		catch (Exception ex) {
			ComponentErrors.Report(this, ex);
		}
		finally {
			CommitDeathGuaranteed(retirementPosition, naturalExpiry);
		}
	}

	private void CommitDeathSideEffects(bool naturalExpiry)
	{
		ref readonly var hot = ref Hot();
		if (hot.OnCollisionSpawnEntity && hot.SpawnEntity is { Length: > 0 } file && World is SpellWorld world) {
			if (naturalExpiry && RandomExplosionCollisionChild(world) != null)
				// The native pass launches independently of the final move's collision child.
				LaunchRandomExplosionChild(world, file, Vel?.Velocity ?? Vector2.Zero);
			else {
				var child = world.Spawn(file, Entity.X, Entity.Y, spawned => Damage.InheritDpsOwner(spawned, Entity));
				ElectricBoxTerminals.Link(Entity, file, child, ElectricBoxTerminals.Effect.ThunderBall, ElectricBoxTerminals.Effect.ThunderBurst);
			}
		}
		if (hot.OnDeathGfxLeaveSprite) ProjectileGroundSprites.Leave(Entity);
		// Ordinary projectiles with this death setting also leave material at the impact point.
		if (hot.OnDeathEmitParticle && NoitaWorldConfig.TerrainDestruction)
			MaterialMap.Deposit(NoitaScale.ToWorld(Entity), S("on_death_emit_particle_type"), Math.Max(1, I("on_death_emit_particle_count", 1)));
	}

	private void CommitDeathGuaranteed(Vector2? retirementPosition, bool naturalExpiry)
	{
		try {
			ref readonly var hot = ref Hot();
			if (hot.OnCollisionSpawnEntity && hot.SpawnEntity is { Length: > 0 } file && World is SpellWorld world) {
				try {
					if (naturalExpiry && RandomExplosionCollisionChild(world) != null)
						// The native pass launches independently of the final move's collision child.
						LaunchRandomExplosionChild(world, file, Vel?.Velocity ?? Vector2.Zero);
					else {
						var child = world.Spawn(file, Entity.X, Entity.Y, spawned => Damage.InheritDpsOwner(spawned, Entity));
						ElectricBoxTerminals.Link(Entity, file, child, ElectricBoxTerminals.Effect.ThunderBall, ElectricBoxTerminals.Effect.ThunderBurst);
					}
				}
				catch (Exception ex) {
					ComponentErrors.Report(this, ex);
				}
			}
			if (hot.OnDeathGfxLeaveSprite) {
				try { ProjectileGroundSprites.Leave(Entity); }
				catch (Exception ex) { ComponentErrors.Report(this, ex); }
			}
			// Ordinary projectiles with this death setting also leave material at the impact point.
			if (hot.OnDeathEmitParticle && NoitaWorldConfig.TerrainDestruction) {
				try {
					MaterialMap.Deposit(NoitaScale.ToWorld(Entity), S("on_death_emit_particle_type"), Math.Max(1, I("on_death_emit_particle_count", 1)));
				}
				catch (Exception ex) {
					ComponentErrors.Report(this, ex);
				}
			}
		}
		catch (Exception ex) {
			ComponentErrors.Report(this, ex);
		}
		finally {
			RetireAfterDeath(retirementPosition);
		}
	}

	private void RetireAfterDeath(Vector2? retirementPosition)
	{
		if (retirementPosition is { } point) SetPos(point);
		GameplayRetirement = true;
		if (!Entity.Alive) return;
		if (World is SpellWorld host) host.RetireProjectile(Entity);
		else World?.Kill(Entity);
	}

	private string RandomExplosionCollisionChild(SpellWorld world)
	{
		if (Entity.FilePath != "data/entities/projectiles/deck/glowing_bolt.xml" ||
			B("on_collision_die", true) || B("on_collision_remove_projectile") ||
			!B("on_collision_spawn_entity") || !B("spawn_entity_is_projectile"))
			return null;
		string file = S("spawn_entity");
		if (file.Length == 0) return null;
		foreach (var component in Entity.Components)
			if (component is LuaScriptComponent script && script.B("execute_on_added") &&
				script.I("mTimesExecuted") > 0 && script.S("script_source_file") == "data/scripts/projectiles/random_explosion.lua")
				return world.Factory.Xml.Load(file)?.Components.Exists(c => c.Type == "ProjectileComponent") == true ? file : null;
		return null;
	}

	private void LaunchRandomExplosionChild(SpellWorld world, string file, Vector2 direction)
	{
		Vector2 at = new(Entity.X, Entity.Y);
		var source = world.Get(I("mWhoShot")) ?? Entity;
		var child = world.Spawn(file, at.X, at.Y, spawned => TerrainProtection.Inherit(spawned, Entity));
		if (child?.First<ProjectileBehaviour>(true) is not { } projectile) return;
		// The native launch uses the caster as shooter and the carrier as physical parent.
		projectile.SetWhoShot(source.Id, source);
		projectile.SetShooterHerdId(world.HerdRelations?.IdOf(FastHerd(source)) ?? -1);
		projectile.SetEntityThatShot(0);
		projectile.Launch(at, direction, Entity, index: 0, ballistic: false);
	}

	public override void OnEntityDeath()
	{
		OwnerCastReconciliation.Died(this);
		if (!_dying && Enabled && Hot().OnDeathExplode) {
			// Native removal visits the authored ON_DEATH component before the projectile's own explosion (then).
			// ExplosionBehaviour remembers its payment for the ordinary teardown visit.
			if (Entity.First<ExplosionBehaviour>() != null) {
				var blasts = SpellWorld.AcquireComponentList();
				try {
					var comps = Entity.Components;
					for (int i = 0; i < comps.Count; i++)
						if (comps[i] is ExplosionBehaviour { Enabled: true }) blasts.Add(comps[i]);
					for (int i = 0; i < blasts.Count; i++)
						blasts[i].OnEntityDeath();
				}
				finally {
					SpellWorld.ReleaseComponentList(blasts);
				}
			}
			_dying = true;
			Explosion.Do(World, Entity.X, Entity.Y, this, "config_explosion", Entity, DamageScale, durabilityBonus: DurabilityBonus,
				dontDamageShooter: Hot().ExplosionDontDamageShooter);
			SetOnDeathExplode(false);
		}
		if (Shot is { Trigger: TriggerKind.Death } && !_triggered)
			FireTrigger();
	}

	private void SpawnBounceEffect(SpellWorld world, Vector2 contact, float rotation)
	{
		string file = S("bounce_fx_file");
		if (file.Length == 0 || !world.AdmitBounceEffect() || world.Spawn(file, contact.X, contact.Y) is not { } effect)
			return;
		// The native passes use the contact and the incoming projectile's shooter fields.
		effect.Rotation = rotation;
		TerrainProtection.Inherit(effect, Entity);
		if (effect.First<ProjectileBehaviour>(true) is { } projectile) {
			projectile.Shooter = Shooter;
			projectile.SetWhoShot(Hot().WhoShotId);
			projectile.SetShooterHerdId(Hot().ShooterHerdId);
			if (Get("mWhoShotEntityTypeID") is { } type) projectile.Set("mWhoShotEntityTypeID", type);
		}
	}
}
