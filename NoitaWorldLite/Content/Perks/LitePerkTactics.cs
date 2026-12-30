using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed class LitePerkTactics : ModPlayer
{
	private const int DodgeCooldown = 130;
	private const string DefaultRetaliationBullet = "data/entities/projectiles/deck/light_bullet.xml";
	internal const string DodgeFieldFile = "data/entities/misc/perks/teleportitis_dodge.xml";
	private int _teleportDelay, _dodgeDelay, _tentacleDelay, _bulletDelay;

	private bool Wears(string id) => Player.GetModPlayer<LitePerkPlayer>().Has(id);
	internal bool Hidden => !Player.dead && Wears("INVISIBILITY") && Player.GetModPlayer<WitchPlayer>().AuthoritativeSpriteInvisible;

	internal bool DodgeReady => _dodgeDelay == 0 && Wears("TELEPORTITIS_DODGE");

	internal void Expose() => Player.GetModPlayer<WitchPlayer>().RevealSprite();

	public override void PostUpdate()
	{
		if (_teleportDelay > 0) _teleportDelay--;
		if (_dodgeDelay > 0) _dodgeDelay--;
		if (_tentacleDelay > 0) _tentacleDelay--;
		if (_bulletDelay > 0) _bulletDelay--;
		if (Authority.Write() && DodgeReady && TWorld.Instance is { } world &&
			Player is { active: true, dead: false, ghost: false } && !PlayerCessation.IsAbsent(Player))
			CheckHostProjectileDodge(world);
	}

	public override void PostUpdateEquips()
	{
		if (Hidden) Player.invis = true;
	}

	internal static void OnKick(Player player, Vector2 origin, Vector2 direction) => player.GetModPlayer<LitePerkTactics>().Expose();

	public override void OnHurt(Player.HurtInfo info)
	{
		if (info.Damage <= 0 || !Authority.Write() || Player.dead)
			return;
		Expose();
		if (!info.PvP) Retaliate(Damage.HurtSource, info.DamageSource);
		OnNativeHealthLoss();
	}

	internal void OnNativeHealthLoss()
	{
		if (Player.dead || !Wears("TELEPORTITIS") || _teleportDelay > 0)
			return;
		_teleportDelay = EnemyPerkEffects.TeleportitisCooldown();
		Player.GetModPlayer<NoitaEffectsPlayer>().Teleport("TELEPORTITIS", EffectTeleport.Rule.Default, InCurrentEncounter);
	}

	internal void Retaliate(NoitaEntity source, PlayerDeathReason reason = null)
	{
		if (TWorld.Instance is not { } world || !Wears("REVENGE_TENTACLE") && !Wears("REVENGE_BULLET"))
			return;
		var incoming = source?.Root.First<ProjectileBehaviour>();
		NoitaEntity opponent = incoming?.Shooter?.Root ?? source?.Root;
		int index = reason?.SourceNPCIndex ?? -1;
		if (opponent == null && index >= 0 && index < Main.maxNPCs && Main.npc[index].active)
			opponent = world.NpcEntity(Main.npc[index]);
		if (opponent is NpcProxy { Npc.friendly: false } && Damage.OwnerOf(source) == null) {
			var wearer = world.PlayerEntity(Player);
			if (_tentacleDelay == 0 && Wears("REVENGE_TENTACLE")) {
				_tentacleDelay = 2;
				FireRetaliation(world, wearer, opponent.X, opponent.Y, VerletPhysicsBehaviour.RevengeTentacle, spread: 5, damage: 1);
			}
			if (_bulletDelay == 0 && Wears("REVENGE_BULLET") && incoming != null &&
				LitePerkPlayer.CanIntercept(incoming) && incoming.Shot?.Payload == null && incoming.F("damage") > 0 &&
				incoming.OF("config_explosion", "damage") == 0 && incoming.F("damage_world") == 0 &&
				source.Root.Components.Find(c => c.Enabled && c.TypeName == "VariableStorageComponent" && c.S("name") == "projectile_file")?.S("value_string") is { } file &&
				file.StartsWith("data/entities/projectiles/", StringComparison.Ordinal)) {
				_bulletDelay = 2;
				FireRetaliation(world, wearer, opponent.X, opponent.Y, file, spread: 2, damage: 2);
			}
			return;
		}
		if (source != null || reason == null)
			return;
		int projIdx = reason.SourceProjectileLocalIndex;
		if ((uint)projIdx >= Main.maxProjectiles)
			return;
		Projectile hostShot = Main.projectile[projIdx];
		if (!hostShot.active || !hostShot.hostile || hostShot.friendly)
			return;
		NpcProxy target = FindNearestHostileNpc(world, Player.Center);
		Vector2 aimWorld = target != null
			? NoitaScale.ToWorld(target)
			: (Vector2.DistanceSquared(hostShot.Center, Player.Center) >= 1f
				? hostShot.Center
				: (hostShot.velocity != Vector2.Zero ? Player.Center - hostShot.velocity * 10f : Player.Center + Vector2.UnitX * 64f));
		Vector2 aimNoita = NoitaScale.FromWorld(aimWorld);
		var playerProxy = world.PlayerEntity(Player);
		if (_tentacleDelay == 0 && Wears("REVENGE_TENTACLE")) {
			_tentacleDelay = 2;
			FireRetaliation(world, playerProxy, aimNoita.X, aimNoita.Y, VerletPhysicsBehaviour.RevengeTentacle, spread: 5, damage: 1);
		}
		if (_bulletDelay == 0 && Wears("REVENGE_BULLET")) {
			_bulletDelay = 2;
			FireRetaliation(world, playerProxy, aimNoita.X, aimNoita.Y, DefaultRetaliationBullet, spread: 2, damage: 2f);
		}
	}

	private static NpcProxy FindNearestHostileNpc(TWorld world, Vector2 fromWorld)
	{
		NPC best = null;
		float bestSq = 640f * 640f;
		foreach (NPC npc in Main.ActiveNPCs) {
			if (TWorld.IsTargetProxy(npc) || npc.friendly || npc.townNPC || npc.CountsAsACritter || npc.dontTakeDamage || npc.life <= 0)
				continue;
			float distSq = Vector2.DistanceSquared(npc.Center, fromWorld);
			if (distSq < bestSq) {
				bestSq = distSq;
				best = npc;
			}
		}
		return best != null ? world.NpcEntity(best) : null;
	}

	private static void FireRetaliation(TWorld world, PlayerProxy wearer, float targetX, float targetY, string file, int spread, float damage)
	{
		Vector2 origin = InheritTransformBehaviour.NativePlayerPosition(wearer);
		if (world.Factory.Create(world, file, origin.X, origin.Y) is not { } shot)
			return;
		world.Random.SetSeed(world.Frame, origin.X + origin.Y + wearer.Id);
		world.Random.Next(1, 360);
		float angle = MathF.Atan2(targetY - origin.Y, targetX - origin.X) - MathHelper.ToRadians(world.Random.Next(-spread, spread));
		Vector2 velocity = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * 900;
		TerrainProtection.Inherit(shot, wearer);
		world.ShootProjectile(wearer, origin.X, origin.Y, origin.X + velocity.X, origin.Y + velocity.Y, shot);
		if (shot.First<VelocityBehaviour>(true) is { } motion)
			motion.Velocity = velocity;
		if (shot.First<ProjectileBehaviour>() is { } projectile)
			projectile.Set("damage", projectile.F("damage") * damage);
		world.Activate(shot);
	}

	internal void CheckHostProjectileDodge(TWorld world)
	{
		if (!Authority.Write() || !DodgeReady || world == null ||
			Player is not { active: true, dead: false, ghost: false } || PlayerCessation.IsAbsent(Player))
			return;
		Vector2 body = InheritTransformBehaviour.NativePlayerPosition(Player) * NoitaScale.Px;
		Vector2 sensorOrigin = body - new Vector2(0, 4 * NoitaScale.Px);
		float sensor = 20 * NoitaScale.Px;
		float sensorSq = sensor * sensor;
		foreach (NoitaEntity entity in world.InRadiusWithTag(sensorOrigin.X / NoitaScale.Px, sensorOrigin.Y / NoitaScale.Px, 40f, "projectile")) {
			if (entity is not ProjectileProxy { Alive: true } proxy)
				continue;
			Projectile p = proxy.Projectile;
			if (!p.hostile || p.friendly || !TerrariaProjectileFilter.CanDeflectOrEat(p))
				continue;
			Vector2 toPlayer = sensorOrigin - p.Center;
			if (Vector2.Dot(p.velocity, toPlayer) <= 0f)
				continue;
			Vector2 next = p.Center + p.velocity;
			if (Vector2.DistanceSquared(sensorOrigin, next) <= sensorSq) {
				TryDodge(next);
				if (!DodgeReady)
					return;
			}
			else if (Vector2.DistanceSquared(sensorOrigin, p.Center) <= sensorSq) {
				TryDodge(p.Center);
				if (!DodgeReady)
					return;
			}
		}
	}

	internal void TryDodge(Vector2 next)
	{
		Vector2 body = InheritTransformBehaviour.NativePlayerPosition(Player) * NoitaScale.Px;
		Vector2 sensorOrigin = body - new Vector2(0, 4 * NoitaScale.Px);
		float sensor = 20 * NoitaScale.Px;
		if (Vector2.DistanceSquared(sensorOrigin, next) > sensor * sensor)
			return;
		Vector2 aim = PlayerAim.Of(Player) - Player.Center;
		if (aim.LengthSquared() < 1)
			aim = new Vector2(Player.direction, 0);
		aim.Normalize();
		Vector2 lateral = aim.X == 0 ? aim : new Vector2(aim.Y, -aim.X) * Math.Sign(aim.X);
		TileRay.Cast(sensorOrigin, sensorOrigin + lateral * (90 * NoitaScale.Px), out Vector2 clipped, out _, out _, pixels: true);
		float distance = Math.Max(0, Vector2.Distance(sensorOrigin, clipped) - 20 * NoitaScale.Px);
		Vector2 destination = sensorOrigin + lateral * distance;
		Vector2 centre = Player.Center + destination - body;
		_dodgeDelay = DodgeCooldown;
		// The host's protected terrain stays in place. Require room for the full character at the ray endpoint.
		if (distance > 0 && InCurrentEncounter(centre) && EffectTeleports.Clear(centre.X / NoitaScale.Px, centre.Y / NoitaScale.Px, Player.width, Player.height))
			Player.GetModPlayer<NoitaEffectsPlayer>().MoveThroughTeleport(sensorOrigin / NoitaScale.Px, destination / NoitaScale.Px, centre,
				TeleportationStyleID.DebugTeleport, flash: false);
	}

	private bool InCurrentEncounter(Vector2 centre)
	{
		const float encounterRange = 1600;
		foreach (NPC npc in Main.ActiveNPCs)
			if (npc.boss && Vector2.DistanceSquared(npc.Center, Player.Center) < encounterRange * encounterRange &&
				Vector2.DistanceSquared(npc.Center, centre) >= encounterRange * encounterRange)
				return false;
		return true;
	}

	public override void SaveData(TagCompound tag)
	{
		if (_teleportDelay > 0) tag["teleportDelay"] = _teleportDelay;
		if (_dodgeDelay > 0) tag["dodgeDelay"] = _dodgeDelay;
		if (_tentacleDelay > 0) tag["tentacleDelay"] = _tentacleDelay;
		if (_bulletDelay > 0) tag["bulletDelay"] = _bulletDelay;
	}

	public override void LoadData(TagCompound tag)
	{
		_teleportDelay = Math.Clamp(tag.GetInt("teleportDelay"), 0, EnemyPerkEffects.TeleportitisCooldown());
		_dodgeDelay = Math.Clamp(tag.GetInt("dodgeDelay"), 0, DodgeCooldown);
		_tentacleDelay = Math.Clamp(tag.GetInt("tentacleDelay"), 0, 2);
		_bulletDelay = Math.Clamp(tag.GetInt("bulletDelay"), 0, 2);
	}
}

public sealed class PerkKickEffects : ModSystem
{
	public override void Load()
	{
		LitePerkMovement.Kicked += LitePerkTactics.OnKick;
		LitePerkMovement.Kicked += PerkArtifact.TryKick;
	}

	public override void Unload()
	{
		LitePerkMovement.Kicked -= LitePerkTactics.OnKick;
		LitePerkMovement.Kicked -= PerkArtifact.TryKick;
	}
}
