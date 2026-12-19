using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class PolyAndCircleContact : Contact
{
	private CircleShape circleB;

	private PolygonShape polygonA;

	public PolyAndCircleContact(Fixture fA, int indexA, Fixture fB, int indexB)
		: base(fA, indexA, fB, indexB)
	{
		ResetShapeCache();
	}

	protected override void ResetShapeCache()
	{
		polygonA = (PolygonShape)m_fixtureA.Shape;
		circleB = (CircleShape)m_fixtureB.Shape;
	}

	protected override void ClearShapeCache()
	{
		polygonA = null;
		circleB = null;
	}

	internal override void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB)
	{
		Vector2d v = Math.Mul(xfB, circleB.m_p);
		Vector2d vector = Math.MulT(xfA, v);
		int num = 0;
		double num2 = double.MinValue;
		double num3 = polygonA.m_radius + circleB.m_radius;
		int count = polygonA.m_count;
		Vector2d[] vertices = polygonA.m_vertices;
		Vector2d[] normals = polygonA.m_normals;
		for (int i = 0; i < count; i++)
		{
			double num4 = Vector2d.Dot(normals[i], vector - vertices[i]);
			if (num4 > num3)
			{
				return;
			}
			if (num4 > num2)
			{
				num2 = num4;
				num = i;
			}
		}
		int num5 = num;
		int num6 = ((num5 + 1 < count) ? (num5 + 1) : 0);
		Vector2d vector2 = vertices[num5];
		Vector2d vector3 = vertices[num6];
		manifold.InitializePoint(0);
		if (num2 < double.Epsilon)
		{
			manifold.pointCount = 1;
			manifold.type = ManifoldType.FaceA;
			manifold.localNormal = normals[num];
			manifold.localPoint = 0.5f * (vector2 + vector3);
			manifold.points[0].localPoint = circleB.m_p;
			manifold.points[0].id.key = 0u;
			return;
		}
		double num7 = Vector2d.Dot(vector - vector2, vector3 - vector2);
		double num8 = Vector2d.Dot(vector - vector3, vector2 - vector3);
		if (num7 <= 0f)
		{
			if (!(Vector2d.DistanceSquared(vector, vector2) > num3 * num3))
			{
				manifold.pointCount = 1;
				manifold.type = ManifoldType.FaceA;
				manifold.localNormal = Vector2d.Normalize(vector - vector2);
				manifold.localPoint = vector2;
				manifold.points[0].localPoint = circleB.m_p;
				manifold.points[0].id.key = 0u;
			}
			return;
		}
		if (num8 <= 0f)
		{
			if (!(Vector2d.DistanceSquared(vector, vector3) > num3 * num3))
			{
				manifold.pointCount = 1;
				manifold.type = ManifoldType.FaceA;
				manifold.localNormal = Vector2d.Normalize(vector - vector3);
				manifold.localPoint = vector3;
				manifold.points[0].localPoint = circleB.m_p;
				manifold.points[0].id.key = 0u;
			}
			return;
		}
		Vector2d vector4 = 0.5f * (vector2 + vector3);
		if (!(Vector2d.Dot(vector - vector4, normals[num5]) > num3))
		{
			manifold.pointCount = 1;
			manifold.type = ManifoldType.FaceA;
			manifold.localNormal = normals[num5];
			manifold.localPoint = vector4;
			manifold.points[0].localPoint = circleB.m_p;
			manifold.points[0].id.key = 0u;
		}
	}
}
