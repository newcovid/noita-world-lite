using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

internal struct SimplexVertex
{
	internal Vector2d wA;

	internal Vector2d wB;

	internal Vector2d w;

	internal double a;

	internal int indexA;

	internal int indexB;
}
