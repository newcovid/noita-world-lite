using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

public struct ShapeCastInput
{
	public DistanceProxy proxyA;

	public DistanceProxy proxyB;

	public Transform transformA;

	public Transform transformB;

	public Vector2d translationB;
}
