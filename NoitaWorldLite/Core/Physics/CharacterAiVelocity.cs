using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's AI walking/flying velocity, before character collision and animation. PhysicsAI keeps this
/// CharacterData velocity independently of its rigid body's motion.</summary>
public static class CharacterAiVelocity
{
	internal readonly record struct WaterEntrySample(Vector2 Velocity, int DryFrames, int SwimmingFrames, bool OnGround)
	{
		// The native pass queues a splash on the first wet update, before buoyancy and drag.
		internal bool Splashes => SwimmingFrames == 0 && DryFrames > 15 && !OnGround &&
			Velocity.Y > 0 && Velocity.Length() > 40;

		internal float Intensity(float minimum, float maximum, float speedDivisor, float scale) =>
			(minimum + (maximum - minimum) * (Velocity.Length() / speedDivisor)) * scale;
	}

	public static Vector2 Advance(NoitaComponent platform, NoitaComponent controls, NoitaComponent character,
		long frame, float entityY, bool swimming = false, bool confused = false,
		bool leftFootOccupied = false, bool rightFootOccupied = false, float dt = 1f / 60, bool acceptJumpCommand = true) =>
		Advance(platform, controls, character, frame, entityY, out _, swimming, confused,
			leftFootOccupied, rightFootOccupied, dt, acceptJumpCommand);

	internal static Vector2 Advance(NoitaComponent platform, NoitaComponent controls, NoitaComponent character,
		long frame, float entityY, out WaterEntrySample entry, bool swimming = false, bool confused = false,
		bool leftFootOccupied = false, bool rightFootOccupied = false, float dt = 1f / 60, bool acceptJumpCommand = true)
	{
		entry = default;
		Vec2 previous = character.V("mVelocity");
		float gravity = platform.F("pixel_gravity", 600) * dt;
		Vector2 velocity = new(previous.X, previous.Y);
		bool fly = controls.B("mButtonDownFly"), left = controls.B("mButtonDownLeft"), right = controls.B("mButtonDownRight");
		bool ground = character.B("is_on_ground");
		long sinceFly = frame - controls.I("mButtonFrameFly");
		if (!platform.B("mIsPrecisionJumping")) {
			if (ground && (controls.B("mButtonDownUp") && frame - controls.I("mButtonFrameUp") <= platform.I("jump_keydown_buffer", 2) ||
				fly && sinceFly <= platform.I("jump_keydown_buffer", 2))) {
				velocity.Y = platform.F("jump_velocity_y", -175);
				if (right) velocity.X += platform.F("jump_velocity_x");
				if (left) velocity.X -= platform.F("jump_velocity_x");
			}
			float energy = character.F("mFlyingTimeLeft", 1000);
			if (!fly) {
				if (ground || sinceFly > character.I("flying_in_air_wait_frames", 44))
					energy += character.F(ground ? "fly_recharge_spd_ground" : "fly_recharge_spd") * dt;
				float throttle = platform.F("mFlyThrottle");
				platform.Set("mFlyThrottle", throttle - throttle * dt * 20);
			}
			else if (!character.B("flying_needs_recharge") || energy > 0) {
				float target = controls.F("mFlyingTargetY");
				if (sinceFly == 1 || !platform.B("fly_smooth_y", true)) platform.Set("mSmoothedFlyingTargetY", target);
				else platform.Set("mSmoothedFlyingTargetY", platform.F("mSmoothedFlyingTargetY") + (target - platform.F("mSmoothedFlyingTargetY")) * .05f);
				float dy = platform.F("mSmoothedFlyingTargetY") - entityY;
				float desired = Clamp(platform.F("fly_speed_mult") * dy - gravity,
					-platform.F("fly_speed_max_up"), platform.F("fly_speed_max_down"));
				velocity.Y = Approach(velocity.Y, desired, platform.F("fly_speed_change_spd", 5));
			}
			if ((fly || sinceFly <= character.I("flying_recharge_removal_frames", 8) && velocity.Y < 0) &&
				energy > 0 && character.B("flying_needs_recharge") && !swimming) energy -= dt;
			character.Set("mFlyingTimeLeft", energy);
			velocity.Y += gravity;
			float desiredX = Clamp(platform.F(fly ? "fly_velocity_x" : "run_velocity", fly ? 30 : 40),
				platform.F("velocity_min_x", -50), platform.F("velocity_max_x", 50));
			if (controls.B("mButtonDownRun")) desiredX *= 2;
			desiredX = left ? -desiredX : right ? desiredX : 0;
			if (character.B("is_on_slippery_ground")) {
				velocity.X += (desiredX - velocity.X) * platform.F("accel_x", 1) * (left || right ? .15f : .085f);
				if (leftFootOccupied != rightFootOccupied) velocity.X += leftFootOccupied ? 1.5f : -1.5f;
			}
			else velocity.X = fly && !ground ? velocity.X + (desiredX - velocity.X) * platform.F("accel_x_air", .1f) :
				Approach(velocity.X, desiredX, platform.F("accel_x", 1));
		}
		velocity = CharacterPrecisionJump.Advance(platform, controls, character, velocity, gravity, swimming, confused, acceptJumpCommand);
		if (swimming) {
			int swimmingFrames = platform.I("mFramesSwimming");
			entry = new(velocity, platform.I("mFramesNotSwimming", 10), swimmingFrames, ground);
			platform.Set("mFramesSwimming", swimmingFrames + 1); platform.Set("mFramesNotSwimming", 0);
			float buoyancy = platform.F(controls.B("mButtonDownDown") ? "swim_down_buoyancy_coeff" : fly ? "swim_up_buoyancy_coeff" : "swim_idle_buoyancy_coeff",
				controls.B("mButtonDownDown") ? .7f : fly ? .9f : 1.2f);
			float drag = platform.F("swim_drag", .95f);
			velocity.X *= drag * platform.F("swim_extra_horizontal_drag", .9f);
			velocity.Y = drag * (velocity.Y - buoyancy * gravity);
		}
		else { platform.Set("mFramesNotSwimming", platform.I("mFramesNotSwimming", 10) + 1); platform.Set("mFramesSwimming", 0); }
		float sticky = character.F("ground_stickyness");
		if (sticky > 0) {
			velocity.X -= MathF.Min(MathF.Abs(velocity.X) * .3f, sticky / 3) * (velocity.X < 0 ? -1 : 1);
			velocity.Y -= MathF.Min(MathF.Abs(velocity.Y) * .3f, sticky / 3) * (velocity.Y < 0 ? -1 : 1);
		}
		velocity.Y = Clamp(velocity.Y, platform.F("velocity_min_y", -200), platform.F("velocity_max_y", 200));
		character.Set("mVelocity", new Vec2(velocity.X, velocity.Y));
		return velocity;
	}
	private static float Clamp(float value, float min, float max) => MathF.Max(min, MathF.Min(value, max));
	private static float Approach(float previous, float desired, float coefficient)
	{
		float next = previous + coefficient * (desired - previous);
		return (desired - next < 0) == (desired - previous < 0) ? next : desired;
	}
}
