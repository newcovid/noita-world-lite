using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints;

public class JointDef
{
	public Body bodyA;

	public Body bodyB;

	public bool collideConnected;

	public object UserData;

	public JointDef()
	{
		UserData = null;
		bodyA = null;
		bodyB = null;
		collideConnected = false;
	}
}
