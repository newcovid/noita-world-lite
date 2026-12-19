using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>One resident chemical voice fed by the positive gain of committed reactions in each 64-pixel worker.</summary>
internal struct ChemicalSoundMix
{
	private Vector2 _target;
	private float _desired, _applied;
	internal Vector2 Position { get; private set; }
	internal float Intensity => _applied * 200f;

	internal void Step(IReadOnlyList<MaterialSoundRegion> regions, Vector2 listener)
	{
		float raw = MaterialSoundRegion.Fold(regions, listener, ref _target);
		Position += (_target - Position) * .1f;
		_desired += (raw - _desired) * .75f;
		_applied += (_desired - _applied) * (_desired > _applied ? 5f / WorldScale.TicksPerSecondF : 2.5f / WorldScale.TicksPerSecondF);
	}
}
