using Box2D.NetStandard.Collision.Shapes;

namespace Box2D.NetStandard.Dynamics.Fixtures;

public class FixtureDef
{
	public double density;

	public Filter filter = new Filter();

	public double friction = 0.2f;

	public bool isSensor;

	public double restitution;

	public Shape shape;

	public object userData;
}
