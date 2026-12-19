using Box2D.NetStandard.Dynamics.Bodies;

namespace Box2D.NetStandard.Dynamics.Joints;

public class JointEdge
{
	public Joint joint;

	public JointEdge next;

	public Body other;

	public JointEdge Prev;
}
