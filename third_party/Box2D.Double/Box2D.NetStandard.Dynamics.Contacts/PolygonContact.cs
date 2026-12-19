using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

public class PolygonContact : Contact
{
	private static readonly Collider<PolygonShape, PolygonShape> collider = new PolygonAndPolygonCollider();

	public PolygonContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		collider.Collide(manifold, (PolygonShape)m_fixtureA.Shape, in xfA, (PolygonShape)m_fixtureB.Shape, in xfB);
	}
}
