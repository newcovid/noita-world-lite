using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

public struct ShapeCastOutput
{
	public Vector2d point;

	public Vector2d normal;

	public double lambda;

	public int iterations;
}
