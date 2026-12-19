using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Distance;

public class DistanceJointDef : JointDef
{
	public double damping;

	[Obsolete("Use stiffness and damping instead of frequencyHz and dampingRatio")]
	public double? dampingRatio;

	[Obsolete("Use stiffness and damping instead of frequencyHz and dampingRatio")]
	public double? frequencyHz;

	public double length;

	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public double stiffness;

	public DistanceJointDef()
	{
		length = 1f;
	}

	public void Initialize(Body bodyA, Body bodyB, Vector2d anchor1, Vector2d anchor2, double frequencyHz = 0f, double dampingRatio = 0f)
	{
		base.bodyA = bodyA;
		base.bodyB = bodyB;
		localAnchorA = bodyA.GetLocalPointPrecise(in anchor1);
		localAnchorB = bodyB.GetLocalPointPrecise(in anchor2);
		length = (anchor2 - anchor1).Length();
		Joint.LinearStiffness(out stiffness, out damping, in frequencyHz, in dampingRatio, in bodyA, in bodyB);
	}
}
