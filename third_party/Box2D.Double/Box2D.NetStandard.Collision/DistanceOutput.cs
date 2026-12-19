using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

public struct DistanceOutput
{
	public Vector2d pointA;

	public Vector2d pointB;

	public double distance;

	public int iterations;
}
