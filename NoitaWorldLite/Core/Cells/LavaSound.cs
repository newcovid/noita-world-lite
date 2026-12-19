using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoitaWorld.Core.Cells;

internal readonly record struct LavaSoundRegion(Vector2 Center, int Cells);

/// <summary>Classified rendered pixels in the clipped 32-cell grid attached to the padded view.</summary>
internal sealed class LavaSoundGrid
{
	private const int RegionSize = 32;
	private readonly Dictionary<(int X, int Y), int> _counts = new();
	private readonly List<LavaSoundRegion> _regions = new();
	private ParticleUpdateBounds _view;
	internal IReadOnlyList<LavaSoundRegion> Regions => _regions;

	internal void Begin(ParticleUpdateBounds view)
	{
		_view = view;
		_counts.Clear();
		_regions.Clear();
	}

	internal void AddChunk(int chunkX, int chunkY, ReadOnlySpan<ulong> rows)
	{
		int x = chunkX * CellChunk.Size, y = chunkY * CellChunk.Size;
		int left = Math.Max(x, _view.Left), right = Math.Min(x + CellChunk.Size, _view.Right + 1);
		int top = Math.Max(y, _view.Top), bottom = Math.Min(y + CellChunk.Size, _view.Bottom + 1);
		for (int py = top; py < bottom;) {
			int by = (py - _view.Top) / RegionSize;
			int endY = Math.Min(bottom, _view.Top + (by + 1) * RegionSize);
			for (int px = left; px < right;) {
				int bx = (px - _view.Left) / RegionSize;
				int endX = Math.Min(right, _view.Left + (bx + 1) * RegionSize);
				ulong mask = ((1UL << (endX - px)) - 1) << (px - x);
				int count = 0;
				for (int row = py; row < endY; row++)
					count += BitOperations.PopCount(rows[row - y] & mask);
				if (count > 0)
					_counts[(bx, by)] = _counts.GetValueOrDefault((bx, by)) + count;
				px = endX;
			}
			py = endY;
		}
	}

	internal void Finish()
	{
		foreach (var (bin, count) in _counts) {
			int x = _view.Left + bin.X * RegionSize, y = _view.Top + bin.Y * RegionSize;
			float centerX = x + Math.Min(RegionSize, _view.Right + 1 - x) * .5f;
			float centerY = y + Math.Min(RegionSize, _view.Bottom + 1 - y) * .5f;
			_regions.Add(new(new Vector2(centerX, centerY), count));
		}
	}
}

/// <summary>The original lava event has separate peak-region intensity and occupied-region count parameters.</summary>
internal struct LavaSoundMix
{
	private const float Gain = .0009f;
	private Vector2 _target;
	private float _desired, _applied;
	internal Vector2 Position { get; private set; }
	internal float Intensity => _applied * Gain;
	internal float HeavyIntensity { get; private set; }

	internal void Step(IReadOnlyList<LavaSoundRegion> regions, Vector2 listener)
	{
		float raw = 0f, total = 0f;
		Vector2 sum = default;
		for (int i = 0; i < regions.Count; i++) {
			var region = regions[i];
			float distance = Vector2.Distance(listener, region.Center);
			float weight = region.Cells * (1f - Math.Clamp((distance - 50f) / 650f, 0f, 1f));
			sum += region.Center * weight;
			total += weight;
			raw = Math.Max(raw, weight);
		}
		if (total > 0)
			_target = sum / total;
		_desired += (raw - _desired) * .75f;
		_applied = _desired > _applied ? _applied + (_desired - _applied) * (5f / WorldScale.TicksPerSecondF) : _desired;
		Position += (_target - Position) * (.2f * MathF.Min(.5f, MathF.Sqrt(_desired * Gain)));
		HeavyIntensity = regions.Count / 30f;
	}
}
