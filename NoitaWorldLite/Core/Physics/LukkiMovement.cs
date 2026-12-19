namespace NoitaWorld.Core.Physics;

/// <summary>Gravity selected by the original attack_foot_climb.lua, in Noita pixels per second squared.</summary>
public static class LukkiMovement
{
	public const float RestingGravity = 350f;

	public static float Gravity(float previous, float verticalSpeed, bool attached, bool swimming, bool up, bool down)
	{
		float target = RestingGravity;
		// The Down branch returns from the controls callback; the outer Lua callback blends once more.
		if (down)
			previous = Blend(previous, RestingGravity);
		else if (attached || swimming)
			target = up ? -RestingGravity * .8f * (swimming ? 15f : 1f) : -verticalSpeed * 200f;
		return Blend(previous, target);
	}

	private static float Blend(float from, float to) => from * .60f + to * .40f;
}
