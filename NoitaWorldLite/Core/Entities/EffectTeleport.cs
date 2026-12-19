using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// TELEPORTATION and UNSTABLE_TELEPORTATION (game effect pass): while one is on an entity, a counter grows every
/// frame; once it passes the effect's minimum delay, or before the first teleport, a random 15-bit number taken
/// modulo probability + 1 below the counter sends the entity to a random spot 128–1024 px away, and the counter
/// starts again. The player aims TELEPORTATION: the first ten of the twenty tries go within 22.5° of where it aims.
/// A try is rejected when its spot is outside the world, when the entity's box there, 2 px larger, touches solid
/// ground, for a player when the spot is in another biome (not from a holy mountain), and for anything else when a
/// player is within 100 px of it.
/// </summary>
public sealed class EffectTeleport
{
	/// <summary>The effects, by Noita's effect name.</summary>
	public static readonly string[] Effects = { "TELEPORTATION", "UNSTABLE_TELEPORTATION" };

	/// <summary>Tries for a spot per teleport, and how many of a player's go where it aims.</summary>
	public const int Tries = 20, AimedTries = 10;

	/// <summary>A creature's spot is rejected with a player this near (Noita px).</summary>
	public const float NearPlayer = 100;

	/// <summary>The chance in 100 that a player's teleport goes where it aims (TELEPORTATION always, the unstable one never).</summary>
	public static float AimChance(string effect) => effect is "TELEPORTATION" or "TELEPORTITIS" ? 100f : 0f;

	/// <summary>A GameEffectComponent's teleportation fields (their defaults in the game: 600, 30, 128, 1024).</summary>
	public readonly record struct Rule(int Probability, int DelayMin, float RadiusMin, float RadiusMax)
	{
		public static readonly Rule Default = new(600, 30, 128, 1024);

		/// <summary>The fields read through <paramref name="number"/> (a field's name and its default).</summary>
		public static Rule From(Func<string, float, float> number) => new(
			(int)number("teleportation_probability", Default.Probability),
			(int)number("teleportation_delay_min_frames", Default.DelayMin),
			number("teleportation_radius_min", Default.RadiusMin),
			number("teleportation_radius_max", Default.RadiusMax));
	}

	/// <summary>The fields of the GameEffectComponent giving the effect (the latest one heard of).</summary>
	public Rule Rules { get; set; }

	/// <summary>Frames since the effect started or the last teleport (mCounter), and teleports so far (teleportations_num).</summary>
	public int Counter { get; private set; }

	public int Count { get; private set; }

	public EffectTeleport(Rule rule) => Rules = rule;

	/// <summary>One frame of the effect: whether a teleport is due (<paramref name="rand15"/> gives 0–32767).</summary>
	public bool Due(Func<int> rand15)
	{
		Counter++;
		if (Counter <= Rules.DelayMin && Count != 0)
			return false;
		return rand15() % (Rules.Probability + 1) < Counter;
	}

	/// <summary>A teleport went through: the counter starts again.</summary>
	public void Done()
	{
		Count++;
		Counter = 0;
	}

	/// <summary>
	/// The spot a teleport from (<paramref name="x"/>, <paramref name="y"/>) goes to, or null when every try is rejected.
	/// <paramref name="aim"/> is the angle a player aims at (null for anything else), <paramref name="u"/> gives 0–1,
	/// <paramref name="accept"/> says whether a spot will do.
	/// </summary>
	public static (float x, float y)? Target(float x, float y, Rule rule, float? aim, float aimChance, Func<float> u, Func<float, float, bool> accept)
	{
		double angle0 = u() * 2 * Math.PI;
		if (aim is { } a && aimChance >= u() * 99.99f + 0.01f)
			angle0 = a;
		for (int i = 0; i < Tries; i++) {
			double angle = aim != null && i < AimedTries ? angle0 + u() * Math.PI / 4 - Math.PI / 8 : u() * 2 * Math.PI;
			float d = rule.RadiusMin + u() * (rule.RadiusMax - rule.RadiusMin);
			float tx = x + d * (float)Math.Cos(angle), ty = y + d * (float)Math.Sin(angle);
			if (accept(tx, ty))
				return (tx, ty);
		}
		return null;
	}
}
