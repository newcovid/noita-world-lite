using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Data;

namespace NoitaWorld.Content.Runtime;

/// <summary>The visual part of a stock managed status holder, selected jointly by dose and contact.</summary>
internal sealed class IngestionOpticalStatus(string id)
{
	private IngestionDose _dose, _priorDose, _hud;
	private readonly OpticalIngestionTimeline _timeline = new();

	internal static bool Supports(string status) => status is IngestionDose.NightVision or IngestionDose.Trip;

	internal double Dose(uint tick) => _dose.At(tick);
	internal StatusInfo ActiveDoseStatus(StatusList statuses, uint tick) => _dose.ActiveStatus(statuses, id, tick);
	internal void ClearDose() => _dose = _priorDose = default;

	internal void Drink(uint tick, double cells, float amount, ushort material)
	{
		_priorDose = _dose;
		_dose = _dose.Drink(tick, cells, amount, material);
	}

	internal uint Profiles(uint tick) => _timeline.Profiles(tick);
	internal int FoodPoisoningUpdates(uint tick) => _timeline.FoodPoisoningUpdates(tick);

	internal IngestionDose Hud => _hud;

	internal void Suspend()
	{
		_timeline.Clear();
		_hud = default;
	}

	internal bool Update(TWorld world, PlayerProxy owner, uint tick, bool foodPoisonProtected = false)
	{
		IngestionDose dose = _dose.SampledAt == tick ? _priorDose : _dose;
		double remaining = dose.At(tick);
		// The HUD consumes the dosage sample from before this update's status calculation.
		_hud = new(dose.At(unchecked(tick - 1)), tick, dose.CauseAt(tick));
		var statuses = NoitaRuntime.Statuses;
		float stain = Stains.Value(owner.Player, id);
		StatusInfo status = remaining > 0 ? dose.ActiveStatus(statuses, id, tick)
			: stain >= Core.Cells.SpriteStains.On ? statuses?.AtStainAmount(id, stain) : null;
		var desired = StatusPostEffects.ManagedProfile(status?.EffectEntity);
		_timeline.Update(desired.Index, desired.Lifetime, tick, desired.CueDelay, desired.FoodPoisonFrames,
			allowBirth: desired.FoodPoisonFrames == 0 || !foodPoisonProtected);
		int cues = _timeline.CountVisualCues(tick);
		if (cues == 0 && id == IngestionDose.Trip && _timeline.TicksUntilVisualCue(tick) is <= FungalShiftRuntime.PreparationLead and var ahead)
			FungalShiftRuntime.Prepare(world, owner, unchecked(tick + ahead));
		for (; cues > 0; cues--) {
			TripEyes.TrySpawn(world, owner.X, owner.Y, tick);
			if (FungalShiftRuntime.TryShift(world, owner)) ClearDose();
		}
		return _dose.At(tick) > 0 || _hud.RawSeconds > 0 || Profiles(tick) != 0;
	}
}
