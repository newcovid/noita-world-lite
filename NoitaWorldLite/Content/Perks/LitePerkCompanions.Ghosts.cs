using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkCompanions
{
	private const string Angry = "ANGRY_GHOST", Hungry = "HUNGRY_GHOST";
	private const int FedFrames = 300;
	private NoitaEntity _angryGhost, _hungryGhost;
	private NoitaEntity _mealEffect;
	private long _nextEcho, _nextMeal, _fedUntil;
	internal bool HungryBoost => Has(Hungry) && TWorld.Instance is { } world && world.Frame < _fedUntil;

	private void UpdateGhosts(TWorld world)
	{
		UpdateGhost(world, Angry, "angry_ghost.xml", "angry_ghost_memory.lua", ref _angryGhost);
		UpdateGhost(world, Hungry, "hungry_ghost.xml", "hungry_ghost_eat.lua", ref _hungryGhost);
		if (_hungryGhost?.Alive == true && world.Frame >= _nextMeal)
			TryEat(world);
		if (_hungryGhost?.Alive == true && _mealEffect?.Alive != true && world.Frame < _fedUntil)
			ProjectMealEffect(world);
	}

	private void UpdateGhost(TWorld world, string perk, string xml, string replacedScript, ref NoitaEntity ghost)
	{
		if (!Has(perk)) {
			if (ghost?.Alive == true) world.Unload(ghost);
			ghost = null;
			return;
		}
		if (ghost?.Alive == true) return;
		NoitaEntity parent = world.PlayerEntity(Player);
		ghost = world.Factory.Create(world, NativePerks + xml, parent.X, parent.Y - 10);
		if (ghost == null) return;
		foreach (NoitaComponent script in ghost.Components)
			if (script.TypeName == "LuaComponent" && script.S("script_source_file").EndsWith(replacedScript, StringComparison.Ordinal))
				script.Enabled = false;
		parent.AddChild(ghost);
		world.Activate(ghost);
	}

	internal void Echo(TWorld world, IReadOnlyList<NoitaEntity> roots, Vector2 direction)
	{
		if (!Authority.Write() || !Has(Angry) || _angryGhost?.Alive != true || world.Frame < _nextEcho) return;
		NoitaEntity owner = world.PlayerEntity(Player);
		foreach (NoitaEntity source in roots) {
			if (source.First<ProjectileBehaviour>() is not { Shooter: var shooter, Shot: { } shot } || shooter != owner ||
				!LitePerkPlayer.CanCopy(shot) || source.HasTag("lite_perk_companion") ||
				world.Factory.Create(world, shot.EntityFile, _angryGhost.X, _angryGhost.Y) is not { } echo) continue;
			_nextEcho = world.Frame + 24;
			echo.Tags.Add("lite_perk_companion");
			world.ShootProjectile(owner, echo.X, echo.Y, echo.X + direction.X, echo.Y + direction.Y, echo);
			if (echo.First<VelocityBehaviour>() is { } velocity) velocity.Velocity = direction * Main.rand.Next(550, 751);
			world.Activate(echo);
			return;
		}
	}

	private void TryEat(TWorld world)
	{
		if (!Authority.Write())
			return;
		const float radius = 12;
		foreach (NoitaEntity shot in world.InRadiusWithTag(_hungryGhost.X, _hungryGhost.Y, radius, "projectile")) {
			if (shot.Dying || shot.Host != null ||
				shot.First<ProjectileBehaviour>() is not { Shooter: NpcProxy { Npc: { friendly: false } } } projectile ||
				projectile.Shot?.Payload != null || projectile.B("never_hit_player") || projectile.OF("damage_by_type", "healing") > 0 ||
				projectile.OF("config_explosion", "explosion_radius") > 32 || shot.HasTag("black_hole")) continue;
			Fed(world, shot.X, shot.Y);
			// Swallow without executing death effects, explosive payloads or callbacks.
			world.Unload(shot);
			return;
		}
		Vector2 at = NoitaScale.ToWorld(_hungryGhost);
		float maxDistSq = radius * radius * NoitaScale.Px * NoitaScale.Px;
		foreach (Projectile projectile in Main.ActiveProjectiles) {
			if (!projectile.hostile || projectile.friendly || !TerrariaProjectileFilter.CanDeflectOrEat(projectile) ||
				Vector2.DistanceSquared(at, projectile.Center) > maxDistSq) continue;
			Fed(world, projectile.Center.X / NoitaScale.Px, projectile.Center.Y / NoitaScale.Px);
			projectile.active = false;
			projectile.netUpdate = true;
			if (Main.netMode == NetmodeID.Server)
				NetMessage.SendData(MessageID.KillProjectile, -1, -1, null, projectile.identity, projectile.owner);
			return;
		}
	}

	private void Fed(TWorld world, float x, float y)
	{
		_nextMeal = world.Frame + 160;
		_fedUntil = world.Frame + FedFrames;
		if (_mealEffect?.Alive == true) world.Unload(_mealEffect);
		ProjectMealEffect(world);
		world.Spawn("data/entities/particles/poof_yellow_tiny.xml", x, y);
	}

	private void ProjectMealEffect(TWorld world)
	{
		_mealEffect = world.SpawnRestored(DirectStatusProjection.HungryGhostFile, _hungryGhost.X, _hungryGhost.Y, effect => {
			effect.First<LifetimeBehaviour>()?.Set("lifetime", (int)(_fedUntil - world.Frame));
			_hungryGhost.AddChild(effect);
		});
	}

	private void ClearGhosts()
	{
		if (_angryGhost?.Alive == true) _angryGhost.World?.Unload(_angryGhost);
		if (_hungryGhost?.Alive == true) _hungryGhost.World?.Unload(_hungryGhost);
		_angryGhost = _hungryGhost = _mealEffect = null;
		_nextEcho = _nextMeal = _fedUntil = 0;
	}
}
