using System;
using System.Collections.Generic;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The scan envelope and cadence of AnimalAI; the host supplies eligible prey and visibility.</summary>
public static class CreaturePerception
{
	/// <summary>JobDefault waits until its first visit inside the camera radius; later visits do not reset it.</summary>
	public static bool HuntingAllowed(NoitaComponent animal)
	{
		if (animal.B("mHasStartedAttacking")) return true;
		int state = animal.I("ai_state");
		// State0 with preferred JobDefault is its initial job dispatch. Other jobs and interruptions have their own
		// callbacks; this camera gate belongs specifically to native.
		if (state != 18 && (state != 0 || animal.I("ai_state_timer") != 0 || animal.S("preferred_job") != "JobDefault")) return true;
		bool started = false;
		foreach (var (x, y) in animal.World.CameraCenters()) {
			float dx = x - animal.Entity.X, dy = y - animal.Entity.Y;
			if (MathF.Sqrt(dx * dx + dy * dy) < animal.F("max_distance_to_cam_to_start_hunting", 300)) {
				started = true;
				break;
			}
		}
		animal.Set("mHasStartedAttacking", started);
		return started;
	}

	// Animal AI state scan permission table.
	public static bool CanScanState(int state) => state is 0 or 1 or 2 or 3 or 6 or 7 or 8 or 12 or 17 or 18 or 20 or 21;

	internal static NoitaEntity ReferencedPrey(NoitaComponent animal) =>
		animal?.World?.Get(animal.I("mGreatestPrey")) is { HasAnimalReference: true, Dying: false } prey ? prey : null;

	public static NoitaEntity Refresh(NoitaComponent animal, IEnumerable<NoitaEntity> candidates,
		Func<NoitaEntity, bool> visible, CreatureHerdSelection herd = null)
	{
		var owner = animal.Entity;
		var world = owner.World;
		// The native pass leaves the stored perception untouched when sensing is disabled or not due.
		if (!animal.B("sense_creatures", true) || !CanScanState(animal.I("ai_state")) ||
			world.Frame < animal.I("mCreatureDetectionNextCheck"))
			return world.Get(animal.I("mGreatestPrey"));
		animal.Set("mCreatureDetectionNextCheck", unchecked((int)world.Frame + animal.I("creature_detection_check_every_x_frames", 120)));
		float rx = animal.F("creature_detection_range_x", 50), ry = animal.F("creature_detection_range_y", 20);
		NoitaEntity nearest = null;
		float distance = float.PositiveInfinity;
		foreach (var candidate in candidates) {
			if (!candidate.Alive || candidate.Dying || candidate == owner || candidate.Root == owner.Root) continue;
			float dx = candidate.X - owner.X, dy = candidate.Y - owner.Y;
			if (Math.Abs(dx) > rx || Math.Abs(dy) > ry) continue;
			if (!animal.B("sense_creatures_through_walls") && !visible(candidate)) continue;
			float squared = dx * dx + dy * dy;
			if (herd != null) herd.Consider(candidate, squared);
			else if (squared < distance) { nearest = candidate; distance = squared; }
		}
		if (herd != null) {
			nearest = herd.Prey;
			if (herd.Threat is { } threat) threat.HasAnimalReference = true;
			animal.Set("mGreatestThreat", herd.Threat?.Id ?? 0);
		}
		// The native pass stores the entity before assigning its numeric reference.
		if (nearest != null) nearest.HasAnimalReference = true;
		animal.Set("mGreatestPrey", nearest?.Id ?? 0);
		return nearest;
	}
}
