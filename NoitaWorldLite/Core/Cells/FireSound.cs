using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

/// <summary>The original worker fire slots smooth their desired level and bypass the slower grain decay.</summary>
internal struct FireSoundMix(float gain)
{
	private Vector2 _target;
	private float _desired, _applied;
	internal Vector2 Position { get; private set; }
	internal float Intensity => _applied * gain;

	internal void Step(IReadOnlyList<MaterialSoundRegion> regions, Vector2 listener)
	{
		float raw = MaterialSoundRegion.Fold(regions, listener, ref _target);
		_desired += (raw - _desired) * .75f;
		Position += (_target - Position) * (.2f * MathF.Min(.5f, MathF.Sqrt(_desired * gain)));
		_applied = _desired > _applied ? _applied + (_desired - _applied) * (5f / WorldScale.TicksPerSecondF) : _desired;
	}
}
