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

/// <summary>Player weapon projectiles, minions, sentries, and whips can strike natural and summoned rigid props.</summary>
public sealed class NativePropProjectiles : GlobalProjectile
{
	public override bool InstancePerEntity => true;

	private Player _shooter;
	private NetworkPeer _peer;
	private int _damage;
	private uint? _firstStep;
	private Vector2 _launchPoint, _launchVelocity, _lastPosition, _lastVelocity;
	private bool _checkedLaunch, _authorized, _authorizedFromWeaponUse, _hitCheckedThisStep;
	private readonly Dictionary<int, ulong> _cooldownUntilByEntityId = new();

	public override void Load() => On_Projectile.HandleMovement += Move;
	public override void Unload() => On_Projectile.HandleMovement -= Move;

	public override bool AppliesToEntity(Projectile projectile, bool lateInstantiation) =>
		lateInstantiation && IsEligiblePropProjectile(projectile);

	internal static bool IsEligiblePropProjectile(Projectile projectile)
	{
		if (projectile == null || projectile.type <= ProjectileID.None || !projectile.friendly || projectile.hostile)
			return false;
		if (projectile.npcProj && !projectile.minion && !projectile.sentry)
			return false;
		if (projectile.bobber || TerrariaProjectileFilter.IsWorldFallingBlock(projectile))
			return false;
		int type = projectile.type;
		if ((uint)type < (uint)Main.projPet.Length && Main.projPet[type])
			return false;
		if ((uint)type < (uint)Main.projHook.Length && Main.projHook[type])
			return false;
		return true;
	}

	private static bool IsCompanionOrWhip(Projectile projectile) =>
		projectile.minion || projectile.sentry ||
		((uint)projectile.type < (uint)ProjectileID.Sets.IsAWhip.Length && ProjectileID.Sets.IsAWhip[projectile.type]);

	private static int ServerDamageCap(Projectile projectile, Player owner)
	{
		int heldCap = Math.Max(64, owner.GetWeaponDamage(owner.HeldItem) * 8);
		if (projectile.minion || projectile.sentry) {
			int summonCap = (int)Math.Ceiling(owner.GetTotalDamage(DamageClass.Summon).ApplyTo(120)) * 8;
			return Math.Max(heldCap, summonCap);
		}
		return heldCap;
	}

	public override void SetDefaults(Projectile entity)
	{
		_shooter = null;
		_peer = null;
		_damage = 0;
		_firstStep = null;
		_launchPoint = default;
		_launchVelocity = default;
		_lastPosition = default;
		_lastVelocity = default;
		_checkedLaunch = false;
		_authorized = false;
		_authorizedFromWeaponUse = false;
		_hitCheckedThisStep = false;
		_cooldownUntilByEntityId.Clear();
	}

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !IsEligiblePropProjectile(projectile))
			return;
		if (projectile.owner is < 0 or >= Main.maxPlayers)
			return;
		Player owner = Main.player[projectile.owner];
		if (owner is not { active: true })
			return;

		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (source is EntitySource_ItemUse { Entity: Player usePlayer } && usePlayer.whoAmI == projectile.owner ||
				source is EntitySource_Parent { Entity: Player parentPlayer } && parentPlayer.whoAmI == projectile.owner ||
				source is EntitySource_Parent { Entity: Projectile parentShot } &&
				parentShot.TryGetGlobalProjectile<NativePropProjectiles>(out var parentProp) &&
				parentProp._authorized && parentProp._shooter == owner) {
				_shooter = owner;
				_damage = projectile.damage;
				_authorized = true;
			}
			return;
		}

		// Server-side child spawned from an already authorized parent projectile.
		if (source is EntitySource_Parent { Entity: Projectile serverParent } &&
			serverParent.TryGetGlobalProjectile<NativePropProjectiles>(out var serverParentProp) &&
			serverParentProp._authorized && serverParentProp._shooter == owner &&
			NetworkSession.Peers.TryGetValue(owner.whoAmI, out var peer) &&
			WorldReplication.InteractionReady(peer)) {
			int cap = ServerDamageCap(projectile, owner);
			if (projectile.damage > 0 && projectile.damage <= cap) {
				_shooter = owner;
				_peer = peer;
				_damage = projectile.damage;
				_authorized = true;
				_checkedLaunch = true;
			}
		}
	}

	public override void AI(Projectile projectile)
	{
		_hitCheckedThisStep = false;
		if (Main.netMode != NetmodeID.MultiplayerClient && projectile.active && IsEligiblePropProjectile(projectile))
			EnsurePropShooter(projectile, projectile.Center);
	}

	public override void PostAI(Projectile projectile)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !projectile.active || _hitCheckedThisStep ||
			!IsEligiblePropProjectile(projectile))
			return;
		_hitCheckedThisStep = true;
		if (!EnsurePropShooter(projectile, projectile.Center))
			return;
		StrikeProps(projectile, projectile.Center, projectile.velocity);
	}

	private static void Move(On_Projectile.orig_HandleMovement original, Projectile projectile, Vector2 wetVelocity,
		out int width, out int height)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !projectile.active || !IsEligiblePropProjectile(projectile) ||
			!projectile.TryGetGlobalProjectile<NativePropProjectiles>(out var flight)) {
			original(projectile, wetVelocity, out width, out height);
			return;
		}
		Vector2 from = projectile.Center;
		Vector2 velocity = projectile.velocity;
		flight.EnsurePropShooter(projectile, from);
		original(projectile, wetVelocity, out width, out height);
		flight._hitCheckedThisStep = true;
		if (!flight._checkedLaunch || flight._damage > 0) {
			flight._lastPosition = projectile.Center;
			flight._lastVelocity = projectile.velocity;
		}
		if (flight.EnsurePropShooter(projectile, projectile.Center))
			flight.StrikeProps(projectile, from, velocity);
	}

	private bool EnsurePropShooter(Projectile projectile, Vector2 currentCenter)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !projectile.active || !IsEligiblePropProjectile(projectile))
			return false;
		if (projectile.owner is < 0 or >= Main.maxPlayers)
			return false;
		Player owner = Main.player[projectile.owner];
		if (owner is not { active: true, dead: false, ghost: false })
			return false;

		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (!_authorized) {
				_shooter = owner;
				_damage = projectile.damage;
				_authorized = true;
			}
			else if (projectile.damage > 0) {
				_damage = projectile.damage;
			}
			return _damage > 0;
		}

		if (!NetworkSession.Peers.TryGetValue(owner.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer)) {
			_damage = 0;
			return false;
		}

		if (!_authorized) {
			ObserveMirror(projectile, currentCenter);
			if (!_authorized && IsCompanionOrWhip(projectile)) {
				int cap = ServerDamageCap(projectile, owner);
				if (projectile.damage > 0 && projectile.damage <= cap) {
					_shooter = owner;
					_peer = peer;
					_damage = projectile.damage;
					_authorized = true;
					_checkedLaunch = true;
				}
			}
		}
		else {
			if (!ReferenceEquals(_peer, peer) || _shooter != owner) {
				_authorized = false;
				_damage = 0;
				return false;
			}
			if (!_authorizedFromWeaponUse) {
				int cap = ServerDamageCap(projectile, owner);
				if (projectile.damage <= 0 || projectile.damage > cap) {
					_damage = 0;
					return false;
				}
				_damage = projectile.damage;
			}
		}
		return _authorized && _damage > 0;
	}

	private readonly record struct PropHitCandidate(
		NoitaWorld.Core.Entities.NoitaEntity Target,
		MortalBehaviour Mortal,
		Vector2 AtNoita,
		float DistSq,
		bool PushBody);

	private void StrikeProps(Projectile projectile, Vector2 from, Vector2 velocity)
	{
		if (!projectile.active || projectile.penetrate == 0 || !_authorized || _damage <= 0 ||
			_shooter is not { active: true } shooter || projectile.owner != shooter.whoAmI ||
			TWorld.Instance is not { } world)
			return;

		Rectangle projBox = projectile.Hitbox;
		Rectangle queryWorld = projBox;
		bool moving = from != projectile.Center;
		if (moving) {
			Rectangle fromBox = new(
				(int)(from.X - projectile.width * 0.5f),
				(int)(from.Y - projectile.height * 0.5f),
				Math.Max(1, projectile.width),
				Math.Max(1, projectile.height));
			queryWorld = Rectangle.Union(queryWorld, fromBox);
		}
		int fluff = (uint)projectile.type < (uint)ProjectileID.Sets.DrawScreenCheckFluff.Length
			? ProjectileID.Sets.DrawScreenCheckFluff[projectile.type]
			: 0;
		bool isWhip = (uint)projectile.type < (uint)ProjectileID.Sets.IsAWhip.Length &&
			ProjectileID.Sets.IsAWhip[projectile.type];
		bool extendedCollision = isWhip || fluff > 0 || (projectile.ModProjectile != null && !moving);
		if (isWhip && projectile.WhipPointsForCollision is { Count: > 0 } whipPoints) {
			int minX = queryWorld.Left, maxX = queryWorld.Right, minY = queryWorld.Top, maxY = queryWorld.Bottom;
			for (int i = 0; i < whipPoints.Count; i++) {
				Point pt = whipPoints[i].ToPoint();
				if (pt.X - 32 < minX) minX = pt.X - 32;
				if (pt.X + 32 > maxX) maxX = pt.X + 32;
				if (pt.Y - 32 < minY) minY = pt.Y - 32;
				if (pt.Y + 32 > maxY) maxY = pt.Y + 32;
			}
			queryWorld = new Rectangle(minX, minY, maxX - minX, maxY - minY);
		}
		else if (extendedCollision && !isWhip) {
			int pad = fluff > 0 ? Math.Min(fluff, 2400) : 1600;
			queryWorld.Inflate(pad, pad);
		}

		float scale = NoitaScale.Px;
		int halfW = Math.Max(0, projectile.width / 2);
		int halfH = Math.Max(0, projectile.height / 2);
		Point fromPt = from.ToPoint();
		ulong now = Main.GameUpdateCount;
		if (_cooldownUntilByEntityId.Count > 16)
			PruneExpiredCooldowns(now);

		List<PropHitCandidate> hits = null;
		HashSet<int> seenIds = null;

		bool OverlapsTarget(Rectangle targetRect, out Vector2 contactWorld)
		{
			bool? modColliding = ProjectileLoader.Colliding(projectile, projBox, targetRect);
			if (modColliding == false) {
				contactWorld = default;
				return false;
			}
			if (modColliding == true || projectile.Colliding(projBox, targetRect)) {
				contactWorld = new Vector2(
					Math.Clamp(projectile.Center.X, targetRect.Left, targetRect.Right),
					Math.Clamp(projectile.Center.Y, targetRect.Top, targetRect.Bottom));
				return true;
			}
			if (moving) {
				Rectangle inflated = targetRect;
				inflated.Inflate(halfW, halfH);
				if (inflated.Contains(fromPt)) {
					contactWorld = new Vector2(
						Math.Clamp(from.X, targetRect.Left, targetRect.Right),
						Math.Clamp(from.Y, targetRect.Top, targetRect.Bottom));
					return true;
				}
				float t = TileRay.SegmentBox(from, projectile.Center, inflated);
				if (t >= 0f) {
					Vector2 along = Vector2.Lerp(from, projectile.Center, t);
					contactWorld = new Vector2(
						Math.Clamp(along.X, targetRect.Left, targetRect.Right),
						Math.Clamp(along.Y, targetRect.Top, targetRect.Bottom));
					return true;
				}
			}
			contactWorld = default;
			return false;
		}

		if (PhysicsSystem.World is { OwnedBodies.Count: > 0 } physics) {
			foreach (var (body, left, top, right, bottom) in physics.BoxesNear(
				queryWorld.Left / scale, queryWorld.Top / scale,
				queryWorld.Right / scale, queryWorld.Bottom / scale, includePassThrough: true)) {
				NoitaWorld.Core.Entities.NoitaEntity bodyTarget = BodyDamage.OwnerOf(body);
				if (!CanStrikeRigidProp(bodyTarget, world, out var bodyMortal))
					continue;
				if (_cooldownUntilByEntityId.TryGetValue(bodyTarget.Id, out ulong until) && now < until)
					continue;
				if (seenIds != null && seenIds.Contains(bodyTarget.Id))
					continue;

				int rx = (int)MathF.Floor(left * scale);
				int ry = (int)MathF.Floor(top * scale);
				int rw = Math.Max(1, (int)MathF.Ceiling(right * scale) - rx);
				int rh = Math.Max(1, (int)MathF.Ceiling(bottom * scale) - ry);
				Rectangle targetRect = new(rx, ry, rw, rh);
				if (!OverlapsTarget(targetRect, out Vector2 contactWorld))
					continue;

				(seenIds ??= new()).Add(bodyTarget.Id);
				Vector2 atNoita = NoitaScale.FromWorld(contactWorld);
				float distSq = Vector2.DistanceSquared(from, contactWorld);
				(hits ??= new()).Add(new(bodyTarget, bodyMortal, atNoita, distSq, PushBody: true));
			}
		}

		foreach (var box in world.Hitboxes) {
			if (!box.Enabled || !CanStrikeRigidProp(box.Entity, world, out var boxMortal))
				continue;
			if (_cooldownUntilByEntityId.TryGetValue(box.Entity.Id, out ulong until) && now < until)
				continue;
			if (seenIds != null && seenIds.Contains(box.Entity.Id))
				continue;

			TileRay.HitboxBounds(box.Entity, box, out Vector2 minNoita, out Vector2 maxNoita);
			int rx = (int)MathF.Floor(minNoita.X * scale);
			int ry = (int)MathF.Floor(minNoita.Y * scale);
			int rw = Math.Max(1, (int)MathF.Ceiling(maxNoita.X * scale) - rx);
			int rh = Math.Max(1, (int)MathF.Ceiling(maxNoita.Y * scale) - ry);
			Rectangle targetRect = new(rx, ry, rw, rh);
			if (!queryWorld.Intersects(targetRect) && !isWhip)
				continue;
			if (!OverlapsTarget(targetRect, out Vector2 contactWorld))
				continue;

			(seenIds ??= new()).Add(box.Entity.Id);
			Vector2 atNoita = NoitaScale.FromWorld(contactWorld);
			float distSq = Vector2.DistanceSquared(from, contactWorld);
			(hits ??= new()).Add(new(box.Entity, boxMortal, atNoita, distSq, PushBody: false));
		}

		if (hits == null || hits.Count == 0)
			return;
		if (hits.Count > 1)
			hits.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

		int cooldown = projectile.usesLocalNPCImmunity ? projectile.localNPCHitCooldown
			: projectile.usesIDStaticNPCImmunity ? projectile.idStaticNPCHitCooldown
			: 10;
		ulong nextCooldown = cooldown < 0 ? ulong.MaxValue : now + (uint)Math.Max(1, cooldown);

		for (int i = 0; i < hits.Count; i++) {
			PropHitCandidate hit = hits[i];
			if (hit.Mortal.Dead || !hit.Target.Alive)
				continue;
			_cooldownUntilByEntityId[hit.Target.Id] = nextCooldown;

			RuntimeDiagnostics.Observer?.Event("native_prop_projectile_hit", new {
				projectile.type, projectile.owner, projectile.identity, hit.Target.FilePath, hit.Target.PersistentId,
				damage = _damage, hit.AtNoita.X, hit.AtNoita.Y, frame = Main.GameUpdateCount,
			});
			hit.Mortal.TakeDamage(_damage / Balance.NoitaDamageUnit, world.PlayerEntity(shooter), at: hit.AtNoita);
			Vector2 impact = NoitaScale.ToWorld(hit.AtNoita.X, hit.AtNoita.Y);
			if (hit.PushBody)
				BodyDamage.Push(hit.Target, impact, velocity / (NoitaScale.Px * NoitaScale.Dt), coeff: 300f, mass: .05f);

			if (projectile.penetrate > 0 && !projectile.minion && !projectile.sentry &&
				!((uint)projectile.type < (uint)ProjectileID.Sets.IsAWhip.Length && ProjectileID.Sets.IsAWhip[projectile.type])) {
				projectile.penetrate--;
				if (projectile.penetrate == 0) {
					projectile.Center = impact;
					if (Main.netMode == NetmodeID.Server)
						NetMessage.SendData(MessageID.KillProjectile, number: projectile.identity, number2: projectile.owner);
					projectile.Kill();
					break;
				}
			}
		}
	}

	private void PruneExpiredCooldowns(ulong now)
	{
		List<int> expired = null;
		foreach (var kvp in _cooldownUntilByEntityId) {
			if (kvp.Value != ulong.MaxValue && kvp.Value <= now)
				(expired ??= new()).Add(kvp.Key);
		}
		if (expired != null) {
			for (int i = 0; i < expired.Count; i++)
				_cooldownUntilByEntityId.Remove(expired[i]);
		}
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
			_lastPosition = from;
			_lastVelocity = projectile.velocity;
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
		_authorized = true;
		_authorizedFromWeaponUse = true;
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
		if (Main.netMode != NetmodeID.Server || weapon.type <= ItemID.None ||
			!player.active || player.dead || damage <= 0 || !(speed > 0) || !float.IsFinite(speed) ||
			!NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) || !WorldReplication.InteractionReady(peer))
			return;

		// This conversion is in Terraria's owner-only branch after the server has recorded its ammo choice.
		if (weapon.type == ItemID.MoltenFury && type == ProjectileID.WoodenArrowFriendly)
			type = ProjectileID.FireArrow;
		if (!ContentSamples.ProjectilesByType.TryGetValue(type, out var sample) || !NativePropProjectiles.IsEligiblePropProjectile(sample))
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
		if (!ContentSamples.ProjectilesByType.TryGetValue(type, out var sample) || sample.aiStyle != ProjAIStyleID.Arrow)
			return speed;
		// Projectile.NewProjectile clamps arrow and bullet speed per axis before publishing the first mirror.
		Vector2 velocity = direction * speed;
		while (velocity.X is >= 16f or <= -16f || velocity.Y is >= 16f or < -16f)
			velocity *= .97f;
		return velocity.Length();
	}
}
