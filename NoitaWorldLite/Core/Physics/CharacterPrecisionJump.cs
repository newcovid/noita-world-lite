using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>CharacterPlatforming's precision-jump command, hold and exit.</summary>
public static class CharacterPrecisionJump
{
	public static Vector2 Advance(NoitaComponent platform, NoitaComponent controls, NoitaComponent character,
		Vector2 normalVelocity, float gravityStep, bool swimming = false, bool confused = false, bool acceptCommand = true)
	{
		Vector2 velocity = normalVelocity;
		if (platform.B("mIsPrecisionJumping")) {
			Vec2 previous = character.V("mVelocity");
			velocity.X = previous.X;
			int time = platform.I("mPrecisionJumpingTime") + 1;
			platform.Set("mPrecisionJumpingTime", time);
			bool collision = character.B("mCollidedHorizontally") || (swimming || character.B("is_on_ground")) && time >= 3;
			int duration = platform.I("precision_jumping_max_duration_frames", -1), left = platform.I("mPrecisionJumpingTimeLeft");
			bool countdownEnded = left > 0 && --left == 0;
			if (platform.I("mPrecisionJumpingTimeLeft") > 0) platform.Set("mPrecisionJumpingTimeLeft", left);
			if (collision || duration >= 0 && time >= duration || countdownEnded) {
				// The native pass shortens the live KNOCKBACK holder on precision exit.
				foreach (var effect in CreatureAllegiance.Effects(platform.Entity)) {
					if (effect.S("effect") != "KNOCKBACK") continue;
					if (effect.I("frames", -1) is < 0 or > 1) effect.Set("frames", 1);
					break;
				}
				platform.Set("mIsPrecisionJumping", false); platform.Set("mPrecisionJumpingTime", 0); platform.Set("mPrecisionJumpingTimeLeft", 0);
			}
			else velocity.X = platform.F("mPrecisionJumpingSpeedX");
			velocity.Y = previous.Y + gravityStep;
		}
		else if (acceptCommand && controls.V("mJumpVelocity") is var command && command != default) {
			float x = confused ? -command.X : command.X;
			platform.Set("mPrecisionJumpingTime", 0); platform.Set("mIsPrecisionJumping", true); platform.Set("mPrecisionJumpingSpeedX", x);
			velocity += new Vector2(x, command.Y); controls.Set("mJumpVelocity", default(Vec2));
		}
		return velocity;
	}
}
