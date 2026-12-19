using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Revolute;

public class RevoluteJointDef : JointDef
{
	public bool enableLimit;

	public bool enableMotor;

	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public double lowerAngle;

	public double maxMotorTorque;

	public double motorSpeed;

	public double referenceAngle;

	public double upperAngle;

	public void Initialize(Body body1, Body body2, Vector2d anchor)
	{
		bodyA = body1;
		bodyB = body2;
		localAnchorA = body1.GetLocalPointPrecise(in anchor);
		localAnchorB = body2.GetLocalPointPrecise(in anchor);
		referenceAngle = body2.GetAnglePrecise() - body1.GetAnglePrecise();
	}
}
