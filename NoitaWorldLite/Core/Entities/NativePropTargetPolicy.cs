using System;
using System.Collections.Generic;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Core.Entities;

public readonly record struct PropTargetSpec(string File, bool Chaseable, bool Killable);

/// <summary>
/// Authoritative registry of pure Noita entities that receive a lightweight host target proxy
/// (<c>NativePropTargetNpc</c>) for Terraria weapon, minion, whip, and projectile targeting.
/// </summary>
public static class NativePropTargetPolicy
{
	public const string WizardOrbDeathFile = "data/entities/animals/boss_wizard/wizard_orb_death.xml";
	public const string WizardOrbBloodFile = "data/entities/animals/boss_wizard/wizard_orb_blood.xml";
	public const string GhostCrystalFile = "data/entities/buildings/ghost_crystal.xml";
	public const string DarkGhostCrystalFile = "data/entities/buildings/darkghost_crystal.xml";

	private static readonly Dictionary<string, PropTargetSpec> Registry = new(StringComparer.OrdinalIgnoreCase) {
		[WizardOrbDeathFile] = new(WizardOrbDeathFile, Chaseable: true, Killable: true),
		[WizardOrbBloodFile] = new(WizardOrbBloodFile, Chaseable: false, Killable: false),
		[GhostCrystalFile] = new(GhostCrystalFile, Chaseable: true, Killable: true),
		[DarkGhostCrystalFile] = new(DarkGhostCrystalFile, Chaseable: true, Killable: true),
	};

	public static IReadOnlyCollection<PropTargetSpec> All => Registry.Values;

	public static bool TryGet(string file, out PropTargetSpec spec)
	{
		if (string.IsNullOrWhiteSpace(file)) {
			spec = default;
			return false;
		}
		string normalized = WakArchive.Normalize(file.Trim());
		while (normalized.Contains("//", StringComparison.Ordinal))
			normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
		return Registry.TryGetValue(normalized, out spec);
	}

	public static string ResolveFallbackChannel(bool isSummonMeleeSpeed, bool isMelee) =>
		isSummonMeleeSpeed || isMelee ? "melee" : "projectile";

	public static int ResolveProxyLife(double preciseHp, int damageUnit, bool dead, bool killable, int lifeMax)
	{
		int max = Math.Max(1, lifeMax);
		if (dead && killable)
			return 0;
		if (!double.IsFinite(preciseHp) || damageUnit <= 0)
			return max;
		int scaled = (int)Math.Clamp(Math.Ceiling(preciseHp * damageUnit), 1, max);
		return Math.Clamp(scaled, 1, max);
	}

	public static (int Width, int Height, float CenterOffsetX, float CenterOffsetY) ComputeWorldBounds(
		float minX, float maxX, float minY, float maxY, float pxScale)
	{
		float spanX = MathF.Max(1f, maxX - minX);
		float spanY = MathF.Max(1f, maxY - minY);
		int width = Math.Max(8, (int)MathF.Ceiling(spanX * pxScale));
		int height = Math.Max(8, (int)MathF.Ceiling(spanY * pxScale));
		return (width, height, (minX + maxX) * 0.5f, (minY + maxY) * 0.5f);
	}
}
