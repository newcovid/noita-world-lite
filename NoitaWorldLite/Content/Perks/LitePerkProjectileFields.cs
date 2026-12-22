using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkPlayer
{
	private NoitaEntity _perkShield, _contactDamage, _repulsionField, _repulsionParticles;
	private NoitaEntity _slowField, _slowParticles;
	private NoitaEntity _repulsionSector, _eaterSector;
	private NoitaEntity _criticalParticles, _riskyCritical, _dodgeField;
	internal const string CriticalParticlesFile = "data/entities/particles/perks/critical_hit_boost.xml";
	internal const string RiskyCriticalFile = "data/entities/misc/perks/risky_critical.xml";
	internal const string ShieldFile = "data/entities/misc/perks/shield.xml";
	internal const string ContactDamageFile = "data/entities/misc/perks/contact_damage.xml";
	internal const string RepulsionFieldFile = "data/entities/misc/perks/projectile_repulsion_field.xml";
	internal const string RepulsionParticlesFile = "data/entities/particles/perks/projectile_repulsion_field.xml";
	internal const string SlowFieldFile = "data/entities/misc/perks/projectile_slow_field.xml";
	internal const string SlowParticlesFile = "data/entities/particles/perks/projectile_slow_field.xml";
	internal const string RepulsionSectorFile = "data/entities/misc/perks/projectile_repulsion_sector.xml";
	internal const string EaterSectorFile = "data/entities/misc/perks/projectile_eater_sector.xml";
	private float? _shieldEnergy;

	public override void PostUpdate() => UpdateProjectilePerks();
	public override void UpdateDead()
	{
		_equipped.Clear();
		_activePerks.Clear();
		UpdateProjectilePerks();
	}
	public override void SaveData(TagCompound tag) => SaveProjectilePerks(tag);
	public override void LoadData(TagCompound tag) => LoadProjectilePerks(tag);

	private void UpdateProjectilePerks()
	{
		if (!Authority.Write() || TWorld.Instance is not { } world)
			return;
		UpdatePersonalLaser(world);
		bool active = Player is { active: true, dead: false, ghost: false } && !PlayerCessation.IsAbsent(Player);
		bool repulsion = active && Has("PROJECTILE_REPULSION"), slowing = active && Has("PROJECTILE_SLOW_FIELD");
		UpdateAttachedField(world, ref _repulsionField, RepulsionFieldFile, repulsion);
		UpdateAttachedField(world, ref _repulsionParticles, RepulsionParticlesFile, repulsion);
		UpdateAttachedField(world, ref _slowField, SlowFieldFile, slowing);
		UpdateAttachedField(world, ref _slowParticles, SlowParticlesFile, slowing);
		UpdateAttachedField(world, ref _repulsionSector, RepulsionSectorFile, active && Has("PROJECTILE_REPULSION_SECTOR"));
		UpdateAttachedField(world, ref _eaterSector, EaterSectorFile, active && Has("PROJECTILE_EATER_SECTOR"));
		UpdateAttachedField(world, ref _criticalParticles, CriticalParticlesFile, active && Has("CRITICAL_HIT"), afterMotion: false);
		UpdateAttachedField(world, ref _riskyCritical, RiskyCriticalFile, active && Has("RISKY_CRITICAL"), afterMotion: false);
		UpdateAttachedField(world, ref _dodgeField, LitePerkTactics.DodgeFieldFile, active && Player.GetModPlayer<LitePerkTactics>().DodgeReady, afterMotion: false);
		if (_perkShield?.Alive != true && _contactDamage?.Alive != true && !Has("SHIELD") && !Has("CONTACT_DAMAGE"))
			return;
		var wearer = world.PlayerEntity(Player);
		if (_perkShield?.Alive == true && (Player.dead || !Has("SHIELD"))) {
			_shieldEnergy = _perkShield.First<EnergyShieldBehaviour>(true)?.F("energy");
			world.Unload(_perkShield);
			_perkShield = null;
		}
		if (!Player.dead && Has("SHIELD") && _perkShield?.Alive != true) {
			_perkShield = MakeChild(world, wearer, ShieldFile);
			if (_perkShield != null) {
				_perkShield.Tags.Add("lite_perk_shield");
				world.DeferProjectileFieldUntilAfterMotion(_perkShield);
				if (_shieldEnergy is { } charge)
					_perkShield.First<EnergyShieldBehaviour>(true)?.Set("energy", charge);
			}
		}
		if (_contactDamage?.Alive == true && (Player.dead || !Has("CONTACT_DAMAGE"))) {
			world.Unload(_contactDamage);
			_contactDamage = null;
		}
		if (!Player.dead && Has("CONTACT_DAMAGE") && _contactDamage?.Alive != true)
			_contactDamage = MakeChild(world, wearer, ContactDamageFile);
	}

	private void UpdateAttachedField(TWorld world, ref NoitaEntity field, string file, bool enabled, bool afterMotion = true)
	{
		if (field?.World != world)
			field = null;
		if (enabled) {
			if (field?.Alive != true) {
				field = MakeChild(world, world.PlayerEntity(Player), file, entity => {
					// EntityLoad(x, y) makes the native only-position sectors start at the wearer's origin.
					if (file is RepulsionSectorFile or EaterSectorFile)
						entity.First<InheritTransformBehaviour>()?.SetObjectField("Transform", "position.y", 0f);
					if (file == LitePerkTactics.DodgeFieldFile && entity.First<LuaScriptComponent>() is { } dodge)
						dodge.Enabled = false;
				});
				if (afterMotion && field != null)
					world.DeferProjectileFieldUntilAfterMotion(field);
			}
			return;
		}
		if (field?.Alive == true)
			world.Unload(field);
		field = null;
	}

	private static NoitaEntity MakeChild(TWorld world, PlayerProxy wearer, string file, Action<NoitaEntity> prepare = null)
	{
		if (world.Factory.Create(world, file, wearer.X, wearer.Y) is not { } entity)
			return null;
		prepare?.Invoke(entity);
		wearer.AddChild(entity);
		TerrainProtection.Inherit(entity, wearer);
		world.Activate(entity);
		return entity;
	}

	internal static bool CanIntercept(ProjectileBehaviour projectile) =>
		projectile.Shooter is NpcProxy { Npc: { friendly: false, boss: false } } &&
		!projectile.B("never_hit_player") && projectile.TotalDamage() > 0 &&
		!projectile.Entity.HasTag("perk_interception_exempt");

	internal void UpdateOrbit(TWorld world, PlayerProxy wearer)
	{
		if (!Authority.Write())
			return;
		Player.GetModPlayer<LitePerkTactics>().CheckHostProjectileDodge(world);
		if (!Has("ORBIT") || Player is not { active: true, dead: false, ghost: false } || PlayerCessation.IsAbsent(Player))
			return;
		Vector2 origin = InheritTransformBehaviour.NativePlayerPosition(wearer);
		// orbit.lua samples projectile positions and velocities after movement, then reflects the bearing about the normal.
		world.Random.SetSeed(origin.X, origin.Y - world.Frame);
		foreach (var shot in world.InRadiusWithTag(origin.X, origin.Y, 12, "projectile")) {
			if (shot.Wreck || shot.First("ProjectileComponent")?.I("mWhoShot") == wearer.Id)
				continue;
			if (shot is ProjectileProxy hostProxy && !TerrariaProjectileFilter.CanDeflectOrEat(hostProxy.Projectile))
				continue;
			Vec2 velocity = shot.First("VelocityComponent")?.V("mVelocity") ?? default;
			if ((double)velocity.X * velocity.X + (double)velocity.Y * velocity.Y >= 1000 * 1000 || world.Random.Next(1, 2) != 2)
				continue;
			double bearing = Math.Atan2(shot.Y - origin.Y, shot.X - origin.X);
			double reflected = 2 * Math.Atan2(velocity.Y, velocity.X) - bearing - Math.PI;
			float nextX = origin.X + (float)(24 * Math.Cos(reflected));
			float nextY = origin.Y + (float)(24 * Math.Sin(reflected));
			if (shot is ProjectileProxy proxy)
				TerrariaProjectileBridge.TryRelocateOrbit(proxy.Projectile, NoitaScale.ToWorld(nextX, nextY), world.Frame);
			else {
				shot.X = nextX;
				shot.Y = nextY;
			}
		}
	}

	internal void SaveProjectilePerks(TagCompound tag)
	{
		if ((_perkShield?.First<EnergyShieldBehaviour>(true)?.F("energy") ?? _shieldEnergy) is float energy)
			tag["perkShieldEnergy"] = energy;
	}

	internal void LoadProjectilePerks(TagCompound tag)
	{
		_shieldEnergy = tag.ContainsKey("perkShieldEnergy") ? Math.Clamp(tag.GetFloat("perkShieldEnergy"), -100, 1) : null;
	}
}
