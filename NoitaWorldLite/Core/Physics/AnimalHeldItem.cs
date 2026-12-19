using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The AI branch of Inventory2's held transform. The host resolves the hand point and wall ray.</summary>
public static class AnimalHeldItem
{
	public static float AimAngle(NoitaEntity owner, NoitaComponent inventory, NoitaComponent controls, NoitaComponent animal)
	{
		Vec2 aim = controls.V("mAimingVector");
		float angle = aim.X == 0 && aim.Y == 0 ? 0 : (float)Math.Atan2(aim.Y, aim.X);
		if (animal == null) return angle;
		float facing = owner.ScaleX > 0 ? 1 : -1;
		float x = facing, y = 0;
		if (owner.World.Get(animal.I("mGreatestPrey")) != null && owner.World.Frame - animal.I("mLastFrameAttackWasDone") < 30) {
			x = (facing - aim.X) * .5f + aim.X;
			y = (0 - aim.Y) * .5f + aim.Y;
		}
		angle = x == 0 && y == 0 ? 0 : (float)Math.Atan2(y, x);
		if (angle < 0) angle += 2 * MathF.PI;
		Vec2 smooth = inventory.V("mSmoothedItemAngleVec");
		static float Move(float value, float target)
		{
			float step = (target - value < 0 ? -1 : 1) * .2f;
			return step > 0 && value + step > target || step < 0 && target > value + step ? target : value + step;
		}
		smooth = new(Move(smooth.X, (float)Math.Cos(angle)), Move(smooth.Y, (float)Math.Sin(angle)));
		inventory.Set("mSmoothedItemAngleVec", smooth);
		return smooth.X == 0 && smooth.Y == 0 ? 0 : (float)Math.Atan2(smooth.Y, smooth.X);
	}

	public static float RotateForFacing(float angle, float amount, bool mirrored) => !mirrored ? amount * angle :
		angle <= 0 ? (angle + MathF.PI) * amount + MathF.PI : MathF.PI - (MathF.PI - angle) * amount;

	public static void Place(NoitaEntity owner, NoitaEntity item, NoitaComponent inventory, NoitaComponent ability,
		float aimAngle, Vector2 hand, float xOffset, float seconds)
	{
		bool mirrored = owner.ScaleX < 0;
		float recoil = ability.F("mItemRecoil");
		float rotation = RotateForFacing(aimAngle, ability.F("rotate_in_hand_amount", 1), mirrored);
		float kick = ability.F("item_recoil_rotation_coeff", 5) * recoil * (MathF.PI / 180);
		rotation = mirrored ? Math.Min(1.5f * MathF.PI, rotation + kick) : Math.Max(-.5f * MathF.PI, rotation - kick);
		float cosine = (float)Math.Cos(rotation), sine = (float)Math.Sin(rotation);
		float distance = ability.F("item_recoil_offset_coeff", 1) * recoil;
		item.X = (cosine * xOffset + (hand.X + owner.ScaleX * .5f)) - cosine * distance;
		item.Y = (sine * xOffset + (hand.Y + owner.ScaleY * .5f)) - sine * distance;
		ability.Set("mItemRecoil", Math.Max(0, recoil - ability.F("item_recoil_recovery_speed", 15) * seconds));
		item.ScaleX = inventory.F("mIntroEquipItemLerp", 1) * Math.Clamp((owner.World.Frame - inventory.I("mLastItemSwitchFrame")) / 4f, 0, 1);
		item.ScaleY = ability.B("rotate_in_hand", true) && mirrored ? -1 : 1;
		item.Rotation = ability.B("rotate_in_hand", true) ? rotation : 0;
	}
}
