using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Motor;

public class MotorJointDef : JointDef
{
	public double angularOffset;

	public double correctionFactor;

	public Vector2d linearOffset;

	public double maxForce;

	public double maxTorque;

	private MotorJointDef()
	{
		maxForce = 1f;
		maxTorque = 1f;
		correctionFactor = 0.3f;
	}

	public void Initialize(Body bA, Body bB)
	{
		bodyA = bA;
		bodyB = bB;
		Vector2d worldPoint = bodyB.GetPositionPrecise();
		linearOffset = bodyA.GetLocalPointPrecise(in worldPoint);
		double angle = bodyA.GetAnglePrecise();
		double angle2 = bodyB.GetAnglePrecise();
		angularOffset = angle2 - angle;
	}
}
