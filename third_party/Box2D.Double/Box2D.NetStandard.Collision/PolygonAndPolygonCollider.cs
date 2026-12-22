using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Math = Box2D.NetStandard.Common.Math;

namespace Box2D.NetStandard.Collision;

internal class PolygonAndPolygonCollider : Collider<PolygonShape, PolygonShape>
{
	internal override void Collide(Manifold manifold, in PolygonShape polyA, in Transform xfA, in PolygonShape polyB, in Transform xfB)
		=> CollideStatic(manifold, in polyA, in xfA, in polyB, in xfB);

	internal static void CollideStatic(Manifold manifold, in PolygonShape polyA, in Transform xfA, in PolygonShape polyB, in Transform xfB)
	{
		double num = polyA.m_radius + polyB.m_radius;
		int edgeIndex;
		double num2 = FindMaxSeparation(out edgeIndex, in polyA, in xfA, in polyB, in xfB, num);
		if (num2 > num)
		{
			return;
		}
		int edgeIndex2;
		double num3 = FindMaxSeparation(out edgeIndex2, in polyB, in xfB, in polyA, in xfA, num);
		if (num3 > num)
		{
			return;
		}
		PolygonShape poly;
		PolygonShape poly2;
		Transform xf;
		Transform xf2;
		int num4;
		byte b;
		if (num3 > num2 + 0.0005f)
		{
			poly = polyB;
			poly2 = polyA;
			xf = xfB;
			xf2 = xfA;
			num4 = edgeIndex2;
			manifold.type = ManifoldType.FaceB;
			b = 1;
		}
		else
		{
			poly = polyA;
			poly2 = polyB;
			xf = xfA;
			xf2 = xfB;
			num4 = edgeIndex;
			manifold.type = ManifoldType.FaceA;
			b = 0;
		}
		Span<ClipVertex> c = stackalloc ClipVertex[2];
		Span<ClipVertex> clipped = stackalloc ClipVertex[2];
		FindIncidentEdge(c, in poly, in xf, num4, in poly2, in xf2);
		int count = poly.m_count;
		Vector2d[] vertices = poly.m_vertices;
		int num5 = num4;
		int num6 = ((num4 + 1 < count) ? (num4 + 1) : 0);
		Vector2d vector = vertices[num5];
		Vector2d vector2 = vertices[num6];
		Vector2d vector3 = Vector2d.Normalize(vector2 - vector);
		Vector2d localNormal = Vectex.Cross(vector3, 1f);
		Vector2d localPoint = 0.5f * (vector + vector2);
		Vector2d normal = Vector2d.Transform(vector3, xf.q);
		Vector2d value = Vectex.Cross(normal, 1f);
		vector = Math.Mul(xf, vector);
		vector2 = Math.Mul(xf, vector2);
		double num7 = Vector2d.Dot(value, vector);
		double offset = 0f - Vector2d.Dot(normal, vector) + num;
		double offset2 = Vector2d.Dot(normal, vector2) + num;
		if (Collision.ClipSegmentToLine(clipped, c, -normal, offset, num5) < 2 ||
			Collision.ClipSegmentToLine(c, clipped, in normal, offset2, num6) < 2)
		{
			return;
		}
		manifold.localNormal = localNormal;
		manifold.localPoint = localPoint;
		int num8 = 0;
		for (int i = 0; i < 2; i++)
		{
			if (Vector2d.Dot(value, c[i].v) - num7 <= num)
			{
				ManifoldPoint manifoldPoint = manifold.InitializePoint(num8);
				manifoldPoint.localPoint = Math.MulT(xf2, c[i].v);
				manifoldPoint.id = c[i].id;
				if (b != 0)
				{
					ContactFeature cf = manifoldPoint.id.cf;
					manifoldPoint.id.cf.indexA = cf.indexB;
					manifoldPoint.id.cf.indexB = cf.indexA;
					manifoldPoint.id.cf.typeA = cf.typeB;
					manifoldPoint.id.cf.typeB = cf.typeA;
				}
				num8++;
			}
		}
		manifold.pointCount = num8;
	}

	private static double FindMaxSeparation(out int edgeIndex, in PolygonShape poly1, in Transform xf1, in PolygonShape poly2, in Transform xf2, double totalRadius)
	{
		int count = poly1.m_count;
		int count2 = poly2.m_count;
		Vector2d[] normals = poly1.m_normals;
		Vector2d[] vertices = poly1.m_vertices;
		Vector2d[] vertices2 = poly2.m_vertices;
		Transform t = Math.MulT(in xf2, in xf1);
		int num = 0;
		double num2 = double.MinValue;
		for (int i = 0; i < count; i++)
		{
			Vector2d value = Vector2d.Transform(normals[i], t.q);
			Vector2d vector = Math.Mul(t, vertices[i]);
			double num3 = double.MaxValue;
			for (int j = 0; j < count2; j++)
			{
				double num4 = Vector2d.Dot(value, vertices2[j] - vector);
				if (num4 < num3)
				{
					num3 = num4;
					if (num3 <= num2)
					{
						break;
					}
				}
			}
			if (num3 > num2)
			{
				num2 = num3;
				num = i;
				if (num2 > totalRadius)
				{
					edgeIndex = num;
					return num2;
				}
			}
		}
		edgeIndex = num;
		return num2;
	}

	private static void FindIncidentEdge(Span<ClipVertex> c, in PolygonShape poly1, in Transform xf1, int edge1, in PolygonShape poly2, in Transform xf2)
	{
		Vector2d[] normals = poly1.m_normals;
		int count = poly2.m_count;
		Vector2d[] vertices = poly2.m_vertices;
		Vector2d[] normals2 = poly2.m_normals;
		Vector2d value = Math.MulT(xf2.q, Vector2d.Transform(normals[edge1], xf1.q));
		int num = 0;
		double num2 = double.MaxValue;
		for (int i = 0; i < count; i++)
		{
			double num3 = Vector2d.Dot(value, normals2[i]);
			if (num3 < num2)
			{
				num2 = num3;
				num = i;
			}
		}
		int num4 = num;
		int num5 = ((num4 + 1 < count) ? (num4 + 1) : 0);
		c.Clear();
		c[0].v = Math.Mul(xf2, vertices[num4]);
		c[0].id.cf.indexA = (byte)edge1;
		c[0].id.cf.indexB = (byte)num4;
		c[0].id.cf.typeA = 1;
		c[0].id.cf.typeB = 0;
		c[1].v = Math.Mul(xf2, vertices[num5]);
		c[1].id.cf.indexA = (byte)edge1;
		c[1].id.cf.indexB = (byte)num5;
		c[1].id.cf.typeA = 1;
		c[1].id.cf.typeB = 0;
	}
}
