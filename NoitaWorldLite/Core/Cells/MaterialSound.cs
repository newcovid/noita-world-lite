using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

internal readonly record struct MaterialSoundRegion(int ChunkX, int ChunkY, Vector3 WeightedPosition)
{
	/// <summary>Fold the original 64-pixel workers into one weighted target and strongest audible worker.</summary>
	internal static float Fold(IReadOnlyList<MaterialSoundRegion> regions, Vector2 listener, ref Vector2 target,
		MaterialLandingSound landings = default)
	{
		float strongest = 0;
		Vector3 sums = default;
		for (int i = 0; i < regions.Count; i++) {
			var region = regions[i];
			Vector2 center = new(region.ChunkX * CellChunk.Size + CellChunk.Size / 2,
				region.ChunkY * CellChunk.Size + CellChunk.Size / 2);
			float distance = Vector2.Distance(center, listener);
			float gain = 1f - Math.Clamp((distance - 32f) / 260f, 0f, 1f);
			if (gain <= 0)
				continue;
			Vector3 weighted = region.WeightedPosition;
			strongest = Math.Max(strongest, weighted.Z * gain / CellChunk.Area);
			sums += weighted * (gain * gain * gain);
		}
		sums += landings.WeightedPosition;
		if (sums.Z > 0)
			target = new(sums.X / sums.Z, sums.Y / sums.Z);
		return strongest + landings.Peak;
	}
}

/// <summary>Direct contributions from retired particles carrying real material.</summary>
internal struct MaterialLandingSound
{
	internal Vector3 WeightedPosition { get; private set; }
	internal float Peak { get; private set; }

	internal void Add(Vector2 position, Vector2 listener, float strength)
	{
		float distance = Vector2.Distance(position, listener);
		float weight = strength * (1f - Math.Clamp((distance - 10f) / 320f, 0f, 1f));
		WeightedPosition += new Vector3(position * weight, weight);
		Peak = Math.Max(Peak, weight);
	}
}

/// <summary>The common envelope of the retained liquid and grain motion voices.</summary>
internal struct MaterialMotionSoundMix
{
	private Vector2 _target;
	private float _applied;
	internal float Raw { get; private set; }
	internal float Desired { get; private set; }
	internal Vector2 Position { get; private set; }
	internal float Intensity { get; private set; }

	internal void Step(IReadOnlyList<MaterialSoundRegion> regions, Vector2 listener, float gain, MaterialLandingSound landings = default)
	{
		Raw = MaterialSoundRegion.Fold(regions, listener, ref _target, landings);
		Desired += (Raw - Desired) * .75f;
		float positionRate = .2f * MathF.Min(.5f, MathF.Sqrt(Desired * gain));
		Position += (_target - Position) * positionRate;
		_applied += (Desired - _applied) * (Desired > _applied ? 5f / WorldScale.TicksPerSecondF : 2.5f / WorldScale.TicksPerSecondF);
		Intensity = _applied * gain;
	}
}

internal struct LiquidDropletSoundMix
{
	private long? _last;
	private Vector2 _target;

	internal Vector2? Step(IReadOnlyList<MaterialSoundRegion> regions, Vector2 listener, long frame, float rawFlow, float desiredFlow)
	{
		if (regions.Count == 0)
			return null;
		MaterialSoundRegion.Fold(regions, listener, ref _target);
		// The native pass checks both liquid flow inputs, then permits the short voice after 15 whole frames.
		if (rawFlow >= .5f || desiredFlow >= .5f || _last is long last && frame - last <= 15)
			return null;
		_last = frame;
		return _target;
	}
}
