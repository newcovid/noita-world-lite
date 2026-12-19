using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

public struct RayCastInput
{
	public Vector2d p1;

	public Vector2d p2;

	public double maxFraction;
}
