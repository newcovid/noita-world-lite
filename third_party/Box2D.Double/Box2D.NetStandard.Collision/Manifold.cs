using System.Diagnostics;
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
