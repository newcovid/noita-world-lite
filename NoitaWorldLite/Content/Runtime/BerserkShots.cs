using System.Linq;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native shot-created message, applied after wand configuration and once the actual shooter is known.</summary>
public static class BerserkShots
{
	private const string RedTrail = "data/entities/particles/tinyspark_red.xml";

	internal readonly record struct PlayerModifiers(bool Critical, bool Homing, bool Glass, bool LowLife, bool LowFirst)
	{
		internal static PlayerModifiers Of(Player player)
		{
			if (player == null) return default;
			var perks = player.GetModPlayer<Perks.LitePerkPlayer>();
			bool glass = perks.Has("GLASS_CANNON"), low = perks.LowLifeBoost, lowFirst = false;
			if (glass && low) foreach (var perk in perks.ActivePerks) {
				if (perk.Id == "GLASS_CANNON") break;
				if (perk.Id == "LOW_HP_DAMAGE_BOOST") { lowFirst = true; break; }
			}
			return new(perks.Has("CRITICAL_HIT"), perks.Has("PROJECTILE_HOMING"), glass, low, lowFirst);
		}
		internal byte Bits => (byte)((Critical ? 1 : 0) | (Homing ? 2 : 0) | (Glass ? 4 : 0) | (LowLife ? 8 : 0) | (LowFirst ? 16 : 0));
		internal static PlayerModifiers From(byte bits) => new((bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0, (bits & 8) != 0, (bits & 16) != 0);
	}

	internal static void FinalizeCritical(ProjectileBehaviour projectile)
	{
		NoitaEntity sender = projectile.World.Get(projectile.WhoShotIdCached);
		int boosts = EnemyPerkRules.EffectCount(sender, "CRITICAL_HIT_BOOST");
		if (sender is PlayerProxy player && player.Player.GetModPlayer<Perks.LitePerkPlayer>().Has("CRITICAL_HIT") ||
			sender is CastActor { PlayerActor: true, Authoritative.Perks.Critical: true }) boosts++;
		EnemyPerkRules.FinalizeCritical(projectile, boosts, EnemyPerkEffects.CriticalChanceBonus(), EnemyPerkEffects.CriticalDamageMultiplier());
	}

	internal static void ApplyMessage(ProjectileBehaviour projectile, NoitaEntity sender)
	{
		int effects;
		if (sender is PlayerProxy or CastActor { PlayerActor: true }) {
			projectile.BerserkCopies = Copies(sender);
			effects = ApplyPlayerShot(projectile, sender is CastActor actor ? actor.Authoritative.Perks : PlayerModifiers.Of(((PlayerProxy)sender).Player));
		}
		else effects = EnemyPerkRules.ApplyGameEffects(projectile, sender, EnemyPerkEffects.GlassCannonMultiplier());
		if (effects > 0 && projectile.World is SpellWorld world)
			for (int i = 0; i < effects; i++) world.LoadInto(RedTrail, projectile.Entity);
	}

	private static int ApplyPlayerShot(ProjectileBehaviour projectile, PlayerModifiers perks)
	{
		int effects = 0;
		int berserk = 0;
		for (int i = 0; i < projectile.BerserkCopies; i++)
			if (RecoveryAndBerserk.ApplyShotEffect(projectile, "BERSERK", ref effects)) berserk++;
		projectile.BerserkCopies = berserk;
		if (perks.Homing && projectile.World is SpellWorld shotWorld)
			shotWorld.LoadInto("data/entities/misc/homing_weak.xml", projectile.Entity);
		if (perks.LowLife && perks.LowFirst)
			RecoveryAndBerserk.ApplyShotEffect(projectile, "LOW_HP_DAMAGE_BOOST", ref effects, perks.LowLife, EnemyPerkEffects.GlassCannonMultiplier());
		if (perks.Glass)
			RecoveryAndBerserk.ApplyShotEffect(projectile, "DAMAGE_MULTIPLIER", ref effects, perks.LowLife, EnemyPerkEffects.GlassCannonMultiplier());
		if (perks.LowLife && !perks.LowFirst)
			RecoveryAndBerserk.ApplyShotEffect(projectile, "LOW_HP_DAMAGE_BOOST", ref effects, perks.LowLife, EnemyPerkEffects.GlassCannonMultiplier());
		return effects;
	}

	public static int Copies(NoitaEntity shooter)
	{
		if (shooter is not { Alive: true } || shooter.Dying)
			return 0;
		int count = 0;
		var comps = shooter.Components;
		for (int i = 0; i < comps.Count; i++) {
			var c = comps[i];
			if (c.Enabled && c.TypeName == "GameEffectComponent" && c.S("effect") == "BERSERK" &&
				!(c.Entity.Parent is { } parent && parent.HasTag("mortal") && parent.Parent?.Name is "inventory_quick" or "inventory_full"))
				count++;
		}
		if (!shooter.HasChildren)
			return count;
		var children = shooter.Children;
		for (int i = 0; i < children.Count; i++)
			count += Copies(children[i]);
		return count;
	}

	/// <summary>Noita's DamageAboutToBeApplied belongs to the source entity, not its projectile's shooter.</summary>
	public static float DamageMultiplier(NoitaEntity source) => RecoveryAndBerserk.BerserkMultiplier(Copies(source?.Root));
}
