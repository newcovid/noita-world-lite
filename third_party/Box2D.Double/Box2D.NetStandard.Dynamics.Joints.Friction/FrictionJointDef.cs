using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Friction;

public class FrictionJointDef : JointDef
{
	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public double maxForce;

	public double maxTorque;

	public void Initialize(Body bA, Body bB, in Vector2d anchor)
	{
		bodyA = bA;
		bodyB = bB;
		localAnchorA = bodyA.GetLocalPointPrecise(in anchor);
		localAnchorB = bodyB.GetLocalPointPrecise(in anchor);
	}
}
