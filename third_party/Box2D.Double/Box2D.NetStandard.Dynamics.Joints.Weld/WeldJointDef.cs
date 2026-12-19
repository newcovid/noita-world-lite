using System;
using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Joints.Weld;

public class WeldJointDef : JointDef
{
	public double damping;

	[Obsolete("Use Joint.AngularStiffness to get stiffness & damping values", true)]
	public double dampingRatio;

	[Obsolete("Use Joint.AngularStiffness to get stiffness & damping values", true)]
	public double frequencyHz;

	public Vector2d localAnchorA;

	public Vector2d localAnchorB;

	public double referenceAngle;

	public double stiffness;
}
