using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Creatures;

/// <summary>
/// A DamageModel's blood on a hit, by Noita's rule (<see cref="BloodSpray"/>): the blow's fields come from <see
/// cref="Damage.Current"/> for Noita's damage, and from the weapon for Terraria's.
/// </summary>
internal static class Blood
{
	/// <summary>The speed a Terraria melee blow carries, as a Noita projectile (the spark bolt's 750–850 px/s).</summary>
	private const float MeleeSpeed = 800;
	/// <summary>The ragdoll_force_multiplier a Terraria weapon's blow carries (the spark bolt's).</summary>
	private const float WeaponRagdollForce = 0.005f;
	private const float Roll15Max = 32767f;

	/// <summary>A Terraria projectile's blow (its velocity in Noita px/s and where it is), kept from ModifyHitByProjectile.</summary>
	public static Damage.Blow Weapon(Projectile p) =>
		WeaponBlow(p.velocity * NoitaScale.TicksPerSecondF / NoitaScale.Px, p.Center / NoitaScale.Px);

	/// <summary>A Terraria melee blow: along the hit's direction at the spark bolt's speed.</summary>
	public static Damage.Blow Melee(NPC npc, int hitDirection) =>
		WeaponBlow(new Vector2(hitDirection * MeleeSpeed, 0), npc.Center / NoitaScale.Px);

	private static Damage.Blow WeaponBlow(Vector2 velocity, Vector2 at) =>
		new(velocity * WeaponRagdollForce, BloodSpray.ImpulseScale(WeaponRagdollForce), 1, at);

	public static void Spray(NPC npc, NPC.HitInfo hit, NoitaComponent damageModel, Damage.Blow? weapon, string damageType = "projectile")
	{
		bool fatal = npc.life <= 0 || damageModel?.F("hp", 1) <= 0;
		Spray(damageModel, hit.Damage, fatal, Damage.Current ?? weapon ?? Melee(npc, hit.HitDirection), damageType, npc.HasBuff(BuffID.Frozen));
	}

	/// <summary>NPCs and standalone DamageModels share the same material, count and damage-message impulse rules.</summary>
	internal static void Spray(NoitaComponent damageModel, float damage, bool fatal, Damage.Blow blow, string damageType, bool frozen = false)
	{
		if (damageModel?.Entity is { } entity && fatal)
			EdibleRagdolls.RememberFatal(entity, damageType);
		if (!Authority.IsOwner || damageModel == null || damage <= 0 || blow.Count <= 0 || EdibleRagdolls.SuppressHitBlood(damageModel.Entity))
			return;
		// Noita's frozen entities do not bleed
		if (frozen || Electric.HasEffect(damageModel.Entity, "FROZEN"))
			return;
		var world = damageModel.World as TWorld ?? TWorld.Instance;
		// The native pass selects the hit sprite independently of the real blood cells.
		bool large = blow.IncludesExplosion || NewGamePlusRules.TypeName(EdibleRagdolls.DamageTypeFor(damageModel.Entity) ?? damageType) == "explosion";
		if (world != null && damageModel.S(large ? "blood_sprite_large" : "blood_sprite_directional") is { Length: > 0 } file &&
			SpriteDef.Load(NoitaRuntime.Vfs, file) is { } sprite) {
			Vector2 toward = -blow.Impulse;
			float angle = toward == Vector2.Zero ? 0 : MathF.Atan2(toward.Y, toward.X);
			// The native impact sprite samples on the DamageModel stream.
			int draw = damageModel is MortalBehaviour || Damage.ImpactFor(damageModel.Entity) != null
				? world.RollEngine15() : Random.Shared.Next(32768);
			angle += draw / Roll15Max * .4f - .2f;
			if (!Main.dedServ && NoitaRuntime.Texture1x(sprite.ImageFile) is { IsLoaded: false } texture)
				texture.Wait?.Invoke();
			if (world.Effects.Add(sprite, blow.At * NoitaScale.Px, rotation: angle, emissive: false) is { } splatter &&
				Main.netMode == NetmodeID.Server)
				splatter.AuthoritativeBloodSplatter = true;
		}
		if (!Matter.Active) return;
		if (!EnemyDeathMatterRules.AllowsFatalBloodCells(NoitaWorldConfig.EnemyDeathMatter, TerrainProtection.IsNoitaEnemy(damageModel.Entity), fatal))
			return;
		var profile = world?.BloodProfile ?? (Multiplier: 1, Alternate: false);
		string spray = profile.Alternate ? damageModel.S("blood_spray_material") : "";
		ushort material = Matter.Id(spray.Length != 0 ? spray : damageModel.S("blood_material"));
		if (material == 0)
			return;
		bool barrelWater = global::NoitaWorld.Content.World.NaturalWaterBarrel.IsOwned(damageModel.Entity) && material == Matter.Id("water");
		Emit(damageModel, blow, material, Main.rand.NextFloat, profile.Multiplier, barrelWater);
	}

	// Called after the authoritative host hurt has actually taken HP, before an enclosing blast scans matter.
	internal static void SpraySelf(PlayerProxy target, Damage.Blow blow)
	{
		if (!Authority.IsOwner || !Matter.Active || blow.Count <= 0 || target.World is not TWorld world ||
			target.First("DamageModelComponent") is not { } model || target.Player.HasBuff(BuffID.Frozen) || Electric.HasEffect(target, "FROZEN"))
			return;
		ushort material = Matter.Id(model.S("blood_material"));
		if (material != 0)
			Emit(model, blow, material, world.RollEngineUnit, 1, false);
	}

	private static void Emit(NoitaComponent model, Damage.Blow blow, ushort material, Func<float> unit, int multiplier, bool barrelWater)
	{
		var range = NativeDifficultyRuntime.BloodRange;
		int n = BloodSpray.Count(model.F("blood_multiplier", 1), blow.Count, unit, range.Min, range.Max);
		n = (int)Math.Min((long)n * multiplier, MatterSystem.World.Particles.Max);
		float impulseX = blow.Impulse.X * blow.Scale, impulseY = blow.Impulse.Y * blow.Scale;
		for (int i = 0; i < n; i++) {
			var (vx, vy, dx, dy) = BloodSpray.Particle(ref impulseX, ref impulseY, unit);
			// real grid particles that land as cells (bounded)
			Matter.EmitOne(new Vector2(blow.At.X + dx + .5f, blow.At.Y + dy + .5f) * NoitaScale.Px,
				new Vector2(vx, vy) / NoitaScale.TicksPerSecondF * NoitaScale.Px, material, false, bounded: true, barrelWater: barrelWater,
				sampleMaterialAppearance: true);
		}
	}
}
