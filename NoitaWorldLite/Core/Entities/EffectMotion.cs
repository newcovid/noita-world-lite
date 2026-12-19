using System;

namespace NoitaWorld.Core.Entities;

/// <summary>
/// The game effects that change how fast an entity walks and flies (game effect pass): while one is on an entity,
/// its CharacterPlatformingComponent's velocity_min_x, velocity_max_x, run_velocity and fly_velocity_x are
/// multiplied by the effect's factor; jumping, falling and the acceleration keep theirs. Two such effects multiply
/// together.
/// </summary>
public static class EffectMotion
{
	/// <summary>GAMEEFFECT_MOVEMENT_FASTER_SPEED_MULTIPLIER (magic_numbers.xml sets 1.5).</summary>
	public const float Faster = 1.5f;

	/// <summary>GAMEEFFECT_MOVEMENT_FASTER_2X_SPEED_MULTIPLIER (its default in the game; magic_numbers.xml leaves it).</summary>
	public const float Faster2X = 2.5f;

	/// <summary>GAMEEFFECT_MOVEMENT_SLOWER_SPEED_MULTIPLIER_MIN / _MAX (their defaults in the game; magic_numbers.xml leaves them).</summary>
	public const float SlowerMin = 0.6f, SlowerMax = 0.85f;

	/// <summary>MOVEMENT_SLOWER: halfway between the two, (MIN − MAX) × 0.5 + MAX = 0.725.</summary>
	public const float Slower = (SlowerMin - SlowerMax) * 0.5f + SlowerMax;

	/// <summary>MOVEMENT_SLOWER_2X: half of that, 0.3625.</summary>
	public const float Slower2X = Slower * 0.5f;

	/// <summary>
	/// FASTER_LEVITATION: the levitation's top climbing and sinking speeds (fly_speed_max_up / _down, inferred from
	/// the field order) × 1.75 every frame, a constant in the game; the sideways flying speed keeps its own.
	/// </summary>
	public const float FasterLevitation = 1.75f;

	/// <summary>The effects this class covers, by Noita's effect name.</summary>
	public static readonly string[] Effects = { "MOVEMENT_FASTER", "MOVEMENT_FASTER_2X", "MOVEMENT_SLOWER", "MOVEMENT_SLOWER_2X", "FROZEN_SPEED_UP" };

	/// <summary>The factor one effect puts on the walking and flying speeds (1 for any other effect).</summary>
	public static float Factor(string effect) => effect switch {
		"MOVEMENT_FASTER" => Faster,
		"MOVEMENT_FASTER_2X" => Faster2X,
		"MOVEMENT_SLOWER" => Slower,
		"MOVEMENT_SLOWER_2X" => Slower2X,
		"FROZEN_SPEED_UP" => 2f,
		_ => 1f,
	};

	/// <summary>The walking and flying speed factor of an entity, given which effects are on it.</summary>
	public static float SpeedFactor(Func<string, bool> has)
	{
		float f = 1f;
		foreach (string e in Effects)
			if (has(e))
				f *= Factor(e);
		return f;
	}
}
