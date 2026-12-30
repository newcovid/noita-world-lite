using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using MoonSharp.Interpreter;
using NoitaWorld.Core.Physics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime.Audio;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ModLoader;
using NoitaWorld.Content.Creatures;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native NPC perk consumers. Player accessories keep their own acquisition and effect rules.</summary>
public static class EnemyPerkEffects
{
	public static bool Handles(string effect) => effect is "SAVING_GRACE" or "CRITICAL_HIT_BOOST" or "BREATH_UNDERWATER" or
		"STAINS_DROP_FASTER" or "STAINLESS_ARMOUR" or "DAMAGE_MULTIPLIER" or "LOW_HP_DAMAGE_BOOST" or "PROJECTILE_HOMING" or "TELEPORTITIS";

	private static float Magic(string name, float fallback) => NoitaRuntime.Vfs is { } vfs &&
		float.TryParse(NoitaApi.MagicNumber(vfs, name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
	internal static float GlassCannonMultiplier() => Magic("GAMEEFFECT_DAMAGE_MULTIPLIER_COEFF", 5);
	internal static float CriticalChanceBonus() => Magic("GAMEEFFECT_CRITICAL_HIT_BOOST_CRIT_EXTRA_CHANCE", 10);
	internal static float CriticalDamageMultiplier() => Magic("DAMAGE_CRITICAL_HIT_MULTIPLIER", 5);
	internal static float TeleportitisMultiplier() => Magic("GAMEEFFECT_TELEPORTITIS_DAMAGE_MULTIPLIER", .8f);
	internal static int TeleportitisCooldown() => (int)Magic("GAMEEFFECT_TELEPORTITIS_COOLDOWN_FRAMES", 60);

	public static void ProjectileShot(NoitaEntity sender, NoitaEntity projectile, bool sendMessage = true)
	{
		if (sender == null || projectile?.World == null || !projectile.World.IsPrivateCast && !Authority.Write()) return;
		projectile.World.CheckRegistry(sender.World);
		// The native pass checks the actual sender, including when GameShootProjectile suppresses the message.
		if (sender.HasTag("player_unit")) projectile.Tags.Add("player_projectile");
		if (!sendMessage) return;
		if (projectile.First<ProjectileBehaviour>(true) is { } component) BerserkShots.ApplyMessage(component, sender);
		projectile.World.SendShot(sender, projectile);
	}

	public static void WandFired(NoitaEntity shooter, NoitaEntity wand)
	{
		if (Authority.Write() && shooter?.Root is NpcProxy npc) EnemyPerkRules.WandFired(npc.World, npc, wand);
	}

	public static IReadOnlyList<string> ShotModifiers(NoitaEntity shooter) => shooter?.Root is NpcProxy npc
		? EnemyPerkRules.ShotModifiers(npc) : Array.Empty<string>();

	/// <summary>Wrap only the native CharacterAiVelocity consumer; fallback movement already uses NoitaEffectsNPC.Haste.</summary>
	public static IDisposable Movement(NoitaEntity target)
	{
		if (target is not NpcProxy npc || target.First("CharacterPlatformingComponent") is not { } platform) return null;
		float factor = 1;
		int present = 0;
		foreach (var component in CreatureAllegiance.Effects(target)) {
			int index = Array.IndexOf(EffectMotion.Effects, component.S("effect"));
			if (index < 0) continue;
			present |= 1 << index; factor *= EffectMotion.Factor(EffectMotion.Effects[index]);
		}
		for (int i = 0; i < EffectMotion.Effects.Length; i++)
			if ((present & (1 << i)) == 0 && npc.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(null, EffectMotion.Effects[i])) factor *= EffectMotion.Factor(EffectMotion.Effects[i]);
		return EnemyPerkRules.Movement(platform, factor);
	}

	internal static float StainShakeMultiplier() => Magic("GAMEEFFECT_STAINS_DROP_FASTER_DROP_CHANCE_MULTIPLIER", 10);
	public static float StainShake(NoitaEntity target) => target is NpcProxy
		? EnemyPerkRules.StainShake(EnemyPerkRules.EffectCount(target, "STAINS_DROP_FASTER"), StainShakeMultiplier()) : 1;

	public static float TakenMultiplier(NoitaEntity target, string type)
	{
		if (target is not NpcProxy || type == "healing") return 1;
		int armour = EnemyPerkRules.EffectCount(target, "STAINLESS_ARMOUR");
		int teleportitis = EnemyPerkRules.EffectCount(target, "TELEPORTITIS");
		float factor = armour == 0 ? 1 : EnemyPerkRules.CleanArmour(armour, Stains.HasActive(target));
		return teleportitis == 0 ? factor : factor * EnemyPerkRules.TeleportitisDamage(teleportitis, TeleportitisMultiplier());
	}

	/// <summary>Post-damage native message; call once only after a positive accepted HP change.</summary>
	public static void DamageReceived(NoitaEntity target, double acceptedNativeDamage)
	{
		if (!Authority.Write() || target is not NpcProxy npc || !npc.Npc.active || npc.Npc.life <= 0 || NativeDamage.Hp(target) <= 0 || target.Dying ||
			acceptedNativeDamage <= 0 || target.World is not TWorld world) return;
		foreach (var effect in CreatureAllegiance.Effects(target).Where(c => c.S("effect") == "TELEPORTITIS").ToArray())
			EnemyPerkRules.TeleportitisReceived(effect, acceptedNativeDamage, TeleportitisCooldown(), () => {
				Vector2 from = new(target.X, target.Y);
				Vector2 offset = from - npc.Npc.Center / NoitaScale.Px;
				var destination = EffectTeleport.Target(from.X, from.Y, EffectTeleport.Rule.From(effect.F), null, 0, EffectTeleports.U,
					(x, y) => EffectTeleports.Clear(x - offset.X, y - offset.Y, npc.Npc.width, npc.Npc.height) &&
						!Main.player.Any(player => player.active && !player.dead && Vector2.DistanceSquared(player.Center / NoitaScale.Px, new(x, y)) < EffectTeleport.NearPlayer * EffectTeleport.NearPlayer));
				if (destination is not { } point || !world.TryTeleportEnemy(npc, new(point.x, point.y))) return false;
				Vector2 to = new(target.X, target.Y);
				EffectTeleports.Marks(from, to);
				const string bank = "data/audio/Desktop/misc.bank", cue = "game_effect/teleport/tick";
				if (!NativeSoundReplica.TryQueueEvent(bank, cue, to.X, to.Y, authoritativeOnly: true))
					NativeAudioSystem.TryPlay(bank, cue, to.X, to.Y, null);
				foreach (var script in target.ComponentsOf("LuaComponent").ToArray())
					if (script.S("script_teleported") is { Length: > 0 } file)
						world.Scripts.Call(script, file, "teleported",
							DynValue.NewNumber(from.X), DynValue.NewNumber(from.Y), DynValue.NewNumber(to.X), DynValue.NewNumber(to.Y));
				return true;
			});
	}

	public static float MaterialStatusAmount(NoitaEntity target, string status, float amount) => target is NpcProxy
		? EnemyPerkRules.MaterialStatusAmount(status, amount, EnemyPerkRules.EffectCount(target, "PROTECTION_RADIOACTIVITY") > 0) : amount;

	internal static void EffectAdded(NoitaComponent effect)
	{
		if (!Authority.Write() || effect.Entity?.Root is not NpcProxy target || effect.S("effect") != "PROTECTION_RADIOACTIVITY" ||
			effect.B("lite_enemy_radioactivity_initialized") || Electric.DamageModelOf(target) is not { } model) return;
		EnemyPerkRules.RadioactivityProtection(model);
		effect.Set("lite_enemy_radioactivity_initialized", true);
		Stains.ClearRadioactiveDose(target);
		NativeStatuses.ClearMaterialRadioactivity(target);
	}

	internal static void TickEffect(NoitaComponent effect)
	{
		EffectAdded(effect);
		if (Authority.Write() && effect.Entity?.Root is NpcProxy && effect.S("effect") == "TELEPORTITIS") EnemyPerkRules.TickTeleportitis(effect);
		if (Authority.Write() && effect.Entity?.Root is NpcProxy target && effect.S("effect") == "PROTECTION_RADIOACTIVITY") {
			Stains.ClearRadioactiveDose(target);
			NativeStatuses.ClearMaterialRadioactivity(target);
		}
	}

	/// <summary>Call after resistance/defense, immediately before actual native HP subtraction. The return has native units.</summary>
	public static double AdjustDamage(NoitaEntity target, double nativeDamage, double? hpBefore = null)
	{
		if (!Authority.Write() || target is PlayerProxy || target is not NpcProxy && target?.First<MortalBehaviour>() == null) return nativeDamage;
		if (nativeDamage > 0 && IsInvulnerable(target)) return 0;
		if (!EnemyPerkRules.SavingGrace(hpBefore ?? NativeDamage.Hp(target), nativeDamage,
			EnemyPerkRules.EffectCount(target, "SAVING_GRACE") > 0, out double accepted)) return nativeDamage;
		var holder = target.World.Register(new NoitaEntity { Name = "enemy_saving_grace", X = target.X, Y = target.Y });
		target.AddChild(holder);
		var effect = new GameEffectBehaviour();
		effect.Set("effect", "PROTECTION_ALL"); effect.Set("frames", EnemyPerkRules.GraceFrames);
		effect.Set("is_globally_applied", false);
		target.World.AddComponent(holder, effect); target.World.OnComponentAddedLive(effect);
		// Publish protection for nested damage before the new holder's first component update.
		GameEffects.Apply(target, "PROTECTION_ALL", EnemyPerkRules.GraceFrames, componentOwned: true);
		return accepted;
	}

	public static bool IsInvulnerable(NoitaEntity target) => target is not PlayerProxy && (target is NpcProxy npc
		? npc.Npc.GetGlobalNPC<NoitaEffectsNPC>().Has(target, "PROTECTION_ALL")
		: Electric.HasEffect(target, "PROTECTION_ALL"));

	internal static void TickAir(NpcProxy target)
	{
		if (!Authority.Write() || target?.Alive != true || !target.Npc.active || target.Npc.life <= 0 ||
			MatterSystem.World == null || Electric.DamageModelOf(target) is not { } model || !model.B("air_needed", true) ||
			EnemyPerkRules.EffectCount(target, "BREATH_UNDERWATER") > 0) return;
		int x = (int)target.X, y = (int)target.Y;
		// Movement by an integer pixel or a twenty-frame timeout refreshes the native origin sample.
		if (!model.B("lite_enemy_air_sampled") || model.I("lite_enemy_air_x") != x || model.I("lite_enemy_air_y") != y ||
			target.World.Frame - model.D("lite_enemy_air_frame", -21) > 20) {
			bool Empty(int cx, int cy) {
				if (MatterSystem.World is not { } cells || !cells.InBounds(cx, cy)) return false;
				return cells.MaterialAt(cx, cy, out bool occupied) == 0 && !occupied && !BodyCells.TryCell(cx, cy, out _, out _);
			}
			model.Set("mAirDoWeHave", EnemyPerkRules.HasAir(x, y, Empty));
			model.Set("lite_enemy_air_sampled", true); model.Set("lite_enemy_air_x", x); model.Set("lite_enemy_air_y", y);
			model.Set("lite_enemy_air_frame", target.World.Frame);
		}
		var next = EnemyPerkRules.Breathe(model.F("air_in_lungs", 5), model.F("air_in_lungs_max", 5), model.I("mAirFramesNotInWater"),
			true, false, model.B("mAirDoWeHave", true), model.F("air_lack_of_damage", .2f));
		model.Set("air_in_lungs", next.Air); model.Set("mAirFramesNotInWater", next.DryFrames);
		if (next.Damage > 0) NativeDamage.Apply(target, next.Damage, "drowning", cause: "$damage_drowning");
	}
}

/// <summary>The host tick updates native air for both creature representations; Terraria NPCs keep their own rules.</summary>
public sealed class EnemyPerkAirSystem : GlobalNPC
{
	public override bool AppliesToEntity(NPC entity, bool lateInstantiation) =>
		lateInstantiation && !TWorld.IsTargetProxy(entity) && entity.ModNPC is NoitaCreature or PhysicsCreature;

	public override void PostAI(NPC npc)
	{
		NpcProxy proxy = npc.ModNPC switch {
			NoitaCreature creature => creature.Proxy,
			PhysicsCreature creature => creature.Proxy,
			_ => null,
		};
		if (proxy != null) EnemyPerkEffects.TickAir(proxy);
	}
}
