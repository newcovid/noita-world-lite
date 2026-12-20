using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// How Noita's blows land on a Terraria character: a typical character of each progression tier dies to as many of
/// them as Noita's player does at the depth that tier meets. Its life against the Noita player's there, and its
/// defence as a share of the blow (the share it takes off a typical Terraria enemy's hit of that tier), not
/// Terraria's flat subtraction that would leave Noita's many small hits at 1.
/// </summary>
public static class PlayerHarm
{
	/// <summary>Classic Terraria defense effectiveness (0.5). Higher-difficulty reference hits scale proportionally so the defense curve keeps its shape across Classic (0.5), Expert (0.75), and Master/Legendary (1.0).</summary>
	public const float ClassicDefenseEffectiveness = 0.5f;
	/// <summary>Floor on <see cref="DefenseShare"/> so extreme defense stacking remains bounded.</summary>
	public const float MinDefenseShare = 0.25f;
	/// <summary>Ceiling on <see cref="DefenseShare"/> so low/zero-defense builds never explode.</summary>
	public const float MaxDefenseShare = 1.65f;

	/// <summary>
	/// A tier's typical Lite character (Terraria life and defence, without Noita heart max-life gain), the typical Classic
	/// contact hit of its Terraria enemies, and Noita's player at the depth the tier meets (100 life, a heart a biome, the mountains' +10).
	/// </summary>
	public readonly record struct Typical(float Life, float Defense, float Hit, float NoitaLife);

	public static readonly Typical[] Tiers = {
		new(120,  4,  15, 100), new(200, 10,  20, 135), new(280, 15,  30, 170), new(360, 19,  35, 205), new(400, 26,  50, 240),
		new(400, 38,  65, 275), new(475, 50,  75, 310), new(500, 60,  85, 345), new(500, 75, 100, 345),
	};

	public static Typical At(int tier) => Tiers[Math.Clamp(tier, 0, Tiers.Length - 1)];

	/// <summary>A Noita blow on the character before its defence: the typical character's life against Noita's player's.</summary>
	public static float LifeShare(int tier) => At(tier).Life / At(tier).NoitaLife;

	/// <summary>What the character's defence leaves of a Noita blow, against what the tier's typical defence leaves.</summary>
	public static float DefenseShare(float defense, float effectiveness, int tier)
	{
		Typical t = At(tier);
		float ratio = Left(defense, effectiveness, t.Hit) / Left(t.Defense, effectiveness, t.Hit);
		return Math.Clamp(ratio, MinDefenseShare, MaxDefenseShare);
	}

	/// <summary>What the character's defence leaves of a Noita blow on its own (balance adjustments off): its share of the tier's typical hit.</summary>
	public static float DefenseLeft(float defense, float effectiveness, int tier) => Left(defense, effectiveness, At(tier).Hit);

	private static float Left(float defense, float effectiveness, float hit)
	{
		float scaledHit = hit * Math.Max(1f, effectiveness / ClassicDefenseEffectiveness);
		return 1f - Math.Clamp(defense * effectiveness / scaledHit, 0f, 0.9f);
	}

	public static float Scale(float damage, float sourceScale, float harm, bool scaled = true) =>
		scaled ? damage / Math.Max(1e-3f, sourceScale) * harm : damage;
}
