using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal struct VelocityConstraintPoint
{
	internal double normalImpulse;

	internal double normalMass;

	internal Vector2d rA;

	internal Vector2d rB;

	internal double tangentImpulse;

	internal double tangentMass;

	internal double velocityBias;
}
