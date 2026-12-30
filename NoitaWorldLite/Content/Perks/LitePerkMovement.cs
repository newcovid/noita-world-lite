using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Creatures;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

/// <summary>Noita player movement on Terraria's movement and control lifecycle.</summary>
public sealed partial class LitePerkMovement : ModPlayer
{
	internal const byte KickAction = 0, HoverHeld = 2, HoverReleased = 3, EatHeld = 4, EatReleased = 5;

	private const int BaseFlight = 3 * 60, KillRecharge = 72, HoverLease = 30, MotionSyncInterval = 6;
	// player_base.xml uses seconds of fuel per second, so these are also frames of fuel per frame.
	private const int GroundRecharge = 6, AirRechargeDelay = 38, ReleaseRemovalFrames = 8;
	private const double AirRecharge = .4;
	private const float BaseRiseSpeed = 95, NativeGravity = 350;
	private double _flight;
	private int _airRestFrames = AirRechargeDelay;
	private ulong _hoverUntil, _nextHoverIntent, _nextFlightMark, _nextDiscoveryCheck, _nextMotionSync;
	private bool _localHover, _flying, _climbing, _motionSyncActive;
	private readonly Queue<NoitaEntity> _trailRoots = new();
	private readonly (Entity Target, ulong Until)[] _trailHits = new (Entity, ulong)[Main.maxNPCs + Main.maxPlayers];
	private readonly HashSet<string> _discoveries = new(StringComparer.Ordinal);

	private bool Has(string id) => Player.GetModPlayer<LitePerkPlayer>().Has(id);
	internal int Flight => (int)_flight;
	internal double FlightFuel => _flight;
	internal int FlightMaximum => Has("HOVER_BOOST") ? BaseFlight * 2 : BaseFlight;
	internal bool Flying => _flying;

	public override void ProcessTriggers(TriggersSet triggersSet)
	{
		if (Player.whoAmI != Main.myPlayer) return;
		if (Main.mapFullscreen || Main.playerInventory || Main.drawingPlayerChat) return;
		if (LiteMovementKeys.Kick.JustPressed) Request(KickAction, PlayerAim.Of(Player));
	}

	private void Request(byte action, Vector2 aim)
	{
		if (Authority.Write()) Receive(Player, action, aim);
		else NetworkPerkActions.SendMovement(action, aim);
	}

	// Sender comes from the accepted server stream, not from the action body.
	internal static void Receive(Player player, byte action, Vector2 aim)
	{
		if (!Authority.Write() || !player.active || player.dead || player.ghost) return;
		var motion = player.GetModPlayer<LitePerkMovement>();
		if (action == HoverReleased) { motion._hoverUntil = 0; return; }
		if (action == EatReleased) { player.GetModPlayer<LitePerkDiet>().ReceiveRemoteEat(false); return; }
		if (!float.IsFinite(aim.X) || !float.IsFinite(aim.Y)) return;
		if (action == EatHeld) { player.GetModPlayer<LitePerkDiet>().ReceiveRemoteEat(true); return; }
		if (!motion.ControlsAvailable()) return;
		switch (action) {
			case KickAction: motion.Kick(aim); break;
			case HoverHeld: motion._hoverUntil = Main.GameUpdateCount + HoverLease; break;
		}
	}

	private bool ControlsAvailable()
	{
		if (!Player.active || Player.dead || Player.ghost || Player.mount.Active || Player.stoned ||
			Player.frozen || Player.webbed || PlayerCessation.IsAbsent(Player) || PlayerPolymorph.ShapeOf(Player) >= 0) return false;
		return !ControlSuppressionPlayer.IsBlocked(Player);
	}

	public override void PreUpdateMovement()
	{
		_flying = _climbing = false;
		if (Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI != Main.myPlayer) return;
		if (SwimWithWaterBreathing()) return;
		bool held = Main.netMode == NetmodeID.Server ? Player.controlJump && RemoteHoverRequested : LocalHoverRequested();
		held = held && ActiveShape != Mutation.Lukki && CanLevitate() && !NativeLiftActive() && !Player.sliding && !Grounded();
		if (Main.netMode == NetmodeID.MultiplayerClient) SyncHoverRequest(held);
		if (!ControlsAvailable()) return;
		if (ActiveShape == Mutation.Lukki)
			_climbing = _lukkiMotionFrame == Main.GameUpdateCount;
		else if (ApplyLeggyClimb()) {
			_climbing = true;
			return;
		}
		if (held) _airRestFrames = 0;
		else {
			if (Grounded()) _flight += GroundRecharge;
			else if (_airRestFrames >= AirRechargeDelay) _flight += AirRecharge;
			if (_airRestFrames < AirRechargeDelay) _airRestFrames++;
			if (_airRestFrames <= ReleaseRemovalFrames && Player.velocity.Y * Player.gravDir < 0 && !Player.wet)
				_flight = Math.Max(0, _flight - 1);
		}
		_flight = Math.Min(_flight, FlightMaximum);
		if (!held || _flight < 1) return;
		float lift = NoitaScale.VelToWorld(new Vector2(0, BaseRiseSpeed)).Y;
		if (Has("FASTER_LEVITATION")) lift *= EffectMotion.FasterLevitation;
		float previousVy = Player.velocity.Y - Player.gravity * Player.gravDir;
		Player.velocity.Y = MathHelper.Lerp(previousVy, -lift * Player.gravDir, .25f) + LevitationGravity();
		Player.fallStart = (int)(Player.position.Y / 16);
		_flight--;
		_flying = true;
	}

	private bool SwimWithWaterBreathing()
	{
		if (!Has("BREATH_UNDERWATER") || !Player.wet || Player.honeyWet || Player.lavaWet || !CanLevitate() ||
			ActiveShape == Mutation.Lukki || NativeLiftActive() || Player.ShouldFloatInWater || Player.merman)
			return false;
		bool down = Player.controlDown;
		bool up = !down && (Player.controlUp || Player.controlJump);
		int inputDirX = (Player.controlRight ? 1 : 0) - (Player.controlLeft ? 1 : 0);
		// The installed perk reduces the idle/up/down coefficients of 1.2/.9/.7 to .72/.18/.14
		// and raises both drag factors to 1.01. Apply the boost only inside the swim speed envelope
		// so high-speed water entry damps safely instead of diverging exponentially.
		float maxSwimX = MathF.Max(MathF.Max(Player.maxRunSpeed, Player.accRunSpeed) * 1.15f, 8f);
		const float maxSwimDown = 6f;
		float lift = NoitaScale.VelToWorld(new Vector2(0, BaseRiseSpeed)).Y;
		var next = Core.Physics.CharacterImpulseChannel.StepWaterBreathing(
			NoitaImpulsePlayer.ToNumeric(Player.velocity),
			Player.gravity,
			MathF.Abs(LevitationGravity()),
			lift,
			maxSwimX,
			maxSwimDown,
			Player.gravDir,
			up,
			down,
			inputDirX != 0,
			inputDirX,
			NoitaImpulsePlayer.HasHorizontalImpulse(Player));
		Player.velocity = NoitaImpulsePlayer.ToXna(next);
		return true;
	}

	private float LevitationGravity() => NativeGravity * Player.GetModPlayer<LitePerkPlayer>().GravityFactor *
		NoitaScale.Px * NoitaScale.Dt * NoitaScale.Dt * Player.gravDir;

	private bool Grounded()
	{
		if (Player.velocity.Y * Player.gravDir < -.05f) return false;
		Vector2 down = new(0, 3 * Player.gravDir);
		Vector2 step = Collision.TileCollision(Player.position, down, Player.width, Player.height,
			Player.controlDown, Player.controlDown, (int)Player.gravDir);
		return Math.Abs(step.Y) < Math.Abs(down.Y);
	}

	public override void PostUpdate()
	{
		if (ActiveShape != Mutation.Lukki) ResetLukkiMotion();
		if (Main.netMode == NetmodeID.MultiplayerClient && Player.whoAmI == Main.myPlayer)
			SyncLocalMotion();
		if (!Authority.Write() || TWorld.Instance is not { } world || !Player.active) return;
		UpdateKickSound();
		FinishKick(world);
		UpdateGrab(world);
		UpdateLimbs(world);
		if (!Player.dead && !Player.ghost && Has("ANGRY_LEVITATION") && Main.GameUpdateCount >= _nextFlightMark) {
			_nextFlightMark = Main.GameUpdateCount + 20;
			LiteMovementKills.MarkForFlight(world, Player);
		}
		if (_flying && Has("LEVITATION_TRAIL") && Main.GameUpdateCount % 3 == 0)
			SpawnTrail(world);
		if (!Has("ADVENTURER") || Player.dead || Player.ghost) _nextDiscoveryCheck = 0;
		else if (_nextDiscoveryCheck == 0) _nextDiscoveryCheck = Main.GameUpdateCount + 60;
		else if (Main.GameUpdateCount >= _nextDiscoveryCheck) {
			_nextDiscoveryCheck += 60;
			Discover();
		}
	}

	private void SyncLocalMotion()
	{
		if (!NetworkSession.Ready) return;
		bool active = _flying || _climbing;
		ulong frame = Main.GameUpdateCount;
		if (!active && !_motionSyncActive || frame < _nextMotionSync) return;
		// Vanilla TrySyncingInput does not compare the custom levitation/cling motion. Send the post-collision position
		// through the owner's normal player-controls relay, including one final sample when the motion stops.
		NetMessage.SendData(MessageID.PlayerControls, number: Player.whoAmI);
		_motionSyncActive = active;
		_nextMotionSync = frame + MotionSyncInterval;
	}

	private void SpawnTrail(TWorld world)
	{
		while (_trailRoots.TryPeek(out var expired) && !expired.Alive) _trailRoots.Dequeue();
		if (_trailRoots.Count >= 80) return;
		var source = world.PlayerEntity(Player);
		using var terrain = TerrainProtection.Enter(source);
		if (world.Spawn("data/entities/projectiles/levitation_trail.xml", source.X, source.Y) is not { } shot) return;
		_trailRoots.Enqueue(shot);
		shot.Tags.Add("lite_perk_levitation_trail");
		world.ShootProjectile(source, source.X, source.Y, source.X - Player.velocity.X, source.Y - Player.velocity.Y, shot);
		if (shot.First<VelocityBehaviour>() is { } velocity)
			velocity.Velocity = new Vector2(-Player.velocity.X * 75, -Player.velocity.Y * 50) / NoitaScale.Px;
	}

	internal static bool TrailHitAllowed(NoitaEntity shot, NoitaEntity shooter, Entity target, bool consume = false)
	{
		if (!shot.HasTag("lite_perk_levitation_trail") || shooter is not PlayerProxy p) return true;
		int index = target switch {
			NPC npc when (uint)npc.whoAmI < Main.maxNPCs => npc.whoAmI,
			Player player when (uint)player.whoAmI < Main.maxPlayers => Main.maxNPCs + player.whoAmI,
			_ => -1,
		};
		if (index < 0) return false;
		var state = p.Player.GetModPlayer<LitePerkMovement>();
		ref var stamp = ref state._trailHits[index];
		ulong now = Main.GameUpdateCount;
		if (stamp.Target == target && now < stamp.Until) return false;
		if (consume) stamp = (target, now + 12);
		return true;
	}

	internal void RefillFromMarkedKill()
	{
		if (!Authority.Write() || !Player.active || Player.dead || Player.ghost) return;
		_flight = Math.Min(FlightMaximum, _flight + KillRecharge);
		if (Main.netMode == NetmodeID.Server) NetworkPerkActions.SendFlight(Player, (ushort)Flight);
	}

	internal static void ReceiveFlight(ushort flight)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		var movement = Main.LocalPlayer.GetModPlayer<LitePerkMovement>();
		movement._flight = Math.Min(flight, movement.FlightMaximum);
	}

	internal bool Discover()
	{
		if (!Authority.Write() || Main.ActiveWorldFileData is not { UniqueId: var world } || world == Guid.Empty) return false;
		var (biomes, layer) = LiteAcquisition.EnvironmentAt(Player.Center, Player);
		// One canonical biome per depth. Overlapping biome flags do not mint additional visits.
		string biome = LiteMovementKeys.BiomePriority.FirstOrDefault(biomes.Contains) ?? "forest";
		string region = $"{biome}/{layer}";
		bool entered;
		if (Main.netMode == NetmodeID.Server) {
			Guid id = NetworkPerkActions.CharacterId(Player);
			if (id == Guid.Empty) return false;
			entered = ModContent.GetInstance<LiteMovementKeys>().DiscoverOnServer(id, region);
		}
		else entered = _discoveries.Count < 4096 && _discoveries.Add($"{world:N}/{region}");
		if (!entered) return false;
		LitePerkVitality.HealWithNativeEffect(Player, 60);
		NetworkStory.Line(Player, "$log_adventurer", Color.White);
		return true;
	}

	public override void SaveData(TagCompound tag)
	{
		if (_discoveries.Count > 0) tag["discoveries"] = _discoveries.Order(StringComparer.Ordinal).ToList();
	}

	public override void LoadData(TagCompound tag)
	{
		_discoveries.Clear();
		foreach (string entry in tag.GetList<string>("discoveries").Take(4096))
			if (entry.Length is > 32 and <= 80) _discoveries.Add(entry);
	}

	public override void OnEnterWorld() => ResetMovement();
	public override void PlayerDisconnect() => ResetMovement();

	public override void UpdateDead()
	{
		_flight = 0;
		ResetMovement();
	}

	private void ResetMovement()
	{
		_trailRoots.Clear();
		Array.Clear(_trailHits);
		_localHover = _flying = _climbing = _motionSyncActive = false;
		_airRestFrames = AirRechargeDelay;
		_hoverUntil = _nextHoverIntent = _nextMotionSync = _nextDiscoveryCheck = 0;
		_nativeLiftFrame = ulong.MaxValue;
		_pendingKick = null;
		_kickPose = null;
		_kickSound = null;
		_nextKick = 0;
		ResetLukkiMotion();
		ReleaseGrab();
		ClearLimbs();
	}
}

public sealed class LiteMovementKeys : ModSystem
{
	internal static ModKeybind Kick;
	internal static readonly string[] BiomePriority = { "underworld", "dungeon", "ocean", "hallow",
		"corruption", "crimson", "mushroom", "jungle", "snow", "desert", "forest" };
	private readonly HashSet<string> _serverDiscoveries = new(StringComparer.Ordinal);

	public override void Load()
	{
		NetworkPerkActions.MovementReceived = LitePerkMovement.Receive;
		NetworkPerkActions.FlightReceived = LitePerkMovement.ReceiveFlight;
		On_Player.JumpMovement += LitePerkMovement.TrackJump;
		On_Player.WingMovement += LitePerkMovement.TrackWings;
		if (Main.dedServ) return;
		Kick = LitePerkBindings.Register(Mod, "NoitaKick", "F");
	}

	public override void Unload()
	{
		NetworkPerkActions.MovementReceived = null;
		NetworkPerkActions.FlightReceived = null;
		On_Player.JumpMovement -= LitePerkMovement.TrackJump;
		On_Player.WingMovement -= LitePerkMovement.TrackWings;
		Kick = null;
		LitePerkMovement.ClearMovementWorld();
	}

	internal bool DiscoverOnServer(Guid character, string region) =>
		_serverDiscoveries.Count < 32768 && _serverDiscoveries.Add($"{character:N}/{region}");
	public override void OnWorldUnload() => LitePerkMovement.ClearMovementWorld();
	public override void ClearWorld() => _serverDiscoveries.Clear();
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<LiteMovementKeys>(tag)) return;
		Runtime.NativeGoldSaving.Capture(() => {
			if (_serverDiscoveries.Count > 0) tag["perkExploration"] = _serverDiscoveries.Order(StringComparer.Ordinal).ToList();
		});
	}

	public override void LoadWorldData(TagCompound tag)
	{
		_serverDiscoveries.Clear();
		foreach (string entry in tag.GetList<string>("perkExploration").Take(32768))
			if (entry.Length is > 32 and <= 80) _serverDiscoveries.Add(entry);
	}
}

public sealed class LiteMovementKills : GlobalNPC
{
	private readonly record struct Mark(Player Owner, Guid Character)
	{
		internal bool Connected => Owner.active && !Owner.dead && !Owner.ghost &&
			(Main.netMode != NetmodeID.Server || NetworkPerkActions.CharacterId(Owner) == Character);
	}
	private Mark? _flight, _mana;
	public override bool InstancePerEntity => true;
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) => !TWorld.IsTargetProxy(entity);

	public override void SetDefaults(NPC entity) => _flight = _mana = null;

	private static bool Eligible(NPC npc) => !TWorld.IsTargetProxy(npc) && !npc.friendly && !npc.townNPC && !npc.SpawnedFromStatue &&
		!npc.CountsAsACritter && npc.lifeMax > 5 && (npc.realLife < 0 || npc.realLife == npc.whoAmI);

	internal static void MarkForFlight(TWorld world, Player wearer) => MarkNearby(world, wearer, mana: false);
	internal static void MarkForMana(TWorld world, Player wearer) => MarkNearby(world, wearer, mana: true);

	private static void MarkNearby(TWorld world, Player wearer, bool mana)
	{
		const float radius = 240 * NoitaScale.Px;
		Guid character = Main.netMode == NetmodeID.Server ? NetworkPerkActions.CharacterId(wearer) : Guid.Empty;
		if (Main.netMode == NetmodeID.Server && character == Guid.Empty) return;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (!Eligible(npc) || npc.life <= 0 || Vector2.DistanceSquared(wearer.Center, npc.Center) > radius * radius) continue;
			var mark = npc.GetGlobalNPC<LiteMovementKills>();
			ref Mark? slot = ref (mana ? ref mark._mana : ref mark._flight);
			if (slot.HasValue) continue;
			var proxy = world.NpcEntity(npc);
			if (proxy == null || proxy.HasTag("polymorphed") ||
				npc.ModNPC is NoitaCreature creature && (creature.PuppetOf >= 0 || !proxy.HasTag("homing_target"))) continue;
			slot = new(wearer, character);
		}
	}

	internal bool MarkedForFlight => _flight.HasValue;
	internal bool MarkedForMana => _mana.HasValue;

	public override void OnKill(NPC npc)
	{
		if (!Authority.Write() || !Eligible(npc)) return;
		if (_flight is { Connected: true } flight) flight.Owner.GetModPlayer<LitePerkMovement>().RefillFromMarkedKill();
		if (_mana is { Connected: true } mana) mana.Owner.GetModPlayer<LitePerkWandRecovery>().RecoverFromMarkedKill();
		if (LiteEnemyRegistry.ForType(npc.type)?.Entry.Id is { } enemy &&
			ModContent.TryFind(Mod.Name, "Perk_LEGGY_FEET", out LitePerkItem perk) &&
			perk.Route.Enemy == enemy && Progression.Tier() >= perk.Route.Tier && Main.rand.NextBool(3))
			Ledger.Spawn("leggy mutation", npc.GetSource_Loot(), npc.Center, new Item(perk.Type));
	}
}
