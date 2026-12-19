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
	/// <summary>
	/// A tier's typical character (Terraria life and defence, plus the Noita hearts found on the way), the typical contact hit
	/// of its Terraria enemies, and Noita's player at the depth the tier meets (100 life, a heart a biome, the mountains' +10).
	/// </summary>
	public readonly record struct Typical(float Life, float Defense, float Hit, float NoitaLife);

	public static readonly Typical[] Tiers = {
		new(140, 4, 15, 100), new(235, 10, 20, 135), new(310, 15, 30, 170), new(405, 19, 30, 205), new(540, 26, 45, 240),
		new(615, 38, 70, 275), new(690, 50, 60, 310), new(745, 60, 70, 345), new(745, 75, 90, 345),
	};

	public static Typical At(int tier) => Tiers[Math.Clamp(tier, 0, Tiers.Length - 1)];

	/// <summary>A Noita blow on the character before its defence: the typical character's life against Noita's player's.</summary>
	public static float LifeShare(int tier) => At(tier).Life / At(tier).NoitaLife;

	/// <summary>What the character's defence leaves of a Noita blow, against what the tier's typical defence leaves.</summary>
	public static float DefenseShare(float defense, float effectiveness, int tier)
	{
		Typical t = At(tier);
		return Left(defense, effectiveness, t.Hit) / Left(t.Defense, effectiveness, t.Hit);
	}

	/// <summary>What the character's defence leaves of a Noita blow on its own (balance adjustments off): its share of the tier's typical hit.</summary>
	public static float DefenseLeft(float defense, float effectiveness, int tier) => Left(defense, effectiveness, At(tier).Hit);

	private static float Left(float defense, float effectiveness, float hit) => 1 - Math.Clamp(defense * effectiveness / hit, 0, 0.9f);

	public static float Scale(float damage, float sourceScale, float harm, bool scaled = true) =>
		scaled ? damage / Math.Max(1e-3f, sourceScale) * harm : damage;
}
