using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

internal class ManifoldPoint
{
	internal ContactID id;

	internal Vector2d localPoint;

	internal double normalImpulse;

	internal double tangentImpulse;
}
