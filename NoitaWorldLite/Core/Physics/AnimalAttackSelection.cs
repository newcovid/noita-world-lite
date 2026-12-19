using System;
using System.Numerics;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>Default-job attack priority, range, facing and retry gate.</summary>
public static class AnimalAttackSelection
{
	public static int Select(NoitaComponent animal, NoitaEntity target, Func<bool> visible, Func<int> random,
		Vector2? sightOrigin = null, Vector2? aimPoint = null, Func<bool> rangedVisible = null, Func<bool> landingVisible = null, bool allowBasicRanged = true)
	{
		if (target?.Alive != true || target.Dying) return 0;
		float dx = target.X - animal.Entity.X, dy = target.Y - animal.Entity.Y;
		float distance = MathF.Sqrt(dx * dx + dy * dy);
		Vector2 aim = (aimPoint ?? new(target.X, target.Y)) - (sightOrigin ?? new(animal.Entity.X, animal.Entity.Y));
		long frame = animal.World.Frame;
		bool melee = animal.B("attack_melee_enabled", true) && distance <= animal.I("attack_melee_max_distance", 20);
		bool dash = animal.B("attack_dash_enabled") && distance <= animal.F("attack_dash_distance", 50) &&
			frame >= animal.I("mMeleeAttackDashNextFrame");
		float angle = animal.F("creature_detection_angular_range_deg", 90);
		bool rangedRange = distance >= animal.F("attack_ranged_min_distance", 10) &&
			distance <= animal.F("attack_ranged_max_distance", 160) && frame >= animal.I("mRangedAttackNextFrame") &&
			(angle >= 90 || MathF.Atan2(MathF.Abs(aim.Y), MathF.Abs(aim.X)) <= angle * MathF.PI / 180);
		bool ranged = allowBasicRanged && animal.B("attack_ranged_enabled") && rangedRange;
		bool landing = allowBasicRanged && animal.B("attack_landing_ranged_enabled") && rangedRange;
		bool hasMulti = false;
		if (frame >= animal.I("mRangedAttackNextFrame")) {
			animal.Set("mSelectedMultiAttack", -1);
			int index = 0;
			foreach (var attack in animal.Entity.ComponentsOf("AIAttackComponent")) {
				hasMulti = true;
				float fov = attack.F("angular_range_deg", 90);
				// Preserve the exact max-distance comparison order here; the native pass checks the probability for every
				// in-range candidate, including equality.
				if (frame >= attack.I("mNextFrameUsable") && distance >= attack.F("min_distance", 10) &&
					distance <= attack.F("max_distance", 160) && random() % 101 <= attack.I("use_probability", 100) &&
					(fov <= 90 || MathF.Atan2(MathF.Abs(aim.Y), MathF.Abs(aim.X)) <= fov * MathF.PI / 180))
				{
					animal.Set("mSelectedMultiAttack", index);
					landing |= attack.B("attack_landing_ranged_enabled");
				}
				index++;
			}
		}
		bool multi = animal.I("mSelectedMultiAttack", -1) >= 0 && frame >= animal.I("mRangedAttackNextFrame");
		if (hasMulti) ranged = multi;
		landing = landing && landingVisible?.Invoke() == true;
		if (animal.B("is_static_turret") && (animal.Entity.ScaleX < 0 ? -1 : 1) != (dx < 0 ? -1 : 1)) ranged = false;
		if (!melee && !dash && !ranged && !landing) return 0;
		if (frame - animal.I("mAiStateLastSwitchFrame") > 1 && random() % 101 > 49) return 0;
		if (!landing && !visible()) return 0;
		if (!landing && !melee && !dash && rangedVisible != null && !rangedVisible()) return 0;
		return melee ? 13 : dash ? 14 : landing ? 10 : multi ? 16 : 15;
	}
}
