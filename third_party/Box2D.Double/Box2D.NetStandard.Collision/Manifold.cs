using System.Diagnostics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

[DebuggerDisplay("localNormal = {localNormal}")]
public class Manifold
{
	internal Vector2d localNormal;

	internal Vector2d localPoint;

	internal int pointCount;

	internal ManifoldPoint[] points = new ManifoldPoint[2];

	internal ManifoldType type;

	public int PointCount
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return pointCount;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public uint GetPointKey(int index)
	{
		return points[index].id.key;
	}

	internal Manifold()
	{
	}

	internal void Reset()
	{
		localNormal = default;
		localPoint = default;
		pointCount = 0;
		type = default;
	}

	internal ManifoldPoint InitializePoint(int index)
	{
		ManifoldPoint point = points[index] ??= new ManifoldPoint();
		point.id = default;
		point.localPoint = default;
		point.normalImpulse = 0;
		point.tangentImpulse = 0;
		return point;
	}
}
