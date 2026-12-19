using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Ranged muzzle placement and turret aiming, before projectile spawning.</summary>
public static class AnimalRangedAim
{
	public readonly record struct Result(Vector2 Muzzle, Vector2 Target, bool FacingAllowed);
	public readonly record struct SightRay(Vector2 Start, Vector2 Direction, float Length)
	{
		public Vector2 End => Start + Direction * Length;
	}

	/// <summary>offset the start five pixels toward the target, then recompute length without reversing direction.</summary>
	public static SightRay LaserSight(Vector2 muzzle, Vector2 target)
	{
		Vector2 delta = target - muzzle;
		Vector2 direction = delta.LengthSquared() > 0 ? Vector2.Normalize(delta) : Vector2.Zero;
		Vector2 start = muzzle + direction * 5;
		return new(start, direction, Vector2.Distance(start, target));
	}
	public static Result Place(NoitaEntity owner, NoitaComponent animal, NoitaComponent attack, Vector2 target)
	{
		float x = attack.F("attack_ranged_offset_x") * owner.ScaleX, y = attack.F("attack_ranged_offset_y") * owner.ScaleY;
		float c = MathF.Cos(owner.Rotation), s = MathF.Sin(owner.Rotation);
		Vector2 muzzle = new(owner.X + c * x - s * y, owner.Y + s * x + c * y);
		bool rotating = attack.B("attack_ranged_aim_rotation_enabled"), turret = animal.B("is_static_turret");
		if (rotating) {
			float facing = target.X - muzzle.X > 0 ? 1 : -1, angle = animal.F("mRangedAttackCurrentAimAngle");
			c = MathF.Cos(angle); s = MathF.Sin(angle);
			x = attack.F("attack_ranged_offset_x"); y = attack.F("attack_ranged_offset_y") * facing;
			muzzle = new(owner.X + c * x - s * y + attack.F("attack_ranged_root_offset_x") * owner.ScaleX,
				owner.Y + s * x + c * y + attack.F("attack_ranged_root_offset_y"));
		}
		if (turret) {
			float facing = owner.ScaleX < 0 ? -1 : 1, desired = target.X - muzzle.X < 0 ? -1 : 1;
			target = new(muzzle.X + MathF.Abs(target.X - muzzle.X) * facing, muzzle.Y);
			return new(muzzle, target, facing == desired);
		}
		if (!rotating) owner.ScaleX = MathF.Abs(owner.ScaleX) * (target.X - owner.X > 0 ? 1 : -1);
		return new(muzzle, target, true);
	}
	public static bool Turn(NoitaComponent animal, NoitaComponent attack, Vector2 delta)
	{
		if (!attack.B("attack_ranged_aim_rotation_enabled")) return true;
		float wanted = delta == Vector2.Zero ? 0 : MathF.Atan2(delta.Y, delta.X), current = animal.F("mRangedAttackCurrentAimAngle");
		static float Wrap(float angle) { angle %= MathF.Tau; return angle < 0 ? angle + MathF.Tau : angle; }
		float a = Wrap(wanted), b = Wrap(current);
		if (a >= b + MathF.PI) b += MathF.Tau;
		else if (a < b - MathF.PI) a += MathF.Tau;
		float difference = a - b;
		float next = current + attack.F("attack_ranged_aim_rotation_speed", 3) * MathF.Min(1, MathF.Abs(difference)) * (difference < 0 ? -1 : 1);
		animal.Set("mRangedAttackCurrentAimAngle", next);
		if (attack != animal) attack.Set("mRangedAttackCurrentAimAngle", next);
		// Native compares against PI / (360 / configured angle), before applying this frame's turn.
		return MathF.Abs(difference) < MathF.PI / (360 / attack.F("attack_ranged_aim_rotation_shooting_ok_angle_deg", 10));
	}
}
