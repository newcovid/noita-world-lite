using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

/// <summary>
/// Host NPC for a Noita creature. Terraria owns the body: collision, life, hits from weapons and minions,
/// despawning, multiplayer sync. The carried Noita entity (<see cref="CreatureProxy"/>) supplies the sprites,
/// numbers and AI parameters, and runs its Lua and other components in <see cref="TWorld"/>. Native
/// task/path/attack components drive ordinary characters through a live CharacterData proxy. The host commits
/// movement while specialised native behaviours retain their own component identities.
/// </summary>
public class NoitaCreature : ModNPC
{
	/// <summary>Component types the host drives (loaded as data, without their phase-1 behaviours).</summary>
	private static readonly HashSet<string> HostDriven = new() {
		"DamageModelComponent", "HitboxComponent", "VelocityComponent", "CharacterDataComponent", "CharacterPlatformingComponent",
		"CharacterCollisionComponent", "AnimalAIComponent", "PhysicsAIComponent", "ControlsComponent",
		"PathFindingGridMarkerComponent", "CameraBoundComponent", "PhysicsBodyComponent", "PhysicsBody2Component",
		"PhysicsImageShapeComponent", "WormComponent", "WormAIComponent", "AdvancedFishAIComponent", "FishAIComponent",
		"ProjectileComponent", "SimplePhysicsComponent",
	};

	public enum Kind { Walker, Flier, Worm, Fish, Native }

	public string File { get; private set; } = "";
	public bool Charmed { get; private set; }
	public string Herd { get; private set; } = "";
	public CreatureProxy Proxy { get; private set; }
	public Kind Movement { get; private set; }
	protected virtual string RegisteredFile => "";
	protected virtual bool RegisteredBoss => false;
	internal bool OwnsFishHostMotion => PuppetOf < 0 && NPC.life > 0 && Proxy is { Alive: true, Dying: false } &&
		_nativeFish?.OwnsHostMotion == true;

	/// <summary>
	/// The player this creature is the shape of (<see cref="PlayerPolymorph"/>), −1 for none: it follows the player and
	/// is drawn for it, takes no blows and does nothing of its own.
	/// </summary>
	public int PuppetOf { get; private set; } = -1;
	internal PolymorphStainKind PuppetStain { get; private set; }
	internal uint PuppetBornAt { get; private set; }
	private uint _puppetRevertAt;
	public int PuppetFramesLeft => _puppetRevertAt == uint.MaxValue ? -1 :
		(int)Math.Min(int.MaxValue, _puppetRevertAt > Main.GameUpdateCount ? _puppetRevertAt - Main.GameUpdateCount : 0);

	internal void SetPuppetTime(uint until)
	{
		_puppetRevertAt = until;
		NPC.netUpdate = true;
	}

	internal void SetPuppetStain(PolymorphStainKind kind)
	{
		PuppetStain = kind;
		NPC.netUpdate = true;
	}

	/// <summary>Makes the creature the shape of a polymorphed player.</summary>
	public void BecomePuppet(Player player)
	{
		PuppetOf = player.whoAmI;
		PuppetBornAt = Main.GameUpdateCount;
		HostWeaponDefense = 0;
		CombatAttackInterval = 1f;
		Strength = EnemyStrength.Classic;
		NPC.dontTakeDamage = true;
		NPC.friendly = true;
		_nativeFish?.ReleaseHostMotion(NPC);
		NPC.noGravity = true;
		NPC.noTileCollide = true;
		Follow(player);
		NPC.netUpdate = true;
	}

	private void Follow(Player p)
	{
		NPC.Bottom = p.Bottom;
		NPC.velocity = p.velocity;
		NPC.direction = NPC.spriteDirection = p.direction;
	}

	/// <summary>The creature's own DamageModelComponent data (materials that hurt it, blood, ignition).</summary>
	public NoitaComponent DamageData => _damage;

	/// <summary>
	/// Terraria's game-mode strength when it spawned (expert, master, journey's slider; classic for the player's own), on
	/// its life and its blows, as Terraria gives every enemy (<see cref="Difficulty.CreatureStrength"/>).
	/// </summary>
	public EnemyStrength Strength { get; private set; } = EnemyStrength.Classic;
	public float CombatAttackInterval { get; private set; } = 1;
	public int HostWeaponDefense { get; private set; }

	/// <summary>Its blows' multiplier: the character's durability now (a tier passed after it spawned counts at once).</summary>
	public float Harm => Progression.Harm;

	// AI parameters (from the entity's data components)
	private NoitaComponent _ai, _plat, _damage;
	private float _walkSpeed, _flySpeed, _jumpSpeed, _detectX, _detectY;
	/// <summary>Noita's pixel_gravity and velocity_max_y in world px per frame² and per frame (Terraria's are 0.3 and 10).</summary>
	private float _gravity = 0.3f, _maxFall = 10;
	private Vector2 _synced;
	private bool _hasBorderClamped;
	private ulong _lastBorderClampedTick;
	private int _nextMelee, _nextRanged, _attackAnim, _wanderTimer, _wanderDir, _targetTimer;
	private bool _rangedAnim;
	private Entity _target;
	/// <summary>What the creature goes for now (a player, a creature; null: no one).</summary>
	internal Entity Target => _target;
	private Vector2 _flyWobble;
	// The host and aquatic worm routes keep a path trail.
	private NoitaComponent _worm, _wormAi;
	private LandWormHunt _landWormHunt;
	private struct LandWormHunt
	{
		internal NoitaEntity Prey;
		internal Vector2 Wander;
		internal long NextSearch, SuppressUntil, Acquired;
		internal int MinX, MinY, MaxX, MaxY;
		internal bool AimingAtPrey;
	}
	private List<Vector2> _trail = new();
	private bool _landWormMoved;
	private long _landWormNextBite;
	private bool _dragonPoseThisUpdate;
	private ulong _dragonSegmentTick = ulong.MaxValue;
	private (SpriteBehaviour Sprite, NoitaComponent Box)[] _dragonHitboxes;
	private (Vector2 Position, float Rotation)? _previousDragonTail;
	private PhysicsAIBehaviour _nativeAI;
	private AdvancedFishBehaviour _nativeFish;
	private NoitaEntity _responsible;
	private string _damageType = "projectile";
	private string _fatalAudioDamageType;
	private bool _usesNativeDamageAudio;
	private float _heading;
	private bool? _wormInGround;
	private int _newGamePlus;
	private float _nativeY;
	private double _baseMaxHp;
	private int _staticFacing;
	private bool _nativeGrounded;

	public override void ModifyTypeName(ref string typeName) => typeName = LiteEnemyRegistry.NameForFile(File) ?? typeName;

	public override string Texture => "Terraria/Images/NPC_" + NPCID.Bunny; // never drawn: the entity's sprites are

	public override ModNPC Clone(NPC newEntity)
	{
		var copy = (NoitaCreature)base.Clone(newEntity);
		copy._trail = new List<Vector2>();
		copy._landWormHunt = default;
		copy._hasBorderClamped = false;
		copy._lastBorderClampedTick = 0;
		return copy;
	}

	public override void SetStaticDefaults()
	{
		NPCID.Sets.NPCBestiaryDrawOffset[Type] = new NPCID.Sets.NPCBestiaryDrawModifiers { Hide = true };
	}

	public override void SetDefaults()
	{
		NPC.width = 16;
		NPC.height = 20;
		NPC.lifeMax = 10;
		NPC.damage = 0; // Noita creatures hurt by their own melee / ranged attacks, not by touch
		NPC.defense = 0;
		NPC.knockBackResist = 0.6f;
		NPC.aiStyle = -1;
		NPC.value = 0;
		NPC.HitSound = SoundID.NPCHit1;
		NPC.DeathSound = SoundID.NPCDeath1;
		_usesNativeDamageAudio = false;
		_hasBorderClamped = false;
		_lastBorderClampedTick = 0;
		UpdateDamageAudioRoute();
		NPC.npcSlots = 0.5f;
	}

	/// <summary>Spawns the creature in an entity file at a Noita position; returns its entity (null on MP clients).</summary>
	public static NoitaEntity Spawn(TWorld w, string file, float x, float y, bool charmed = false)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !LiteRuntimePolicy.AllowsEntity(file))
			return null;
		Vector2 pos = NoitaScale.ToWorld(x, y);
		int idx = NPC.NewNPC(new EntitySource_Misc("NoitaWorld"), (int)pos.X, (int)pos.Y,
			LiteEnemyRegistry.TypeFor(file, ModContent.NPCType<NoitaCreature>()));
		if (idx >= Main.maxNPCs)
			return null;
		var c = (NoitaCreature)Main.npc[idx].ModNPC;
		bool skyApparition = file == TWorld.SkyApparitionFile && w.UpdatedEntity?.FilePath == TWorld.SkyEffectFile;
		if (!c.Init(w, file, charmed, x, y, forceBoss: skyApparition)) {
			Main.npc[idx].active = false;
			return null;
		}
		Main.npc[idx].netUpdate = true;
		return c.Proxy;
	}

	/// <summary>Turns this (just transformed) NPC into the creature in a file, standing where it stood (polymorph).</summary>
	public bool Become(string file, Vector2 bottomWorld)
	{
		var w = TWorld.Instance;
		if (w == null)
			return false;
		Vector2 origin = bottomWorld / NoitaScale.Px - new Vector2(0, 2);
		return Init(w, file, charmed: false, origin.X, origin.Y);
	}

	internal bool SpawnNatural(string file, Vector2 originWorld, NpcSpawnOrigin origin = NpcSpawnOrigin.Natural,
		Guid encounterId = default, bool forceBoss = false) => TWorld.Instance is { } world &&
		Init(world, file, charmed: false, originWorld.X / NoitaScale.Px, originWorld.Y / NoitaScale.Px, origin, encounterId, forceBoss);

	// Terraria synchronizes NPC.position (the top left). Both peers need the installed hitbox
	// to interpret that point as the same centre, feet and collision surface.
	private Vector2 ApplyFileHitbox(EntityDef def)
	{
		var (x0, y0, x1, y1) = FileHitbox(def);
		NPC.width = Math.Max(8, (int)((x1 - x0) * NoitaScale.Px));
		NPC.height = Math.Max(8, (int)((y1 - y0) * NoitaScale.Px));
		return new Vector2(-(x0 + x1) / 2, -(y0 + y1) / 2);
	}

	internal static (float Left, float Top, float Right, float Bottom) FileHitbox(EntityDef def, bool collision = false)
	{
		var hitbox = def.Components.FirstOrDefault(c => c.Type == "HitboxComponent");
		var character = def.Components.FirstOrDefault(c => c.Type == "CharacterDataComponent");
		float Bound(string side, float fallback)
		{
			var box = collision ? character ?? hitbox : hitbox ?? character;
			return NoitaComponent.ToFloat(box?.Attr("aabb_" + side),
				NoitaComponent.ToFloat(box?.Attr("collision_aabb_" + side), fallback));
		}
		return (Bound("min_x", -4), Bound("min_y", -8), Bound("max_x", 4), Bound("max_y", 2));
	}

	private bool Init(TWorld w, string file, bool charmed, float x, float y,
		NpcSpawnOrigin spawnOrigin = NpcSpawnOrigin.Unspecified, Guid encounterId = default, bool forceBoss = false)
	{
		EntityDef def = w?.Factory.Xml.Load(file);
		if (def == null)
			return false;
		File = file;
		_skyHealthSource = null;
		_nativeAI = null;
		_nativeGrounded = false;
		_landWormMoved = false;
		_landWormNextBite = 0;
		_hasBorderClamped = false;
		_lastBorderClampedTick = 0;
		Charmed = charmed;
		ComponentDef First(string type) => def.Components.FirstOrDefault(c => c.Type == type);
		Vector2 origin = NoitaScale.ToWorld(x, y);
		Vector2 fromCenter = ApplyFileHitbox(def);
		NPC.Center = origin - fromCenter * NoitaScale.Px;

		// Terraria scales no friendly NPC; its own NPC.ScaleStats skipped this one (no contact damage) and its life is set here
		var entry = LiteEnemyRegistry.ForFile(file)?.Entry;
		bool isBoss = forceBoss || entry?.Boss == true || First("BossHealthBarComponent") != null;
		bool critter = entry?.Critter == true;
		NPC.boss |= isBoss;
		ComponentDef dm = First("DamageModelComponent");
		double initialHp = NoitaComponent.ToDouble(dm?.Attr("hp", "1"), 1);
		double authoredMax = NoitaComponent.ToDouble(dm?.Attr("max_hp", "0"));
		double rawNoitaHp = authoredMax > 0 ? authoredMax : initialHp;
		bool initiallyFriendly = charmed || critter || entry?.Role == Core.Lite.LiteSpawnRole.Companion ||
			First("GenomeDataComponent")?.Attr("herd_id") == "player";
		Strength = initiallyFriendly ? EnemyStrength.Classic : Difficulty.CreatureStrength(boss: isBoss, at: origin, file: file, rawNoitaHp: rawNoitaHp);
		TWorld.ClearNoitaBossDeathReceipt(NPC);
		float hostBossScale = !initiallyFriendly && isBoss
			? Difficulty.CreatureStrength(boss: true, at: origin, nativeLife: false).Life : 1f;
		CombatAttackInterval = 1f;
		HostWeaponDefense = 0;
		_nativeY = global::NoitaWorld.Content.World.NoitaMap.ToMap(x, y, true)?.Y ?? y;
		// Native init scripts can replace max_hp. Apply the calibrated mode/stage/biome profile after activation, keeping host boss scaling.
		_baseMaxHp = rawNoitaHp * hostBossScale;
		_newGamePlus = global::NoitaWorld.Content.World.SubworldRun.NewGamePlusCount;
		NPC.lifeMax = Math.Max(1, NativeDamage.CreatureBar(ScaledMaxHp));
		NPC.knockBackResist = isBoss ? 0f : 0.6f * Strength.Knockback;
		NPC.friendly = charmed || critter;
		if (critter) NPC.chaseable = false;

		// the entity: an NPC proxy carrying the creature's components (movement/health/AI ones as data)
		var proxy = new CreatureProxy(NPC, fromCenter) { Name = def.Name, FilePath = def.File, Host = this, ScaleX = def.ScaleX, ScaleY = def.ScaleY };
		proxy.SpawnOrigin = TWorld.ResolveNpcSpawnOrigin(spawnOrigin, file, charmed || First("GenomeDataComponent")?.Attr("herd_id") == "player", w.UpdatedEntity);
		proxy.EncounterId = encounterId;
		if (encounterId != Guid.Empty && !w.RegisterEncounterMember(encounterId, proxy, LiteEnemyRegistry.ForFile(file)?.Entry.Id)) return false;
		NativeDamage.SetCreatureHp(proxy, initialHp * hostBossScale * NewGamePlusRules.EnemyHp(_newGamePlus, _nativeY));
		NPC.direction = NPC.spriteDirection = def.ScaleX < 0 ? -1 : 1;
		_staticFacing = NoitaComponent.ToBool(First("AnimalAIComponent")?.Attr("is_static_turret")) ? NPC.direction : 0;
		proxy.Tags.Clear();
		proxy.Tags.UnionWith(def.Tags);
		if (charmed || critter)
			proxy.Tags.Remove("enemy");
		// The native scripts and combat systems must see the same model. A second generic proxy
		// would shadow native resistance/max-health edits (homunculus_init.lua, friend_status.lua).
		proxy.Components.RemoveAll(c => c.TypeName is "CharacterDataComponent" or "DamageModelComponent" or "HitboxComponent");
		var character = new ProxyComponent("CharacterDataComponent", f => f switch {
			"mVelocity" => new Vec2(NPC.velocity.X / NoitaScale.Px * 60, NPC.velocity.Y / NoitaScale.Px * 60),
			"is_on_ground" => OnGround,
			"mCollidedHorizontally" => NPC.collideX,
			_ => null,
		}, (f, v) => {
			if (f == "mVelocity" && v is Vec2 velocity) NPC.velocity = NoitaScale.VelToWorld(new Vector2(velocity.X, velocity.Y));
			if (f == "is_on_ground") _nativeGrounded = NoitaComponent.ToBool(v);
		});
		proxy.Components.Add(character);
		bool nativeMotion = !def.Components.Any(c => c.Type is "AnimalAIComponent" or "WormComponent" or "WormAIComponent" or
			"BossDragonComponent" or "AdvancedFishAIComponent" or "FishAIComponent");
		foreach (ComponentDef cd in def.Components) {
			var component = w.Factory.CreateComponent(cd, dataOnly: HostDriven.Contains(cd.Type) &&
				!(nativeMotion && cd.Type is "VelocityComponent" or "SimplePhysicsComponent" or "ProjectileComponent"));
			if (cd.Type == "DamageModelComponent") {
				var model = new ProxyComponent("DamageModelComponent", f => f switch {
					"hp" => NativeDamage.Hp(proxy), "max_hp" => NativeMaxHp, _ => null,
				}, (f, v) => {
					if (f == "max_hp") {
						double rawVal = NoitaComponent.ToDouble(v);
						double max = SkyCalibratedHp(rawVal);
						if (double.IsFinite(max)) {
							_baseMaxHp = max / NewGamePlusRules.EnemyHp(_newGamePlus, _nativeY);
							NPC.lifeMax = Math.Max(1, NativeDamage.CreatureBar(max));
							NPC.netUpdate = true;
						}
					}
					else if (f == "hp") NativeDamage.SetCreatureHp(proxy, SkyCalibratedHp(NoitaComponent.ToDouble(v)));

					double SkyCalibratedHp(double rawVal)
					{
						if (_skyHealthSource == null || w.UpdatedEntity != _skyHealthSource || !double.IsFinite(rawVal))
							return rawVal;
						var skyProfile = Difficulty.CalibrateCreature(origin, file, rawVal, rawVal, boss: true, skyApparition: true);
						CombatAttackInterval = skyProfile.AttackInterval;
						HostWeaponDefense = skyProfile.HostWeaponDefense;
						Strength = new((float)(skyProfile.HpMultiplier(rawVal) * hostBossScale), 1f, Strength.Knockback);
						return skyProfile.MaxNoitaHp * hostBossScale;
					}
				});
				foreach (var field in component.Fields) model.Fields[field.Key] = field.Value;
				foreach (var (obj, fields) in component.Objects)
					foreach (var (field, value) in fields) model.SetObjectField(obj, field, value);
				model.Tags.UnionWith(component.Tags); model.Enabled = component.Enabled;
				component = _damage = model;
			}
			if (cd.Type == "CharacterDataComponent") {
				foreach (var field in component.Fields) character.Fields[field.Key] = field.Value;
				character.Tags.UnionWith(component.Tags);
			}
			else proxy.Components.Add(component);
		}
		bool characterAI = def.Components.Any(c => c.Type == "AnimalAIComponent") &&
			!def.Components.Any(c => c.Type is "WormComponent" or "WormAIComponent" or "FishAIComponent" or "AdvancedFishAIComponent");
		if (characterAI) proxy.Components.Add(_nativeAI = new PhysicsAIBehaviour("LiteCharacterAIController"));
		_nativeFish = null;
		if (AdvancedFishBehaviour.IsInstalled(file) && proxy.Components.Any(c => c.TypeName == "AdvancedFishAIComponent" && c.Enabled))
			proxy.Components.Add(_nativeFish = new AdvancedFishBehaviour());
		_dragonPoseThisUpdate = false;
		_dragonSegmentTick = ulong.MaxValue;
		_dragonHitboxes = null;
		Proxy = proxy;
		w.RetireReusedNpcSlot(NPC);
		w.Host(proxy);
		foreach (EntityDef childDef in def.Children)
			proxy.AddChild(w.Factory.Instantiate(w, childDef, proxy.X, proxy.Y));
		w.Activate(proxy);

		NoitaComponent genome = proxy.First("GenomeDataComponent");
		Herd = charmed ? "player" : genome?.S("herd_id") ?? "";
		Charmed = charmed || Herd == "player";
		NPC.friendly = Charmed || critter;
		if (NPC.friendly) proxy.Tags.Remove("enemy");
		if (genome != null && charmed)
			genome.Set("herd_id", "player");

		if (!NPC.friendly && _skyHealthSource == null) {
			bool isSkyPhase2 = forceBoss && file == TWorld.SkyApparitionFile;
			double activatedNoitaMax = NativeMaxHp / Math.Max(1e-6, hostBossScale * NewGamePlusRules.EnemyHp(_newGamePlus, _nativeY));
			double hpFraction = NativeMaxHp > 0 ? Math.Clamp(NativeDamage.Hp(proxy) / NativeMaxHp, 0.0, 1.0) : 1.0;
			var calibrated = Difficulty.CalibrateCreature(origin, file, rawNoitaHp, activatedNoitaMax, boss: isBoss,
				skyApparition: isSkyPhase2, resistance: DamageResistanceProfile.From(dm));
			CombatAttackInterval = calibrated.AttackInterval;
			HostWeaponDefense = calibrated.HostWeaponDefense;
			_baseMaxHp = calibrated.MaxNoitaHp * hostBossScale;
			Strength = new((float)(calibrated.HpMultiplier(rawNoitaHp) * hostBossScale), 1f, Strength.Knockback);
			NPC.lifeMax = Math.Max(1, NativeDamage.CreatureBar(ScaledMaxHp));
			NativeDamage.SetCreatureHp(proxy, hpFraction * ScaledMaxHp);
			NPC.netUpdate = true;
		}
		_ai = proxy.Components.FirstOrDefault(c => c.TypeName == "AnimalAIComponent");
		_plat = proxy.Components.FirstOrDefault(c => c.TypeName == "CharacterPlatformingComponent");
		_damage = proxy.First("DamageModelComponent", includeDisabled: true);
		_worm = proxy.Components.FirstOrDefault(c => c.TypeName is "WormComponent" or "BossDragonComponent");
		_wormAi = proxy.Components.FirstOrDefault(c => c.TypeName == "WormAIComponent");
		if (_worm?.TypeName == "BossDragonComponent") _wormAi = _worm;
		Movement = _worm != null || _wormAi != null ? Kind.Worm
			: proxy.Components.Any(c => c.TypeName is "AdvancedFishAIComponent" or "FishAIComponent") ? Kind.Fish
			: nativeMotion ? Kind.Native : _ai?.B("can_fly") == true ? Kind.Flier : Kind.Walker;
		ConfigureMovement();
		if (_nativeAI != null) NPC.noGravity = true; // CharacterAiVelocity applies the native platforming gravity.
		_nativeFish?.BeginHostMotion(NPC);
		_wanderTimer = Main.rand.Next(30, 120);
		return true;
	}

	private void ConfigureMovement()
	{
		const float perFrame = NoitaScale.Px / NoitaScale.TicksPerSecondF; // Noita px/s -> world px/frame
		float run = _plat?.F("run_velocity", 30) ?? 30, maxX = _plat?.F("velocity_max_x", 50) ?? 50;
		_walkSpeed = Math.Max(run, maxX * 0.5f) * perFrame;
		_flySpeed = Math.Max(_plat?.F("fly_velocity_x", 40) ?? 40, maxX) * perFrame;
		// falling as in Noita (base_enemy_basic: 600 Noita px/s², at most 500 Noita px/s)
		_gravity = NoitaScale.GravityToTick(_plat?.F("pixel_gravity", 600) ?? 600);
		_maxFall = (_plat?.F("velocity_max_y", 500) ?? 500) * perFrame;
		// a jump clears three tiles of Terraria ground (64 px) under that gravity; 0 = can't jump (sheep)
		_jumpSpeed = (_plat?.F("jump_velocity_y", -1) ?? -1) == 0 ? 0 : MathF.Sqrt(2 * _gravity * 64);
		_detectX = (_ai?.F("creature_detection_range_x", 200) ?? 200) * NoitaScale.Px;
		_detectY = (_ai?.F("creature_detection_range_y", 200) ?? 200) * NoitaScale.Px;
		NPC.noGravity = Movement is Kind.Flier or Kind.Worm or Kind.Native;
		NPC.noTileCollide = Movement is Kind.Worm or Kind.Native;
		if (Movement == Kind.Worm) {
			_detectX = _detectY = (_wormAi?.F("hunt_box_radius", 256) ?? 256) * NoitaScale.Px;
			// WormAI speeds are Noita px per frame
			_flySpeed = Math.Max(1f, (_wormAi?.F("speed", _worm?.F("speed", 1) ?? 1) ?? 1) * NoitaScale.Px);
			int size = Math.Max(10, (int)((_worm?.F("hitbox_radius", 4) ?? 4) * 2 * NoitaScale.Px));
			Vector2 c = NPC.Center;
			NPC.width = NPC.height = size;
			NPC.Center = c;
			_heading = MathHelper.PiOver2;
		}
	}

	private bool Helpless => Herd == "helpless" || (_ai != null && !_ai.B("attack_melee_enabled") && !_ai.B("attack_ranged_enabled") && !Charmed);

	private double ScaledMaxHp => _baseMaxHp * NewGamePlusRules.EnemyHp(_newGamePlus, _nativeY);
	internal double NativeMaxHp {
		get {
			double max = ScaledMaxHp;
			return NPC.lifeMax == Math.Max(1, NativeDamage.CreatureBar(max)) ? max : NPC.lifeMax / (double)Balance.NoitaDamageUnit;
		}
	}

	public override void AI()
	{
		UpdateDamageAudioRoute();
		if (!Core.Multiplayer.Authority.IsOwner) return;
		_dragonPoseThisUpdate = false;
		if (Proxy == null) {
			if (NPC.IsABestiaryIconDummy) return;
			string file = File.Length > 0 ? File : RegisteredFile;
			bool forceBoss = File.Length == 0 && RegisteredBoss;
			if (file.Length == 0 || TWorld.Instance is not { } world ||
				!Init(world, file, Charmed, NPC.Center.X / NoitaScale.Px, NPC.Center.Y / NoitaScale.Px,
					spawnOrigin: NpcSpawnOrigin.Unspecified, forceBoss: forceBoss)) {
				NPC.active = false;
				NPC.netUpdate = true;
				return;
			}
			NPC.netUpdate = true;
		}
		else if (!Proxy.Alive) {
			return;
		}
		// The native pass caps an overfull model on its next enabled update, after Lua can read either double.
		if (_damage is { Enabled: true } && NativeDamage.Hp(Proxy) > NativeMaxHp)
			NativeDamage.SetCreatureHp(Proxy, NativeMaxHp);
		if (PuppetOf >= 0) {
			// a polymorphed player's shape: where the player is, as it moves, until the polymorph ends
			Player owner = Main.player[PuppetOf];
			if (!owner.active || owner.dead || !PlayerPolymorph.IsShapeOf(NPC, owner)) {
				NPC.active = false;
				NPC.netUpdate = true;
				return;
			}
			Follow(owner);
			NPC.dontTakeDamage = true;
			Animate();
			if (Main.netMode == NetmodeID.Server)
				NPC.netUpdate = true;
			return;
		}
		if (!NPC.noGravity) {
			NPC.GravityMultiplier *= _gravity / 0.3f;
			NPC.MaxFallSpeedMultiplier *= _maxFall / 10f;
		}
		int newGamePlus = global::NoitaWorld.Content.World.SubworldRun.NewGamePlusCount;
		if (_newGamePlus != newGamePlus) {
			double fraction = NativeMaxHp > 0 ? NativeDamage.Hp(Proxy) / NativeMaxHp : 0;
			_newGamePlus = newGamePlus;
			NPC.lifeMax = Math.Max(1, NativeDamage.CreatureBar(ScaledMaxHp));
			NativeDamage.SetCreatureHp(Proxy, fraction * ScaledMaxHp);
			NPC.netUpdate = true;
		}
		// remote clients hit the NPC where it is (its look comes with EntityReplica): its position every six frames while it moves
		if (Main.netMode == NetmodeID.Server && (Main.GameUpdateCount + (uint)NPC.whoAmI) % 6 == 0 && Vector2.DistanceSquared(NPC.position, _synced) > 1) {
			NPC.netUpdate = true;
			_synced = NPC.position;
		}
		RefreshAllegiance();
		if (Charmed)
			NPC.timeLeft = NPC.activeTime; // the player's creatures stay
		if (_nativeAI != null) {
			// Terraria moves the NPC after AI. Native platforming velocity belongs to this same frame.
			_nativeAI.PrepareHostCharacterMotion(Proxy);
			ConfineBossToPlayableWorld();
			if (NPC.velocity.X != 0) NPC.direction = NPC.spriteDirection = Math.Sign(NPC.velocity.X);
			Animate();
			return;
		}
		if (_nativeFish?.PrepareHostMotion(Proxy) == true) { ConfineBossToPlayableWorld(); return; }
		_nativeFish?.ReleaseHostMotion(NPC);
		if (Movement == Kind.Native) { NPC.velocity = Vector2.Zero; ConfineBossToPlayableWorld(); return; }
		if (--_targetTimer <= 0) {
			_targetTimer = 10;
			_target = PickTarget();
		}
		if (_target is NPC { active: false } or NPC { life: <= 0 } or NPC { dontTakeDamage: true } || _target is Player { dead: true } || _target is Player { active: false })
			_target = null;

		Vector2 goal = Vector2.Zero;
		int dir = 0;
		if (_target != null) {
			Vector2 d = _target.Center - NPC.Center;
			if (Helpless) {
				dir = -Math.Sign(d.X); // flee
				goal = NPC.Center - Vector2.Normalize(d == Vector2.Zero ? Vector2.UnitX : d) * 100 * NoitaScale.Px;
			}
			else {
				dir = Math.Abs(d.X) > NPC.width / 2f + 4 ? Math.Sign(d.X) : 0;
				goal = _target.Center + (_ai?.B("attack_ranged_enabled") == true ? new Vector2(-Math.Sign(d.X) * 45, -20) * NoitaScale.Px : Vector2.Zero);
			}
		}
		else {
			if (--_wanderTimer <= 0) {
				_wanderTimer = Main.rand.Next(90, 300);
				_wanderDir = Main.rand.Next(-1, 2);
			}
			dir = _wanderDir;
			goal = NPC.Center + new Vector2(_wanderDir * 60, MathF.Sin((float)Main.GameUpdateCount / 50f + NPC.whoAmI) * 20) * NoitaScale.Px;
		}
		bool handledWormBite = false;
		if (!EffectControls.Prepare(Proxy)) switch (Movement) {
			case Kind.Walker:
				Walk(dir);
				break;
			case Kind.Flier:
				Fly(goal);
				break;
			case Kind.Worm:
				handledWormBite = Worm(goal);
				break;
			case Kind.Fish:
				Swim(goal, dir);
				break;
		}
		if (!EffectControls.Prepare(Proxy) && !handledWormBite) {
			if (_worm?.TypeName == "BossDragonComponent") AttackDragon(TWorld.Instance);
			else if (_target != null && !Helpless) Attack();
		}
		if (NPC.velocity.X != 0)
			NPC.direction = NPC.spriteDirection = Math.Sign(NPC.velocity.X);
		if (_target != null && !Helpless && Math.Abs(NPC.velocity.X) < 0.3f)
			NPC.direction = NPC.spriteDirection = Math.Sign(_target.Center.X - NPC.Center.X) is var s && s != 0 ? s : NPC.direction;
		ConfineBossToPlayableWorld();
		Animate();
	}

	private void ConfineBossToPlayableWorld()
	{
		if (!NPC.boss || PuppetOf >= 0 || Main.netMode == NetmodeID.MultiplayerClient || Proxy == null) {
			_hasBorderClamped = false;
			_lastBorderClampedTick = 0;
			return;
		}
		float clearance = MathF.Max(NPC.width, NPC.height) * 0.5f / NoitaScale.Px;
		Core.Physics.BossNavigationRules.ComputePlayableBounds(Main.maxTilesX, Main.maxTilesY, clearance,
			out float minX, out float minY, out float maxX, out float maxY);
		float minWorldX = minX * NoitaScale.Px, minWorldY = minY * NoitaScale.Px;
		float maxWorldX = maxX * NoitaScale.Px, maxWorldY = maxY * NoitaScale.Px;

		Vector2 beforeCenter = NPC.Center;
		Vector2 center = beforeCenter;
		Vector2 next = center + NPC.velocity;
		bool posClamped = false;
		bool velClamped = false;
		if (center.X < minWorldX || center.X > maxWorldX || center.Y < minWorldY || center.Y > maxWorldY) {
			center = new Vector2(Math.Clamp(center.X, minWorldX, maxWorldX), Math.Clamp(center.Y, minWorldY, maxWorldY));
			NPC.Center = center;
			posClamped = true;
		}
		if (next.X < minWorldX && NPC.velocity.X < 0f) { NPC.velocity.X = MathF.Max(0f, minWorldX - center.X); velClamped = true; }
		else if (next.X > maxWorldX && NPC.velocity.X > 0f) { NPC.velocity.X = MathF.Min(0f, maxWorldX - center.X); velClamped = true; }
		if (next.Y < minWorldY && NPC.velocity.Y < 0f) { NPC.velocity.Y = MathF.Max(0f, minWorldY - center.Y); velClamped = true; }
		else if (next.Y > maxWorldY && NPC.velocity.Y > 0f) { NPC.velocity.Y = MathF.Min(0f, maxWorldY - center.Y); velClamped = true; }

		if (Proxy.First<VelocityBehaviour>() is { } nativeVel) {
			Vector2 v = nativeVel.Velocity;
			if (center.X <= minWorldX + 1f && v.X < 0f) v.X = 0f;
			else if (center.X >= maxWorldX - 1f && v.X > 0f) v.X = 0f;
			if (center.Y <= minWorldY + 1f && v.Y < 0f) v.Y = 0f;
			else if (center.Y >= maxWorldY - 1f && v.Y > 0f) v.Y = 0f;
			nativeVel.Velocity = v;
		}
		bool clamped = posClamped || velClamped;
		if (clamped) {
			ulong now = Main.GameUpdateCount;
			bool enteredEdge = !_hasBorderClamped || now < _lastBorderClampedTick || now - _lastBorderClampedTick > 1;
			_hasBorderClamped = true;
			_lastBorderClampedTick = now;
			if (Main.netMode == NetmodeID.Server) {
				bool significantPullback = posClamped && Vector2.DistanceSquared(beforeCenter, center) > 1f;
				bool periodicTangential = (now + (uint)NPC.whoAmI) % 6 == 0 &&
					Vector2.DistanceSquared(NPC.position, _synced) > 1f;
				if (enteredEdge || significantPullback || periodicTangential) {
					NPC.netUpdate = true;
					_synced = NPC.position;
				}
			}
		}
	}

	/// <summary>
	/// Whose side it is on now. Scripts change it after the creature is made: egg_hatch.lua charms a hatchling for good
	/// (CHARM, frames -1) and gives it the player's herd_id; a charm spell's CHARM lasts its frames. CHARM is kept on the
	/// NPC as Terraria's Lovestruck (<see cref="GameEffects.BuffFor"/>), so the player's side is: of the player's herd, or
	/// lovestruck. Its life stays as it is (the hatch script has just quadrupled it).
	/// </summary>
	private void RefreshAllegiance()
	{
		Herd = Proxy.First("GenomeDataComponent")?.S("herd_id") ?? Herd;
		bool charmed = Herd == "player" || NPC.HasBuff(BuffID.Lovestruck);
		if (charmed == Charmed)
			return;
		Charmed = charmed;
		NPC.friendly = charmed || LiteEnemyRegistry.ForFile(File)?.Entry.Critter == true;
		if (NPC.friendly)
			Proxy.Tags.Remove("enemy");
		else if (TWorld.Instance?.Factory.Xml.Load(File)?.Tags.Contains("enemy") == true)
			Proxy.Tags.Add("enemy");
		_target = null;
		_targetTimer = 0;
		_landWormHunt = default;
		NPC.netUpdate = true;
	}

	/// <summary>
	/// Charmed: the nearest hostile NPC. Hostile: the nearest player or charmed creature (none after the peaceful ending).
	/// Helpless: whatever is near (to flee).
	/// </summary>
	internal Entity PickTarget()
	{
		Entity best = null;
		float bestD = float.MaxValue;
		void Consider(Entity e)
		{
			Vector2 d = e.Center - NPC.Center;
			if (Math.Abs(d.X) > _detectX || Math.Abs(d.Y) > _detectY)
				return;
			float dd = d.LengthSquared();
			if (dd < bestD) {
				bestD = dd;
				best = e;
			}
		}
		bool berserk = Proxy != null && (CreatureAllegiance.HasEffect(Proxy, "BERSERK") ||
			NPC.GetGlobalNPC<NoitaEffectsNPC>().Has(Proxy, "BERSERK"));
		// a healer (tries_to_ranged_attack_friends: Parantajahiisi) shoots its friends, the wounded ones, and no foe; its
		// friends are its side's creatures (Noita's genome relation table is not read yet)
		if (_ai?.B("tries_to_ranged_attack_friends") == true) {
			if (berserk && !Charmed)
				return null;
			NoteOnce("healer", "a creature that shoots its friends takes its side's wounded creatures (and players, when charmed) for friends; Noita's herd relation table is not read");
			if (Charmed)
				foreach (Player p in Main.ActivePlayers)
					if (!p.dead && p.statLife < p.statLifeMax2)
						Consider(p);
			foreach (NPC n in Main.ActiveNPCs)
				if (n != NPC && n.ModNPC is NoitaCreature { PuppetOf: < 0 } c && c.Charmed == Charmed && n.life > 0 && n.life < n.lifeMax)
					Consider(n);
			return best;
		}
		if (Charmed) {
			Player owner = Perks.LitePerkCompanions.OwnerOf(Proxy) ?? Damage.OwnerOf(Proxy);
			if (Perks.LitePerkCompanions.TryGetMinionAttackTarget(owner, NPC.Center, MathF.Max(_detectX, _detectY), out NPC designated))
				return designated;
			foreach (NPC n in Main.ActiveNPCs)
				if (n != NPC && !n.friendly && n.life > 0 && !n.dontTakeDamage && n.CanBeChasedBy())
					Consider(n);
			return best;
		}
		Player bestPlayer = null;
		float bestPlayerScore = float.MaxValue;
		float bestPlayerDistSq = float.MaxValue;
		foreach (Player p in Main.ActivePlayers) {
			if (p.dead || !p.active || (!NPC.boss && (p.GetModPlayer<Perks.LitePerkTactics>().Hidden ||
				!berserk && Perks.LitePerkCompanions.RatPacified(Proxy, p))))
				continue;
			Vector2 d = p.Center - NPC.Center;
			if (Math.Abs(d.X) > _detectX || Math.Abs(d.Y) > _detectY)
				continue;
			float dd = d.LengthSquared();
			float score = NpcControlPolicy.PlayerAggroTargetScore(dd, p.aggro);
			if (score < bestPlayerScore || score == bestPlayerScore && dd < bestPlayerDistSq) {
				bestPlayerScore = score;
				bestPlayerDistSq = dd;
				bestPlayer = p;
			}
		}
		if (bestPlayer != null) {
			best = bestPlayer;
			bestD = bestPlayerDistSq;
		}
		bool protectBerserkFriends = berserk && Proxy?.First("GenomeDataComponent")?.B("berserk_dont_attack_friends") == true;
		foreach (NPC n in Main.ActiveNPCs) {
			if (n == NPC || n.life <= 0)
				continue;
			if (n.ModNPC is NoitaCreature { PuppetOf: < 0 } otherNoita) {
				if (otherNoita.Charmed || berserk && !n.boss && !n.CountsAsACritter && !n.dontTakeDamage && !n.immortal &&
					(!protectBerserkFriends || otherNoita.Herd != Herd))
					Consider(n);
				continue;
			}
			if (berserk && !TerrariaStatusSync.IsSpecialControlExcluded(n) && n.CanBeChasedBy())
				Consider(n);
		}
		if (Perks.LitePerkEcology.HasHatredNear(Proxy) && TWorld.Instance is { HerdRelations: { } relations } world && _ai != null) {
			float aggression = _ai.F("mAggression", 80);
			foreach (NPC n in Main.ActiveNPCs) {
				if (n == NPC || n.friendly || n.dontTakeDamage || n.life <= 0 ||
					Vector2.DistanceSquared(n.Center, NPC.Center) >= bestD || world.NpcEntityIfAny(n) is not { } other) continue;
				float delta = Perks.LitePerkEcology.RelationDelta(Proxy, other);
				if (delta < 0 && relations.Between(Herd, Core.Physics.CreatureAllegiance.Herd(other)) + delta < aggression) Consider(n);
			}
		}
		return best;
	}

	private static readonly HashSet<string> Noted = new();

	private static void NoteOnce(string key, string text)
	{
		lock (Noted)
			if (!Noted.Add(key))
				return;
		NoitaWorldMod.Instance?.Logger.Info($"Creatures [{key}]: {text}.");
	}

	private bool OnGround => NPC.velocity.Y >= 0 && (_nativeGrounded || NPC.collideY ||
		Collision.SolidCollision(new Vector2(NPC.position.X, NPC.Bottom.Y), NPC.width, 2));

	/// <summary>The movement effects on it (<see cref="Core.Entities.EffectMotion"/>) on its walking and flying speeds.</summary>
	private float Haste => NPC.GetGlobalNPC<NoitaEffectsNPC>().SpeedFactor(Proxy);

	private void Walk(int dir)
	{
		float speed = (Helpless && _target != null ? _walkSpeed * 1.4f : _walkSpeed) * Haste;
		NPC.velocity.X = MathHelper.Lerp(NPC.velocity.X, dir * speed, 0.12f);
		if (Math.Abs(NPC.velocity.X) < 0.02f)
			NPC.velocity.X = 0;
		Collision.StepUp(ref NPC.position, ref NPC.velocity, NPC.width, NPC.height, ref NPC.stepSpeed, ref NPC.gfxOffY);
		if (OnGround && _jumpSpeed > 0 && dir != 0) {
			bool blocked = NPC.collideX || Collision.SolidCollision(NPC.position + new Vector2(dir * 8, 0), NPC.width, NPC.height - 4);
			bool targetAbove = _target != null && _target.Center.Y < NPC.Center.Y - 48 && Math.Abs(_target.Center.X - NPC.Center.X) < 120;
			if (blocked || (targetAbove && Main.rand.NextBool(30)))
				NPC.velocity.Y = -_jumpSpeed;
		}
	}

	private void Fly(Vector2 goal)
	{
		_flyWobble = new Vector2(MathF.Sin(Main.GameUpdateCount / 23f + NPC.whoAmI), MathF.Cos(Main.GameUpdateCount / 31f + NPC.whoAmI)) * 0.4f;
		Vector2 d = goal - NPC.Center;
		Vector2 want = (d.LengthSquared() > 64 ? Vector2.Normalize(d) * _flySpeed * Haste : Vector2.Zero) + _flyWobble;
		NPC.velocity = Vector2.Lerp(NPC.velocity, want, 0.06f);
		if (NPC.collideX)
			NPC.velocity.X *= -0.5f;
		if (NPC.collideY)
			NPC.velocity.Y *= -0.5f;
	}

	internal static event Action<NoitaCreature, Vector2, float?> WormGoalSelected;

	/// <summary>
	/// A worm's goal after the worm attractors and detractors (<see cref="WormLures"/>, worm AI pass): its prey or
	/// wandering spot is pushed out of the detractors' circles (pushed by more than one, it forgets its prey and looks
	/// again on the next frame); the nearest attractor, at any range, is where it goes instead, at min(distance / (50
	/// + 5 sin(id / 2 + frame / 60)), max_speed) Noita px a frame.
	/// </summary>
	/// <returns>Whether this move handled bite dispatch.</returns>
	private bool Worm(Vector2 goal)
	{
		float px = NoitaScale.Px;
		Vector2 aim = _target != null ? _target.Center : goal, me = NPC.Center / px;
		if (TWorld.Instance is not { } world) return Burrow(aim, null, null);
		bool landHunt = UsesLandWormHunt;
		bool dragonHead = UsesDragonHeadMotion;
		if (landHunt) aim = SelectLandWormAim(world);
		if (world.WormDetractors.Count > 0) {
			var (tx, ty, hits) = WormLures.Detract(me.X, me.Y, aim.X / px, aim.Y / px, world.WormDetractors);
			aim = new Vector2(tx, ty) * px;
			if (hits > 0) dragonHead = false;
			if (hits > 1) {
				_target = null;
				_targetTimer = 0;
				if (landHunt) {
					_landWormHunt.Prey = null;
					_landWormHunt.NextSearch = world.Frame;
				}
			}
		}
		float max = _worm?.F("max_speed", _flySpeed / px) ?? _flySpeed / px;
		if (WormLures.Attract(me.X, me.Y, Proxy?.Id ?? NPC.whoAmI, Main.GameUpdateCount, max, world.WormAttractors) is var (ax, ay, speed)) {
			aim = new Vector2(ax, ay) * px;
			if (landHunt) _landWormHunt.Prey = null;
			WormGoalSelected?.Invoke(this, aim, speed);
			return Burrow(aim, speed * px, world);
		}
		if (dragonHead) {
			AdvanceDragonHead(world);
			return true;
		}
		if (landHunt) FinishLandWormHunt(world);
		WormGoalSelected?.Invoke(this, aim, null);
		return Burrow(aim, null, world);
	}

	private bool IsInstalledDragon => Proxy.FilePath == "data/entities/animals/boss_dragon.xml" && _worm?.TypeName == "BossDragonComponent";

	private bool IsInstalledMaggot => PuppetOf < 0 && DragonHeadMotion.IsInstalledMaggot(Proxy.FilePath, _worm) && !Polymorph.IsMorphed(NPC);

	private bool UsesDragonSegments => IsInstalledDragon || IsInstalledMaggot;

	private bool UsesDragonHeadMotion => UsesDragonSegments && _worm.Enabled && !Charmed && !Helpless;

	private void AdvanceDragonHead(TWorld world)
	{
		long frame = world.Frame;
		int phase = _worm.I("mPhase");
		if (frame >= _worm.D("mNextPhaseSwitchTime")) {
			phase = DragonHeadMotion.NextPhase(phase);
			_worm.Set("mPhase", phase);
			_worm.Set("mNextPhaseSwitchTime", frame + DragonHeadMotion.Duration(phase));
		}

		var at = new Vec2(Proxy.X, Proxy.Y);
		NoitaEntity prey = DragonPrey(world, at, frame);
		Vec2 aim = _worm.V("mRandomTarget");
		var motion = new DragonHeadMotion(_worm.V("mTargetVec"), _worm.F("mSpeed"));
		if (prey != null) {
			var living = new Vec2(prey.X, prey.Y);
			_worm.Set("mLastLivingTargetPos", living);
			aim = DragonHeadMotion.PursuitGoal(living, phase, frame);
			if (world.RollEngine15() % 21 == 1 && motion.PointsUp())
				motion = motion with { Speed = _worm.F("speed_hunt") };
		}
		WormGoalSelected?.Invoke(this, NoitaScale.ToWorld(aim.X, aim.Y), null);
		float turn = _worm.F(prey == null ? "direction_adjust_speed" : "direction_adjust_speed_hunt");
		motion = motion.Advance(at, aim, _worm.F("speed"), _worm.F("acceleration"), turn, out Vec2 next);
		if (NPC.boss) {
			float clearance = MathF.Max(NPC.width, NPC.height) * 0.5f / NoitaScale.Px;
			Core.Physics.BossNavigationRules.ComputePlayableBounds(Main.maxTilesX, Main.maxTilesY, clearance,
				out float minX, out float minY, out float maxX, out float maxY);
			if (next.X < minX || next.X > maxX || next.Y < minY || next.Y > maxY) {
				next = new Vec2(Math.Clamp(next.X, minX, maxX), Math.Clamp(next.Y, minY, maxY));
				float dirX = motion.Direction.X, dirY = motion.Direction.Y;
				if ((next.X <= minX && dirX < 0f) || (next.X >= maxX && dirX > 0f)) dirX = -dirX * 0.5f;
				if ((next.Y <= minY && dirY < 0f) || (next.Y >= maxY && dirY > 0f)) dirY = -dirY * 0.5f;
				float len = MathF.Sqrt(dirX * dirX + dirY * dirY);
				if (len > 1e-4f) motion = motion with { Direction = new Vec2(dirX / len, dirY / len) };
			}
		}
		else if (!WorldGen.InWorld((int)next.X >> WorldScale.TileBits, (int)next.Y >> WorldScale.TileBits, 0)) {
			next = at;
			motion = motion with { Speed = 0f };
		}
		NPC.velocity = NoitaScale.ToWorld(next.X - at.X, next.Y - at.Y);
		_heading = NPC.rotation = WormMotion.Facing(next.X - at.X, next.Y - at.Y);
		_worm.Set("mTargetVec", motion.Direction);
		_worm.Set("mSpeed", motion.Speed);
		RememberWormStep();
		AttackDragon(world, next);
		// The first step can round to the same Terraria position while still giving the sprite a direction.
		float headRotation = next == at && motion.Speed > 0f ? WormMotion.Facing(motion.Direction.X, motion.Direction.Y) : _heading;
		PublishDragonSprites(at, next, phase, headRotation);
		if (IsInstalledDragon) ShootDragonMouth(world, phase, next, motion.Direction);
	}

	private void ShootDragonMouth(TWorld world, int phase, Vec2 head, Vec2 direction)
	{
		int mode = DragonHeadMotion.Mode(phase);
		if ((world.Frame & 1) != 0 || mode is not (2 or 3)) return;
		bool flame = mode == 2;
		string file = flame ? _worm.S("projectile_1", "data/entities/projectiles/bossdragon.xml") :
			_worm.S("projectile_2", "data/entities/projectiles/bossdragon_ray.xml");
		if (file.Length == 0) return;
		int count = flame ? _worm.I("projectile_1_count", 2) : _worm.I("projectile_2_count", 5);

		// The native passes launch from the accepted head along the updated direction.
		Vector2 forward = new(direction.X, direction.Y);
		if (forward != Vector2.Zero) forward.Normalize();
		Vector2 origin = new Vector2(head.X, head.Y) + forward * (flame ? 15f : 5f);
		Vector2 target = origin + forward * 200f;
		using var terrain = TerrainProtection.Enter(Proxy);
		for (int i = 0; i < count; i++)
			if (world.Spawn(file, origin.X, origin.Y) is { } shot)
				world.ShootAt(Proxy, origin.X, origin.Y, target.X, target.Y, shot, i);
	}

	private const int DragonTailSprite = 10;

	private void PublishDragonSprites(Vec2 at, Vec2 next, int phase, float headRotation)
	{
		// The native pass seeds the sprite transforms and the native pass follows each preceding segment.
		bool initialize = !_worm.B("mIsInitialized");
		float gap = _worm.F("mPartDistance", 2f);
		float distance = Math.Min(gap + 10f * WorldScale.NoitaEntityDelta, _worm.F("part_distance", 16f));
		Vector2 spawnPosition = NoitaScale.ToWorld(at.X, at.Y);
		Vector2 offset = new(2f * gap * (2f * gap), 0f);
		float sine = initialize ? MathF.Sin(MathHelper.PiOver2) : 0f;
		float cosine = initialize ? MathF.Cos(MathHelper.PiOver2) : 0f;
		Vec2 ahead = next;
		bool inGround = false;
		int groundOffset = _worm.I("ground_check_offset", 8);
		bool regularDragon = IsInstalledDragon;
		SpriteBehaviour head = null;
		int index = 0;
		_previousDragonTail = null;
		foreach (var component in Proxy.Components) {
			if (component is not SpriteBehaviour { Enabled: true } sprite || sprite.Tags.Contains("ui")) continue;
			if (regularDragon && index == DragonTailSprite) {
				// InheritTransform consumed the old tail before BossDragon published this update's pose.
				_previousDragonTail = initialize ? (Vector2.Zero, 0f) :
					((sprite.DrawAt ?? Vector2.Zero) / NoitaScale.Px, sprite.DrawRotation ?? 0f);
			}
			Vec2 previous = at;
			if (initialize) {
				if (index != 0) {
					offset = new(offset.X * cosine - offset.Y * sine, offset.X * sine + offset.Y * cosine);
					previous = new(at.X + offset.X, at.Y + offset.Y);
				}
			}
			else {
				Vector2 prior = (sprite.DrawAt ?? spawnPosition) / NoitaScale.Px;
				previous = new(prior.X, prior.Y);
			}
			// The native pass samples three columns below each preceding sprite pose.
			if (!inGround) inGround = GroundUnderDragon(previous, groundOffset);
			float rotation = headRotation;
			if (index == 0)
				head = sprite;
			else
				ahead = WormMotion.Follow(previous, ahead, distance, 0f, inGround: false, out rotation);
			sprite.DrawAt = NoitaScale.ToWorld(ahead.X, ahead.Y);
			sprite.DrawRotation = rotation;
			sprite.DrawScale = new Vector2(-1f, 1f);
			index++;
		}
		if (initialize) _worm.Set("mIsInitialized", true);
		if (distance != gap) _worm.Set("mPartDistance", distance);
		if (inGround != _worm.B("mOnGroundPrev")) _worm.Set("mOnGroundPrev", inGround);
		if (regularDragon) head?.SetDragonMouthAnimation(DragonHeadMotion.MouthAnimation(phase, inGround));
		_dragonPoseThisUpdate = true;
		if (index > 0) _dragonSegmentTick = Main.GameUpdateCount;
	}

	private static bool GroundUnderDragon(Vec2 at, int offset)
	{
		if (MatterSystem.World is not { Rules: not null } cells) return false;
		int x = (int)at.X, y = (int)at.Y + offset;
		return DragonPlatform(cells, x - 10, y) || DragonPlatform(cells, x, y) || DragonPlatform(cells, x + 10, y);
	}

	private static bool DragonPlatform(CellWorld cells, int x, int y)
	{
		// The native pass accepts class 1 from the cell at this point, including placed rigid-body pixels.
		if (cells.Get(x, y) != 0)
			return cells.BlocksProjectile(x, y, endpointOnly: true);
		if (BodyCells.TryCell(x, y, out _, out ushort material))
			return BodyPlatform.CarriesCharacters(cells.Rules.Defs[material]);
		return cells.Rules.ProjectileSandPlatform[cells.MaterialAt(x, y)];
	}

	private NoitaEntity DragonPrey(TWorld world, Vec2 at, long frame)
	{
		var previous = world.Get(_worm.I("mTargetEntityId"));
		if (CanFollowWormPrey(previous)) return previous;
		if (frame < _worm.D("mNextTargetCheckFrame")) return null;

		_worm.Set("mNextTargetCheckFrame", frame + _worm.I("new_hunt_target_check_every"));
		NoitaEntity nearest = null;
		if (frame >= _worm.D("mNextHuntTargetCheckFrame")) {
			float closest = float.MaxValue;
			foreach (var candidate in world.WithTag("player_unit")) {
				if (candidate == Proxy || !CanFollowWormPrey(candidate)) continue;
				float dx = candidate.X - at.X, dy = candidate.Y - at.Y;
				float distance = dx * dx + dy * dy;
				if (distance >= closest) continue;
				nearest = candidate;
				closest = distance;
			}
		}

		if (nearest != null) {
			var preyGenome = nearest.First("GenomeDataComponent");
			var dragonGenome = Proxy.First("GenomeDataComponent");
			if (preyGenome != null && dragonGenome != null && preyGenome.S("herd_id") == dragonGenome.S("herd_id"))
				nearest = null;
			_worm.Set("mTargetEntityId", nearest?.Id ?? 0);
			return nearest;
		}

		_worm.Set("mTargetEntityId", 0);
		ChooseDragonWander(world);
		return null;
	}

	private void ChooseDragonWander(TWorld world)
	{
		if (MatterSystem.World is not { } cells) return;
		Vec2 centre = _worm.V("mLastLivingTargetPos");
		float radius = _worm.F("random_target_box_radius");
		for (int i = 0; i < 20; i++) {
			float y = world.RollEngineUnit() * (radius * 2f) - radius + centre.Y;
			float x = world.RollEngineUnit() * (radius * 2f) - radius + centre.X;
			if (y < 0f) continue;
			cells.MaterialAt((int)x, (int)y, out bool occupied);
			if (!occupied && !BodyCells.TryCell((int)x, (int)y, out _, out _)) continue;
			_worm.Set("mRandomTarget", new Vec2(x, y));
			return;
		}
	}

	private bool UsesLandWormHunt => IsLandWorm && !Charmed && !Helpless && _wormAi is { Enabled: true };

	private bool CanFollowWormPrey(NoitaEntity entity) => entity is { Alive: true, Dying: false, DeathSent: false } &&
		(entity is not NpcProxy npc || npc.Npc.active && npc.Npc.life > 0) &&
		(entity is not PlayerProxy player || player.Player.active && !player.Player.dead && !player.Player.ghost &&
			(NPC.boss || !player.Player.GetModPlayer<Perks.LitePerkTactics>().Hidden));

	private Vector2 SelectLandWormAim(TWorld world)
	{
		ref var hunt = ref _landWormHunt;
		long frame = world.Frame;
		if (!CanFollowWormPrey(hunt.Prey)) hunt.Prey = null;
		if (hunt.Prey == null && frame >= hunt.NextSearch) {
			hunt.NextSearch = frame + _wormAi.I("new_hunt_target_check_every", 120);
			if (frame >= hunt.SuppressUntil) {
				var candidate = FindLandWormPrey(world);
				var genome = candidate?.First("GenomeDataComponent");
				var ownGenome = Proxy.First("GenomeDataComponent");
				if (candidate != null && (genome == null || ownGenome == null || genome.S("herd_id") != ownGenome.S("herd_id")))
					hunt.Prey = candidate;
				if (candidate != null) hunt.Acquired = frame;
			}
			if (hunt.Prey == null) ChooseLandWormWander(world);
		}

		hunt.AimingAtPrey = hunt.Prey != null;
		if (!hunt.AimingAtPrey) return hunt.Wander;
		// a hunting worm can jump by setting its current speed before worm pass advances it.
		if (world.RollEngine15() % 21 == 1) {
			var direction = _worm.V("mTargetVec");
			float length = MathF.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
			if (length > 0 && -direction.Y / length > .85f)
				_worm.Set("mSpeed", _wormAi.F("speed_hunt", _wormAi.F("speed", 1)));
		}
		return NoitaScale.ToWorld(hunt.Prey.X, hunt.Prey.Y);
	}

	private NoitaEntity FindLandWormPrey(TWorld world)
	{
		float x = Proxy.X, y = Proxy.Y, radius = _wormAi.F("hunt_box_radius", 256), nearest = float.MaxValue;
		NoitaEntity prey = null;
		// The native pass scans the mortal tag vector in order. The caller compares herds only after this selection.
		foreach (var candidate in world.WithTag("mortal")) {
			if (candidate == Proxy || !CanFollowWormPrey(candidate) || candidate.X < x - radius || candidate.X >= x + radius ||
				candidate.Y < y - radius || candidate.Y >= y + radius) continue;
			float dx = candidate.X - x, dy = candidate.Y - y, distance = dx * dx + dy * dy;
			if (distance >= nearest) continue;
			nearest = distance;
			prey = candidate;
		}
		return prey;
	}

	private void ChooseLandWormWander(TWorld world)
	{
		float radius = _wormAi.F("random_target_box_radius", 128);
		if (MatterSystem.World is not { } cells) return;
		for (int i = 0; i < 20; i++) {
			// The native pass samples Y before X. Empty foreground leaves the previous goal in place.
			float y = world.RollEngineUnit() * (radius * 2f) - radius + Proxy.Y;
			float x = world.RollEngineUnit() * (radius * 2f) - radius + Proxy.X;
			cells.MaterialAt((int)x, (int)y, out bool occupied);
			if (!occupied && !BodyCells.TryCell((int)x, (int)y, out _, out _)) continue;
			_landWormHunt.Wander = NoitaScale.ToWorld(x, y);
			return;
		}
	}

	private void FinishLandWormHunt(TWorld world)
	{
		ref var hunt = ref _landWormHunt;
		int x = (int)Proxy.X, y = (int)Proxy.Y;
		long frame = world.Frame;
		if (hunt.Prey != null && frame - hunt.Acquired > _wormAi.I("give_up_time_frames", 250)) {
			int extent = Math.Max(hunt.MaxX - hunt.MinX, hunt.MaxY - hunt.MinY);
			if (extent < _wormAi.F("give_up_area_radius", 60)) {
				hunt.Prey = null;
				ChooseLandWormWander(world);
				hunt.Acquired = frame;
				hunt.SuppressUntil = frame + _wormAi.I("new_hunt_target_check_every", 120) * 4L;
			}
			hunt.MinX = hunt.MaxX = x;
			hunt.MinY = hunt.MaxY = y;
		}
		hunt.MinX = Math.Min(hunt.MinX, x);
		hunt.MaxX = Math.Max(hunt.MaxX, x);
		hunt.MinY = Math.Min(hunt.MinY, y);
		hunt.MaxY = Math.Max(hunt.MaxY, y);
	}

	private bool Burrow(Vector2 goal, float? attracted, TWorld world)
	{
		if (IsLandWorm) return AdvanceLandWorm(goal, attracted, world);
		bool hunting = _target != null && attracted == null;
		if (_trail.Count == 0 && goal != NPC.Center)
			_heading = (goal - NPC.Center).ToRotation(); // set off towards the goal
		bool inGround = Collision.SolidCollision(NPC.position, NPC.width, NPC.height) || (NPC.wet && (_worm?.B("is_water_worm") ?? false));
		// Noita: a worm leaping out of the ground or diving back in shakes the camera by jump_cam_shake
		if (_wormInGround is { } was && was != inGround)
			Cosmetics.Shake(NPC.Center, _worm?.F("jump_cam_shake", 4) ?? 4);
		_wormInGround = inGround;
		float speed = attracted ?? (hunting ? Math.Max(_flySpeed, (_wormAi?.F("speed_hunt", 0) ?? 0) * NoitaScale.Px) : _flySpeed);
		if (inGround) {
			float adjust = hunting ? _wormAi?.F("direction_adjust_speed_hunt", 0.04f) ?? 0.04f : _wormAi?.F("direction_adjust_speed", 0.01f) ?? 0.01f;
			float turn = Math.Max(0.02f, adjust * 1.5f);
			Vector2 d = goal - NPC.Center;
			if (d != Vector2.Zero)
				_heading += MathHelper.Clamp(MathHelper.WrapAngle(d.ToRotation() - _heading), -turn, turn);
			Vector2 want = _heading.ToRotationVector2() * speed;
			NPC.velocity = Vector2.Lerp(NPC.velocity, want, Math.Clamp(_worm?.F("acceleration", .25f) ?? .25f, 0, 1));
		}
		else {
			// airborne: falls, steering a little towards its prey (leaps out at it, dives back in)
			// Noita: mGravVelocity (px per frame) += gravity × dt each frame in the air
			NPC.velocity.Y += (_worm?.F("gravity", 3) ?? 3) * NoitaScale.Dt * NoitaScale.Px;
			if (hunting) {
				Vector2 d = goal - NPC.Center;
				NPC.velocity += (d == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(d)) * 0.08f;
			}
			if (NPC.velocity.LengthSquared() > 1e-3f)
				_heading = NPC.velocity.ToRotation();
		}
		NPC.rotation = _heading;
		RememberWormStep();
		return false;
	}

	private void RememberWormStep()
	{
		_trail.Insert(0, NPC.Center);
		if (_trail.Count > 240)
			_trail.RemoveAt(_trail.Count - 1);
	}

	private bool IsLandWorm => _worm is { TypeName: "WormComponent", Enabled: true } && !_worm.B("is_water_worm");

	private bool AdvanceLandWorm(Vector2 goal, float? attracted, TWorld world)
	{
		bool hunting = (UsesLandWormHunt ? _landWormHunt.AimingAtPrey : _target != null) && attracted == null;
		var at = new Vec2(Proxy.X, Proxy.Y);
		var target = new Vec2(goal.X / NoitaScale.Px, goal.Y / NoitaScale.Px);
		float speed = attracted.HasValue ? attracted.Value / NoitaScale.Px : _wormAi?.F("speed", _worm.F("speed", 1)) ?? _worm.F("speed", 1);
		float turn = _wormAi?.F(hunting ? "direction_adjust_speed_hunt" : "direction_adjust_speed", 1) ?? 1;
		int checkOffset = _worm.I("ground_check_offset");
		bool inGround = GroundUnderWorm(at, checkOffset);
		var motion = new WormMotion(_worm.V("mTargetVec"), _worm.F("mGravVelocity"), _worm.F("mSpeed"));
		motion = motion.Advance(at, target, speed, turn, _worm.F("acceleration", 3),
			_worm.F("gravity", 3), _worm.F("ground_decceleration", 3), inGround, out Vec2 proposed);

		// The authoritative Terraria map already has a tile value at every in-bounds point.
		// Sparse material chunks add contents to that map; their absence represents an empty cell layer.
		bool inside = WorldGen.InWorld((int)proposed.X >> WorldScale.TileBits, (int)proposed.Y >> WorldScale.TileBits, 0);
		Vec2 next = inside ? proposed : at;
		if (!inside) motion = motion.Reject();
		NPC.velocity = NoitaScale.ToWorld(next.X - at.X, next.Y - at.Y);
		_worm.Set("mTargetPosition", target);
		_worm.Set("mTargetSpeed", speed);
		_worm.Set("mDirectionAdjustSpeed", turn);
		_worm.Set("mTargetVec", motion.Direction);
		_worm.Set("mGravVelocity", motion.Vertical);
		_worm.Set("mSpeed", motion.Speed);
		if (inGround != _worm.B("mOnGroundPrev"))
			Cosmetics.Shake(NoitaScale.ToWorld(proposed.X, proposed.Y), _worm.F("jump_cam_shake", 4));
		_worm.Set("mOnGroundPrev", inGround);
		_heading = NPC.rotation = WormMotion.Facing(proposed.X - at.X, proposed.Y - at.Y);
		bool handlesBite = world != null && !NPC.boss && !Charmed && !Helpless;
		if (handlesBite) BiteLandWorm(world, at, next);
		PublishLandWormSprites(next, checkOffset);
		_landWormMoved = true;
		return handlesBite;
	}

	private void BiteLandWorm(TWorld world, Vec2 at, Vec2 next)
	{
		if (world.Frame < _landWormNextBite) return;
		// The native pass queries mortal origins from the new head, then starts a delay after any eligible contact.
		float radius = _worm.F("target_kill_radius", 7);
		var victims = DragonBite.Targets(Proxy, radius, world.WithTag("mortal"), BiteHerd, next).ToArray();
		if (victims.Length == 0) return;

		var delta = new Vector2(next.X - at.X, next.Y - at.Y);
		Vector2 impulse = delta == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(delta) * _worm.F("target_kill_ragdoll_force", 8);
		float amount = _worm.F("bite_damage", 1) * Balance.NoitaDamageUnit;
		foreach (var victim in victims)
			Damage.Apply(victim, amount, Proxy, impulse, false, scaled: true, damageType: "melee",
				blow: new Damage.Blow(impulse, 1, 1, new(victim.X, victim.Y)) { AuthoredContact = true });

		_landWormNextBite = world.Frame + 30;
		if (_wormAi is { Enabled: true }) _landWormHunt.Acquired = world.Frame;
		if (NativeAudioSystem.CanPublish)
			foreach (var (_, bank, path) in EntityWorld.EntitySoundLayers(Proxy, "attack_bite"))
				NativeAudioSystem.TryPlay(bank, path, next.X, next.Y, fallback: null);
	}

	private void PublishLandWormSprites(Vec2 head, int checkOffset)
	{
		Vec2 ahead = head;
		bool isHead = true;
		float distance = _worm.F("part_distance", 10), gravity = _worm.F("tail_gravity", 30);
		foreach (var component in Proxy.Components) {
			if (component is not SpriteBehaviour sprite || sprite.Tags.Contains("ui")) continue;
			float angle;
			if (isHead) {
				angle = _heading;
				isHead = false;
			}
			else {
				Vector2 old = (sprite.DrawAt ?? Vector2.Zero) / NoitaScale.Px;
				var previous = new Vec2(old.X, old.Y);
				ahead = WormMotion.Follow(previous, ahead, distance, gravity, GroundUnderWorm(previous, checkOffset), out angle);
			}
			sprite.DrawAt = NoitaScale.ToWorld(ahead.X, ahead.Y);
			sprite.DrawRotation = angle;
			// The native pass uses a negative X scale for the segments' sprite transform.
			sprite.DrawScale = new Vector2(-1f, 1f);
		}
	}

	private static bool GroundUnderWorm(Vec2 at, int offset)
	{
		int x = (int)at.X, y = (int)at.Y + offset;
		return WormPlatform(x - 10, y) || WormPlatform(x, y) || WormPlatform(x + 10, y);
	}

	private static bool WormPlatform(int x, int y)
	{
		int tileX = x >> WorldScale.TileBits, tileY = y >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tileX, tileY)) return false;
		if (BodyCells.TryCell(x, y, out _, out ushort material) && MatterSystem.Rules is { } rules)
			return BodyPlatform.CarriesCharacters(rules.Defs[material]);
		if (MatterSystem.World?.BlocksProjectile(x, y, endpointOnly: true) == true) return true;
		int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
		return (TileSolids.SolidMask(tileX, tileY, out _) & (1UL << bit)) != 0;
	}

	/// <summary>Head at the NPC, then each further sprite (body..., tail) part_distance further back along the path.</summary>
	private void PlaceWormSegments()
	{
		float gap = (_worm?.F("part_distance", 10) ?? 10) * NoitaScale.Px;
		bool dragon = UsesDragonSegments;
		int seg = 0;
		float walked = 0;
		int k = 0;
		foreach (NoitaComponent c in Proxy.Components) {
			if (c is not SpriteBehaviour s || s.Tags.Contains("ui"))
				continue;
			if (dragon) s.DrawScale = Vector2.One;
			if (seg == 0) {
				s.DrawAt = null;
				s.DrawRotation = _heading;
				seg++;
				continue;
			}
			float want = seg * gap;
			while (k + 1 < _trail.Count && walked + Vector2.Distance(_trail[k], _trail[k + 1]) < want) {
				walked += Vector2.Distance(_trail[k], _trail[k + 1]);
				k++;
			}
			Vector2 at = _trail.Count == 0 ? NPC.Center : _trail[Math.Min(k, _trail.Count - 1)];
			Vector2 ahead = k > 0 ? _trail[k - 1] : NPC.Center;
			s.DrawAt = at;
			s.DrawRotation = ahead == at ? _heading : (ahead - at).ToRotation();
			seg++;
		}
		if (dragon && seg > 0) _dragonSegmentTick = Main.GameUpdateCount;
	}

	internal void UpdateWormHitboxes()
	{
		if (Proxy is not { Alive: true, Dying: false, World: { } world }) return;
		if (UsesDragonSegments) {
			UpdateDragonHitboxes(world);
			return;
		}
		if (!IsLandWorm || !_landWormMoved) return;

		// The native pass registers the default boxes on the first worm pass update; the native pass writes segment bounds later.
		if (Proxy.First("HitboxComponent", includeDisabled: true) == null) {
			int count = Proxy.Components.Count;
			for (int i = 0; i < count; i++) {
				if (Proxy.Components[i] is not SpriteBehaviour sprite || sprite.Tags.Contains("no_hitbox")) continue;
				world.AddComponent(Proxy, new NoitaComponent("HitboxComponent") { Fields = {
					["aabb_min_x"] = -5f, ["aabb_max_x"] = 5f, ["aabb_min_y"] = -5f, ["aabb_max_y"] = 5f,
				} });
			}
			return;
		}

		float radius = _worm.F("hitbox_radius", 4);
		var root = new Vector2(Proxy.X, Proxy.Y);
		int boxIndex = 0;
		foreach (var component in Proxy.Components) {
			if (component is not SpriteBehaviour sprite) continue;
			while (boxIndex < Proxy.Components.Count && Proxy.Components[boxIndex].TypeName != "HitboxComponent")
				boxIndex++;
			if (boxIndex == Proxy.Components.Count || sprite.Def == null) break;
			var box = Proxy.Components[boxIndex++];
			Vector2 offset = sprite.DrawAt is Vector2 at ? at / NoitaScale.Px - root : Vector2.Zero;
			float angle = sprite.DrawRotation ?? Proxy.Rotation;
			float halfPivot = sprite.F("offset_x") * 0.5f;
			float x = (float)Math.Cos(angle) * halfPivot + offset.X;
			float y = (float)Math.Sin(angle) * halfPivot + offset.Y;
			box.Set("aabb_min_x", x - radius);
			box.Set("aabb_max_x", x + radius);
			box.Set("aabb_min_y", y - radius);
			box.Set("aabb_max_y", y + radius);
		}
	}

	private static bool DragonHitboxSprite(SpriteBehaviour sprite) =>
		sprite.Enabled && !sprite.Tags.Contains("ui") && !sprite.Tags.Contains("no_hitbox");

	private void UpdateDragonHitboxes(EntityWorld world)
	{
		bool published = _worm.Enabled && _dragonSegmentTick == Main.GameUpdateCount;
		if (_dragonHitboxes == null) {
			if (!published) return;
			var sprites = Proxy.Components.OfType<SpriteBehaviour>().Where(DragonHitboxSprite).ToArray();
			if (sprites.Length == 0) return;
			_dragonHitboxes = new (SpriteBehaviour, NoitaComponent)[sprites.Length];
			// BossDragon registers the default boxes together on its first update.
			for (int i = 0; i < sprites.Length; i++) {
				var box = new NoitaComponent("HitboxComponent") { Fields = {
					["aabb_min_x"] = -5f, ["aabb_max_x"] = 5f, ["aabb_min_y"] = -5f, ["aabb_max_y"] = 5f,
				} };
				world.AddComponent(Proxy, box);
				_dragonHitboxes[i] = (sprites[i], box);
			}
			return;
		}

		float radius = _worm.F("hitbox_radius", 9f);
		var root = new Vector2(Proxy.X, Proxy.Y);
		foreach (var (sprite, box) in _dragonHitboxes) {
			box.Enabled = published && DragonHitboxSprite(sprite);
			if (!box.Enabled) continue;
			Vector2 offset = sprite.DrawAt is Vector2 at ? at / NoitaScale.Px - root : Vector2.Zero;
			var (min, max) = DragonHeadMotion.SegmentBounds(new(offset.X, offset.Y), radius);
			box.Set("aabb_min_x", min.X);
			box.Set("aabb_max_x", max.X);
			box.Set("aabb_min_y", min.Y);
			box.Set("aabb_max_y", max.Y);
		}
	}

	/// <summary>The native child may inherit a particular sprite's pose, e.g. the dragon's tail at index 10.</summary>
	internal bool TryWormSpriteTransform(int index, out Vector2 position, out float rotation)
	{
		position = default; rotation = 0;
		if (Movement != Kind.Worm || Proxy == null || index < 0) return false;
		if (_dragonPoseThisUpdate && index == DragonTailSprite && _previousDragonTail is { } previous) {
			(position, rotation) = previous;
			return true;
		}
		if (!_dragonPoseThisUpdate && !IsLandWorm) PlaceWormSegments();
		var sprite = Proxy.Components.OfType<SpriteBehaviour>().ElementAtOrDefault(index);
		if (sprite == null) return false;
		position = (sprite.DrawAt ?? NoitaScale.ToWorld(Proxy)) / NoitaScale.Px;
		rotation = sprite.DrawRotation ?? Proxy.Rotation;
		return true;
	}

	private void AttackDragon(TWorld world, Vec2? acceptedHead = null)
	{
		if (world == null || Proxy == null) return;
		float radius = _worm.F("target_kill_radius", 1), amount = _worm.F("bite_damage", 2) * Balance.NoitaDamageUnit;
		if (amount <= 0) return;
		Vector2 impulse = NPC.velocity == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(NPC.velocity) * _worm.F("target_kill_ragdoll_force", 1);
		// Boss dragon pass queries the accepted head before Terraria commits the position.
		foreach (var target in DragonBite.Targets(Proxy, radius, world.WithTag("mortal"), BiteHerd, acceptedHead).ToArray())
			Damage.Apply(target, amount, Proxy, impulse, false, scaled: true, damageType: "melee",
				blow: new Damage.Blow(impulse, 1, 1, new(target.X, target.Y)) {
					AuthoredContact = acceptedHead.HasValue, MeleeBite = acceptedHead.HasValue && IsInstalledDragon });
	}

	private static string BiteHerd(NoitaEntity entity) => CreatureAllegiance.Herd(entity,
		entity is NpcProxy npc && npc.Npc.HasBuff(BuffID.Lovestruck));

	private void Swim(Vector2 goal, int dir)
	{
		if (NPC.wet) {
			NPC.noGravity = true;
			Vector2 d = goal - NPC.Center;
			Vector2 want = d.LengthSquared() > 64 ? Vector2.Normalize(d) * _walkSpeed * 1.5f : Vector2.Zero;
			NPC.velocity = Vector2.Lerp(NPC.velocity, want, 0.08f);
		}
		else {
			NPC.noGravity = false; // out of water: flop
			if (OnGround && Main.rand.NextBool(40))
				NPC.velocity = new Vector2(Main.rand.NextFloat(-1.5f, 1.5f), -Main.rand.NextFloat(2f, 4f));
		}
	}

	/// <summary>A melee blow or bite (Noita damage × 25) as a player takes it: the character's durability, NG+ melee, the mode's strength.</summary>
	/// <summary>A melee blow to a player in Terraria life: the character's durability, the game mode, the player's melee multiplier.</summary>
	public int BlowTo(float damage, Player p)
	{
		double blow = (double)Progression.ToPlayer(damage, 1, "melee") * Strength.Damage * (TWorld.Instance?.PlayerEntity(p).Multiplier("melee") ?? 1);
		return blow <= 0 ? 0 : (int)Math.Clamp(blow, 1, int.MaxValue);
	}

	/// <summary>A melee blow to the player, as Noita's damage (its effects counted in <see cref="BlowTo"/>); none when they zero it.</summary>
	private void Strike(Player p, float damage, int dir)
	{
		int blow = BlowTo(damage * Damage.BannerDefense(p, Proxy), p);
		if (blow > 0)
			Damage.AsNoita(() => Multiplayer.NetworkDamage.Apply(p, Terraria.DataStructures.PlayerDeathReason.ByNPC(NPC.whoAmI), blow, dir, false, 4.5f), Proxy);
	}

	private void Attack()
	{
		var w = TWorld.Instance;
		Vector2 d = _target.Center - NPC.Center;
		if (Movement == Kind.Worm) {
			// WormComponent.bite_damage when the head reaches the target
			if ((int)Main.GameUpdateCount >= _nextMelee && _target.Hitbox.Intersects(NPC.Hitbox)) {
				float bite = (_worm?.F("bite_damage", 1) ?? 1) * Balance.NoitaDamageUnit;
				int dir = Math.Sign(d.X) == 0 ? 1 : Math.Sign(d.X);
				if (_target is Player p)
					Strike(p, bite, dir);
				else if (_target is NPC n)
					Damage.HitNpc(n, bite, null, new Vector2(dir, 0), false, false, 4, damageType: "melee", source: Proxy);
				_nextMelee = (int)Main.GameUpdateCount + Difficulty.AttackFrames(Proxy, 30);
			}
			return;
		}
		if (_ai == null)
			return;
		if (_ai.B("attack_melee_enabled") && (int)Main.GameUpdateCount >= _nextMelee) {
			float reach = _ai.F("attack_melee_max_distance", 10) * NoitaScale.Px + 6;
			Rectangle box = _target.Hitbox;
			box.Inflate((int)reach, (int)reach);
			if (box.Intersects(NPC.Hitbox)) {
				NoitaEffectsNPC.RevealSprite(Proxy);
				float dmg = Main.rand.NextFloat(_ai.F("attack_melee_damage_min", 0.4f), Math.Max(_ai.F("attack_melee_damage_min", 0.4f), _ai.F("attack_melee_damage_max", 0.6f)))
					* Balance.NoitaDamageUnit;
				int hitDir = Math.Sign(d.X) == 0 ? NPC.direction : Math.Sign(d.X);
				if (_target is Player p)
					Strike(p, dmg, hitDir);
				else if (_target is NPC n) {
					Player owner = Damage.OwnerOf(Proxy) ??
						(Charmed ? Main.player[Player.FindClosest(NPC.position, NPC.width, NPC.height)] : null);
					Damage.HitNpc(n, dmg, owner, new Vector2(hitDir, 0), false, false, 3, damageType: "melee", source: Proxy);
				}
				_nextMelee = (int)Main.GameUpdateCount + Difficulty.AttackFrames(Proxy, Math.Max(10, _ai.I("attack_melee_frames_between", 20)));
				_attackAnim = 15;
				_rangedAnim = false;
			}
		}
		string shot = _ai.S("attack_ranged_entity_file");
		if (_ai.B("attack_ranged_enabled") && shot.Length > 0 && w != null && (int)Main.GameUpdateCount >= _nextRanged) {
			float dist = d.Length() / NoitaScale.Px;
			if (dist >= _ai.F("attack_ranged_min_distance", 10) && dist <= Math.Max(80, _ai.F("attack_ranged_max_distance", 160))
				&& Collision.CanHitLine(NPC.Center, 1, 1, _target.Center, 1, 1)) {
				float ox = Proxy.X + _ai.F("attack_ranged_offset_x") * NPC.direction, oy = Proxy.Y + _ai.F("attack_ranged_offset_y");
				Vector2 aim = _target.Center / NoitaScale.Px;
				if (_ai.B("attack_ranged_predict"))
					aim += _target.velocity * NoitaScale.TicksPerSecondF / NoitaScale.Px * Math.Min(1f, dist / 150f) * 0.5f;
				int count = Main.rand.Next(Math.Max(1, _ai.I("attack_ranged_entity_count_min", 1)), Math.Max(1, _ai.I("attack_ranged_entity_count_max", 1)) + 1);
				for (int i = 0; i < count; i++) {
					NoitaEntity p = w.Spawn(shot, ox, oy);
					if (p == null)
						break;
					w.ShootProjectile(Proxy, ox, oy, aim.X, aim.Y, p);
				}
				_nextRanged = (int)Main.GameUpdateCount + Difficulty.AttackFrames(Proxy, Math.Max(15, _ai.I("attack_ranged_frames_between", 60)));
				_attackAnim = 20;
				_rangedAnim = true;
			}
		}
	}

	private static readonly Dictionary<string, string[]> AnimFallbacks = new() {
		["attack_ranged"] = new[] { "attack_ranged", "attack", "stand" },
		["attack"] = new[] { "attack", "stand" },
		["fly"] = new[] { "fly", "walk", "stand" },
		["jump_up"] = new[] { "jump_up", "jump", "stand" },
		["jump_fall"] = new[] { "jump_fall", "fall", "jump", "stand" },
		["walk"] = new[] { "walk", "stand" },
		["stand"] = new[] { "stand" },
	};

	internal void SetHeldItemFacing(int facing)
	{
		if (_staticFacing == 0 && PuppetOf < 0 && Movement != Kind.Worm)
			NPC.spriteDirection = facing;
	}

	private void Animate()
	{
		if (Proxy == null)
			return;
		if (Movement == Kind.Worm) {
			Proxy.ScaleX = 1;
			if (!IsLandWorm || PuppetOf >= 0) {
				Proxy.Rotation = NPC.rotation;
				if (!_dragonPoseThisUpdate) PlaceWormSegments();
			}
			return;
		}
		Proxy.ScaleX = _staticFacing != 0 ? _staticFacing : NPC.spriteDirection == 0 ? 1 : NPC.spriteDirection;
		if (_nativeAI != null && _ai?.I("ai_state") is 3 or 4 or 5 or 9 or 10 or 13 or 14 or 15 or 16) return;
		string want = _attackAnim > 0 ? (_rangedAnim ? "attack_ranged" : "attack")
			: Movement == Kind.Flier ? "fly"
			: !OnGround && Movement == Kind.Walker ? (NPC.velocity.Y < 0 ? "jump_up" : "jump_fall")
			: Math.Abs(NPC.velocity.X) > 0.15f ? "walk" : "stand";
		_attackAnim = Math.Max(0, _attackAnim - 1);
		foreach (NoitaComponent c in Proxy.Components) {
			if (c is not SpriteBehaviour s || s.Def == null)
				continue;
			foreach (string name in AnimFallbacks[want]) {
				if (s.Def.Get(name) == null)
					continue;
				if (s.S("rect_animation") != name)
					s.Set("rect_animation", name);
				break;
			}
		}
	}

	/// <summary>A Terraria projectile's blow, kept for the hit effect that follows (melee blows are taken from the hit).</summary>
	private Damage.Blow? _weapon;

	public override void ModifyHitByProjectile(Projectile projectile, ref NPC.HitModifiers modifiers)
	{
		string channel = TerrariaProjectileFilter.ClassifyDamageChannel(projectile);
		SpriteDamageFlash.BeginHostWeapon(Proxy, projectile);
		_responsible = projectile.owner >= 0 && projectile.owner < Main.maxPlayers ? TWorld.Instance?.PlayerEntity(Main.player[projectile.owner]) : null;
		_damageType = channel;
		_weapon = Blood.Weapon(projectile);
		if (!Charmed && !NPC.friendly && HostWeaponDefense > 0) {
			modifiers.Defense.Base += HostWeaponDefense;
			if (NoitaWorldConfig.SpellDefenseRule == SpellDefenseMode.BalancedTerraria)
				Damage.ArmSmoothHostDefense(ref modifiers);
		}
		modifiers.FinalDamage *= Damage.Multiplier(Proxy, channel);
	}

	public override void ModifyHitByItem(Player player, Item item, ref NPC.HitModifiers modifiers)
	{
		SpriteDamageFlash.BeginHostWeapon(Proxy, item);
		_responsible = TWorld.Instance?.PlayerEntity(player);
		_damageType = "melee";
		_weapon = null;
		if (!Charmed && !NPC.friendly && HostWeaponDefense > 0) {
			modifiers.Defense.Base += HostWeaponDefense;
			if (NoitaWorldConfig.SpellDefenseRule == SpellDefenseMode.BalancedTerraria)
				Damage.ArmSmoothHostDefense(ref modifiers);
		}
		modifiers.FinalDamage *= Damage.Multiplier(Proxy, "melee");
	}

	public override bool? CanBeHitByItem(Player player, Item item) =>
		(Core.Multiplayer.Authority.IsOwner && Proxy == null) || Damage.Multiplier(Proxy, "melee") <= 0 ? false : null;
	public override bool? CanBeHitByProjectile(Projectile projectile)
	{
		string channel = TerrariaProjectileFilter.ClassifyDamageChannel(projectile);
		return (Core.Multiplayer.Authority.IsOwner && Proxy == null) || Damage.Multiplier(Proxy, channel) <= 0 ? false : null;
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
		var responsible = _responsible; var weapon = _weapon; string damageType = EdibleRagdolls.DamageTypeFor(Proxy) ?? _damageType;
		_responsible = null; _weapon = null; _damageType = "projectile";
		if (Core.Multiplayer.Authority.IsOwner && Proxy != null) {
			bool isFatal = NPC.life <= 0;
			double? hpBefore = EnemyPerkDamageSystem.TakeCallbackHealth(Proxy);
			double? accepted = EnemyPerkDamageSystem.ReceiveImpact(Proxy);
			var impact = accepted.HasValue ? Damage.ImpactFor(Proxy) : null;
			float nativeAmount = (float)(accepted ?? (hit.Damage / Balance.NoitaDamageUnit));
			bool canPlayHurt = hit.Damage > 0 && !NPC.immortal && Proxy is { Alive: true, Dying: false, DeathSent: false };
			if (canPlayHurt && impact.HasValue) PresentDamageCue(damageType, isFatal, nativeFeedback: true);
			if (accepted.HasValue && NativeDamageNumbers.Reports(Proxy))
				NativeDamageNumbers.Record(Proxy, nativeAmount, hit.Crit);
			if (!NPC.immortal)
				EnemyPerkEffects.DamageReceived(Proxy, nativeAmount);
			if (hit.Damage > 0 && !NPC.immortal)
				NoitaEffectsNPC.RevealSprite(Proxy);
			var projectile = impact.HasValue ? impact.Value.Projectile : Necromancy.ProjectileFor(Proxy);
			if (canPlayHurt && nativeAmount > 0 && _damage is { Enabled: true })
				DamageModelCellScan.RecordDamageFeedback(_damage, AnimalDamageReaction.Kinds(damageType, projectile));
			Necromancy.Hit(NPC, hit); // Native damage callbacks may remove the entity before GlobalNPC.HitEffect runs.
			responsible = impact is { } delivery ? delivery.Responsible : responsible;
			_nativeAI?.Damaged(damageType, responsible, projectile);
			using (new DamageCallbackHealth.Scope(Proxy, hpBefore))
				foreach (var script in Proxy.Components.OfType<LuaScriptComponent>().ToArray())
					script.DamageReceived(nativeAmount, impact?.Message ?? "", responsible?.Id ?? 0, isFatal, projectile?.Entity);
			if (!impact.HasValue && canPlayHurt && Proxy is { Alive: true, Dying: false, DeathSent: false })
				PresentDamageCue(damageType, isFatal, nativeFeedback: false);
		}
		Blood.Spray(NPC, hit, _damage, weapon, damageType);
	}

	public override bool PreDraw(SpriteBatch spriteBatch, Vector2 screenPos, Color drawColor) => false;

	public override void OnKill()
	{
		if (TWorld.Instance is { } world) {
			bool nativeDeath = DamageAudioReady && Proxy is { Alive: true, Dying: false, DeathSent: false };
			if (PuppetOf < 0 && !Perks.LitePerkCompanions.IsSummonDamage(Proxy)) {
				var parts = EdibleRagdolls.Drop(world, Proxy, NPC);
				Perks.LitePerkMatter.OnEnemyDeath(NPC, Perks.PerkKillAttribution.Owner(NPC), parts);
			}
			world.RecordNoitaBossCombatDeath(NPC, Proxy);
			world.SendDeath(Proxy);
			if (nativeDeath && Proxy.DeathSent && _fatalAudioDamageType != "ice") {
				bool alternate = _fatalAudioDamageType is "fire" or "material" or "drowning" or "radioactive" or "poison";
				world.PlayEntitySound(Proxy, alternate ? "death_alt" : "death");
			}
		}
		// the coins it carries drop here, whole (Terraria's own money drop comes after, and finds none left)
		if (Perks.LitePerkCompanions.IsSummonDamage(Proxy)) NPC.extraValue = 0;
		else global::NoitaWorld.Content.World.WorldLoot.DropCarried(NPC, Proxy);
		Polymorph.MorphKilled(NPC);
	}

	private static bool DamageAudioReady => NativeAudioSystem.CanPublish;

	private void UpdateDamageAudioRoute()
	{
		bool native = DamageAudioReady;
		if (native == _usesNativeDamageAudio)
			return;
		_usesNativeDamageAudio = native;
		NPC.HitSound = native ? null : SoundID.NPCHit1;
		NPC.DeathSound = native ? null : SoundID.NPCDeath1;
	}

	private void PresentDamageCue(string damageType, bool fatal, bool nativeFeedback)
	{
		damageType = EdibleRagdolls.DamageTypeFor(Proxy) ?? damageType;
		if (fatal) _fatalAudioDamageType = damageType;
		// Ordinary explosions supply the native 0/1 small-blast field, both below its audio leaf threshold.
		string cue = damageType switch {
			"projectile" or "slice" or "explosion" => "damage/projectile",
			"melee" or "kick" => "damage/melee",
			"physics_hit" => "damage/physics_hit",
			_ => null,
		};
		if (cue == null) return;
		if (nativeFeedback && Proxy.World is TWorld world) {
			// The native pass visits enabled AudioComponents in order. Standard hit events have unity parameter ranges.
			if (NoitaRuntime.AudioEvents is not { } events) return;
			foreach (var audio in Proxy.ComponentsOf("AudioComponent")) {
				if (audio.S("event_root") is not { Length: > 0 } root) continue;
				string path = root + "/" + cue;
				string eventPath = path.StartsWith("event:/", StringComparison.Ordinal) ? path : "event:/" + path;
				if (!events.TryResolve(eventPath, out string bank)) continue;
				world.RollEngine15();
				world.RollEngine15();
				NativeAudioSystem.TryPlayComponent(audio, bank ?? audio.S("file"), eventPath, authoritativeOnly: true);
			}
		}
		else if (DamageAudioReady) Proxy.World.PlayEntitySound(Proxy, cue);
	}

	/// <summary>Terraria's despawning: not for the charmed, nor for the world's own creatures (the stash keeps those, NoitaPersistence).</summary>
	public override bool CheckActive() => PuppetOf < 0 && !Charmed && !NPC.boss &&
		Proxy?.SpawnOrigin != NpcSpawnOrigin.BossEncounter && !global::NoitaWorld.Content.World.NoitaPersistence.IsWorldBorn(Proxy);

	// Native SyncNPC already carries ai[3]. Only the encounter's own ghost gets the sky boss head.
	internal bool IsSkyApparition => NPC.ai[3] == 1 && File == TWorld.SkyApparitionFile;

	private NoitaEntity _skyHealthSource;

	internal void MarkSkyApparition(NoitaEntity source)
	{
		_skyHealthSource = source;
		NPC.ai[3] = 1;
		NPC.boss = true;
		NPC.netUpdate = true;
	}

	public override void BossHeadSlot(ref int index)
	{
		if (IsSkyApparition && LiteEnemyRegistry.ForFile(TWorld.SkyBossFile) is { } boss)
			index = NPCID.Sets.BossHeadTextures[boss.NpcType];
	}

	public override void SendExtraAI(BinaryWriter writer)
	{
		writer.Write(File);
		writer.Write(Charmed);
		writer.Write((short)PuppetOf);
		if (PuppetOf >= 0) {
			writer.Write(PuppetFramesLeft);
			writer.Write((byte)PuppetStain);
		}
		// what Init worked out on the server, which a client never runs: Terraria's NPC sync carries life, not its maximum
		// (a player's shape takes both, PlayerShape)
		writer.Write(NPC.lifeMax);
		writer.Write((byte)Movement);
		writer.Write(NPC.extraValue);
		writer.Write((short)HostWeaponDefense);
	}

	public override void ReceiveExtraAI(BinaryReader reader)
	{
		string previousFile = File;
		int previousLifeMax = NPC.lifeMax;
		File = reader.ReadString();
		Charmed = reader.ReadBoolean();
		PuppetOf = reader.ReadInt16();
		if (PuppetOf >= 0) {
			int frames = reader.ReadInt32();
			_puppetRevertAt = frames < 0 ? uint.MaxValue : Main.GameUpdateCount + (uint)frames;
			PuppetStain = PolymorphStain.ReadKind(reader);
		}
		else PuppetStain = default;
		NPC.lifeMax = Math.Max(1, reader.ReadInt32());
		if (NPC.lifeMax != previousLifeMax && (NPC.life == previousLifeMax || NPC.life > NPC.lifeMax))
			NPC.life = NPC.lifeMax;
		Movement = (Kind)reader.ReadByte();
		NPC.extraValue = Math.Max(0, reader.ReadInt32());
		HostWeaponDefense = Math.Max((short)0, reader.ReadInt16());
		if (Movement is Kind.Walker or Kind.Flier) {
			if (File != previousFile && NoitaRuntime.Factory?.Xml.Load(File) is { } definition)
				ApplyFileHitbox(definition);
			// On the server CharacterPlatforming supplies gravity in PrepareHostCharacterMotion.
			NPC.noGravity = true;
			NPC.noTileCollide = PuppetOf >= 0;
		}
		if (PuppetOf < 0 && Movement == Kind.Fish && AdvancedFishBehaviour.IsInstalled(File) &&
			NoitaRuntime.Factory?.Xml.Load(File) is { } fish && fish.Components.Any(c => c.Type == "AdvancedFishAIComponent" &&
				NoitaComponent.ToBool(c.Attr("_enabled"), true))) {
			if (File != previousFile) ApplyFileHitbox(fish);
			AdvancedFishBehaviour.ConfigureHost(NPC);
			NPC.noTileCollide = false;
		}
		if (LiteEnemyRegistry.ForFile(File)?.Entry.Critter == true) {
			NPC.friendly = true;
			NPC.chaseable = false;
		}
		if (IsSkyApparition || LiteEnemyRegistry.ForFile(File)?.Entry.Boss == true) NPC.boss = true;
	}
}
