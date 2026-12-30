using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// The Noita world inside a Terraria world session: owns live Noita entities, keeps player/NPC proxies in sync,
/// ticks components once per game update and implements the host hooks (EntityLoad, damage, flags).
/// </summary>
public sealed partial class TWorld : SpellWorld, ILuaPostFxHost
{
	public static TWorld Instance { get; private set; }
	internal ElectricBoxTerminals ElectricTerminals { get; }
	internal sealed record LuaTexture(string File, PngImage Pixels, int Filter, int Wrap, long Revision);
	private sealed class LuaTextureBinding
	{
		internal string File;
		internal int Filter, Wrap;
		internal bool Update, Dirty;
		internal LuaTexture Applied;
		internal LuaPostFxImages.Image Source;
		internal long SourceRevision;
		internal (long Ticks, long Length) LooseStamp;
	}
	private LuaPostFxImages _luaImages;
	private readonly Dictionary<LuaPostFxValue, Vector4> _luaPostFxValues = new();
	private readonly Dictionary<LuaPostFxSampler, LuaTextureBinding> _luaPostFxTextures = new();
	internal Vector4? LuaColorGrade => LuaPostFx(LuaPostFxValue.Grade);
	internal Vector4? LuaPostFx(LuaPostFxValue key) => _luaPostFxValues.TryGetValue(key, out Vector4 value) ? value : null;
	internal LuaTexture LuaPostFx(LuaPostFxSampler key)
	{
		if (!_luaPostFxTextures.TryGetValue(key, out var binding)) return null;
		if (binding.Dirty || binding.Update) RefreshLuaTexture(binding);
		return binding.Applied;
	}

	private bool OwnsLuaPostFx => ReferenceEquals(this, Instance) && !Main.dedServ && Main.netMode == NetmodeID.SinglePlayer && Authority.Role() == PeerRole.SinglePlayer;
	LuaPostFxImages ILuaPostFxHost.LuaImages => OwnsLuaPostFx ? _luaImages : null;

	void ILuaPostFxHost.SetLuaPostFxValue(LuaPostFxValue key, System.Numerics.Vector4? value)
	{
		if (!OwnsLuaPostFx) return;
		if (value is { } v) _luaPostFxValues[key] = new Vector4(v.X, v.Y, v.Z, v.W);
		else _luaPostFxValues.Remove(key);
	}

	void ILuaPostFxHost.SetLuaPostFxTexture(LuaPostFxSampler key, string file, int filter, int wrap, bool update)
	{
		if (!OwnsLuaPostFx) return;
		if (!LuaPostFxImages.VirtualPath(file, ".png")) {
			LuaHost.ReportMissingApi("GameSetPostFxTextureParameter (virtual PNG path)");
			return;
		}
		if (!_luaPostFxTextures.TryGetValue(key, out var binding))
			_luaPostFxTextures.Add(key, binding = new LuaTextureBinding());
		binding.File = file;
		binding.Filter = filter;
		binding.Wrap = wrap;
		binding.Update = update;
		binding.Dirty = update || binding.Applied == null;
		if (binding.Applied is { } applied) {
			// Filtering is selected at every bind. A frozen texture keeps its last wrap mode.
			int appliedWrap = update ? wrap : applied.Wrap;
			if (applied.Filter != filter || applied.Wrap != appliedWrap)
				binding.Applied = applied with { Filter = filter, Wrap = appliedWrap };
		}
	}

	private void RefreshLuaTexture(LuaTextureBinding binding)
	{
		bool dirty = binding.Dirty;
		binding.Dirty = false;
		LuaTexture previous = binding.Applied;
		long revision = (previous?.Revision ?? 0) + 1;
		if (_luaImages?.Find(binding.File) is { } source) {
			if (ReferenceEquals(binding.Source, source) && binding.SourceRevision == source.Revision) return;
			PngImage pixels = source.Pixels;
			PngImage copy = previous?.Pixels;
			if (copy == null || copy.Width != pixels.Width || copy.Height != pixels.Height)
				copy = new PngImage(pixels.Width, pixels.Height);
			pixels.Rgba.AsSpan().CopyTo(copy.Rgba);
			binding.Applied = new LuaTexture(binding.File, copy, binding.Filter, binding.Wrap, revision);
			binding.Source = source;
			binding.SourceRevision = source.Revision;
			return;
		}

		try {
			var stamp = NoitaRuntime.Vfs.LooseStamp(binding.File);
			if (!dirty && binding.LooseStamp == stamp) return;
			binding.LooseStamp = stamp;
			byte[] bytes = NoitaRuntime.Vfs.ReadBytes(binding.File, LuaPostFxImages.MaxBytes, confined: true);
			PngImage image = PngImage.Decode(bytes, LuaPostFxImages.MaxSide);
			// Native custom post-process texture upload exposes the PNG's B and R in reverse order.
			for (int i = 0; i < image.Rgba.Length; i += 4)
				(image.Rgba[i], image.Rgba[i + 2]) = (image.Rgba[i + 2], image.Rgba[i]);
			binding.Applied = new LuaTexture(binding.File, image, binding.Filter, binding.Wrap, revision);
			binding.Source = null;
		}
		catch (Exception error) when (LuaPostFxImages.ImageReadError(error)) {
			LuaHost.ReportMissingApi("GameSetPostFxTextureParameter (unreadable PNG)");
		}
	}

	private void InitializeLuaPostFxImages()
	{
		if (!OwnsLuaPostFx) return;
		string init = ModContent.GetInstance<NoitaWorldClientConfig>()?.PostFxImageInit;
		if (string.IsNullOrWhiteSpace(init)) return;
		try {
			var loaded = LuaPostFxInit.Load(NoitaRuntime.Vfs, init.Trim());
			_luaImages = loaded.LuaImages;
			loaded.ApplyTo(this);
		}
		catch (Exception error) when (error is MoonSharp.Interpreter.InterpreterException || LuaPostFxImages.ImageReadError(error)) {
			LuaHost.Log("[lua] Could not initialize PostFX images. " + error.Message);
		}
	}

	private readonly Dictionary<int, NpcProxy> _npcs = new();
	private readonly Dictionary<int, PlayerProxy> _players = new();
	private readonly Dictionary<int, ProjectileProxy> _projectiles = new();
	private readonly List<KeyValuePair<int, NpcProxy>> _npcSyncScratch = new();
	private readonly List<KeyValuePair<int, ProjectileProxy>> _projectileSyncScratch = new();
	private readonly List<NoitaComponent> _pendingAdded = new();
	internal readonly Core.Physics.BodyCharacterDamage.BossTracker BossPhysics = new();

	private TWorld(EntityFactory factory) : base(factory, privateCast: false)
	{
		ElectricTerminals = new(this);
	}

	public static void Create()
	{
		World.LiteWorldState.CloseSaveWorld(Instance);
		if (!Authority.IsOwner) { Instance = null; return; }
		MortalBehaviour.All.Clear();
		CameraBodies.ResetRuntime();
		Instance = NoitaRuntime.Factory == null ? null : new TWorld(NoitaRuntime.Factory);
		World.LiteWorldState.OpenSaveWorld(Instance);
		NoitaRuntime.Engine.World = Instance;
		Instance?.InitializeLuaPostFxImages();
		World.SubworldRun.RestoreRuntime();
	}

	public static void Destroy()
	{
		World.LiteWorldState.CloseSaveWorld(Instance);
		if (Instance is { } world) {
			world.BossPhysics.Clear();
			world.ElectricTerminals.Clear();
			Explosion.Clear(world);
			foreach (NoitaEntity entity in world._live.ToArray())
				if (entity.Alive) world.Unload(entity);
			world._ordinaryHostNpcs.Clear();
			world._activeHostPlayers.Clear();
			world.Effects.Clear();
		}
		if (NoitaRuntime.Engine != null)
			NoitaRuntime.Engine.World = new EntityWorld();
		Instance = null;
	}

	public override long Frame => (long)Main.GameUpdateCount;
	// Held input can create components before the host advances the entity clock.

	protected override void OnKilled(NoitaEntity entity)
	{
		NativeStatuses.Forget(entity);
		// A cleaned root may remove its PhysicsBody component while other rig parts remain.
		BodyRig.Of(entity)?.Destroy();
		base.OnKilled(entity);
	}
	public override (int width, int height) BiomeMapSize => base.BiomeMapSize;
	public override (int x, int y) ParallelPosition(double x, double y) => (0, 0);

	/// <summary>The player's entity when it has one already (none is made).</summary>
	public PlayerProxy PlayerEntityIfAny(Player p) =>
		_players.TryGetValue(p.whoAmI, out var proxy) && proxy.Player == p && proxy.Alive ? proxy : null;

	/// <summary>The NPC's entity when it has one already (none is made).</summary>
	public NpcProxy NpcEntityIfAny(NPC n) =>
		_npcs.TryGetValue(n.whoAmI, out var proxy) && proxy.Npc == n && proxy.Alive ? proxy : null;

	private readonly List<Core.Entities.WormLure> _wormAttractors = new(), _wormDetractors = new();
	private long _wormLuresFrame = -1;

	/// <summary>This frame's worm attractors and detractors (<see cref="WormAttractorBehaviour.Gather"/>), gathered once a frame.</summary>
	public override IReadOnlyList<Core.Entities.WormLure> WormAttractors
	{
		get {
			GatherWormLures();
			return _wormAttractors;
		}
	}

	public override IReadOnlyList<Core.Entities.WormLure> WormDetractors
	{
		get {
			GatherWormLures();
			return _wormDetractors;
		}
	}

	private void GatherWormLures()
	{
		if (_wormLuresFrame == Frame)
			return;
		_wormLuresFrame = Frame;
		WormAttractorBehaviour.Gather(this, _wormAttractors, _wormDetractors);
	}

	private long _livingHostActorsFrame = long.MinValue;
	private readonly List<NPC> _ordinaryHostNpcs = new();
	private long _ordinaryHostNpcsFrame = long.MinValue;
	private readonly List<Player> _activeHostPlayers = new();
	private long _activeHostPlayersFrame = long.MinValue;
	private long _purePlayersFrame = long.MinValue;
	private uint _purePlayersHitboxVersion = uint.MaxValue;
	private bool _allPlayersPurePlayerHerd;

	internal void InvalidateHostActorRegistration()
	{
		_livingHostActorsFrame = long.MinValue;
		_ordinaryHostNpcsFrame = long.MinValue;
		_activeHostPlayersFrame = long.MinValue;
		_purePlayersFrame = long.MinValue;
	}

	internal bool AllActivePlayersPurePlayerHerd
	{
		get {
			long frame = Frame;
			uint hv = HitboxVersion;
			if (frame > 0 && _purePlayersFrame == frame && _purePlayersHitboxVersion == hv && LastCharmFrame != frame)
				return _allPlayersPurePlayerHerd;
			bool pure = ComputeAllActivePlayersPurePlayerHerd();
			if (frame > 0 && LastCharmFrame != frame) {
				_purePlayersFrame = frame;
				_purePlayersHitboxVersion = hv;
				_allPlayersPurePlayerHerd = pure;
			}
			return pure;
		}
	}

	private bool ComputeAllActivePlayersPurePlayerHerd()
	{
		if (LastCharmFrame == Frame) return false;
		int playerHerd = PlayerHerdId;
		if (playerHerd < 0) return false;
		var relations = HerdRelations;
		if (relations == null) return false;
		var players = ActiveHostPlayers;
		for (int i = 0; i < players.Count; i++) {
			if (PlayerEntityIfAny(players[i]) is not { } pp) continue;
			if (ProjectileBehaviour.HasAnyGameEffect(pp)) return false;
			string raw = pp.FastGenomeDataComponent?.S("herd_id", "-1") ?? "-1";
			if (relations.IdOf(relations.Resolve(raw)) != playerHerd) return false;
		}
		return true;
	}

	internal List<NPC> OrdinaryHostNpcs
	{
		get {
			long frame = Frame;
			if (_ordinaryHostNpcsFrame != frame || frame <= 0) {
				_ordinaryHostNpcs.Clear();
				foreach (NPC npc in Main.ActiveNPCs) {
					if (npc.active && npc.ModNPC is not (global::NoitaWorld.Content.Creatures.NoitaCreature or global::NoitaWorld.Content.Creatures.PhysicsCreature or NativePropTargetNpc))
						_ordinaryHostNpcs.Add(npc);
				}
				_ordinaryHostNpcsFrame = frame > 0 ? frame : long.MinValue;
			}
			return _ordinaryHostNpcs;
		}
	}

	internal List<Player> ActiveHostPlayers
	{
		get {
			long frame = Frame;
			if (_activeHostPlayersFrame != frame || frame <= 0) {
				_activeHostPlayers.Clear();
				foreach (Player p in Main.ActivePlayers)
					_activeHostPlayers.Add(p);
				_activeHostPlayersFrame = frame > 0 ? frame : long.MinValue;
			}
			return _activeHostPlayers;
		}
	}

	internal void EnsureLivingHostActorsRegistered()
	{
		if (_livingHostActorsFrame == Frame && Frame > 0)
			return;
		foreach (NPC npc in Main.ActiveNPCs)
			if (npc.life > 0 && !IsTargetProxy(npc)) NpcEntity(npc);
		foreach (Player player in Main.ActivePlayers)
			if (!player.dead) PlayerEntity(player).DeadCleaned = false;
		if (Frame > 0)
			_livingHostActorsFrame = Frame;
	}

	public PlayerProxy PlayerEntity(Player p)
	{
		if (!_players.TryGetValue(p.whoAmI, out var proxy) || proxy.Player != p || !proxy.Alive) {
			proxy = Register(new PlayerProxy(p));
			_players[p.whoAmI] = proxy;
		}
		return proxy;
	}

	internal static bool IsTargetProxy(NPC npc) => npc?.ModNPC is NativePropTargetNpc;

	public NpcProxy NpcEntity(NPC n)
	{
		if (IsTargetProxy(n))
			return null;
		// a creature with an entity of its own is that entity: a slot's earlier creature of the same type has another
		NpcProxy own = n.ModNPC switch {
			global::NoitaWorld.Content.Creatures.PhysicsCreature { Proxy: { Alive: true } p } when p.Npc == n => p,
			global::NoitaWorld.Content.Creatures.NoitaCreature { Proxy: { Alive: true } p } when p.Npc == n => p,
			_ => null,
		};
		if (!_npcs.TryGetValue(n.whoAmI, out var proxy) || proxy.Npc != n || !proxy.Alive || proxy.Npc.type != n.type || own != null && proxy != own) {
			if (proxy is { Alive: true } && proxy != own)
				base.Kill(proxy);
			proxy = own ?? Register(new NpcProxy(n));
			_npcs[n.whoAmI] = proxy;
		}
		return proxy;
	}

	/// <summary>Removes an NPC's current proxy without harming the NPC (it is being transformed or taken over).</summary>
	public void Retire(NPC n)
	{
		if (_npcs.TryGetValue(n.whoAmI, out var old) && old.Alive) {
			old.Retired = true;
			base.Kill(old);
		}
		_npcs.Remove(n.whoAmI);
		InvalidateHostActorRegistration();
	}

	/// <summary>A Noita creature's entity: registered as the NPC's proxy and updated and drawn like any live entity.</summary>
	public void Host(NpcProxy proxy)
	{
		if (_npcs.TryGetValue(proxy.Npc.whoAmI, out var current) && current != proxy)
			Retire(proxy.Npc);
		if (base.Get(proxy.Id) == null)
			Register(proxy);
		_npcs[proxy.Npc.whoAmI] = proxy;
		if (!_live.Contains(proxy))
			AddLive(proxy);
		InvalidateHostActorRegistration();
	}

	private const string PebbleProjectile = "data/entities/projectiles/deck/pebble_player.xml";
	private const string PebbleChild = "data/entities/projectiles/deck/pebble_player_physics.xml";
	private const string PebbleRemoval = "data/scripts/animals/pebble_player_spawn.lua";
	private LuaScriptComponent _playerPebbleRemoval;

	internal bool IsPlayerPebbleRemoval(NoitaEntity entity, NoitaComponent component) =>
		entity.FilePath == PebbleProjectile && component is LuaScriptComponent script &&
		script.B("execute_on_removed") && script.S("script_source_file") == PebbleRemoval &&
		entity.First<ProjectileBehaviour>(includeDisabled: true)?.Shooter?.Root is PlayerProxy player &&
		player.World == this && !TerrainProtection.FromEnemy(entity);

	internal void RunPlayerPebbleRemoval(LuaScriptComponent component)
	{
		var previous = _playerPebbleRemoval;
		_playerPebbleRemoval = component;
		try { component.OnEntityDeath(); }
		finally { _playerPebbleRemoval = previous; }
	}

	private bool IsPlayerPebbleChild(string file) => file == PebbleChild &&
		_playerPebbleRemoval is { } script && ReferenceEquals(UpdatedComponent, script) &&
		ReferenceEquals(TerrainProtection.Source, script.Entity) &&
		(CellOrigin.Flags & CellChunk.EnemyMatter) == 0 && !TerrainProtection.FromEnemy(script.Entity);

	/// <summary>EntityLoad + activation (OnAdded on every component, children included).</summary>
	private Action<NoitaEntity> _beforeActivation;
	internal NoitaEntity SpawnRestored(string file, float x, float y, Action<NoitaEntity> restore)
	{
		var previous = _beforeActivation;
		_beforeActivation = entity => {
			if (entity.Parent == null && entity.FilePath == file) { _beforeActivation = previous; restore(entity); LiteAcquisition.PreserveNative(entity); }
			else previous?.Invoke(entity);
		};
		try { return Spawn(file, x, y); }
		finally { _beforeActivation = previous; }
	}
	internal override NoitaEntity Spawn(string file, float x, float y, Action<NoitaEntity> beforeActivation)
	{
		if (!Authority.Write()) return null;
		file = Core.Data.WakArchive.Normalize(file.Trim());
		if (!LiteRuntimePolicy.AllowsEntity(file)) return null;
		if (global::NoitaWorld.Content.Creatures.PhysicsCreature.Accepts(Factory.Xml.Load(file)))
			return global::NoitaWorld.Content.Creatures.PhysicsCreature.Spawn(this, file, x, y, IsPlayerPebbleChild(file));
		if (Creatures.IsCreature(Core.Data.WakArchive.Normalize(file.Trim())))
			return Creatures.Spawn(this, Core.Data.WakArchive.Normalize(file.Trim()), x, y);
		// A wand stays an entity until the next tick so its loading script can claim it for an NPC's inventory.
		bool wand = World.WorldLoot.IsWandFile(file);
		if (!wand && World.WorldLoot.TryConvert(file, x, y))
			return null;
		file = NativeGold.ResolveFile(file, UpdatedEntity);
		NoitaEntity e = Factory.Create(this, file, x, y);
		if (e == null)
			return null;
		bool isItemOrChest = e.First("ItemComponent", includeDisabled: true) != null ||
			e.First("ItemChestComponent", includeDisabled: true) != null;
		if (EnemyDeathMatterRules.ShouldTagDeathEffect(InEnemyDeathCallback, isItemOrChest))
			TagEnemyDeathEffectTree(e);
		CastEvents.BindTree(e, CastEvents.Next(CastEventSite.LoadEntity));
		NativeGold.Created(e, UpdatedEntity);
		if (UpdatedEntity != null && !InEnemyDeathCallback)
			Damage.InheritDpsOwner(e, UpdatedEntity);
		if (wand) _newWands[e] = World.WorldLoot.Placing;
		LiteAcquisition.TrackNative(e, UpdatedEntity);
		if (e.First("ItemComponent", includeDisabled: true) != null)
			// EntityLoad preserves explicitly disabled world components (e.g. stonestone's converter).
			PutItemInWorld(e, activateWorldTags: false);
		beforeActivation?.Invoke(e);
		Activate(e);
		TryAttachNativePropTarget(e);
		NativeGold.PublishBirth(e);
		return e;
	}

	private static void TryAttachNativePropTarget(NoitaEntity e)
	{
		if (e is { Alive: true, Host: null } &&
			NativePropTargetPolicy.TryGet(e.FilePath, out var spec) &&
			e.First<MortalBehaviour>() != null) {
			NativePropTargetNpc.Attach(e, spec);
		}
	}


	internal override void EntityLoadedByLua(NoitaEntity source, string file, NoitaEntity child)
	{
		base.EntityLoadedByLua(source, file, child);
		if (!InEnemyDeathCallback)
			Damage.InheritDpsOwner(child, source);
		TerrainProtection.Inherit(child, source);
		ElectricBoxTerminals.Link(source, file, child, ElectricBoxTerminals.Effect.ThunderBurst, ElectricBoxTerminals.Effect.Lightning);
		if (Authority.IsOwner && World.ElectricBoxLive.Owns(source) && file == World.ElectricBoxLive.Walker &&
			child?.World == this && TerrainProtection.HasEnvironmentTag(child) &&
			child.First<ElectricityBehaviour>()?.Spark is { Sounded: false } spark)
			spark.NaturalBoxHeat = true;
	}

	public override NoitaEntity Load(string file, float x, float y) => Spawn(file, x, y);
	internal override string ResolveDeathScript(NoitaEntity entity, string file) => NativeGold.ResolveDeathScript(entity, file);
	public override void LoadCameraBound(string file,float x,float y) => CameraBodies.Load(this,file,x,y);

	/// <summary>
	/// A spell card made by a script. One the script puts in a wand (AddGunAction: a wand entity's own spells) stays its
	/// card; one left lying (an orb's spell, a chest's) becomes a Terraria spell item, as loot is, at the next tick.
	/// </summary>
	public override NoitaEntity CreateActionItem(string actionId, float x, float y)
	{
		NoitaEntity card = base.CreateActionItem(actionId, x, y);
		if (card != null) {
			LiteAcquisition.TrackNative(card, UpdatedEntity);
			LiteAcquisition.PreservePlayerCopy(card, actionId, UpdatedEntity);
			_newCards.Add(card);
		}
		return card;
	}

	private readonly List<NoitaEntity> _newCards = new();

	/// <summary>The cards made since the last tick that no wand took: Terraria spell items where they lie.</summary>
	private void DropLooseCards()
	{
		if (_newCards.Count == 0)
			return;
		foreach (NoitaEntity card in _newCards.ToArray())
			if (card.Alive && card.Parent == null && card.First("ItemActionComponent")?.S("action_id") is { Length: > 0 } id &&
				World.WorldLoot.DropSpell(id, card.X, card.Y, card))
				Kill(card);
		_newCards.Clear();
	}

	// Shared Lua queries use a single ordinary world and the character's spell flags.
	public override int OrbsTaken => 0;
	public override int OrbsTakenHere => 0;
	private protected override string StatValue(string name) => name == "enemies_killed"
		? World.SubworldRun.EnemiesKilled.ToString(System.Globalization.CultureInfo.InvariantCulture)
		: World.SubworldRun.Stats.TryGetValue(name, out long n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : base.StatValue(name);
	public override bool OrbTaken(int id, bool thisWorld) => false;
	public override int NewGamePlusCount { get => 0; set { } }
	private protected override bool PersistentValue(string flag) => NoitaLore.HasFlag(flag);

	private protected override void StorePersistent(string flag)
	{
		base.StorePersistent(flag);
		NoitaLore.AddFlag(flag);
	}

	protected override void OnRegistered(NoitaEntity entity)
	{
		if (ElectricTerminals.DeferBirthUpdate) _firstUpdateNextFrame.Add(entity);
		TerrainProtection.Inherit(entity, TerrainProtection.Source);
		TrackBossSpawn(entity, TerrainProtection.Source);
		base.OnRegistered(entity);
	}

	protected override void OnDying(NoitaEntity entity)
	{
		if (entity is ProjectileProxy shot && shot.Projectile.active)
			TerrariaProjectileBridge.TryKill(shot.Projectile);
		// The native pass marks the creature for removal. Its ordinary teardown runs without a DamageModel death message.
		if (entity is CreatureProxy { Retired: false, Npc: { active: true, life: > 0 } native } && IsMarkedForRemoval(entity)) {
			native.life = 0;
			native.active = false;
			if (Main.netMode == NetmodeID.Server)
				NetMessage.SendData(MessageID.SyncNPC, number: native.whoAmI);
		}
		else if (entity.Host is global::NoitaWorld.Content.Creatures.PhysicsCreature physics && entity is NpcProxy { Retired: false })
			physics.KillFromScript();
		else if (entity is NpcProxy { Retired: false } np && np.Npc.active && np.Npc.life > 0 &&
			!HostBossClassifier.IsProtectedFromLuaKill(np.Npc))
			Damage.HitNpc(np.Npc, np.Npc.life + np.Npc.defense + 1, Main.netMode == Terraria.ID.NetmodeID.Server ? null : Main.LocalPlayer, Vector2.Zero,
				crit: false, healing: false, knockback: 0);
		base.OnDying(entity);
		Content.World.PotionThrowWorldEscrow.MarkSpent(entity);
	}

	internal override void SetLuaTransform(NoitaEntity entity, float x, float? y, float? rotation, float? scaleX, float? scaleY, bool apply)
	{
		// Protect non-authored host Bosses, worm segments, and anchored/friendly/invulnerable NPCs from Lua relocation
		// (e.g. TELEPORT_PROJECTILE_CLOSER, wizard_swapper_damage, vacuum_entities) while preserving native Noita Boss AI.
		if (entity is NpcProxy { Host: null } hostNpc && HostBossClassifier.IsTeleportBlocked(hostNpc))
			return;
		base.SetLuaTransform(entity, x, y, rotation, scaleX, scaleY, apply);
	}

	private void SyncProxies()
	{
		if (_npcs.Count > 0) {
			_npcSyncScratch.Clear();
			foreach (var kv in _npcs) _npcSyncScratch.Add(kv);
			for (int i = 0; i < _npcSyncScratch.Count; i++) {
				var kv = _npcSyncScratch[i];
				var proxy = kv.Value;
				NPC n = proxy.Npc;
				if (n.active && n.whoAmI == kv.Key && ReferenceEquals(Main.npc[kv.Key], n) && proxy.Alive) {
					proxy.SyncHostTags();
					continue;
				}
				if ((!proxy.Alive || !proxy.Dying && !proxy.DeathSent) &&
					proxy.SpawnOrigin is NpcSpawnOrigin.Natural or NpcSpawnOrigin.BossEncounter or NpcSpawnOrigin.ScriptSummon) {
					if (proxy.SpawnOrigin == NpcSpawnOrigin.BossEncounter) OnBossEncounterMemberLost(proxy);
					Unload(proxy);
				}
				else base.Kill(proxy);
				_npcs.Remove(kv.Key);
			}
			_npcSyncScratch.Clear();
		}
		foreach (NPC n in Main.ActiveNPCs) {
			if (IsTargetProxy(n))
				continue;
			if (!_npcs.ContainsKey(n.whoAmI))
				NpcEntity(n);
			if (n.ModNPC is global::NoitaWorld.Content.Creatures.NoitaCreature creature)
				creature.UpdateWormHitboxes();
		}
		foreach (Player p in Main.ActivePlayers) {
			var proxy = PlayerEntity(p);
			proxy.ScaleX = p.direction < 0 ? -1f : 1f;
			if (!p.dead)
				proxy.DeadCleaned = false;
		}
		InvalidateHostActorRegistration();
		bool needsProxies = TerrariaProjectileBridge.NeedsHostProjectileProxies(this);
		if (_projectiles.Count > 0) {
			_projectileSyncScratch.Clear();
			foreach (var kv in _projectiles) _projectileSyncScratch.Add(kv);
			for (int i = 0; i < _projectileSyncScratch.Count; i++) {
				var (id, shot) = _projectileSyncScratch[i];
				if (needsProxies && shot.MatchesLiveHost(id)) {
					shot.SyncFromHost(this);
					continue;
				}
				Unload(shot);
				_projectiles.Remove(id);
			}
			_projectileSyncScratch.Clear();
		}
		if (needsProxies) {
			foreach (Projectile shot in Main.ActiveProjectiles) {
				if (_projectiles.ContainsKey(shot.whoAmI) || !TerrariaProjectileFilter.IsNativeCombatProjectile(shot))
					continue;
				int shooterSlot = shot.owner;
				if (shooterSlot == Main.maxPlayers && TerrariaProjectileState.TryGet(shot, out var shotState))
					shooterSlot = shotState.ReflectedByPlayerSlot;
				NoitaEntity shooter = shot.friendly && !shot.hostile && shooterSlot is >= 0 and < Main.maxPlayers && Main.player[shooterSlot].active
					? PlayerEntity(Main.player[shooterSlot])
					: null;
				var proxy = Register(new ProjectileProxy(shot, shooter));
				proxy.SyncFromHost(this);
				_projectiles[shot.whoAmI] = proxy;
			}
		}
	}

	// ---- host hooks ----------------------------------------------------------------------------------------------

	/// <summary>Noita's GamePrint: to the player picking something up, else to everyone in this world.</summary>
	public override void Print(string text, bool important = false)
	{
		Color c = important ? Color.Gold : Color.White;
		if (NoitaLore.Picker != null)
			Multiplayer.NetworkStory.Line(NoitaLore.Picker, text, c);
		else
			Multiplayer.NetworkStory.LineForAll(text, c);
	}

	public override void PrintImportant(string title, string description, string decoration) =>
		Multiplayer.NetworkNotices.Publish(NoitaLore.Picker, title, description, decoration);

	public override void TriggerMusicEvent(string path, bool canBeFaded) => NativeAudioSystem.QueueMusic(path, canBeFaded);

	public override void FadeOutAndDequeueMusic(float relativeSpeed) => NativeAudioSystem.FadeMusic(relativeSpeed);


	internal override IEnumerable<(int id, Core.Physics.FlyingPathSearch.Point camera)> PathCameras()
	{
		if (Main.netMode != Terraria.ID.NetmodeID.Server) {
			var (x, y, w, h) = CameraBounds();
			yield return (-1, new((int)(x + w * .5f), (int)(y + h * .5f)));
			yield break;
		}
		foreach (var peer in Multiplayer.NetworkSession.Peers.Values) {
			Player p = Main.player[peer.Guard.Sender];
			if (p.active && !p.dead) yield return (peer.Guard.Sender,
				new((int)(p.Center.X / NoitaScale.Px), (int)(p.Center.Y / NoitaScale.Px)));
		}
	}

	public override IEnumerable<(float x, float y)> CameraCenters() =>
		Main.netMode != Terraria.ID.NetmodeID.Server ? base.CameraCenters() :
		Multiplayer.NetworkSession.Peers.Values.Select(peer => Main.player[peer.Guard.Sender])
			.Where(player => player.active && !player.dead)
			.Select(player => (player.Center.X / NoitaScale.Px, player.Center.Y / NoitaScale.Px));

	public override (float x, float y, float w, float h) CameraBounds()
	{
		if (Main.netMode != Terraria.ID.NetmodeID.Server) return (Main.screenPosition.X / NoitaScale.Px, Main.screenPosition.Y / NoitaScale.Px, Main.screenWidth / NoitaScale.Px, Main.screenHeight / NoitaScale.Px);
		return CastViewports.Union(NetworkSession.Peers.Values.Where(peer => Main.player[peer.Guard.Sender] is { active: true, dead: false })
			.Select(peer => CastViewports.Bounds(Main.player[peer.Guard.Sender].Center, peer.ViewWidth, peer.ViewHeight)));
	}




}

/// <summary>Invalidates <see cref="TWorld"/>'s per-frame living-host-actor registration cache on mid-frame NPC lifecycle transitions.</summary>
public sealed class HostActorRegistrationNpc : GlobalNPC
{
	public override void SetDefaults(NPC entity) => TWorld.Instance?.InvalidateHostActorRegistration();
	public override void OnSpawn(NPC npc, IEntitySource source) => TWorld.Instance?.InvalidateHostActorRegistration();
	public override void OnKill(NPC npc) => TWorld.Instance?.InvalidateHostActorRegistration();
}

/// <summary>Logs each distinct component exception once (and counts them for tests).</summary>
public static class ComponentErrors
{
	public static readonly Dictionary<string, int> Counts = new();

	public static void Report(NoitaComponent c, Exception e)
	{
		string key = $"{c.TypeName}@{c.Entity?.FilePath}: {e.GetType().Name}: {e.Message}";
		lock (Counts) {
			Counts.TryGetValue(key, out int n);
			Counts[key] = n + 1;
			if (n == 0)
				NoitaWorldMod.Instance?.Logger.Warn("Noita component error: " + key + "\n" + e.StackTrace);
		}
	}
}
