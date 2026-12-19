using System;
using Terraria;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerSpellWorld
{
	private sealed record ClockSample(long Frame, long Order, long Offset, DateTime Calendar, long Seed, int Plus, double Cursor);
	private ClockSample _latestClock;
	private long _worldOffset;
	private bool _clockPending;
	private long _lastLuaMutation = long.MinValue;
	private bool HasLiveClock => OwnerCastReconciliation.TracksMaterialPhases || _indexed.Count != 0 ||
		DirectComponents.Count != 0 || Explosion.HasScheduled(this) || HasRunningGameEffects ||
		StatusTable.Count != 0 || Particles.Count != 0 || Effects.Count != 0;

	internal long LocalEntityFrame {
		get {
			if (_clockPending && !HasLiveClock) InstallEntityClock();
			return (long)Main.GameUpdateCount + _worldOffset;
		}
	}
	internal void SampleEntityClock(long frame, DateTime calendar, long seed, int plus, double cursor, long age, long order)
	{
		if (frame < 0 || !double.IsFinite(cursor)) throw new System.IO.InvalidDataException("invalid cast entity clock");
		if (_latestClock is { } previous && (frame < previous.Frame ||
			order <= previous.Order && (order != 0 || frame == previous.Frame))) return;
		bool initial = _latestClock == null;
		_latestClock = new(frame,order,frame + age - (long)Main.GameUpdateCount,calendar,seed,plus,cursor);
		_clockPending = true;
		if (initial || !HasLiveClock) InstallEntityClock();
	}
	private void InstallEntityClock()
	{
		var clock = _latestClock;
		_clockPending = false;
		_worldOffset = clock.Offset;
		FrameCounter = (long)Main.GameUpdateCount + _worldOffset;
		_calendarFrame = clock.Frame; _calendar = clock.Calendar;
		Random.WorldSeed = clock.Seed; NewGamePlusCount = clock.Plus;
		// A delayed capture from before a predicted Lua draw cannot roll its shared generator back.
		// An inherited read after an external draw is checked at the exact authoritative callback.
		if (_lastLuaMutation < clock.Frame) {
			Random.Cursor = clock.Cursor;
			ForgetLuaCursorWriter();
		}
	}
	private protected override void LuaCursorChanged() => _lastLuaMutation = Math.Max(_lastLuaMutation,Frame);
}
