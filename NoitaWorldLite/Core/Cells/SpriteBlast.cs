using System;
using System.Collections.Generic;

namespace NoitaWorld.Core.Cells;

/// <summary>The host's pixel sprites present when an explosion casts its rays.</summary>
internal interface ISpritePixels
{
	int Count { get; }
	SpriteBounds Bounds(int layer);
	bool At(int layer, int x, int y, out int hp, out int durability);
	bool Remove(int layer, int x, int y, out ushort material, out uint colour);
	void Darken(int layer, int x, int y, float amount);
}

internal readonly record struct SpriteBounds(float Left, float Top, float Right, float Bottom)
{
	public bool IntersectsCircle(float x, float y, float radiusSquared)
	{
		float dx = x - Math.Clamp(x, Left, Right), dy = y - Math.Clamp(y, Top, Bottom);
		return dx * dx + dy * dy < radiusSquared;
	}
}

/// <summary>The sprite bounds and separate ray reach that the blast holds while it sweeps its material pixels.</summary>
internal sealed class SpriteBlast
{
	private const int BucketSide = 16;
	// The native pass doubles the single-precision diagonal before the native pass squares it for the bucket test.
	private static readonly float BucketRadius = MathF.Sqrt(2f * BucketSide * BucketSide) * 2f;
	private static readonly float BucketRadiusSquared = BucketRadius * BucketRadius;
	private readonly int _x, _y, _pad, _origin, _side;
	private readonly SpriteBounds[] _bounds;
	private readonly Dictionary<(int X, int Y), int[]> _buckets = new();
	internal readonly ISpritePixels Pixels;
	internal readonly float[] Reach = new float[Blast.Rays];
	internal readonly float[] Penetration = new float[Blast.Rays];

	internal SpriteBlast(Blast blast, ISpritePixels pixels)
	{
		Pixels = pixels;
		_x = (int)blast.X;
		_y = (int)blast.Y;
		_pad = (int)blast.MaterialScanRadius + 2 * BucketSide;
		_origin = _pad / BucketSide;
		_side = 2 * _pad / BucketSide;
		_bounds = new SpriteBounds[pixels.Count];
		for (int i = 0; i < _bounds.Length; i++)
			_bounds[i] = pixels.Bounds(i);
		for (int i = 0; i < Blast.Rays; i++)
			Reach[i] = Trace(blast, i);
	}

	// The native pass groups sprite bounds against circles around the 16-cell bucket centres.
	internal ReadOnlySpan<int> LayersAt(int x, int y)
	{
		int bx = (x - _x) / BucketSide + _origin, by = (y - _y) / BucketSide + _origin;
		if ((uint)bx >= (uint)_side || (uint)by >= (uint)_side)
			return default;
		if (_buckets.TryGetValue((bx, by), out int[] bucket))
			return bucket;
		float cx = _x + bx * BucketSide + BucketSide / 2 - _pad;
		float cy = _y + by * BucketSide + BucketSide / 2 - _pad;
		List<int> matches = null;
		for (int i = 0; i < _bounds.Length; i++)
			if (_bounds[i].IntersectsCircle(cx, cy, BucketRadiusSquared))
				(matches ??= new()).Add(i);
		bucket = matches?.ToArray() ?? Array.Empty<int>();
		_buckets.Add((bx, by), bucket);
		return bucket;
	}

	// The native pass charges every sprite layer at a changed ray pixel. A stop returns the previous accepted position.
	private float Trace(Blast blast, int ray)
	{
		var (dx, dy, limit) = CellWorld.BlastRay(blast.X, blast.Y, blast.Radius, ray);
		float px = blast.X, py = blast.Y, lastX = px, lastY = py, d2 = 0;
		int energy = blast.RayEnergy;
		for (int step = 1; d2 < limit && step <= 2048; step++) {
			px += dx;
			py += dy;
			int x = (int)px, y = (int)py;
			if (x != (int)lastX || y != (int)lastY) {
				foreach (int layer in LayersAt(x, y)) {
					if (!Pixels.At(layer, x, y, out int hp, out int durability))
						continue;
					int before = energy;
					energy -= hp;
					if (energy < 0)
						Penetration[ray] = (float)before / hp;
					if (energy < 0 || durability > blast.MaxDurability)
						return DistanceSquared(blast, lastX, lastY);
				}
				lastX = px;
				lastY = py;
			}
			d2 = DistanceSquared(blast, px, py);
		}
		return d2;
	}

	private static float DistanceSquared(Blast blast, float x, float y)
	{
		float dx = x - blast.X, dy = y - blast.Y;
		return dx * dx + dy * dy;
	}
}

public sealed partial class CellWorld
{
	// The native pass follows air-cell creation in the y/x scan; the sprite pass shares the cell's impulse and engine stream.
	private void BlastSpritePixels(Blast blast, int x, int y, int dx, int dy, int d2, int sector, float groundReach,
		float radiusSquared, float outerSquared)
	{
		SpriteBlast sprites = blast.Sprites;
		ReadOnlySpan<int> layers = sprites.LayersAt(x, y);
		if (layers.IsEmpty)
			return;
		float reach = sprites.Reach[sector];
		for (int i = -2; i <= 2; i++)
			reach = MathF.Min(reach, sprites.Reach[(sector + i + Blast.Rays) % Blast.Rays]);
		reach = MathF.Min(groundReach, blast.RaggedReach(dx, dy, reach));
		if (reach > 1f && sprites.Penetration[sector] * 3f > blast.Rand01()) {
			float length = MathF.Sqrt(reach) + 1f;
			reach = length * length;
		}
		bool cut = reach > d2;
		foreach (int layer in layers) {
			if (cut) {
				if (!sprites.Pixels.Remove(layer, x, y, out ushort material, out uint colour))
					continue;
				var (vx, vy) = ShardVelocity(blast, PixelForce(blast, dx, dy), false);
				AddBrokenPixel(x, y, material, (vx * .1f, vy * .1f), colour);
			}
			else if (blast.ScorchRadius > 0 && sprites.Pixels.At(layer, x, y, out _, out _)) {
				float amount = CellStains.ScorchAmount(blast.Rand(), sector, blast.ScorchOffset, d2, reach, radiusSquared,
					outerSquared, blast.ScorchTable);
				if (amount > 0)
					sprites.Pixels.Darken(layer, x, y, amount);
			}
		}
	}
}
