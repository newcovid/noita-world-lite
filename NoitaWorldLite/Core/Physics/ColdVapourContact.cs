using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Physics;

/// <summary>The material-damage scan and settlement for one player's cold vapour exposure.</summary>
internal sealed class ColdVapourContact
{
	private bool _hasScanned;
	private int _lastX, _lastY, _lastScan;
	private int _lastContact = int.MinValue;
	private float _pending;
	private DamageFraction _fraction;

	internal void PauseScan() => _hasScanned = false;

	internal void DiscardPending()
	{
		PauseScan();
		_pending = 0;
	}

	internal void Scan(CellWorld world, float x, float y, int frame, ushort material, int minimum, float rate)
	{
		int cellX = (int)x, cellY = (int)y;
		if (_hasScanned && cellX == _lastX && cellY == _lastY && frame != unchecked(_lastContact + 1) &&
			unchecked(frame - _lastScan) <= 20)
			return;

		_hasScanned = true;
		_lastX = cellX;
		_lastY = cellY;
		_lastScan = frame;

		int count = 0;
		for (int row = (int)(y - 12); row <= (int)(y + 4); row++)
			for (int column = (int)(x - 2); column <= (int)(x + 2); column++)
				if (world.Rules.EffectiveOf(world.Get(column, row)) == material)
					count++;

		// Contact still keeps the scan active when it is below the damage threshold.
		if (count > 0)
			_lastContact = frame;
		if (count >= minimum)
			_pending += count * rate;
	}

	internal int Settle(int frame, int entityId, float hostMultiplier, out DamageFlashKind flash)
	{
		flash = DamageFlashKind.Material;
		if (_pending <= 0 || unchecked((uint)(frame + entityId)) % 15 != 0)
			return 0;

		double amount = (double)_pending * hostMultiplier;
		_pending = 0;
		if (!(amount > 0) || !double.IsFinite(amount))
			return 0;

		_fraction = _fraction.Add(amount, DamageFlashKind.Material, out int whole, out flash);
		return whole;
	}
}
