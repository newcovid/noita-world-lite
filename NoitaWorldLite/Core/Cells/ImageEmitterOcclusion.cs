using System;
using System.Buffers.Binary;

namespace NoitaWorld.Core.Cells;

/// <summary>The 360 distance limits learned from cells encountered by an image emitter.</summary>
internal sealed class ImageEmitterOcclusion
{
	private const int BearingCount = 360;
	private const float Unblocked = 1_000_000f;
	private const float RadiansPerDegree = 0.017453292f;
	private const float NativeAngleScale = -57.29578f;
	private static readonly (float X, float Y)[] Directions = MakeDirections();
	private readonly float[] _limits = new float[BearingCount];
	private bool _hasBlock;

	internal ImageEmitterOcclusion() => Array.Fill(_limits, Unblocked);

	internal bool CanReach(int dx, int dy, out int bearing, out float distance)
	{
		float square = (float)((long)dx * dx + (long)dy * dy);
		distance = MathF.Sqrt(square);
		float angle = distance == 0 ? 0 : (float)Math.Atan2(dy / distance, dx / distance);
		bearing = Math.Clamp(179 - (int)(angle * NativeAngleScale), 0, BearingCount - 1);
		float limit = _limits[bearing];
		return square < limit * limit;
	}

	internal void Block(int bearing, float distance)
	{
		_hasBlock = true;
		_limits[bearing] = distance;
		var point = Position(bearing, distance);
		int leftExtent = 0, rightExtent = 0;
		for (int gap = 1; gap < 120; gap++) {
			int left = (bearing - gap + BearingCount) % BearingCount;
			if (Separation(point, Position(left, distance)) > 10f) break;
			int right = (bearing + gap) % BearingCount;
			if (Separation(point, Position(left, _limits[left])) <= 9f) leftExtent = gap;
			if (Separation(point, Position(right, _limits[right])) <= 9f) rightExtent = gap;
		}
		// Existing near neighbours cover intermediate bearings at this shorter distance.
		for (int gap = 1; gap < leftExtent; gap++) Shorten((bearing - gap + BearingCount) % BearingCount, distance);
		for (int gap = 1; gap < rightExtent; gap++) Shorten((bearing + gap) % BearingCount, distance);
	}

	private void Shorten(int bearing, float distance) => _limits[bearing] = Math.Min(_limits[bearing], distance);
	private static (float X, float Y) Position(int bearing, float distance)
		=> (Directions[bearing].X * -distance, Directions[bearing].Y * -distance);

	private static float Separation((float X, float Y) a, (float X, float Y) b)
	{
		float dx = a.X - b.X, dy = a.Y - b.Y;
		return dx * dx + dy * dy;
	}

	private static (float X, float Y)[] MakeDirections()
	{
		var directions = new (float X, float Y)[BearingCount];
		for (int i = 0; i < directions.Length; i++) {
			float angle = i * RadiansPerDegree;
			directions[i] = ((float)Math.Cos(angle), (float)Math.Sin(angle));
		}
		return directions;
	}

	internal byte[] Capture()
	{
		if (!_hasBlock) return Array.Empty<byte>();
		var packed = new byte[BearingCount * sizeof(float)];
		for (int i = 0; i < _limits.Length; i++)
			BinaryPrimitives.WriteSingleLittleEndian(packed.AsSpan(i * sizeof(float)), _limits[i]);
		return packed;
	}

	internal static ImageEmitterOcclusion Restore(byte[] packed)
	{
		if (packed.Length != BearingCount * sizeof(float))
			throw new System.IO.InvalidDataException("Unexpected image emitter distance table length");
		var occlusion = new ImageEmitterOcclusion();
		for (int i = 0; i < BearingCount; i++) {
			float value = BinaryPrimitives.ReadSingleLittleEndian(packed.AsSpan(i * sizeof(float)));
			if (value is < 0 or > Unblocked || !float.IsFinite(value))
				throw new System.IO.InvalidDataException("Invalid image emitter distance");
			occlusion._limits[i] = value;
			occlusion._hasBlock |= value < Unblocked;
		}
		return occlusion;
	}
}
