using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

/// <summary>A creature whose Noita PhysicsBody and PhysicsAI drive its NPC; Lua retains native health and death timing.</summary>
public class PhysicsCreature : ModNPC
{
	public string File { get; private set; } = "";
	public PhysicsCreatureProxy Proxy { get; private set; }
	public CreatureHealth Health { get; private set; }
	public NoitaComponent DamageData { get; private set; }
	protected virtual string RegisteredFile => "";
	protected virtual bool RegisteredBoss => false;
	/// <summary>Terraria's game-mode strength when it spawned, on its life and blows (<see cref="Difficulty.CreatureStrength"/>).</summary>
	public EnemyStrength Strength { get; private set; } = EnemyStrength.Classic;
	public float CombatAttackInterval { get; private set; } = 1;
	public int HostWeaponDefense { get; private set; }
	private bool _finishing, _announced, _hasBorderClamped;
	private ulong _lastBorderClampedTick;
	private Vector2 _syncedBorderPos;
	private float _replicaHitboxMultiplier = 1;
	private static readonly HashSet<string> HitboxApproximations = new(StringComparer.Ordinal);
	private float _damageMultiplier = 1;
	private double _damageProjection = 1;
	private static bool _coverageLogged;
	private NoitaEntity _responsible;
	private NoitaComponent _damageProjectile;
	private string _damageType = "projectile";
	private bool Replica => Main.netMode == NetmodeID.MultiplayerClient;
	public bool IsKolmi => File == "data/entities/animals/boss_centipede/boss_centipede.xml";
	/// <summary>Collision hits require an enabled damageable hitbox. Material/script damage keeps its own rules.</summary>
	public bool HitboxProtected => HitboxMultiplier <= 0;
	/// <summary>The active weak spot's collision multiplier; mixed positive regions require a future contact selector.</summary>
	public float HitboxMultiplier
	{
		get {
			if (Replica) return _replicaHitboxMultiplier;
			if (Proxy == null) return 0;
			float multiplier = 0;
			foreach (var hitbox in Proxy.ComponentsOf("HitboxComponent")) {
				float value = hitbox.F("damage_multiplier", 1);
				if (value <= 0) continue;
				if (multiplier > 0 && value != multiplier) {
					if (HitboxApproximations.Add(File))
						NoitaWorldMod.Instance?.Logger.Warn($"Physics creature '{File}' has mixed positive hitbox multipliers; the host collision envelope uses 1 until per-contact region selection is supported.");
					return 1;
				}
				multiplier = value;
			}
			return multiplier;
		}
	}
	public bool Protected => Proxy == null || Proxy.First("HitboxComponent") == null ||
		Proxy.Children.Any(c => c.Alive && c.First("GameEffectComponent")?.S("effect") == "PROTECTION_ALL");

	public static bool Accepts(EntityDef def) => def != null && def.Components.Any(c => c.Type == "PhysicsAIComponent") &&
		def.Components.Any(c => c.Type is "PhysicsBodyComponent" or "PhysicsBody2Component") &&
		def.Components.Any(c => c.Type == "DamageModelComponent") && !def.Components.Any(c => c.Type == "ProjectileComponent");

	public override void ModifyTypeName(ref string typeName) => typeName = LiteEnemyRegistry.NameForFile(File) ?? typeName;

	public override string Texture => "Terraria/Images/NPC_" + NPCID.Bunny;
	public override void SetStaticDefaults() => NPCID.Sets.NPCBestiaryDrawOffset[Type] = new NPCID.Sets.NPCBestiaryDrawModifiers { Hide = true };
	public override void SetDefaults()
	{
		NPC.width = NPC.height = 32;
		NPC.lifeMax = 1;
		NPC.damage = NPC.defense = 0;
		NPC.value = 0;
		NPC.aiStyle = -1;
		NPC.noGravity = NPC.noTileCollide = true;
		NPC.knockBackResist = 0;
		NPC.HitSound = SoundID.NPCHit1;
		NPC.DeathSound = SoundID.NPCDeath1;
		_hasBorderClamped = false;
		_lastBorderClampedTick = 0;
		_syncedBorderPos = Vector2.Zero;
	}

	public override ModNPC Clone(NPC newEntity)
	{
		var copy = (PhysicsCreature)base.Clone(newEntity);
		copy._hasBorderClamped = false;
		copy._lastBorderClampedTick = 0;
		copy._syncedBorderPos = Vector2.Zero;
		return copy;
	}

	public static NoitaEntity Spawn(TWorld world, string file, float x, float y) =>
		Spawn(world, file, x, y, playerPebble: false);

	internal static NoitaEntity Spawn(TWorld world, string file, float x, float y, bool playerPebble)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !LiteRuntimePolicy.AllowsEntity(file)) return null;
		int index = NPC.NewNPC(new EntitySource_Misc("NoitaWorld"), (int)(x * NoitaScale.Px), (int)(y * NoitaScale.Px),
			LiteEnemyRegistry.TypeFor(file, ModContent.NPCType<PhysicsCreature>(), physics: true));
		if (index >= Main.maxNPCs) return null;
		var host = (PhysicsCreature)Main.npc[index].ModNPC;
		if (!host.Init(world, file, x, y, playerPebble: playerPebble)) { host.NPC.active = false; return null; }
		host.NPC.netUpdate = true;
		return host.Proxy;
	}

	public bool Become(string file, Vector2 bottomWorld) => TWorld.Instance != null &&
		Init(TWorld.Instance, file, bottomWorld.X / NoitaScale.Px, bottomWorld.Y / NoitaScale.Px - 2);

	internal bool SpawnNatural(string file, Vector2 originWorld, NpcSpawnOrigin origin = NpcSpawnOrigin.Natural,
		Guid encounterId = default, bool forceBoss = false) => TWorld.Instance is { } world &&
		Init(world, file, originWorld.X / NoitaScale.Px, originWorld.Y / NoitaScale.Px, origin, encounterId, forceBoss);

	private bool Init(TWorld world, string file, float x, float y,
		NpcSpawnOrigin spawnOrigin = NpcSpawnOrigin.Unspecified, Guid encounterId = default, bool forceBoss = false, bool playerPebble = false)
	{
		EntityDef def = world.Factory.Xml.Load(file);
		if (!Accepts(def)) return false;
		File = file;
		_hasBorderClamped = false;
		_lastBorderClampedTick = 0;
		_syncedBorderPos = Vector2.Zero;
		Vector2 origin = NoitaScale.ToWorld(x, y);
		bool isBoss = forceBoss || LiteEnemyRegistry.ForFile(file)?.Entry.Boss == true || def.Components.Any(c => c.Type == "BossHealthBarComponent");
		NPC.boss |= isBoss;
		var dmDef = def.Components.FirstOrDefault(c => c.Type == "DamageModelComponent");
		double initialHp = NoitaComponent.ToDouble(dmDef?.Attr("hp", "1"), 1);
		double authoredMax = NoitaComponent.ToDouble(dmDef?.Attr("max_hp", "0"));
		double rawNoitaHp = authoredMax > 0 ? authoredMax : initialHp;
		bool initiallyFriendly = playerPebble || LiteEnemyRegistry.ForFile(file)?.Entry.Critter == true ||
			def.Components.FirstOrDefault(c => c.Type == "GenomeDataComponent")?.Attr("herd_id") == "player";
		Strength = initiallyFriendly ? EnemyStrength.Classic : Difficulty.CreatureStrength(boss: isBoss, at: origin, file: file, rawNoitaHp: rawNoitaHp);
		TWorld.ClearNoitaBossDeathReceipt(NPC);
		float hostBossScale = !initiallyFriendly && isBoss
			? Difficulty.CreatureStrength(boss: true, at: origin, nativeLife: false).Life : 1f;
		CombatAttackInterval = 1f;
		HostWeaponDefense = 0;
		var proxy = new PhysicsCreatureProxy(NPC) { FilePath = file, Name = def.Name, Host = this, PlayerPebble = playerPebble };
		proxy.SpawnOrigin = TWorld.ResolveNpcSpawnOrigin(spawnOrigin, file,
			def.Components.FirstOrDefault(c => c.Type == "GenomeDataComponent")?.Attr("herd_id") == "player", world.UpdatedEntity);
		proxy.EncounterId = encounterId;
		if (encounterId != Guid.Empty && !world.RegisterEncounterMember(encounterId, proxy, LiteEnemyRegistry.ForFile(file)?.Entry.Id)) return false;
		proxy.ClearHostComponents();
		proxy.Tags.Clear();
		proxy.Tags.UnionWith(def.Tags);
		foreach (ComponentDef cd in def.Components) {
			NoitaComponent c = world.Factory.CreateComponent(cd, dataOnly: Replica && !VisualComponent(cd.Type) || cd.Type is "DamageModelComponent" or "AnimalAIComponent" or "CharacterDataComponent" or "CharacterPlatformingComponent");
			if (cd.Type == "DamageModelComponent") {
				Health = new CreatureHealth(c.D("hp", 1)) { Units = Balance.NoitaDamageUnit * hostBossScale };
				if (c.D("max_hp") is > 0 and var authored) Health.Set("max_hp", authored);
				if (!IsKolmi)
					Health.Units *= NewGamePlusRules.EnemyHp(World.SubworldRun.NewGamePlusCount, World.NoitaMap.ToMap(x, y, true)?.Y ?? y);
				var damage = new ProxyComponent("DamageModelComponent", f => f switch { "hp" => Health.Hp, "max_hp" => Health.MaxHp, _ => null },
					(f, v) => {
						if (f is "hp" or "max_hp") { Health.Set(f, v); SyncHealth(); }
					});
				foreach (var (key, value) in c.Fields) damage.Fields[key] = value;
				foreach (var (obj, values) in c.Objects) foreach (var (key, value) in values) damage.SetObjectField(obj, key, value);
				damage.Tags.UnionWith(c.Tags);
				damage.Enabled = c.Enabled;
				c = DamageData = damage;
			}
			proxy.Components.Add(c);
		}
		// Lite encounters start in combat; the original Sampo quest does not exist in a Terraria world.
		if (IsKolmi && !Replica) {
			// InitializeDisabled also invokes OnAdded, so remove the pre-fight coroutine rather than merely disabling it.
			proxy.Components.RemoveAll(c => c.Tags.Contains("enabled_at_start"));
			foreach (var c in proxy.Components) {
				if (c.Tags.Contains("disabled_at_start")) c.Enabled = true;
			}
			proxy.Tags.Add("boss_centipede_active");
		}
		Proxy = proxy;
		RefreshHitbox();
		proxy.X = x; proxy.Y = y;
		RefreshAllegiance();
		world.RetireReusedNpcSlot(NPC);
		world.Host(proxy);
		foreach (EntityDef child in def.Children)
			if (!IsKolmi || !child.Tags.Contains("protection"))
				proxy.AddChild(Replica ? VisualEntity(world, child, x, y) : world.Factory.Instantiate(world, child, x, y));
		if (IsKolmi && !Replica) {
			var reference = new NoitaEntity { X = x, Y = y };
			reference.Tags.Add("reference"); world.Register(reference); proxy.AddChild(reference);
		}
		NPC.dontTakeDamage = Protected;
		if (IsKolmi) NPC.BossBar = ModContent.GetInstance<KolmiBossBar>();
		SyncHealth();
		world.Activate(proxy);
		RefreshAllegiance();
		if (!Replica && !NPC.friendly && !playerPebble && Health != null) {
			// Keep Noita max_hp canonical for healing, money, and damage_received ratios; Units is host projection only.
			double hpFraction = Health.MaxHp > 0 ? Math.Clamp(Health.Hp / Health.MaxHp, 0.0, 1.0) : 1.0;
			var calibrated = Difficulty.CalibrateCreature(origin, file, rawNoitaHp, Health.MaxHp, boss: isBoss,
				resistance: DamageResistanceProfile.From(dmDef));
			CombatAttackInterval = calibrated.AttackInterval;
			HostWeaponDefense = calibrated.HostWeaponDefense;
			Strength = new((float)(calibrated.HpMultiplier(rawNoitaHp) * hostBossScale), 1f, Strength.Knockback);
			Health.Set("max_hp", calibrated.MaxNoitaHp);
			Health.Set("hp", calibrated.MaxNoitaHp * hpFraction);
			SyncHealth();
		}
		RefreshHitbox(); // OnAdded scripts may select a different authored hitbox set.
		if (IsKolmi && !_coverageLogged) {
			_coverageLogged = true;
			NoitaWorldMod.Instance.Logger.Warn("Kolmi runtime approximations: physics steering, pathfinding, IK, collapse fragments, enemy chest loot, native audiovisual effects and metadata components.");
		}
		return true;
	}

	/// <summary>
	/// Project the currently damageable native boxes to Terraria's one axis-aligned NPC box. If all active boxes are
	/// armored, retain their envelope for collision/query geometry. This does not implement per-contact multipliers.
	/// </summary>
	private void RefreshHitbox()
	{
		if (Proxy == null || Replica) return;
		var active = Proxy.ComponentsOf("HitboxComponent").ToArray();
		var vulnerable = active.Where(c => c.F("damage_multiplier", 1) > 0).ToArray();
		var boxes = vulnerable.Length > 0 ? vulnerable : active;
		if (boxes.Length == 0) return;
		float minX = boxes.Min(c => c.F("aabb_min_x", -8)), maxX = boxes.Max(c => c.F("aabb_max_x", 8));
		float minY = boxes.Min(c => c.F("aabb_min_y", -8)), maxY = boxes.Max(c => c.F("aabb_max_y", 8));
		int width = Math.Max(4, (int)Math.Ceiling((maxX - minX) * NoitaScale.Px));
		int height = Math.Max(4, (int)Math.Ceiling((maxY - minY) * NoitaScale.Px));
		Vector2 offset = new(-(minX + maxX) / 2, -(minY + maxY) / 2);
		if (NPC.width == width && NPC.height == height && Proxy.OriginFromCenter == offset) return;
		// Native physics and child transforms address the entity origin, not the center of a selected weak spot.
		float x = Proxy.X, y = Proxy.Y;
		NPC.width = width; NPC.height = height;
		Proxy.OriginFromCenter = offset;
		Proxy.X = x; Proxy.Y = y;
		NPC.netUpdate = true;
	}

	private static bool VisualComponent(string type) => type is "SpriteComponent" or "LightComponent" or "InheritTransformComponent" or
		"IKLimbComponent" or "IKLimbWalkerComponent" or "VerletPhysicsComponent";
	private static NoitaEntity VisualEntity(TWorld world, EntityDef def, float x, float y)
	{
		var e = new NoitaEntity { FilePath = def.File, Name = def.Name, X = x, Y = y };
		e.Tags.UnionWith(def.Tags);
		foreach (ComponentDef cd in def.Components) e.Components.Add(world.Factory.CreateComponent(cd, dataOnly: !VisualComponent(cd.Type)));
		world.Register(e);
		foreach (EntityDef child in def.Children) e.AddChild(VisualEntity(world, child, x, y));
		return e;
	}

	public void SyncHealth()
	{
		if (Health == null) return;
		NPC.lifeMax = Health.BarMax;
		NPC.life = Health.BarLife;
	}

	internal void ClampToPlayableBounds()
	{
		if (Replica || Main.netMode == NetmodeID.MultiplayerClient || Proxy is not { Alive: true }) {
			_hasBorderClamped = false;
			_lastBorderClampedTick = 0;
			return;
		}
		float shapeRadius = Proxy.First("PhysicsShapeComponent")?.F("radius_x", 8f) ?? 8f;
		float boxRadius = MathF.Max(NPC.width, NPC.height) * 0.5f / NoitaScale.Px;
		float clearance = MathF.Max(shapeRadius, boxRadius);
		Core.Physics.BossNavigationRules.ComputePlayableBounds(Main.maxTilesX, Main.maxTilesY, clearance,
			out float minX, out float minY, out float maxX, out float maxY);

		Vector2 beforePos = NPC.position;
		bool posClamped = false;
		bool velClamped = false;
		float bodyPullbackWorldSq = 0f;
		if (Proxy.First<PhysicsBodyBehaviour>()?.Body is { } body) {
			var centerPx = Core.Physics.PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
			var vel = body.GetLinearVelocity();
			if (Core.Physics.BossNavigationRules.ClampPositionAndVelocity(
				new System.Numerics.Vector2(centerPx.X, centerPx.Y), vel,
				minX, minY, maxX, maxY, out var clampedCenter, out var clampedVel)) {
				float dxPx = clampedCenter.X - centerPx.X;
				float dyPx = clampedCenter.Y - centerPx.Y;
				if (dxPx != 0f || dyPx != 0f) {
					posClamped = true;
					bodyPullbackWorldSq = (dxPx * dxPx + dyPx * dyPx) * (NoitaScale.Px * NoitaScale.Px);
				}
				if (clampedVel != vel)
					velClamped = true;
				var deltaMeters = new Box2D.NetStandard.Numerics.Vector2d(
					dxPx / Core.Physics.PhysicsWorld.PxPerMeter,
					dyPx / Core.Physics.PhysicsWorld.PxPerMeter);
				body.SetTransform(body.GetPositionPrecise() + deltaMeters, body.GetAngle());
				body.SetLinearVelocity(clampedVel);
				body.SetAwake(true);
			}
		}

		float px = Math.Clamp(Proxy.X, minX, maxX);
		float py = Math.Clamp(Proxy.Y, minY, maxY);
		if (px != Proxy.X || py != Proxy.Y) {
			Proxy.X = px;
			Proxy.Y = py;
			posClamped = true;
		}
		bool clamped = posClamped || velClamped;
		if (clamped) {
			ulong now = Main.GameUpdateCount;
			bool enteredEdge = !_hasBorderClamped || now < _lastBorderClampedTick || now - _lastBorderClampedTick > 1;
			_hasBorderClamped = true;
			_lastBorderClampedTick = now;
			if (Main.netMode == NetmodeID.Server) {
				bool significantPullback = posClamped &&
					(bodyPullbackWorldSq > 1f || Vector2.DistanceSquared(beforePos, NPC.position) > 1f);
				bool periodicTangential = (now + (uint)NPC.whoAmI) % 6 == 0 &&
					Vector2.DistanceSquared(NPC.position, _syncedBorderPos) > 1f;
				if (enteredEdge || significantPullback || periodicTangential) {
					NPC.netUpdate = true;
					_syncedBorderPos = NPC.position;
				}
			}
		}
	}

	public override void AI()
	{
		NPC.velocity = Vector2.Zero;
		NPC.timeLeft = NPC.activeTime;
		if (!Replica && !_finishing && !NPC.IsABestiaryIconDummy && Proxy == null) {
			string file = File.Length > 0 ? File : RegisteredFile;
			bool forceBoss = File.Length == 0 && RegisteredBoss;
			if (file.Length == 0 || TWorld.Instance is not { } world ||
				!Init(world, file, NPC.Center.X / NoitaScale.Px, NPC.Center.Y / NoitaScale.Px,
					spawnOrigin: NpcSpawnOrigin.Unspecified, forceBoss: forceBoss)) {
				NPC.active = false;
				NPC.netUpdate = true;
				return;
			}
			NPC.netUpdate = true;
		}
		if (Proxy is not { Alive: true }) return;
		if (Replica) return;
		if (DamageData.Enabled && Health.Hp > Health.MaxHp) Health.Set("hp", Health.MaxHp);
		RefreshAllegiance();
		RefreshHitbox();
		NPC.dontTakeDamage = Protected || Health.Dead;
		NPC.boss = Proxy.First("BossHealthBarComponent") != null || LiteEnemyRegistry.ForFile(File)?.Entry.Boss == true;
		if (NPC.boss || IsKolmi) ClampToPlayableBounds();
		SyncHealth();
		if (!Health.Dead) _fatalCredit = null;
		if (IsKolmi && !_announced && Proxy.HasTag("boss_centipede_active")) {
			_announced = true;
		}
		if (DamageData.B("kill_now") || Health.Dead && !DamageData.B("wait_for_kill_flag_on_death")) Finish();
		if (Main.netMode == NetmodeID.Server && Main.GameUpdateCount % 6 == 0) NPC.netUpdate = true;
	}

	private void RefreshAllegiance()
	{
		if (Proxy == null) return;
		bool critter = LiteEnemyRegistry.ForFile(File)?.Entry.Critter == true;
		bool friendly = critter || Proxy.First("GenomeDataComponent")?.S("herd_id") == "player" || NPC.HasBuff(BuffID.Lovestruck);
		if (critter) NPC.chaseable = false;
		if (NPC.friendly != friendly) { NPC.friendly = friendly; NPC.netUpdate = true; }
		if (friendly) Proxy.Tags.Remove("enemy");
		else if (LiteEnemyRegistry.ForFile(File)?.Definition.Tags.Contains("enemy") == true) Proxy.Tags.Add("enemy");
	}

	private void Finish()
	{
		if (_finishing || Main.netMode == NetmodeID.MultiplayerClient) return;
		_finishing = true;
		NPC.dontTakeDamage = false;
		NPC.life = 0;
		using var credit = _fatalCredit is { } death
			? (IDisposable)Perks.PerkKillAttribution.Enter(NPC, death.Owner, death.Trick, death.Summon) : null;
		NPC.checkDead();
		if (!NPC.active && Main.netMode == NetmodeID.Server) NetMessage.SendData(MessageID.SyncNPC, number: NPC.whoAmI);
	}
	public void KillFromScript()
	{
		if (Proxy is { SpawnOrigin: NpcSpawnOrigin.BossEncounter, DeathSent: false } proxy && !HasCombatDeathPending) {
			TWorld.Instance?.RetireNpcProxy(proxy);
			return;
		}
		Finish();
	}

	internal bool HasCombatDeathPending => Health.Dead && _fatalCredit.HasValue;

	private (Player Owner, bool Trick, bool Summon)? _fatalCredit;
	internal void RememberDamageDeath(NoitaEntity responsible, string type, Damage.Blow? blow) => _fatalCredit = (
		Damage.OwnerOf(responsible), Perks.PerkKillAttribution.IsTrickDamage(type, responsible, blow), Perks.LitePerkCompanions.IsSummonDamage(responsible));

	public override bool CheckDead()
	{
		if (_finishing) return true;
		SyncHealth();
		return false;
	}

	internal void ProjectImpact(double points, int whole) => _damageProjection *= points / whole;

	public void Hit(float damage, Player owner, Vector2 direction, bool crit, bool healing, float knockback,
		string type = "projectile", NoitaComponent projectile = null, NoitaEntity source = null, bool precise = false, Damage.Blow? blow = null,
		NoitaEntity dpsSource = null, Player dpsOwnerOverride = null)
	{
		if (Health == null || Health.Dead || !NPC.active) return;
		if (healing) {
			damage = -Math.Abs(damage) * Damage.Multiplier(Proxy, "healing");
			if (damage <= 0) {
				NativeDamage.ReceiveHealing(Proxy, -damage / Health.Units, blow?.Message ?? type,
					blow is { Message: not null } hit ? hit.Responsible : source, projectile);
				return;
			}
			type = "healing";
		}
		if (Protected) return;
		bool collisionHit = !healing && !precise && (projectile != null || NewGamePlusRules.TypeName(type) is "projectile" or "melee");
		float hitboxMultiplier = collisionHit ? HitboxMultiplier : 1;
		if (hitboxMultiplier <= 0) return;
		_damageMultiplier = (healing ? 1 : Damage.Multiplier(Proxy, type, projectile, blow)) * hitboxMultiplier;
		if (_damageMultiplier <= 0) {
			if (_damageMultiplier < 0)
				NativeDamage.ReceiveHealing(Proxy, Math.Abs(damage * _damageMultiplier) / Health.Units, blow?.Message ?? type,
					blow is { Message: not null } hit ? hit.Responsible : source, projectile);
			_damageMultiplier = 1;
			return;
		}
		_responsible = source;
		_damageProjectile = projectile;
		_damageType = type;
		try {
			if (owner != null && !precise) damage = owner.GetTotalDamage(DamageClass.Magic).ApplyTo(damage);
			bool nativeImpact = projectile is ProjectileBehaviour || blow?.IncludesExplosion == true;
			if (precise || nativeImpact) { damage *= _damageMultiplier; _damageMultiplier = 1; }
			// Bosses take thrown tablet hits solely through rigid-body kinetic contact, never via base_book.xml's passive ProjectileComponent.
			if (!healing && projectile?.Entity?.HasTag("lite_thrown_tablet") == true && BodyCharacterContacts.IsBossNpc(NPC))
				return;
			_damageProjection = Math.Max(1, damage / 1_000_000d);
			float amount = Damage.IsFixedNativeImpact(projectile, blow)
				? (float)(damage / _damageProjection)
				: (int)Math.Clamp(Math.Round(damage / _damageProjection), 1, 1_000_000);
			// EntityInflictDamage supplies a fixed Noita amount. Keep its fractional resisted health change through the integer host hit.
			if (precise) _damageProjection = damage / amount;
			int barBefore = Health.BarLife;
			int dealt = Damage.Struck(NPC, () => Damage.StrikeNative(NPC, amount, owner, direction.X >= 0 ? 1 : -1, crit, knockback, variation: !precise, type, projectile, source: source, dpsSource: dpsSource, dpsOwnerOverride: dpsOwnerOverride), blow);
			Damage.DealtToNpcs += dealt;
			int barDealt = NPC.immortal ? (int)Math.Clamp(Math.Round(dealt * _damageProjection), 0, int.MaxValue) : Math.Max(0, barBefore - Health.BarLife);
			NoitaEntity attributionSource = dpsSource ?? source ?? projectile?.Entity;
			Player dpsOwner = dpsOwnerOverride is { active: true } ? dpsOwnerOverride : Damage.DpsOwnerOf(attributionSource, owner);
			Damage.RecordDps(dpsOwner, NPC, barDealt, NPC, barDealt, crit,
				DpsExtremeBridge.ResolveAbilityId(attributionSource, type, blow?.Message, blow));
		}
		finally { _damageMultiplier = 1; _damageProjection = 1; _responsible = null; _damageProjectile = null; _damageType = "projectile"; }
	}

	/// <summary>A Terraria projectile's blow, kept for the hit effect that follows (melee blows are taken from the hit).</summary>
	private Damage.Blow? _weapon;

	public override void ModifyHitByItem(Player player, Item item, ref NPC.HitModifiers modifiers)
	{
		SpriteDamageFlash.BeginHostWeapon(Proxy, item);
		_damageType = "melee";
		_responsible = TWorld.Instance?.PlayerEntity(player);
		_damageProjectile = null;
		_weapon = null;
		if (!NPC.friendly && HostWeaponDefense > 0) {
			modifiers.Defense.Base += HostWeaponDefense;
			if (NoitaWorldConfig.SpellDefenseRule == SpellDefenseMode.BalancedTerraria)
				Damage.ArmSmoothHostDefense(ref modifiers);
		}
		modifiers.FinalDamage *= Damage.Multiplier(Proxy, "melee") * HitboxMultiplier;
	}

	public override void ModifyHitByProjectile(Projectile projectile, ref NPC.HitModifiers modifiers)
	{
		string channel = TerrariaProjectileFilter.ClassifyDamageChannel(projectile);
		SpriteDamageFlash.BeginHostWeapon(Proxy, projectile);
		_damageType = channel;
		_responsible = projectile.owner >= 0 && projectile.owner < Main.maxPlayers && Main.player[projectile.owner].active ?
			TWorld.Instance?.PlayerEntity(Main.player[projectile.owner]) : null;
		_damageProjectile = null;
		_weapon = Blood.Weapon(projectile);
		if (!NPC.friendly && HostWeaponDefense > 0) {
			modifiers.Defense.Base += HostWeaponDefense;
			if (NoitaWorldConfig.SpellDefenseRule == SpellDefenseMode.BalancedTerraria)
				Damage.ArmSmoothHostDefense(ref modifiers);
		}
		modifiers.FinalDamage *= Damage.Multiplier(Proxy, channel) * HitboxMultiplier;
	}
	public override void ModifyIncomingHit(ref NPC.HitModifiers modifiers) => modifiers.FinalDamage *= _damageMultiplier;
	public override bool? CanBeHitByItem(Player player, Item item) => Protected || HitboxProtected || Health?.Dead == true || Damage.Multiplier(Proxy, "melee") <= 0 ? false : null;
	public override bool? CanBeHitByProjectile(Projectile projectile)
	{
		string channel = TerrariaProjectileFilter.ClassifyDamageChannel(projectile);
		return Protected || HitboxProtected || Health?.Dead == true || Damage.Multiplier(Proxy, channel) <= 0 ? false : null;
	}
	public override void OnHitByItem(Player player, Item item, NPC.HitInfo hit, int damageDone)
	{
		Damage.ClearSmoothHostDefense();
		SpriteDamageFlash.EndHostWeapon(Proxy, item, hit);
	}
	public override void OnHitByProjectile(Projectile projectile, NPC.HitInfo hit, int damageDone)
	{
		Damage.ClearSmoothHostDefense();
		SpriteDamageFlash.EndHostWeapon(Proxy, projectile, hit);
	}

	public override void HitEffect(NPC.HitInfo hit)
	{
		if (Health == null || _finishing || Main.netMode == NetmodeID.MultiplayerClient) return;
		if (hit.InstantKill && NPC.immortal) return;
		// StrikeInstantKill carries Damage=1; its flag represents the remaining health, including our native projection.
		double damage = hit.InstantKill ? Health.Hp * Health.Units : hit.Damage * _damageProjection;
		var responsible = _responsible; var projectile = _damageProjectile; var weapon = _weapon; string damageType = _damageType;
		_responsible = null; _damageProjectile = null; _weapon = null; _damageType = "projectile";
		bool grace = false;
		if (!hit.InstantKill) {
			double requested = damage / Health.Units;
			double accepted = EnemyPerkEffects.AdjustDamage(Proxy, requested);
			grace = accepted < requested && accepted > 0;
			damage = accepted * Health.Units;
			if (!DamageCallbackHealth.HasPayment(damage, instantKill: false)) { SyncHealth(); return; }
		}
		double hpBefore = Health.Hp;
		if (hit.InstantKill) Health.Set("hp", 0);
		else if (grace) Health.Set("hp", EnemyPerkRules.GraceHp);
		else Health.Damage(damage);
		SyncHealth();
		bool isFatal = Health.Dead;
		EnemyPerkEffects.DamageReceived(Proxy, damage / Health.Units);
		if (isFatal) RememberDamageDeath(responsible, damageType, Damage.Current);
		if (damage > 0 && !NPC.immortal)
			NoitaEffectsNPC.RevealSprite(Proxy);
		Necromancy.Hit(NPC, hit);
		var impact = Damage.ImpactFor(Proxy);
		if ((projectile is ProjectileBehaviour || impact != null) && NativeDamageNumbers.Reports(Proxy))
			NativeDamageNumbers.Record(Proxy, damage / Health.Units, hit.Crit);
		responsible = impact is { } delivery ? delivery.Responsible : responsible;
		Proxy.First<PhysicsAIBehaviour>()?.Damaged(damageType, responsible, projectile);
		using (new DamageCallbackHealth.Scope(Proxy, hpBefore))
			foreach (LuaScriptComponent c in Proxy.Components.OfType<LuaScriptComponent>().ToArray())
				c.DamageReceived((float)(damage / Health.Units), impact?.Message ?? "", responsible?.Id ?? 0, isFatal, projectile?.Entity);
		Blood.Spray(NPC, hit, DamageData, weapon, damageType);
		NPC.netUpdate = true;
	}

	/// <summary>
	/// Native callbacks release their owned items; Terraria retains kill credit, Bestiary, banners and global loot hooks.
	/// </summary>
	public override bool PreKill()
	{
		return true;
	}

	public override void OnKill()
	{
		if (Replica) return;
		if (TWorld.Instance is { } world && !Perks.LitePerkCompanions.IsSummonDamage(Proxy)) {
			var parts = EdibleRagdolls.Drop(world, Proxy, NPC);
			Perks.LitePerkMatter.OnEnemyDeath(NPC, Perks.PerkKillAttribution.Owner(NPC), parts);
		}
		NPC.GetGlobalNPC<World.RunKills>().Record(NPC);
		TWorld.Instance?.RecordNoitaBossCombatDeath(NPC, Proxy);
		TWorld.Instance?.SendDeath(Proxy);
		World.WorldLoot.DropCarried(NPC, Proxy);
		if (Proxy is { Alive: true }) TWorld.Instance?.Kill(Proxy);
	}
	public override bool CheckActive() => false;
	public override bool CanHitPlayer(Player target, ref int cooldownSlot) => false;
	public override bool PreDraw(SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor) => false;
	public override void SendExtraAI(BinaryWriter writer)
	{
		double defaultNoitaLife = Math.Max(1, NPC.life) / (double)Balance.NoitaDamageUnit;
		double defaultNoitaMax = Math.Max(1, NPC.lifeMax) / (double)Balance.NoitaDamageUnit;
		writer.Write(File); writer.Write(Health?.Hp ?? defaultNoitaLife); writer.Write(Health?.MaxHp ?? defaultNoitaMax); writer.Write(Proxy?.HasTag("boss_centipede_active") == true);
		writer.Write(Health?.Units ?? 25); writer.Write(Proxy?.Rotation ?? 0); writer.Write(Protected);
		writer.Write(Proxy?.First("SpriteComponent")?.S("rect_animation") ?? "");
		var multipliers = DamageData?.Objects.GetValueOrDefault("damage_multipliers");
		writer.Write(multipliers?.Count ?? 0);
		if (multipliers != null) foreach (var (key, value) in multipliers) { writer.Write(key); writer.Write(NoitaComponent.ToFloat(value, 1)); }
		writer.Write(NPC.extraValue);
		writer.Write(NPC.width); writer.Write(NPC.height);
		writer.Write(Proxy?.OriginFromCenter.X ?? 0); writer.Write(Proxy?.OriginFromCenter.Y ?? 0);
		writer.Write(HitboxMultiplier);
		writer.Write((short)HostWeaponDefense);
	}
	public override void ReceiveExtraAI(BinaryReader reader)
	{
		string file = reader.ReadString(); double hp = reader.ReadDouble(), max = reader.ReadDouble(); bool active = reader.ReadBoolean();
		double units = reader.ReadDouble(); float rotation = reader.ReadSingle(); bool protect = reader.ReadBoolean(); string animation = reader.ReadString();
		Vector2 position = NPC.position;
		if (Proxy == null && file.Length > 0 && TWorld.Instance is { } world) Init(world, file, NPC.Center.X / NoitaScale.Px, NPC.Center.Y / NoitaScale.Px);
		NPC.position = position;
		// a client has no runtime world: it keeps the boss's identity and health from the server for its bar
		if (Proxy == null) {
			File = file;
			Health ??= new CreatureHealth(max);
			if (IsKolmi) NPC.BossBar = ModContent.GetInstance<KolmiBossBar>();
		}
		Health?.Set("max_hp", max); Health?.Set("hp", hp);
		if (Health != null) Health.Units = units;
		for (int i = 0, count = reader.ReadInt32(); i < count; i++) {
			string key = reader.ReadString(); float value = reader.ReadSingle();
			DamageData?.SetObjectField("damage_multipliers", key, value);
		}
		if (Proxy != null) {
			Proxy.Rotation = rotation;
			Proxy.First("SpriteComponent")?.Set("rect_animation", animation);
			if (Proxy.First("HitboxComponent", includeDisabled: true) is { } hitbox) hitbox.Enabled = !protect;
			if (Proxy.First("BossHealthBarComponent", includeDisabled: true) is { } bar) bar.Enabled = active;
			if (active) {
				Proxy.Tags.Add("boss_centipede_active");
				foreach (var child in Proxy.Children) foreach (var c in child.Components)
					if (c.Tags.Contains("disabled_at_start")) c.Enabled = true;
			}
			if (!protect) foreach (var child in Proxy.Children.Where(c => c.HasTag("protection")).ToArray()) Proxy.World.Unload(child);
		}
		NPC.extraValue = Math.Max(0, reader.ReadInt32());
		NPC.width = Math.Max(4, reader.ReadInt32()); NPC.height = Math.Max(4, reader.ReadInt32());
		Vector2 offset = new(reader.ReadSingle(), reader.ReadSingle());
		if (Proxy != null) Proxy.OriginFromCenter = offset;
		_replicaHitboxMultiplier = reader.ReadSingle();
		HostWeaponDefense = Math.Max((short)0, reader.ReadInt16());
		NPC.position = position; // SyncNPC supplies top-left coordinates for the server's current dimensions.
		NPC.dontTakeDamage = protect || Health?.Dead == true;
		NPC.boss = active || LiteEnemyRegistry.ForFile(file)?.Entry.Boss == true;
		SyncHealth();
	}
}

public sealed class PhysicsCreatureProxy(NPC npc) : NpcProxy(npc, hasAuthoredDefinition: true)
{
	internal bool PlayerPebble { get; init; }
	public Vector2 OriginFromCenter;
	public override float X { get => Npc.Center.X / NoitaScale.Px + OriginFromCenter.X; set => Npc.Center = new Vector2((value - OriginFromCenter.X) * NoitaScale.Px, Npc.Center.Y); }
	public override float Y { get => Npc.Center.Y / NoitaScale.Px + OriginFromCenter.Y; set => Npc.Center = new Vector2(Npc.Center.X, (value - OriginFromCenter.Y) * NoitaScale.Px); }
	public void ClearHostComponents() => Components.Clear();
}
