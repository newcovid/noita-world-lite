using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>The world-state blood LensValue shared by native hit spray and corpse budgets.</summary>
internal sealed class BloodGovernor
{
	internal const string Effect = "GLOBAL_GORE";
	internal const string MultiplierKey = "GAMEEFFECT_GLOBAL_GORE_GORE_MULTIPLIER";

	private readonly HashSet<int> _holders = new();
	private long _lastWrite = -2;
	private int _multiplier = 1;

	internal (int Multiplier, bool Alternate) Read(long frame) =>
		frame - _lastWrite <= 1 ? (_multiplier, true) : (1, false);

	// Game effect pass applies the magic multiplier to the first effect on each owner and doubles for each additional
	// one. A new frame's writes start from the base value.
	internal void Publish(int owner, long frame, int firstEffectMultiplier)
	{
		if (frame != _lastWrite) {
			_holders.Clear();
			_lastWrite = frame;
			_multiplier = 1;
		}
		int factor = _holders.Add(owner) ? firstEffectMultiplier : 2;
		_multiplier = (int)Math.Min((long)_multiplier * factor, int.MaxValue);
	}
}
