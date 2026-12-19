using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints.Pulley;

public class PulleyJointDef : JointDef
{
	public Vector2d GroundAnchorA;

	public Vector2d GroundAnchorB;

	public double LengthA;

	public double LengthB;

	public Vector2d LocalAnchorA;

	public Vector2d LocalAnchorB;

	public double MaxLength1;

	public double MaxLength2;

	public double Ratio;

	public PulleyJointDef()
	{
		GroundAnchorA = new Vector2d(-1f, 1f);
		GroundAnchorB = new Vector2d(1f, 1f);
		LocalAnchorA = new Vector2d(-1f, 0f);
		LocalAnchorB = new Vector2d(1f, 0f);
		Ratio = 1f;
		collideConnected = true;
	}

	public void Initialize(Body body1, Body body2, Vector2d groundAnchor1, Vector2d groundAnchor2, Vector2d anchor1, Vector2d anchor2, double ratio)
	{
		bodyA = body1;
		bodyB = body2;
		GroundAnchorA = groundAnchor1;
		GroundAnchorB = groundAnchor2;
		LocalAnchorA = body1.GetLocalPointPrecise(in anchor1);
		LocalAnchorB = body2.GetLocalPointPrecise(in anchor2);
		LengthA = (anchor1 - groundAnchor1).Length();
		LengthB = (anchor2 - groundAnchor2).Length();
		Ratio = ratio;
	}
}
