using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class EdgeAndCircleContact : Contact
{
	private CircleShape circleB;

	protected EdgeShape edgeA;

	internal EdgeAndCircleContact(Fixture fixtureA, int indexA, Fixture fixtureB, int indexB)
		: base(fixtureA, indexA, fixtureB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		m_manifold.pointCount = 0;
		m_manifold.InitializePoint(0);
		m_manifold.points[0].normalImpulse = 0f;
		m_manifold.points[0].tangentImpulse = 0f;
		edgeA = ((m_fixtureA.Shape is EdgeShape) ? ((EdgeShape)m_fixtureA.Shape) : null);
		circleB = (CircleShape)m_fixtureB.Shape;
	}

	protected override void ClearShapeCache()
	{
		edgeA = null;
		circleB = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		Vector2d vector = Math.MulT(xfA, Math.Mul(xfB, circleB.m_p));
		Vector2d vertex = edgeA.m_vertex1;
		Vector2d vertex2 = edgeA.m_vertex2;
		Vector2d vector2 = vertex2 - vertex;
		double num = Vector2d.Dot(vector2, vertex2 - vector);
		double num2 = Vector2d.Dot(vector2, vector - vertex);
		double num3 = edgeA.m_radius + circleB.m_radius;
		ContactFeature cf = default(ContactFeature);
		cf.indexB = 0;
		cf.typeB = 0;
		if (num2 <= 0f)
		{
			Vector2d vector3 = vertex;
			Vector2d vector4 = vector - vector3;
			if (Vector2d.Dot(vector4, vector4) > num3 * num3)
			{
				return;
			}
			if (edgeA.m_vertex0.HasValue)
			{
				Vector2d value = edgeA.m_vertex0.Value;
				Vector2d vector5 = vertex;
				if (Vector2d.Dot(vector5 - value, vector5 - vector) > 0f)
				{
					return;
				}
			}
			cf.indexA = 0;
			cf.typeA = 0;
			manifold.pointCount = 1;
			manifold.type = ManifoldType.Circles;
			manifold.localNormal = Vector2d.Zero;
			manifold.localPoint = vector3;
			manifold.InitializePoint(0);
			manifold.points[0].id.key = 0u;
			manifold.points[0].id.cf = cf;
			manifold.points[0].localPoint = circleB.m_p;
			return;
		}
		if (num <= 0f)
		{
			Vector2d vector6 = vertex2;
			Vector2d vector7 = vector - vector6;
			if (Vector2d.Dot(vector7, vector7) > num3 * num3)
			{
				return;
			}
			if (edgeA.m_vertex3.HasValue)
			{
				Vector2d value2 = edgeA.m_vertex3.Value;
				Vector2d vector8 = vertex2;
				if (Vector2d.Dot(value2 - vector8, vector - vector8) > 0f)
				{
					return;
				}
			}
			cf.indexA = 1;
			cf.typeA = 0;
			manifold.pointCount = 1;
			manifold.type = ManifoldType.Circles;
			manifold.localNormal = Vector2d.Zero;
			manifold.localPoint = vector6;
			manifold.InitializePoint(0);
			manifold.points[0].id.key = 0u;
			manifold.points[0].id.cf = cf;
			manifold.points[0].localPoint = circleB.m_p;
			return;
		}
		double num4 = Vector2d.Dot(vector2, vector2);
		Vector2d vector9 = 1f / num4 * (num * vertex + num2 * vertex2);
		Vector2d vector10 = vector - vector9;
		if (!(Vector2d.Dot(vector10, vector10) > num3 * num3))
		{
			Vector2d vector11 = new Vector2d(0f - vector2.Y, vector2.X);
			if (Vector2d.Dot(vector11, vector - vertex) < 0f)
			{
				vector11 = new Vector2d(0f - vector11.X, 0f - vector11.Y);
			}
			vector11 = Vector2d.Normalize(vector11);
			cf.indexA = 0;
			cf.typeA = 1;
			manifold.pointCount = 1;
			manifold.type = ManifoldType.FaceA;
			manifold.localNormal = vector11;
			manifold.localPoint = vertex;
			manifold.InitializePoint(0);
			manifold.points[0].id.key = 0u;
			manifold.points[0].id.cf = cf;
			manifold.points[0].localPoint = circleB.m_p;
		}
	}
}
