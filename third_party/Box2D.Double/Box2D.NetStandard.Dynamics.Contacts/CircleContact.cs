using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

public class CircleContact : Contact
{
	private CircleShape circleA;

	private CircleShape circleB;

	public CircleContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		circleB = (CircleShape)m_fixtureB.Shape;
		circleA = (CircleShape)m_fixtureA.Shape;
	}

	protected override void ClearShapeCache()
	{
		circleA = null;
		circleB = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		Vector2d vector = Math.Mul(xfA, circleA.m_p);
		Vector2d vector2 = Math.Mul(xfB, circleB.m_p) - vector;
		double num = Vector2d.Dot(vector2, vector2);
		double radius = circleA.m_radius;
		double radius2 = circleB.m_radius;
		double num2 = radius + radius2;
		if (!(num > num2 * num2))
		{
			manifold.type = ManifoldType.Circles;
			manifold.localPoint = circleA.m_p;
			manifold.localNormal = Vector2d.Zero;
			manifold.pointCount = 1;
			manifold.InitializePoint(0);
			manifold.points[0].localPoint = circleB.m_p;
			manifold.points[0].id.key = 0u;
		}
	}
}
