using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints;

namespace Box2D.NetStandard.Dynamics.World.Callbacks;

public abstract class DestructionListener
{
	public abstract void SayGoodbye(Joint joint);

	public abstract void SayGoodbye(Fixture fixture);
}
