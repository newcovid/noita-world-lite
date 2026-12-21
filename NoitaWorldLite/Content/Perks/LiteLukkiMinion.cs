using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

public sealed class LiteLukkiMinionBuff : ModBuff
{
	public override string Texture => "Terraria/Images/Buff_17";
	public override LocalizedText DisplayName => NoitaRuntime.LiveText(ModIdentity.LivePrefix + "Buffs.LukkiMinion.DisplayName",
		() => NoitaRuntime.T("$perk_lukki_minion"), "Lukki Minion");
	public override LocalizedText Description => NoitaRuntime.LiveText(ModIdentity.LivePrefix + "Buffs.LukkiMinion.Description",
		() => NoitaRuntime.T("$perkdesc_lukki_minion"), "Your Lukki minion fights alongside you.");
	public override void SetStaticDefaults()
	{
		Main.buffNoSave[Type] = true;
		Main.buffNoTimeDisplay[Type] = true;
		if (NoitaRuntime.Texture2x("data/ui_gfx/perk_icons/lukki_minion.png") is { } icon) TextureAssets.Buff[Type] = icon;
	}
	public override void Update(Player player, ref int buffIndex)
	{
		if (player.ownedProjectileCounts[ModContent.ProjectileType<LiteLukkiMinion>()] > 0)
			player.buffTime[buffIndex] = 18000;
	}
}

/// <summary>Terraria owns the slot and minion selection. The server owns the original Noita body and damage area.</summary>
public sealed class LiteLukkiMinion : ModProjectile
{
	private const string NativeFile = "data/entities/misc/perks/lukki_minion.xml";
	private const string NativeAreaTag = "lite_lukki_minion";
	private NoitaEntity _actor;
	private int _noBuffFrames;
	public override string Texture => "Terraria/Images/Projectile_1";
	public override LocalizedText DisplayName => NoitaRuntime.LiveText(ModIdentity.LivePrefix + "Projectiles.LukkiMinion.DisplayName",
		() => NoitaRuntime.T("$perk_lukki_minion"), "Lukki Minion");
	internal NoitaEntity Actor => _actor;
	public override void SetStaticDefaults()
	{
		Main.projPet[Type] = true;
		ProjectileID.Sets.MinionSacrificable[Type] = true;
		ProjectileID.Sets.MinionTargettingFeature[Type] = true;
	}
	public override void SetDefaults()
	{
		Projectile.width = Projectile.height = 24;
		Projectile.minion = true;
		Projectile.minionSlots = 1;
		Projectile.friendly = true;
		Projectile.tileCollide = false;
		Projectile.penetrate = -1;
		Projectile.timeLeft = 60;
		Projectile.DamageType = DamageClass.Summon;
	}
	public override bool? CanDamage() => false;
	public override bool ShouldUpdatePosition() => false;
	public override bool PreDraw(ref Color lightColor) => false;

	public override void AI()
	{
		if ((uint)Projectile.owner >= Main.maxPlayers) { Projectile.Kill(); return; }
		Player owner = Main.player[Projectile.owner];
		bool active = owner.active && !owner.dead && owner.HasBuff(ModContent.BuffType<LiteLukkiMinionBuff>());
		if (!active && ++_noBuffFrames >= 30) { Projectile.Kill(); return; }
		if (active) { _noBuffFrames = 0; Projectile.timeLeft = 60; }
		if (!active || !Authority.Write() || TWorld.Instance is not { } world) return;
		if (_actor == null) {
			if (!owner.inventory.Any(i => i.ModItem is LitePerkItem { Route.Id: "LUKKI_MINION" }) ||
				owner.ownedProjectileCounts[Type] > owner.maxMinions) { Projectile.Kill(); return; }
			Vector2 at = (owner.Center - new Vector2(24 * owner.direction, 24)) / NoitaScale.Px;
			_actor = world.Factory.Create(world, NativeFile, at.X, at.Y);
			if (_actor == null) { Projectile.Kill(); return; }
			foreach (var script in _actor.Components)
				if (script.TypeName == "LuaComponent" && script.S("script_source_file").EndsWith("lukki_minion_movement.lua", StringComparison.Ordinal))
					script.Enabled = false;
			if (_actor.First<AreaDamageBehaviour>(true) is { } area) area.Set("entities_with_tag", "enemy");
			_actor.Tags.Add(NativeAreaTag);
			LitePerkCompanions.BindMinion(_actor, owner);
			world.Activate(_actor);
		}
		if (!_actor.Alive || _actor.Dying) { Projectile.Kill(); return; }
		Vector2 here = NoitaScale.ToWorld(_actor);
		NPC target = Target(owner, here);
		float f = (float)world.Frame * .065f + Projectile.identity;
		Vector2 goal = target?.Center ?? owner.Center + new Vector2(-36 * owner.direction + MathF.Cos(f) * 18, -26 + MathF.Sin(f) * 12);
		if (_actor.First<PhysicsBodyBehaviour>()?.OwnedBody is { } body) {
			if (Vector2.DistanceSquared(here, owner.Center) > MathF.Pow(900 * NoitaScale.Px, 2)) {
				_actor.X = owner.Center.X / NoitaScale.Px;
				_actor.Y = owner.Center.Y / NoitaScale.Px;
				body.SetTransform(PhysicsWorld.ToMetersPrecise(_actor.X, _actor.Y), body.GetAngle());
				body.SetLinearVelocity(System.Numerics.Vector2.Zero);
			}
			else {
				Vector2 delta = (goal - here) / NoitaScale.Px;
				if (delta.LengthSquared() > 32 * 32) delta = Vector2.Normalize(delta) * 32;
				var velocity = body.GetLinearVelocity();
				world.ApplyForce(_actor, delta.X - velocity.X * 3, delta.Y - velocity.Y * 3);
			}
		}
		Projectile.Center = NoitaScale.ToWorld(_actor);
		if (Main.netMode == NetmodeID.Server && Main.GameUpdateCount % 12 == 0) Projectile.netUpdate = true;
	}

	private static NPC Target(Player owner, Vector2 at)
	{
		const float range = 480;
		if (owner.HasMinionAttackTargetNPC && Main.npc[owner.MinionAttackTargetNPC] is { } designated &&
			designated.CanBeChasedBy() && Vector2.DistanceSquared(at, designated.Center) < range * range * 4) return designated;
		NPC result = null;
		float best = range * range;
		foreach (NPC npc in Main.ActiveNPCs) {
			float distance = Vector2.DistanceSquared(at, npc.Center);
			if (distance >= best || !npc.CanBeChasedBy() || !Collision.CanHitLine(at, 1, 1, npc.position, npc.width, npc.height)) continue;
			best = distance;
			result = npc;
		}
		return result;
	}

	public override void OnKill(int timeLeft)
	{
		if (_actor?.Alive == true) _actor.World?.Unload(_actor);
		_actor = null;
	}
}
