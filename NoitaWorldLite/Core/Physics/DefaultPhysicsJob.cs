using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The JobDefault, RandomMove and first-player Alert transitions used by flying PhysicsAI creatures. Other
/// jobs retain their own dispatch. Native.</summary>
public sealed class DefaultPhysicsJob
{
	private bool _ownsAlert;
	private bool _alertEntryPending;
	public AnimalTaskStack Tasks { get; } = new();
	public bool Alerting { get; private set; }
	public bool EnteredAlert { get; private set; }
	/// <summary>The native pass explicitly selects RandomMove's path logic; pushing state1 alone does not execute it.</summary>
	public bool SelectsRoamingPath { get; private set; }
	/// <summary>The attack-selection notice gate also runs when damage selects a new prey.</summary>
	public bool NoticePlayer(NoitaComponent animal, bool preyIsPlayer)
	{
		if (!preyIsPlayer || animal.B("mHasNoticedPlayer")) return false;
		Tasks.Push(animal, 9, 24);
		_ownsAlert = _alertEntryPending = true;
		return true;
	}
	public bool Update(NoitaComponent animal, bool hasPrey, bool hasPathNode, bool preyIsPlayer = false, bool advanceTimers = true)
	{
		EnteredAlert = false;
		SelectsRoamingPath = false;
		if (advanceTimers) Tasks.Expire(animal);
		int state = animal.I("ai_state");
		if (state == 0 && animal.I("ai_state_timer") == 0 && animal.S("preferred_job") == "JobDefault") {
			state = 18; animal.Set("ai_state", state);
			animal.Set("mAiStateLastSwitchFrame", animal.World.Frame);
		}
		long frame = animal.World.Frame;
		Alerting = state == 9 && _ownsAlert;
		if (Alerting) {
			if (_alertEntryPending) {
				_alertEntryPending = false; EnteredAlert = true;
				animal.Set("mHasFoundPrey", true); animal.Set("mHasNoticedPlayer", true);
			}
			return false;
		}
		if (state != 9) _ownsAlert = false;
		if (state != 1 && state != 18) return false;
		if (state == 1) { SelectsRoamingPath = true; return true; }
		animal.Set("ai_state_timer", frame + 2);
		if (!CreaturePerception.HuntingAllowed(animal)) return false;
		if (hasPrey) {
			animal.Set("mFramesWithoutTarget", 0);
			// The native pass checks the prey's player_unit tag, then pushes Alert for24 frames. Its entry records both
			// flags; sensing alone does not set them.
			NoticePlayer(animal, preyIsPlayer);
			return false;
		}
		if (!animal.B("mHasFoundPrey")) {
			Tasks.Push(animal, 1, 60);
			return true;
		}
		if (hasPathNode) { animal.Set("mFramesWithoutTarget", 0); return true; }
		int missing = animal.I("mFramesWithoutTarget");
		if (missing > 40) { SelectsRoamingPath = true; return true; }
		animal.Set("mFramesWithoutTarget", missing + 1);
		return false;
	}
}
