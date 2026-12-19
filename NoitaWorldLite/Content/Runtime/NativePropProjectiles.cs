using System;
using System.Collections.Generic;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Runtime;

/// <summary>Stock weapon projectiles can strike natural and summoned rigid props along their native movement.</summary>
public sealed class NativePropProjectiles : GlobalProjectile
{
	public override bool InstancePerEntity => true;

	private Player _shooter;
	private NetworkPeer _peer;
	private int _damage;
	private uint? _firstStep;
	private Vector2 _launchPoint, _launchVelocity, _lastPosition, _lastVelocity;
	private bool _checkedLaunch;

	public override void Load() => On_Projectile.HandleMovement += Move;
	public override void Unload() => On_Projectile.HandleMovement -= Move;

	public override bool AppliesToEntity(Projectile projectile, bool lateInstantiation) =>
		lateInstantiation && IsStockShot(projectile);

	internal static bool IsStockShot(Projectile projectile) =>
		projectile.type > ProjectileID.None && projectile.type < ProjectileID.Count && projectile.friendly && !projectile.hostile &&
		!projectile.npcProj && !projectile.minion && !projectile.sentry && !ProjectileID.Sets.IsAWhip[projectile.type];

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		if (Main.netMode != NetmodeID.SinglePlayer ||
			source is not EntitySource_ItemUse { Entity: Player player } ||
			player.whoAmI != projectile.owner)
			return;
		_shooter = player;
		_damage = projectile.damage;
	}

	private static void Move(On_Projectile.orig_HandleMovement original, Projectile projectile, Vector2 wetVelocity,
		out int width, out int height)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !projectile.active || !IsStockShot(projectile) ||
			!projectile.TryGetGlobalProjectile<NativePropProjectiles>(out var flight)) {
			original(projectile, wetVelocity, out width, out height);
			return;
		}
		var from = projectile.Center;
		var velocity = projectile.velocity;
		if (Main.netMode == NetmodeID.Server)
			flight.ObserveMirror(projectile, from);
		original(projectile, wetVelocity, out width, out height);
		if (!flight._checkedLaunch || flight._damage > 0) {
			flight._lastPosition = projectile.Center;
			flight._lastVelocity = projectile.velocity;
		}
		if (!projectile.active || flight._damage <= 0 || from == projectile.Center ||
			flight._shooter is not { active: true } shooter || projectile.owner != shooter.whoAmI || TWorld.Instance is not { } world)
			return;

		NoitaWorld.Core.Entities.NoitaEntity target = null;
		MortalBehaviour mortal = null;
		Vector2 atNoita = default;
		float bestDistSq = float.PositiveInfinity;
		bool pushBody = false;
		Vector2 fromNoita = NoitaScale.FromWorld(from), toNoita = NoitaScale.FromWorld(projectile.Center);

		if (PhysicsSystem.World is { OwnedBodies.Count: > 0 } physics &&
			physics.RayCast(ToNoita(from), ToNoita(projectile.Center), IsWorldBody, out var body, out var bodyAt, out _, includeStatic: true) &&
			BodyDamage.OwnerOf(body) is { } bodyTarget && CanStrikeRigidProp(bodyTarget, world, out var bodyMortal)) {
			target = bodyTarget;
			mortal = bodyMortal;
			atNoita = new Vector2(bodyAt.X, bodyAt.Y);
			bestDistSq = Vector2.DistanceSquared(fromNoita, atNoita);
			pushBody = true;
		}

		var hitboxRay = new TileRay.HitboxRay(fromNoita, toNoita);
		foreach (var box in world.Hitboxes) {
			if (!box.Enabled || !CanStrikeRigidProp(box.Entity, world, out var boxMortal)) continue;
			if (hitboxRay.Clip(box, out Vector2 boxHit) < 0) continue;
			float distSq = Vector2.DistanceSquared(fromNoita, boxHit);
			if (distSq >= bestDistSq) continue;
			bestDistSq = distSq;
			target = box.Entity;
			mortal = boxMortal;
			atNoita = boxHit;
			pushBody = false;
		}

		if (target == null || mortal == null)
			return;
		int damage = flight._damage;
		flight._damage = 0;

		RuntimeDiagnostics.Observer?.Event("native_prop_projectile_hit", new {
			projectile.type, projectile.owner, projectile.identity, target.FilePath, target.PersistentId,
			damage, atNoita.X, atNoita.Y, frame = Main.GameUpdateCount,
		});
		mortal.TakeDamage(damage / Balance.NoitaDamageUnit, world.PlayerEntity(shooter), at: atNoita);
		var impact = NoitaScale.ToWorld(atNoita.X, atNoita.Y);
		if (pushBody) BodyDamage.Push(target, impact, velocity / (NoitaScale.Px * NoitaScale.Dt), coeff: 300f, mass: .05f);
		if (projectile.penetrate != 1) {
			if (projectile.penetrate > 1) projectile.penetrate--;
			return;
		}
		projectile.Center = impact;
		if (Main.netMode == NetmodeID.Server)
			NetMessage.SendData(MessageID.KillProjectile, number: projectile.identity, number2: projectile.owner);
		projectile.Kill();
	}

	private void ObserveMirror(Projectile projectile, Vector2 from)
	{
		if (_firstStep != null && (!_checkedLaunch || _damage > 0) &&
			(!(Vector2.DistanceSquared(from, _lastPosition) <= 1) || !(Vector2.DistanceSquared(projectile.velocity, _lastVelocity) <= 1))) {
			_checkedLaunch = true;
			_damage = 0;
			return;
		}
		if (_checkedLaunch) {
			if (_damage > 0 && (!NetworkSession.Peers.TryGetValue(projectile.owner, out var current) || !ReferenceEquals(_peer, current)))
				_damage = 0;
			return;
		}
		if (_firstStep == null) {
			_firstStep = Main.GameUpdateCount;
			_launchPoint = from;
			_launchVelocity = projectile.velocity;
			RuntimeDiagnostics.Observer?.Event("native_prop_mirror_start", new {
				projectile.type, projectile.owner, projectile.identity, from.X, from.Y,
				speed = projectile.velocity.Length(), frame = _firstStep.Value,
			});
		}
		if (Main.GameUpdateCount - _firstStep.Value > NativePropWeaponUse.MatchFrames ||
			projectile.owner >= Main.maxPlayers || projectile.owner < 0) {
			_checkedLaunch = true;
			return;
		}
		Player player = Main.player[projectile.owner];
		if (!player.GetModPlayer<NativePropWeaponUse>().TryUse(projectile.type, _firstStep.Value, _launchPoint, _launchVelocity, out _peer, out _damage))
			return;
		_checkedLaunch = true;
		_shooter = player;
		RuntimeDiagnostics.Observer?.Event("native_prop_mirror_admitted", new {
			projectile.type, projectile.owner, projectile.identity, damage = _damage, frame = Main.GameUpdateCount,
		});
	}

	internal static bool CanStrikeRigidProp(NoitaWorld.Core.Entities.NoitaEntity target, TWorld world, out MortalBehaviour mortal)
	{
		mortal = null;
		if (target is not { Alive: true, Host: null } || target.World != world ||
			target.First<MortalBehaviour>() is not { Armed: true, Dead: false } active)
			return false;
		if (!NaturalPropState.IsWorldOwned(target) &&
			target.First("ExplodeOnDamageComponent", includeDisabled: true) == null &&
			!(target.HasTag("hittable") && !target.HasTag("projectile_player") && !target.HasTag("summon_player") &&
				target.First("GenomeDataComponent", includeDisabled: true)?.S("herd_id") != "player"))
			return false;
		mortal = active;
		return true;
	}

	private static bool IsWorldBody(Body body) => BodyDamage.OwnerOf(body) is { Alive: true, Host: null };
	private static System.Numerics.Vector2 ToNoita(Vector2 world) => new(world.X / NoitaScale.Px, world.Y / NoitaScale.Px);
}

/// <summary>One native use can authorize one matching primary mirror in the same peer session.</summary>
public sealed class NativePropWeaponUse : ModPlayer
{
	internal const uint MatchFrames = 8;
	private readonly record struct Launch(NetworkPeer Peer, uint Frame, int Type, Vector2 Origin, float Speed, int Damage);
	private readonly List<Launch> _launches = new();

	public override void Load() => IL_Player.ItemCheck_Shoot += ObserveShoot;
	public override void Unload() => IL_Player.ItemCheck_Shoot -= ObserveShoot;

	private static void ObserveShoot(ILContext il)
	{
		var cursor = new ILCursor(il);
		int type = -1, speed = -1, damage = -1;
		if (!cursor.TryGotoNext(MoveType.After,
			i => i.MatchLdarg(0), i => i.MatchLdarg(2), i => i.MatchLdloca(out type), i => i.MatchLdloca(out speed),
			i => i.MatchLdloca(out _), i => i.MatchLdloca(out damage), i => i.MatchLdloca(out _), i => i.MatchLdloca(out _),
			i => i.MatchLdsfld(typeof(ItemID.Sets), nameof(ItemID.Sets.gunProj))) ||
			!cursor.TryGotoNext(MoveType.After,
				i => i.MatchLdarg(0), i => i.MatchLdfld<Entity>(nameof(Entity.whoAmI)),
				i => i.MatchLdsfld<Main>(nameof(Main.myPlayer)), i => i.MatchBeq(out _))) {
			NoitaWorldMod.Instance?.Logger.Warn("Natural prop projectile admission could not locate the native server weapon use.");
			return;
		}

		// On the remote branch, the native use passed CanShoot and selected actual ammo. Stat and
		// damage fields in the incoming projectile mirror are never the source of the prop damage.
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[type]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[speed]);
		cursor.Emit(OpCodes.Ldloc, il.Body.Variables[damage]);
		cursor.EmitDelegate<Action<Player, Item, int, float, int>>(Record);
	}

	private static void Record(Player player, Item weapon, int type, float speed, int damage)
	{
		if (Main.netMode != NetmodeID.Server || weapon.type <= ItemID.None || weapon.type >= ItemID.Count ||
			!player.active || player.dead || damage <= 0 || !(speed > 0) || !float.IsFinite(speed) ||
			!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer))
			return;

		// This conversion is in Terraria's owner-only branch after the server has recorded its ammo choice.
		if (weapon.type == ItemID.MoltenFury && type == ProjectileID.WoodenArrowFriendly)
			type = ProjectileID.FireArrow;
		if (!ContentSamples.ProjectilesByType.TryGetValue(type, out var sample) || !NativePropProjectiles.IsStockShot(sample))
			return;

		var launches = player.GetModPlayer<NativePropWeaponUse>()._launches;
		uint frame = Main.GameUpdateCount;
		launches.RemoveAll(launch => frame - launch.Frame > MatchFrames || !ReferenceEquals(launch.Peer, peer));
		if (launches.Count > MatchFrames) return;
		launches.Add(new(peer, frame, type, player.MountedCenter, speed, damage));
		RuntimeDiagnostics.Observer?.Event("native_prop_weapon_use", new {
			weapon = weapon.type, type, speed, damage, frame, player.whoAmI, player.MountedCenter.X, player.MountedCenter.Y,
		});
	}

	internal bool TryUse(int projectileType, uint firstStep, Vector2 origin, Vector2 velocity, out NetworkPeer peer, out int damage)
	{
		peer = null;
		damage = 0;
		if (_launches.Count == 0 || !NetworkSession.Peers.TryGetValue(Player.whoAmI, out var current))
			return false;
		float speed = velocity.Length();
		if (!(speed > 0) || !float.IsFinite(speed))
			return false;
		for (int i = 0; i < _launches.Count; i++) {
			var shot = _launches[i];
			if (shot.Type != projectileType || !ReferenceEquals(shot.Peer, current) || Main.GameUpdateCount - shot.Frame > MatchFrames ||
				(firstStep - shot.Frame > MatchFrames && shot.Frame - firstStep > MatchFrames) ||
				!(Vector2.DistanceSquared(origin, shot.Origin) <= 48f * 48f) ||
				!(Math.Abs(speed - SpawnSpeed(projectileType, velocity / speed, shot.Speed)) < 1f))
				continue;
			_launches.RemoveAt(i);
			peer = current;
			damage = shot.Damage;
			return true;
		}
		return false;
	}

	private static float SpawnSpeed(int type, Vector2 direction, float speed)
	{
		if (ContentSamples.ProjectilesByType[type].aiStyle != ProjAIStyleID.Arrow) return speed;
		// Projectile.NewProjectile clamps arrow and bullet speed per axis before publishing the first mirror.
		Vector2 velocity = direction * speed;
		while (velocity.X is >= 16f or <= -16f || velocity.Y is >= 16f or < -16f)
			velocity *= .97f;
		return velocity.Length();
	}
}
