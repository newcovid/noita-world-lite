using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Wand;
using Terraria;
using NoitaWorld.Core.Entities;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkPlayer : ModPlayer
{
	private static readonly (string Perk, string Modifier)[] GunModifiers = {
		("EXTRA_KNOCKBACK", "extra_knockback"),
		("LOWER_SPREAD", "lower_spread"),
		("LOW_RECOIL", "low_recoil"),
		("BOUNCE", "bounce"),
		("LASER_AIM", "laser_aim"),
		("FAST_PROJECTILES", "fast_projectiles"),
		("PROJECTILE_HOMING_SHOOTER", "projectile_homing_shooter"),
		("PROJECTILE_HOMING_SHOOTER", "powerful_shot"),
		("FOOD_CLOCK", "food_clock"),
		("DUPLICATE_PROJECTILE", "duplicate_projectile"),
	};

	private readonly HashSet<string> _equipped = new(StringComparer.Ordinal);
	private readonly List<PerkInfo> _activePerks = new();
	private readonly List<string> _gunModifiers = new();
	private bool _wasWaterBreathing;

	public override void ResetEffects()
	{
		_equipped.Clear();
		_activePerks.Clear();
	}

	internal IReadOnlyList<PerkInfo> ActivePerks => _activePerks;
	internal void Equip(PerkInfo perk)
	{
		if (_equipped.Add(perk.Id)) _activePerks.Add(perk);
	}
	internal bool Has(string id) => _equipped.Contains(id);
	internal bool Unlimited => Has("UNLIMITED_SPELLS");
	internal int DisplayedSpellUses(ActionInfo action, int storedUses) => Unlimited && action?.CanBeUnlimited == true ? -1 : storedUses;
	internal float GravityFactor => (Has("BLEED_GAS") ? .75f : 1f) * (Has("FASTER_LEVITATION") ? 1.4f : 1f);
	internal bool ChangesCast => Unlimited || Has("RISKY_CRITICAL") || Has("GLASS_CANNON") || Has("LOW_HP_DAMAGE_BOOST")
		|| Has("CRITICAL_HIT") || Has("PROJECTILE_HOMING") || Has("ANGRY_GHOST") || Has("HUNGRY_GHOST") ||
		PersonalLaser || Array.Exists(GunModifiers, entry => Has(entry.Perk));

	private NoitaComponent RiskyCriticalShot => _riskyCritical?.Alive == true ? _riskyCritical.First("ShotEffectComponent") : null;
	internal bool NearEnemy
	{
		get {
			if (!Has("RISKY_CRITICAL")) return false;
			if (Authority.Write()) return RiskyCriticalShot != null;
			// The client tooltip estimates availability from its current NPC positions. Shots use the server's script.
			Vector2 origin = InheritTransformBehaviour.NativePlayerPosition(Player);
			foreach (NPC npc in Main.ActiveNPCs)
				if (!TWorld.IsTargetProxy(npc) && !npc.friendly && npc.life > 0 && Vector2.DistanceSquared(npc.Center / NoitaScale.Px, origin) < 56 * 56)
					return true;
			return false;
		}
	}

	internal bool LowLifeBoost => Has("LOW_HP_DAMAGE_BOOST") && RecoveryAndBerserk.LowHealthShot(Player.statLife, Player.statLifeMax2, 25);

	internal IReadOnlyList<string> ShotModifiers()
	{
		_gunModifiers.Clear();
		foreach (var (perk, modifier) in GunModifiers)
			if (Has(perk))
				_gunModifiers.Add(modifier);
		if (Has("RISKY_CRITICAL") && RiskyCriticalShot?.S("extra_modifier") is { Length: > 0 } riskyModifier)
			_gunModifiers.Add(riskyModifier);
		if (PersonalLaser) _gunModifiers.Add("slow_firing");
		if (Has("HUNGRY_GHOST") && Player.GetModPlayer<LitePerkCompanions>().HungryBoost)
			_gunModifiers.Add("damage_plus_small");
		return _gunModifiers;
	}

	public override void PostUpdateEquips()
	{
		bool waterBreathing = Has("BREATH_UNDERWATER");
		if (waterBreathing) {
			if (!_wasWaterBreathing) Player.breath = Player.breathMax;
			Player.gills = true;
			if (!Player.honeyWet && !Player.lavaWet && !Player.shimmerWet)
				Player.ignoreWater = true;
		}
		_wasWaterBreathing = waterBreathing;
		if (Has("NO_MORE_KNOCKBACK"))
			Player.noKnockback = true;
		ApplyHostProtections();
	}

	public override void PostUpdateMiscEffects()
	{
		if (Has("GLASS_CANNON"))
			Player.GetModPlayer<LitePerkVitality>().ApplyGlassCannon();
	}

	public override void PostUpdateRunSpeeds()
	{
		Player.gravity *= GravityFactor;
		if (Has("MOVEMENT_FASTER")) {
			Player.maxRunSpeed *= EffectMotion.Faster;
			Player.accRunSpeed *= EffectMotion.Faster;
			Player.runAcceleration *= EffectMotion.Faster;
		}
	}
}
