using System;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>Positions from the direct grid-emission branch, in Noita pixels.</summary>
internal readonly record struct GridEmitterShape(
	Vec2 Offset, Vec2 MinOffset, Vec2 MaxOffset, Vec2 RadialRange, float SectorDegrees,
	int Chance, float ImageChance, bool RotateImage);

internal struct GridEmitterTrailCell
{
	private (int X, int Y)? _last;

	internal bool Advance(Vec2 position)
	{
		// The native pass rounds away from zero at half-pixels before comparing the last render-on-grid sample.
		var cell = ((int)(position.X + MathF.CopySign(0.5f, position.X)),
			(int)(position.Y + MathF.CopySign(0.5f, position.Y)));
		if (_last == cell)
			return false;
		_last = cell;
		return true;
	}
}

internal readonly struct GridEmitterPulse
{
	private const float RadiansPerDegree = 0.017453292f;
	private readonly GridEmitterShape _shape;
	private readonly float _angle, _sin, _cos;
	private readonly Vec2 _commonOffset;

	internal float Cos => _cos;
	internal float Sin => _sin;
	internal float VelSin => _angle == 0f ? 0f : _sin;

	internal GridEmitterPulse(GridEmitterShape shape, float rotation, ref uint state)
	{
		_shape = shape;
		_angle = rotation;
		_cos = (float)Math.Cos(rotation);
		_sin = (float)Math.Sin(rotation);
		_commonOffset = RandomOffset(shape, ref state);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool Next(ref uint state, ref Vec2 origin, Vec2 stride, bool imagePulse, ImageEmitterPoint point, out Vec2 position)
	{
		if (!NextPosition(ref state, ref origin, stride, imagePulse, point, out position))
			return false;
		// A direct cell write ignores velocity; the native pass still samples Y, X and direction before it writes.
		state = NoitaRandom.EngineAdvanceSteps(state, 3u);
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool NextPositionNonRadial(ref uint state, ref float originX, ref float originY, float strideX, float strideY, out float px, out float py)
	{
		float jx = Range(_shape.MinOffset.X, _shape.MaxOffset.X, ref state);
		float jy = Range(_shape.MinOffset.Y, _shape.MaxOffset.Y, ref state);
		if (NoitaRandom.EngineRoll15(ref state) % 100 + 1 > _shape.Chance) {
			px = 0f;
			py = 0f;
			return false;
		}
		float localX = _shape.Offset.X + jx;
		float localY = _shape.Offset.Y + jy;
		px = originX + (_cos * localX - _sin * localY);
		py = originY + (_cos * localY + _sin * localX);
		originX += strideX;
		originY += strideY;
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool NextPosition(ref uint state, ref Vec2 origin, Vec2 stride, bool imagePulse, ImageEmitterPoint point, out Vec2 position)
	{
		Vec2 jitter = imagePulse ? _commonOffset : RandomOffset(_shape, ref state);
		position = default;
		if (NoitaRandom.EngineRoll15(ref state) % 100 + 1 > _shape.Chance)
			return false;

		float localX = _shape.Offset.X + jitter.X;
		float localY = _shape.Offset.Y + jitter.Y;
		float x = origin.X + (_cos * localX - _sin * localY);
		float y = origin.Y + (_cos * localY + _sin * localX);
		if (_shape.RadialRange.Y > 0) {
			float radius = MathF.Sqrt(NoitaRandom.EngineUnit(ref state)) * (_shape.RadialRange.Y - _shape.RadialRange.X)
				+ _shape.RadialRange.X;
			float half = _shape.SectorDegrees * RadiansPerDegree * 0.5f;
			float low = _angle - half, high = _angle + half;
			float angle = Range(low, high, ref state);
			x += (float)Math.Cos(angle) * radius;
			y += (float)Math.Sin(angle) * radius;
		}
		else if (imagePulse) {
			if (NoitaRandom.EngineUnit(ref state) * 255f >= point.Chance * _shape.ImageChance)
				return false;
			if (_shape.RotateImage) {
				x += _cos * point.X - _sin * point.Y;
				y += _cos * point.Y + _sin * point.X;
			}
			else {
				x += point.X;
				y += point.Y;
			}
		}
		else {
			origin = new(origin.X + stride.X, origin.Y + stride.Y);
		}

		position = new(x, y);
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Vec2 NextVelocity(Vec2 min, Vec2 max, Vec2 scale, float directionRandomDegrees, ref uint state)
	{
		float y = VelocityRange(min.Y, max.Y, ref state) * scale.Y;
		float x = VelocityRange(min.X, max.X, ref state) * scale.X;
		if (directionRandomDegrees == 0f) {
			NoitaRandom.EngineRoll15(ref state);
			float baseSin = VelSin;
			return new(x * _cos - y * baseSin, x * baseSin + y * _cos);
		}
		float jitter = MathF.Abs(directionRandomDegrees) * RadiansPerDegree;
		float angle = _angle + Range(-jitter, jitter, ref state);
		float sin = (float)Math.Sin(angle), cos = (float)Math.Cos(angle);
		return new(x * cos - y * sin, x * sin + y * cos);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static Vec2 RandomOffset(GridEmitterShape shape, ref uint state) =>
		new(Range(shape.MinOffset.X, shape.MaxOffset.X, ref state), Range(shape.MinOffset.Y, shape.MaxOffset.Y, ref state));

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float VelocityRange(float a, float b, ref uint state) =>
		Range(MathF.Min(a, b), MathF.Max(a, b), ref state);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static float Range(float min, float max, ref uint state) => (max - min) * NoitaRandom.EngineUnit(ref state) + min;
}
