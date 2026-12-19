using System;
using NoitaWorld.Content.Cells;
using Terraria.ID;

namespace NoitaWorld.Content.Perks;

public sealed partial class LitePerkPlayer
{
	private bool FireWard => Has("PROTECTION_FIRE") || LitePerkMatter.HasFireWard(Player);
	internal bool RadioactiveMaterialWard => Has("PROTECTION_RADIOACTIVITY") || LitePerkMatter.HasToxicWard(Player);
	private bool ElectricWard => Has("PROTECTION_ELECTRICITY") || LitePerkMatter.HasElectricWard(Player);
	internal bool CleanDefense => Has("STAINLESS_ARMOUR") && !Stains.HasActive(Player);
	internal bool BlocksDamage(string type) => type switch {
		"fire" => FireWard,
		"explosion" => Has("PROTECTION_EXPLOSION"),
		"melee" => Has("PROTECTION_MELEE"),
		"electricity" => ElectricWard,
		_ => false,
	};

	internal float DamageTaken(string type, bool native)
	{
		if (native && BlocksDamage(type))
			return 0;
		float damage = type != "healing" && CleanDefense ? 0.5f : 1f;
		if (native && (type is "projectile" or "explosion") && Has("ORBIT"))
			damage *= 1.33f;
		if (native && type == "projectile") {
			if (Has("PROJECTILE_REPULSION")) damage *= 1.26f;
			if (Has("DUPLICATE_PROJECTILE")) damage *= 1.25f;
			if (Has("REVENGE_TENTACLE")) damage *= 0.75f;
			if (Has("REVENGE_BULLET")) damage *= 0.8f;
		}
		if (native && type == "explosion" && Has("REVENGE_BULLET")) damage *= 0.8f;
		if (type != "healing" && Has("TELEPORTITIS")) damage *= Runtime.EnemyPerkEffects.TeleportitisMultiplier();
		return damage * (native ? LitePerkMatter.ExtraTaken(Player, type) : 1f);
	}

	internal bool PreventsStatus(string effect) => effect switch {
		"ON_FIRE" => FireWard || Player.lavaImmune && Player.buffImmune[BuffID.OnFire],
		"ELECTROCUTION" => ElectricWard,
		_ => false,
	};

	private static readonly int[] Burning = [BuffID.OnFire, BuffID.OnFire3, BuffID.Burning];
	private static readonly int[] Toxic = [BuffID.Poisoned, BuffID.Venom];

	private void ApplyHostProtections()
	{
		if (FireWard) Protect(Burning);
		if (RadioactiveMaterialWard) Protect(Toxic);
		if (ElectricWard) {
			Player.buffImmune[BuffID.Electrified] = true;
			Player.ClearBuff(BuffID.Electrified);
		}
	}

	private void Protect(int[] buffs)
	{
		foreach (int buff in buffs) {
			Player.buffImmune[buff] = true;
			Player.ClearBuff(buff);
		}
	}
}
