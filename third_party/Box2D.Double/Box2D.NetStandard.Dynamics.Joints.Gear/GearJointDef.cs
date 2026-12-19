namespace Box2D.NetStandard.Dynamics.Joints.Gear;

public class GearJointDef : JointDef
{
	public Joint Joint1;

	public Joint Joint2;

	public double Ratio;

	public GearJointDef()
	{
		Ratio = 1f;
	}
}
