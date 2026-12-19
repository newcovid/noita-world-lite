using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class EdgeAndPolygonContact : Contact
{
	private static readonly Collider<EdgeShape, PolygonShape> collider = new EdgeAndPolygonCollider();

	private EdgeShape edgeA;

	private PolygonShape polygonB;

	public EdgeAndPolygonContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		edgeA = (EdgeShape)m_fixtureA.Shape;
		polygonB = (PolygonShape)m_fixtureB.Shape;
	}

	protected override void ClearShapeCache()
	{
		edgeA = null;
		polygonB = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		collider.Collide(manifold, in edgeA, in xfA, in polygonB, in xfB);
	}
}
