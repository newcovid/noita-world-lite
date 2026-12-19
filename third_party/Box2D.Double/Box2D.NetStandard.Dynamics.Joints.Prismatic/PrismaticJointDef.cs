using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Prismatic;

public class PrismaticJointDef : JointDef
{
	public bool enableLimit;

	public bool enableMotor;

	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public Vector2d localAxisA;

	public double lowerTranslation;

	public double maxMotorForce;

	public double motorSpeed;

	public double referenceAngle;

	public double upperTranslation;

	public PrismaticJointDef()
	{
		localAxisA = new Vector2d(1f, 0f);
	}

	public void Initialize(Body body1, Body body2, Vector2d anchor, Vector2d axis)
	{
		bodyA = body1;
		bodyB = body2;
		localAnchorA = body1.GetLocalPointPrecise(in anchor);
		localAnchorB = body2.GetLocalPointPrecise(in anchor);
		localAxisA = body1.GetLocalVectorPrecise(in axis);
		referenceAngle = body2.GetAnglePrecise() - body1.GetAnglePrecise();
	}
}
