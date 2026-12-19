using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class ChainAndPolygonContact : Contact
{
	private static readonly Collider<EdgeShape, PolygonShape> collider = new EdgeAndPolygonCollider();

	private EdgeShape edge;

	public ChainAndPolygonContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		((ChainShape)base.FixtureA.Shape).GetChildEdge(out edge, base.ChildIndexA);
	}

	protected override void ClearShapeCache()
	{
		edge = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		collider.Collide(manifold, in edge, in xfA, (PolygonShape)base.FixtureB.Shape, in xfB);
	}
}
