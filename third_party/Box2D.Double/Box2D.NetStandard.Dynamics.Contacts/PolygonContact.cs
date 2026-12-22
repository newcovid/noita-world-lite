using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

public class PolygonContact : Contact
{
	private PolygonShape polygonA;

	private PolygonShape polygonB;

	public PolygonContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		polygonA = (PolygonShape)m_fixtureA.Shape;
		polygonB = (PolygonShape)m_fixtureB.Shape;
	}

	protected override void ClearShapeCache()
	{
		polygonA = null;
		polygonB = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		PolygonAndPolygonCollider.CollideStatic(manifold, in polygonA, in xfA, in polygonB, in xfB);
	}
}
