using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Joints.Mouse;

public class MouseJointDef : JointDef
{
	public double DampingRatio;

	public double FrequencyHz;

	public double MaxForce;

	public Vector2d Target;

	public MouseJointDef()
	{
		FrequencyHz = 5f;
		DampingRatio = 0.7f;
	}
}
