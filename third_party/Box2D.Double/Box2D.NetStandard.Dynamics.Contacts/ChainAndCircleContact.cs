using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class ChainAndCircleContact : EdgeAndCircleContact
{
	public ChainAndCircleContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		((ChainShape)base.FixtureA.Shape).GetChildEdge(out edgeA, indexA);
	}

	protected override void ResetShapeCache()
	{
		base.ResetShapeCache();
		((ChainShape)base.FixtureA.Shape).GetChildEdge(out edgeA, base.ChildIndexA);
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		base.Evaluate(manifold, in xfA, in xfB);
	}
}
