using System;
using System.Linq;
using System.Collections.Generic;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Core.Entities;

/// <summary>Engine messages used by installed enemy perks, separate from Lite's player accessory rules.</summary>
public static class EnemyPerkRules
{
	public const double GraceHp = 1d / 25;
	public const int GraceFrames = 60;
	public static readonly string[] RadioactiveMaterials = { "radioactive_gas", "radioactive_gas_static", "ice_radioactive_static",
		"ice_radioactive_glass", "rock_static_radioactive", "gold_radioactive", "gold_static_radioactive" };
	public static int EffectCount(NoitaEntity owner, string effect)
	{
		if (owner?.Alive != true || owner.Dying) return 0;
		int copies = 0;
		foreach (var component in owner.Components)
			if (component.Enabled && component.TypeName == "GameEffectComponent" && component.S("effect") == effect)
				copies++;
		foreach (var child in owner.Children) copies += EffectCount(child, effect);
		return copies;
	}

	/// <summary>The native passes permanently updates only these material-contact entries.</summary>
	public static void RadioactivityProtection(NoitaComponent model)
	{
		var materials = model.S("materials_that_damage").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
		var amounts = model.S("materials_how_much_damage").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
		while (amounts.Count < materials.Count) amounts.Add("0.1");
		foreach (string material in RadioactiveMaterials) {
			int index = materials.IndexOf(material);
			if (index < 0) { materials.Add(material); amounts.Add("0"); }
			else amounts[index] = "0";
		}
		model.Set("materials_that_damage", string.Join(',', materials));
		model.Set("materials_how_much_damage", string.Join(',', amounts));
	}

	public static float MaterialStatusAmount(string status, float amount, bool radiationProtection) =>
		radiationProtection && status == "RADIOACTIVE" ? 0 : amount;

	public static float TeleportitisDamage(int copies, float coefficient = .8f) => MathF.Pow(coefficient, Math.Max(0, copies));
	public static bool TeleportitisReceived(NoitaComponent effect, double damage, int cooldownFrames, Func<bool> attempt)
	{
		if (!effect.Enabled || damage <= 0 || effect.I("mCooldown") > 0) return false;
		try { return attempt(); }
		finally { effect.Set("mCooldown", cooldownFrames); }
	}
	public static void TickTeleportitis(NoitaComponent effect)
	{
		if (effect.I("mCooldown") is > 0 and var cooldown) effect.Set("mCooldown", cooldown - 1);
	}

	/// <summary>only a lethal hit while above one displayed native HP can leave 1/25 HP.</summary>
	public static bool SavingGrace(double hp, double damage, bool hasEffect, out double accepted)
	{
		accepted = damage;
		if (!hasEffect || !double.IsFinite(hp) || !double.IsFinite(damage) || damage <= 0 || hp <= GraceHp || hp - damage > 0) return false;
		accepted = Math.Max(0, hp - GraceHp);
		return true;
	}

	public static float CleanArmour(int copies, bool stained) => stained ? 1 : MathF.Pow(.5f, Math.Max(0, copies));
	public static float StainShake(int copies, float perCopy)
	{
		float value = 1;
		for (int i = 0; i < copies; i++) value = MathF.Truncate(value * Math.Max(0, perCopy));
		return value;
	}

	private sealed class MovementLens(NoitaComponent platform, float factor) : IDisposable
	{
		private static readonly (string Field, float Fallback)[] Fields = {
			("velocity_min_x", -50), ("velocity_max_x", 50), ("run_velocity", 40), ("fly_velocity_x", 30),
		};
		private readonly (string Field, object Value)[] _saved = Apply(platform, factor);
		private static (string, object)[] Apply(NoitaComponent platform, float factor)
		{
			var values = new List<(string, object)>();
			foreach (var (field, fallback) in Fields) {
				values.Add((field, platform.Get(field)));
				platform.Set(field, platform.F(field, fallback) * factor);
			}
			return values.ToArray();
		}
		public void Dispose()
		{
			foreach (var (field, value) in _saved) {
				if (value == null) platform.Fields.Remove(field);
				else platform.Set(field, value);
			}
		}
	}

	/// <summary>Noita's four horizontal platforming LensValues, consumed without baking the effect into saved fields.</summary>
	public static IDisposable Movement(NoitaComponent platform, float factor) => platform == null || factor == 1 ? null : new MovementLens(platform, factor);

	/// <summary>Shot-effect children include Hungry Ghost's temporary damage_plus_small holder.</summary>
	public static IReadOnlyList<string> ShotModifiers(NoitaEntity owner)
	{
		var modifiers = new List<string>();
		Visit(owner);
		return modifiers;
		void Visit(NoitaEntity entity)
		{
			if (entity?.Alive != true || entity.Dying || entity.First("LifetimeComponent")?.I("lifetime", -1) == 0) return;
			foreach (var component in entity.ComponentsOf("ShotEffectComponent"))
				if (component.S("extra_modifier") is { Length: > 0 } modifier) modifiers.Add(modifier);
			foreach (var child in entity.Children) {
				if (child.HasTag("mortal") && child.Parent?.Name is "inventory_quick" or "inventory_full") continue;
				Visit(child);
			}
		}
	}

	public readonly record struct Breath(float Air, int DryFrames, float Damage);
	/// <summary>the perk skips the complete air branch; ordinary air refills faster after twenty dry frames.</summary>
	public static Breath Breathe(float air, float maximum, int dryFrames, bool needsAir, bool underwaterBreathing,
		bool hasAir, float drowningPerSecond, float dt = 1f / 60)
	{
		if (!needsAir || underwaterBreathing) return new(air, dryFrames, 0);
		if (hasAir) { dryFrames++; air = Math.Min(maximum, air + dt * (dryFrames > 20 ? 5 : 1)); }
		else { air -= dt; dryFrames = 0; }
		air = Math.Max(0, air);
		return new(air, dryFrames, air <= .2f ? drowningPerSecond * dt : 0);
	}

	/// <summary>The native pass samples the origin rectangle, counting null cells rather than only liquid contact.</summary>
	public static bool HasAir(int x, int y, Func<int, int, bool> empty)
	{
		int count = 0;
		for (int cy = y - 12; cy <= y + 4; cy++)
			for (int cx = x - 2; cx <= x + 2; cx++) if (empty(cx, cy) && ++count >= 12) return true;
		return false;
	}

	/// <summary>The native pass sends Message_Shot to the actual shooter when sendMessage is true.</summary>
	public static bool ProjectileShot(EntityWorld world, NoitaEntity shooter, NoitaEntity projectile, float criticalChancePerEffect,
		bool sendMessage = true, float criticalMultiplier = 5, float damageMultiplier = 5)
	{
		if (world == null || shooter?.Alive != true || projectile?.Alive != true) return false;
		int copies = EffectCount(shooter, "CRITICAL_HIT_BOOST");
		foreach (var component in projectile.ComponentsOf("ProjectileComponent")) {
			component.Set("mWhoShot", shooter.Id);
			FinalizeCritical(component, copies, criticalChancePerEffect, criticalMultiplier);
		}
		if (!sendMessage) return false;
		foreach (var component in projectile.ComponentsOf("ProjectileComponent")) ApplyGameEffects(component, shooter, damageMultiplier);
		world.SendShot(shooter, projectile);
		return true;
	}

	/// <summary>The native pass updates the existing critical fields on each launch of this projectile.</summary>
	internal static void FinalizeCritical(NoitaComponent projectile, int copies, float chancePerEffect, float multiplier)
	{
		projectile.SetObjectField("damage_critical", "damage_multiplier", projectile.OF("damage_critical", "damage_multiplier", 1) * multiplier);
		if (copies > 0) projectile.SetObjectField("damage_critical", "chance", projectile.OF("damage_critical", "chance") + copies * chancePerEffect);
		DamageModelRules.CopyExplosionCritical(projectile);
	}

	/// <summary>Berserk and Glass Cannon share two multiplier slots; low HP can use a third.</summary>
	public static int ApplyGameEffects(NoitaComponent projectile, NoitaEntity shooter, float damageMultiplier = 5)
	{
		int applied = 0;
		var model = shooter.First("DamageModelComponent");
		bool lowHealth = model != null && RecoveryAndBerserk.LowHealthShot(model.F("hp"), model.F("max_hp"), 1);
		foreach (var effect in CreatureAllegiance.Effects(shooter))
			RecoveryAndBerserk.ApplyShotEffect(projectile, effect.S("effect"), ref applied, lowHealth, damageMultiplier);
		projectile.Set("lite_enemy_gamefx_count", applied);
		return applied;
	}

	public static void WandFired(EntityWorld world, NoitaEntity shooter, NoitaEntity wand)
	{
		if (world?.Scripts == null || shooter?.Alive != true || wand?.Alive != true) return;
		foreach (var script in shooter.ComponentsOf("LuaComponent").ToArray()) {
			string file = script.S("script_wand_fired");
			if (file.Length > 0) world.Scripts.Call(script, file, "wand_fired", wand.Id);
		}
	}
}
