using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Wheel;

public class WheelJointDef : JointDef
{
	public double damping;

	[Obsolete("Use stiffness and damping instead of frequencyHz and dampingRatio")]
	public double? dampingRatio;

	public bool enableLimit;

	public bool enableMotor;

	[Obsolete("Use stiffness and damping instead of frequencyHz and dampingRatio")]
	public double? frequencyHz;

	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public Vector2d localAxisA;

	public double lowerTranslation;

	public double maxMotorTorque;

	public double motorSpeed;

	public double stiffness;

	public double upperTranslation;

	public void Initialize(Body bA, Body bB, in Vector2d anchor, in Vector2d axis)
	{
		bodyA = bA;
		bodyB = bB;
		localAnchorA = bodyA.GetLocalPointPrecise(in anchor);
		localAnchorB = bodyB.GetLocalPointPrecise(in anchor);
		localAxisA = bodyA.GetLocalVectorPrecise(in axis);
	}
}
