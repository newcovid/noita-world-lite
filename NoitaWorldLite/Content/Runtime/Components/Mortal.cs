using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// DamageModelComponent on an ordinary Noita entity (props like the TNT box, propane tank, eggs; player-side projectiles
/// such as pollen and mines): hit points in Noita units, hit by projectiles and explosions, dies at 0 hp.
/// ExplodeOnDamageComponent rolls explode_on_damage_percent on every hit and explode_on_death_percent on death.
/// Explosions enter the native delay/cache scheduler when damage is delivered; lethal
/// entities finish their destruction on the following component update.
/// </summary>
public sealed partial class MortalBehaviour() : NoitaComponent("DamageModelComponent"), IOrdered
{
	public int Order => 5;
	public override bool UsesTerrainScope => false;

	/// <summary>Live mortal entities, for projectile and explosion hit tests.</summary>
	public static readonly List<MortalBehaviour> All = new();

	private long _born;
	private bool _explode, _dead, _destroyOnUpdate;
	private uint _vitalsVersion = uint.MaxValue;
	private uint _nonVitalWrites;
	private double _cachedHp = 1, _cachedMaxHp = 1;
	private bool _materialsDamage = true;
	private float _fireProb = 0.5f;
	private long _lastMatterContactFrame = long.MinValue;
	private bool _fireTriedIgniting;
	private int _poolIndex = -1;

	private void EnsureVitals()
	{
		uint stamp = unchecked(FieldVersion - _nonVitalWrites);
		if (!HasDirectFieldBagAccess && _vitalsVersion == stamp)
			return;
		_cachedHp = D("hp", 1);
		_cachedMaxHp = D("max_hp", 1);
		_materialsDamage = B("materials_damage", true);
		_fireProb = F("fire_probability_of_ignition", 0.5f);
		_fireTriedIgniting = B("mFireTriedIgniting");
		if (!HasDirectFieldBagAccess)
			_vitalsVersion = stamp;
	}

	public float Hp => (float)PreciseHp;
	internal double PreciseHp { get { EnsureVitals(); return _cachedHp; } private set => Set("hp", value); }
	internal long LivingAge => World.Frame - _born;
	internal long BornFrame => _born;
	internal long DeathFrame { get; private set; }

	internal void RestoreLivingState(double hp, long age)
	{
		PreciseHp = hp;
		_born = World.Frame - age;
	}

	/// <summary>Game effect pass's direct HP increment bypasses damage resistances and damage callbacks.</summary>
	internal void Regenerate(double amount)
	{
		if (!_dead && amount > 0) {
			EnsureVitals();
			PreciseHp = Math.Min(_cachedMaxHp, _cachedHp + amount);
		}
	}

	/// <summary>A death whose explosion was requested and whose body cleanup is pending.</summary>
	public bool Exploding => _explode;

	public bool Dead => _dead;
	internal byte DeathOrigin { get; private set; }
	internal int DeathResponsibleId { get; private set; }

	/// <summary>Death by a modified body (<see cref="BodyDamage"/>, no hit points lost): see <see cref="Die"/>.</summary>
	public void BodyDestroyed() => Die();

	/// <summary>
	/// Death without hit points lost (a modified body, a drained inventory's kill_when_empty): the ExplodeOnDamageComponent
	/// explosion at explode_on_death_percent is requested now, with body cleanup at the next update; else dead now, its bodies left
	/// as a wreck (<see cref="BodyDamage.Die"/>).
	/// </summary>
	public void Die() => Die(0);

	internal void Die(byte origin)
	{
		if (_dead)
			return;
		if (NaturalPropState.IsWorldOwned(Entity))
			DeathOrigin = (byte)(TerrainProtection.OriginOf(Entity) | origin);
		using var source = CellOrigin.Enter((byte)(CellOrigin.Flags | DeathOrigin));
		_dead = true;
		World.SendDeath(Entity);
		if (!QueueDeathExplosion(Entity.First("ExplodeOnDamageComponent")))
			BodyDamage.Die(Entity);
	}

	private bool QueueDeathExplosion(NoitaComponent eod, string damageType = "")
	{
		bool admitted = QueueExplosion(eod, "explode_on_death_percent", damageType);
		// The native pass receives the tank's death after the native pass returns, even when the blast was queued.
		if (World is TWorld && Entity.FilePath == NaturalPropState.TankPath)
			Entity.First<MaterialInventoryBehaviour>()?.SpillDeathInventory();
		return admitted;
	}

	private bool QueueExplosion(NoitaComponent eod, string probability, string damageType = "")
	{
		if (_explode) return true;
		if (eod == null || eod.B("mDone") || !Explosion.RollDamageProbability(World, eod.F(probability, 1)))
			return false;
		eod.Set("mDone", true);
		if (damageType == "explosion") {
			eod.SetObjectField("config_explosion", "delay.min", eod.OF("config_explosion", "delay.min") + 4);
			eod.SetObjectField("config_explosion", "delay.max", eod.OF("config_explosion", "delay.max") + 6);
		}
		_explode = _dead;
		var projectile = Entity.First<ProjectileBehaviour>(includeDisabled: true);
		Explosion.Do(World, Entity.X, Entity.Y, eod, "config_explosion", Entity, projectile?.DamageScale ?? 1f, durabilityBonus: projectile?.DurabilityBonus ?? 0);
		return true;
	}

	/// <summary>Props become hittable a few frames after spawning, so the spells cast together with them don't set them off.</summary>
	public bool Armed => World != null && World.Frame - _born > 10;

	/// <summary>Collision radius in world pixels (physics image size, else 6 Noita px).</summary>
	public float WorldRadius
	{
		get {
			NoitaComponent shape = Entity.First("PhysicsImageShapeComponent");
			var img = shape == null ? null : NoitaRuntime.Image(shape.S("image_file"));
			float r = img == null ? 6f : Math.Max(3f, Math.Max(img.Width, img.Height) / 2f);
			return r * NoitaScale.Px;
		}
	}

	/// <summary>
	/// Centre of the entity's body in world pixels: a physics image that isn't centred hangs from the entity position by
	/// its offset (Box2D bodies turn it with the entity), so the middle of the image is the thing to hit.
	/// </summary>
	public Vector2 WorldCenter
	{
		get {
			Vector2 pos = NoitaScale.ToWorld(Entity);
			NoitaComponent shape = Entity.First("PhysicsImageShapeComponent");
			var img = shape == null || shape.B("centered") ? null : NoitaRuntime.Image(shape.S("image_file"));
			if (img == null)
				return pos;
			Vector2 local = new(img.Width / 2f - shape.F("offset_x"), img.Height / 2f - shape.F("offset_y"));
			return pos + Vector2.Transform(local, Matrix.CreateRotationZ(Entity.Rotation)) * NoitaScale.Px;
		}
	}

	public override void OnAdded()
	{
		EnsureVitals();
		if (_cachedHp > _cachedMaxHp) Set("max_hp", _cachedHp);
		_born = World.Frame;
		AddToPool();
		if (B("is_on_fire") || B("mIsOnFire") || F("mFireDamageBuffered") > 0) NativeStatuses.WatchFire(Entity);
	}

	private void AddToPool()
	{
		if (_poolIndex >= 0)
			return;
		var pool = Pool(World);
		_poolIndex = pool.Count;
		pool.Add(this);
	}

	private void RemoveFromPool()
	{
		int index = _poolIndex;
		if (index < 0)
			return;
		_poolIndex = -1;
		var pool = Pool(World);
		if ((uint)index >= (uint)pool.Count || !ReferenceEquals(pool[index], this)) {
			index = pool.IndexOf(this);
			if (index < 0)
				return;
		}
		int last = pool.Count - 1;
		if (index != last) {
			MortalBehaviour moved = pool[last];
			pool[index] = moved;
			moved._poolIndex = index;
		}
		pool.RemoveAt(last);
	}

	public override void Set(string field, object value)
	{
		if (field is "mLastCheckX" or "mLastCheckY" or "mLastCheckTime" or "mLastMaterialDamageFrame" or "mFireTriedIgniting" or "mFireDurationFrames") {
			_nonVitalWrites++;
			if (field == "mFireTriedIgniting") _fireTriedIgniting = ToBool(value);
		}
		base.Set(field, value);
		if (field is ("is_on_fire" or "mIsOnFire" or "mFireDamageBuffered") && ToBool(value)) NativeStatuses.WatchFire(Entity);
	}

	[ThreadStatic] private static Stack<List<NoitaComponent>> t_componentScratchPool;

	private static List<NoitaComponent> AcquireComponentScratch() =>
		t_componentScratchPool is { Count: > 0 } pool ? pool.Pop() : new List<NoitaComponent>(4);

	private static void ReleaseComponentScratch(List<NoitaComponent> list)
	{
		list.Clear();
		(t_componentScratchPool ??= new()).Push(list);
	}

	private static List<MortalBehaviour> Pool(EntityWorld world) => world is OwnerSpellWorld local ? local.Mortals : All;
	public override void OnEntityDeath() => RemoveFromPool();

	public override void OnUnloaded() => RemoveFromPool();

	/// <summary>Can a projectile from this shooter hit the entity? Player-side summons and projectiles don't block their own team's shots.</summary>
	public bool HittableBy(NoitaEntity projectile, string collideWithTag, bool shooterIsPlayer)
	{
		if (!Armed || _dead || Entity == null || !Entity.Alive || Entity == projectile || Entity.Root == projectile.Root)
			return false;
		if (collideWithTag is { Length: 0 } || !Entity.HasTag(collideWithTag ?? "hittable"))
			return false;
		bool prop = Entity.First("ExplodeOnDamageComponent", includeDisabled: true) != null;
		return prop || !shooterIsPlayer || !(Entity.HasTag("projectile_player") || Entity.HasTag("summon_player"));
	}

	/// <summary>
	/// Damage in Noita units (25 hp each), already scaled by the source's wand tier, struck at <paramref name="at"/> (Noita
	/// px; the blow's point, else the entity's position). The damage message reaches the material inventory too, which
	/// may start leaking (<see cref="MaterialInventoryBehaviour.OnDamaged"/>).
	/// </summary>
	public void TakeDamage(float noitaDamage, NoitaEntity responsible, string message = "", Vector2? at = null, string damageType = "projectile",
		NoitaComponent projectile = null, bool healing = false, bool critical = false, float knockback = 0, Damage.Blow? blow = null) =>
		TakeDamageCore(noitaDamage, responsible, message, at, damageType, projectile, healing, critical, knockback, blow, applyMultiplier: true);

	internal void TakeHostDamage(float noitaDamage, NoitaEntity responsible, string message = "", Vector2? at = null,
		string damageType = "projectile", bool critical = false, float knockback = 0, Damage.Blow? blow = null) =>
		TakeDamageCore(noitaDamage, responsible, message, at, damageType, projectile: null, healing: false, critical: critical,
			knockback: knockback, blow: blow, applyMultiplier: false);

	private void TakeDamageCore(float noitaDamage, NoitaEntity responsible, string message, Vector2? at, string damageType,
		NoitaComponent projectile, bool healing, bool critical, float knockback, Damage.Blow? blow, bool applyMultiplier)
	{
		if (_dead || noitaDamage <= 0)
			return;
		var incomingBlow = blow;
		blow ??= Damage.Current;
		var messageResponsible = blow is { Message: not null } messageHit ? messageHit.Responsible : responsible;
		if (applyMultiplier) {
			noitaDamage *= healing ? -Damage.Multiplier(Entity, damageType == "projectile" ? "healing" : damageType) : Damage.Multiplier(Entity, damageType, projectile, incomingBlow);
			if (noitaDamage == 0) return;
			if (noitaDamage < 0) {
				NativeDamage.ReceiveHealing(Entity, -noitaDamage, blow?.Message ?? message, messageResponsible, projectile);
				return;
			}
		}
		double accepted = EnemyPerkEffects.AdjustDamage(Entity, noitaDamage);
		bool grace = accepted < noitaDamage && accepted > 0;
		noitaDamage = (float)accepted;
		if (noitaDamage <= 0) return;
		bool naturalProp = NaturalPropState.IsWorldOwned(Entity);
		byte origin = naturalProp ? (byte)(TerrainProtection.OriginOf(responsible) | TerrainProtection.OriginOf(projectile?.Entity)) : CellOrigin.Flags;
		using var hitOrigin = CellOrigin.Enter(origin);
		double hpBefore = PreciseHp;
		bool unkillableTarget = Entity.Host is NativePropTargetNpc { Killable: false };
		double nextHp = grace ? EnemyPerkRules.GraceHp : hpBefore - noitaDamage;
		if (unkillableTarget && nextHp <= 0)
			nextHp = 1.0 / Balance.NoitaDamageUnit;
		PreciseHp = nextHp;
		bool isFatal = !unkillableTarget && PreciseHp <= 0;
		EnemyPerkEffects.DamageReceived(Entity, noitaDamage);
		if (NativeDamageNumbers.Reports(Entity))
			NativeDamageNumbers.Record(Entity, noitaDamage, critical);
		if (noitaDamage > 0)
			SpriteDamageFlash.Record(Entity, damageType, projectile, critical, isFatal, knockback);
		Entity.First<PhysicsAIBehaviour>()?.Damaged(damageType, responsible, projectile);
		Vector2 hit = at ?? blow?.At ?? new Vector2(Entity.X, Entity.Y);
		if (Core.Multiplayer.Authority.IsOwner)
			global::NoitaWorld.Content.Creatures.Blood.Spray(this, noitaDamage, isFatal,
				(blow ?? new Damage.Blow(Vector2.Zero, 1, 1, hit)) with { At = hit }, damageType);
		// a leak adds a component to the entity
		List<NoitaComponent> mats = null;
		List<NoitaComponent> luas = null;
		var comps = Entity.Components;
		for (int i = 0; i < comps.Count; i++) {
			NoitaComponent c = comps[i];
			if (!c.Enabled) continue;
			string typeName = c.TypeName;
			if (typeName == "MaterialInventoryComponent")
				(mats ??= AcquireComponentScratch()).Add(c);
			else if (typeName == "LuaComponent")
				(luas ??= AcquireComponentScratch()).Add(c);
		}
		if (mats != null) {
			try {
				for (int i = 0; i < mats.Count; i++)
					(mats[i] as MaterialInventoryBehaviour)?.OnDamaged(noitaDamage, hit, PreciseHp <= 0);
			}
			finally {
				ReleaseComponentScratch(mats);
			}
		}
		if (luas != null) {
			try {
				using (new DamageCallbackHealth.Scope(Entity, hpBefore))
					for (int i = 0; i < luas.Count; i++)
						if (luas[i] is LuaScriptComponent lua)
							lua.DamageReceived(noitaDamage, blow?.Message ?? message, messageResponsible?.Id ?? 0, isFatal, projectile?.Entity);
			}
			finally {
				ReleaseComponentScratch(luas);
			}
		}
		foreach (NoitaComponent c in Entity.ComponentsOf("ExplosionComponent"))
			(c as ExplosionBehaviour)?.OnDamaged();
		NoitaComponent eod = Entity.First("ExplodeOnDamageComponent");
		if (!unkillableTarget && PreciseHp <= 0) {
			if (naturalProp) DeathOrigin = TerrainProtection.OriginOf(Entity);
			DeathResponsibleId = messageResponsible?.Id ?? 0;
			_dead = true;
			DeathFrame = World.Frame;
			ProjectileBehaviour.NotifyHitboxRetired(World);
			World.SendDeath(Entity);
			if (!QueueDeathExplosion(eod, damageType))
				_destroyOnUpdate = true;
		}
		else QueueExplosion(eod, "explode_on_damage_percent", damageType);
		if (Entity.Host is NativePropTargetNpc targetNpc)
			targetNpc.SyncLifeFromTarget();
	}

	/// <summary>
	/// Death by damage without an explosion. A projectile dies its own way: shooting your bomb or dynamite sets it off
	/// (on_death_explode), as in Noita. Anything else leaves its bodies as a wreck (<see cref="BodyDamage.Die"/>: a
	/// physics_box_harmless killed by damage stays where it lay, measured in vanilla).
	/// </summary>
	private void Destroy()
	{
		if (Entity.First<ProjectileBehaviour>(includeDisabled: true) is { } proj)
			proj.Die(proj.OnDeathExplodeCached);
		else
			BodyDamage.Die(Entity);
	}

	internal bool TryFastSkipUpdate()
	{
		if (!LifecycleAdded || HasDirectFieldBagAccess || _destroyOnUpdate || _dead || _explode)
			return false;
		EnsureVitals();
		if (_cachedHp > _cachedMaxHp)
			return false;
		if (Core.Physics.MaterialDamageScan.FireSampled != null ||
			Core.Physics.MaterialDamageScan.Sampled != null)
			return false;
		if (!_materialsDamage && _fireProb == 0f && !_fireTriedIgniting)
			return true;
		return Entity.Host is not (null or NativePropTargetNpc) || !NoitaWorld.Content.Cells.Matter.Active || CanSkipEmptyMatterScan();
	}

	public override void Update()
	{
		if (_destroyOnUpdate) {
			_destroyOnUpdate = false;
			using var destroyTerrain = TerrainProtection.Enter(Entity);
			Destroy();
			return;
		}
		if (!_dead) {
			EnsureVitals();
			if (_cachedHp > _cachedMaxHp) PreciseHp = _cachedMaxHp;
			if (_materialsDamage || _fireProb != 0f || _fireTriedIgniting ||
				(HasDirectFieldBagAccess && B("mFireTriedIgniting")) ||
				Core.Physics.MaterialDamageScan.FireSampled != null ||
				Core.Physics.MaterialDamageScan.Sampled != null) {
				if (Entity.Host is null or NativePropTargetNpc && NoitaWorld.Content.Cells.Matter.Active &&
					!CanSkipEmptyMatterScan()) {
					using var matterTerrain = TerrainProtection.Enter(Entity);
					_lastMatterContactFrame = World.Frame;
					NoitaWorld.Content.Cells.MatterContact.UpdateNativeDamage(this, Entity.X, Entity.Y);
				}
			}
		}
		// Explosion.Tick consumes the due batch before the entity's components update.
		if (!_explode || Explosion.HasQueuedCrateDeath(Entity))
			return;
		_explode = false;
		using var explodeTerrain = TerrainProtection.Enter(Entity);
		NoitaComponent eod = Entity.First("ExplodeOnDamageComponent");
		var proj = Entity.First<ProjectileBehaviour>(includeDisabled: true);
		if (proj != null || eod == null)
			World.Kill(Entity);
		else
			BodyDamage.Exploded(Entity);
	}

	private bool CanSkipEmptyMatterScan()
	{
		if (Core.Physics.MaterialDamageScan.FireSampled != null ||
			Core.Physics.MaterialDamageScan.Sampled != null)
			return false;
		if (_lastMatterContactFrame != long.MinValue &&
			unchecked((ulong)(World.Frame - _lastMatterContactFrame)) < 16UL)
			return false;
		if (_fireTriedIgniting || HasDirectFieldBagAccess && B("mFireTriedIgniting"))
			return false;
		if (NoitaWorld.Content.Cells.MatterSystem.World is not { } cells || cells.LoadPage != null ||
			cells.BeforeRigidRead != null)
			return false;
		float fx = Entity.X, fy = Entity.Y;
		if (!float.IsFinite(fx) || !float.IsFinite(fy))
			return false;
		int x0 = (int)(fx - 2f), x1 = (int)(fx + 2f);
		int y0 = (int)(fy - 12f), y1 = (int)(fy + 4f);
		if (!cells.InBounds(x0, y0) || !cells.InBounds(x1, y1))
			return false;
		if (cells.RigidCells is { Count: > 0 } &&
			(!ReferenceEquals(cells.RigidCells, NoitaWorld.Content.Cells.BodyCells.FireRigidCells) ||
			NoitaWorld.Content.Cells.BodyCells.AnyInBoxFast(x0, y0, x1, y1)))
			return false;
		int tx0 = x0 >> WorldScale.TileBits, tx1 = x1 >> WorldScale.TileBits;
		int ty0 = y0 >> WorldScale.TileBits, ty1 = y1 >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx0, ty0, 0) || !WorldGen.InWorld(tx1, ty1, 0))
			return false;

		int cx0 = x0 >> CellChunk.Bits, cx1 = x1 >> CellChunk.Bits;
		int cy0 = y0 >> CellChunk.Bits, cy1 = y1 >> CellChunk.Bits;
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++) {
				CellChunk chunk = cells.ResidentChunk(cx, cy);
				if (chunk == null) {
					int ctx0 = Math.Max(tx0, cx << CellChunk.TileSideBits);
					int ctx1 = Math.Min(tx1, (cx << CellChunk.TileSideBits) + CellChunk.TileSideMask);
					int cty0 = Math.Max(ty0, cy << CellChunk.TileSideBits);
					int cty1 = Math.Min(ty1, (cy << CellChunk.TileSideBits) + CellChunk.TileSideMask);
					for (int tx = ctx0; tx <= ctx1; tx++) {
						for (int ty = cty0; ty <= cty1; ty++) {
							Tile tile = Main.tile[tx, ty];
							if (tile.HasTile || tile.LiquidAmount > 0)
								return false;
						}
					}
					continue;
				}
				int rx0 = Math.Max(x0, cx << CellChunk.Bits) & CellChunk.Mask;
				int rx1 = Math.Min(x1, (cx << CellChunk.Bits) + CellChunk.Mask) & CellChunk.Mask;
				int ry0 = Math.Max(y0, cy << CellChunk.Bits) & CellChunk.Mask;
				int ry1 = Math.Min(y1, (cy << CellChunk.Bits) + CellChunk.Mask) & CellChunk.Mask;
				int width = rx1 - rx0 + 1;
				ulong rowMask = (width >= 64 ? ulong.MaxValue : ((1UL << width) - 1UL)) << rx0;
				bool hasLoose = chunk.Population > 0;
				for (int ly = ry0; ly <= ry1; ly++) {
					if ((chunk.Solid[ly] & rowMask) != 0 || chunk.HasHostLiquidOnRow(ly))
						return false;
					if (!hasLoose)
						continue;
					int rowBase = ly << CellChunk.Bits;
					for (int lx = rx0; lx <= rx1; lx++) {
						if (chunk.ReadMaterial(rowBase | lx) != 0)
							return false;
					}
				}
			}
		}
		return true;
	}

	private bool InBlast(EntityWorld world, Vector2 origin, float radius, NoitaEntity source) =>
		Enabled && !_dead && Entity is { Alive: true, Dying: false, Host: null or NativePropTargetNpc } && Entity.World == world &&
		Entity != source && (world is not SpellWorld spells || !spells.IsMarkedForRemoval(Entity)) &&
		ExplosionHitboxes.InRange(Entity.X - origin.X, Entity.Y - origin.Y, radius);

	internal static List<MortalBehaviour> BlastOriginTargets(EntityWorld world, Vector2 origin, float radius, NoitaEntity source)
	{
		List<MortalBehaviour> targets = null;
		foreach (MortalBehaviour mortal in Pool(world))
			if (mortal.InBlast(world, origin, radius, source))
				(targets ??= new()).Add(mortal);
		return targets;
	}

	/// <summary>DamageModel receivers admitted by the native origin query share the NPC ray and Hitbox rules.</summary>
	internal static void Blast(EntityWorld world, Explosion.HitImpulse impact, float noitaDamage, NoitaEntity source, NoitaEntity responsible,
		List<MortalBehaviour> originTargets, Core.Cells.Blast rays, Damage.Critical critical)
	{
		if (originTargets == null) return;
		foreach (MortalBehaviour m in originTargets) {
			if (!m.InBlast(world, impact.Origin, impact.Radius, source)) continue;
			float multiplier = ExplosionHitboxes.Multiplier(m.Entity, impact.Origin.X, impact.Origin.Y, impact.Radius, rays);
			if (multiplier <= 0) continue;
			using var sample = new Multiplayer.CastActorSamples.HitScope(m.Entity);
			var blow = impact.At(new(m.Entity.X, m.Entity.Y)) with { Message = "$damage_explosion", Responsible = responsible, Recipient = m.Entity };
			float factor = critical.Roll(m.Entity, 0, blow);
			m.TakeDamage(noitaDamage * multiplier * factor, responsible, "$damage_explosion", damageType: "explosion", critical: factor > 1, blow: blow);
			if (m.Entity?.Host is NativePropTargetNpc targetNpc)
				targetNpc.SyncLifeFromTarget();
		}
	}

	/// <summary>
	/// A physics body's frame: its change of speed and the relative speed at its last contact (Noita px/s; −1 when the
	/// body is not simulated by Box2D, the change of speed then stands for both). PhysicsBodyCollisionDamageComponent, as
	/// in Noita: a newly added first contact point faster than speed_threshold takes speed × damage_multiplier
	/// (a dropped lantern or potion breaks). Typed resistance applies immediately, without the fallback spawn grace.
	/// The non-Box2D fallback retains its separate falling-damage approximation.
	/// </summary>
	public static void Impact(NoitaEntity e, float noitaSpeed, float contactSpeed = -1, bool isInGrid = true, NoitaEntity responsible = null)
	{
		if (e.First<MortalBehaviour>() is not { Dead: false } m)
			return;
		// The ten-frame grace belongs to the fallback hit path; native Box2D collision messages have no age gate.
		if (contactSpeed < 0 && (noitaSpeed < ImpactSpeed || !m.Armed)) return;
		float touch = contactSpeed >= 0 ? contactSpeed : noitaSpeed;
		if (isInGrid && e.First("PhysicsBodyCollisionDamageComponent") is { } collision && touch > collision.F("speed_threshold", 60)) {
			// The native pass copies the collision message's explicit responsible ID. Ordinary solver contact sends zero there.
			Damage.Blow? blow = responsible == null ? null : new Damage.Blow(Vector2.Zero, 1, 1, new(e.X, e.Y)) {
				Message = "physics_hit", Responsible = responsible, Recipient = e,
			};
			Damage.Apply(e, touch * collision.F("damage_multiplier", NoitaScale.Dt) * Balance.NoitaDamageUnit,
				null, Vector2.Zero, false, scaled: true, damageType: "physics_hit", blow: blow);
		}
		const float threshold = 250f;
		// Native Body1/Body2 report physics-hit messages; Character falling damage is not a second body impact.
		if (contactSpeed < 0 && noitaSpeed > threshold && m.B("falling_damages", true))
			m.TakeDamage((noitaSpeed - threshold) / 200f, null, "physics_hit", damageType: "fall");
	}

	/// <summary>Speeds below this (Noita px/s) are no impact: under every PhysicsBodyCollisionDamageComponent threshold in Noita's files (60).</summary>
	public const float ImpactSpeed = 50f;
}
