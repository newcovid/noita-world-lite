using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal class EdgeAndPolygonCollider : Collider<EdgeShape, PolygonShape>
{
	[InlineArray(8)]
	private struct TempVec8
	{
		private Vector2d _first;
	}

	private struct TempPolygon
	{
		internal TempVec8 normals;

		internal TempVec8 vertices;

		internal int count;
	}

	private struct EPAxis
	{
		internal enum AxisType
		{
			Unknown,
			EdgeA,
			EdgeB
		}

		internal AxisType type;

		internal int index;

		internal double separation;
	}

	private struct ReferenceFace
	{
		internal int i1;

		internal int i2;

		internal Vector2d v1;

		internal Vector2d v2;

		internal Vector2d normal;

		internal Vector2d sideNormal1;

		internal double sideOffset1;

		internal Vector2d sideNormal2;

		internal double sideOffset2;
	}

	internal override void Collide(Manifold manifold, in EdgeShape edgeA, in Transform xfA, in PolygonShape polygonB, in Transform xfB)
	{
		Transform t = Box2D.NetStandard.Common.Math.MulT(in xfA, in xfB);
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(t, polygonB.m_centroid);
		Vector2d? vertex = edgeA.m_vertex0;
		Vector2d v = edgeA.m_vertex1;
		Vector2d v2 = edgeA.m_vertex2;
		Vector2d? vertex2 = edgeA.m_vertex3;
		Vector2d vector2 = Vector2d.Normalize(v2 - v);
		Vector2d vector3 = new Vector2d(vector2.Y, 0f - vector2.X);
		Vector2d vector4 = Vector2d.Zero;
		Vector2d vector5 = Vector2d.Zero;
		double num = Vector2d.Dot(vector3, vector - v);
		double num2 = 0f;
		double num3 = 0f;
		bool flag = false;
		bool flag2 = false;
		if (vertex.HasValue)
		{
			Vector2d a = Vector2d.Normalize(v - vertex.Value);
			vector4 = new Vector2d(a.Y, 0f - a.X);
			flag = Vectex.Cross(a, vector2) >= 0f;
			num2 = Vector2d.Dot(vector4, vector - vertex.Value);
		}
		if (vertex2.HasValue)
		{
			Vector2d b = Vector2d.Normalize(vertex2.Value - v2);
			vector5 = new Vector2d(b.Y, 0f - b.X);
			flag2 = Vectex.Cross(vector2, b) > 0f;
			num3 = Vector2d.Dot(vector5, vector - v2);
		}
		bool flag3;
		Vector2d normal;
		Vector2d lowerLimit;
		Vector2d upperLimit;
		if (vertex.HasValue && vertex2.HasValue)
		{
			if (flag && flag2)
			{
				flag3 = num2 >= 0f || num >= 0f || num3 >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector4;
					upperLimit = vector5;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector3;
					upperLimit = -vector3;
				}
			}
			else if (flag)
			{
				flag3 = num2 >= 0f || (num >= 0f && num3 >= 0f);
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector4;
					upperLimit = vector3;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector5;
					upperLimit = -vector3;
				}
			}
			else if (flag2)
			{
				flag3 = num3 >= 0f || (num2 >= 0f && num >= 0f);
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector3;
					upperLimit = vector5;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector3;
					upperLimit = -vector4;
				}
			}
			else
			{
				flag3 = num2 >= 0f && num >= 0f && num3 >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector3;
					upperLimit = vector3;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector5;
					upperLimit = -vector4;
				}
			}
		}
		else if (vertex.HasValue)
		{
			if (flag)
			{
				flag3 = num2 >= 0f || num >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector4;
					upperLimit = -vector3;
				}
				else
				{
					normal = -vector3;
					lowerLimit = vector3;
					upperLimit = -vector3;
				}
			}
			else
			{
				flag3 = num2 >= 0f && num >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = vector3;
					upperLimit = -vector3;
				}
				else
				{
					normal = -vector3;
					lowerLimit = vector3;
					upperLimit = -vector4;
				}
			}
		}
		else if (vertex2.HasValue)
		{
			if (flag2)
			{
				flag3 = num >= 0f || num3 >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = -vector3;
					upperLimit = vector5;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector3;
					upperLimit = vector3;
				}
			}
			else
			{
				flag3 = num >= 0f && num3 >= 0f;
				if (flag3)
				{
					normal = vector3;
					lowerLimit = -vector3;
					upperLimit = vector3;
				}
				else
				{
					normal = -vector3;
					lowerLimit = -vector5;
					upperLimit = vector3;
				}
			}
		}
		else
		{
			flag3 = num >= 0f;
			if (flag3)
			{
				normal = vector3;
				lowerLimit = -vector3;
				upperLimit = -vector3;
			}
			else
			{
				normal = -vector3;
				lowerLimit = vector3;
				upperLimit = vector3;
			}
		}
		TempPolygon polygonB2 = default;
		polygonB2.count = polygonB.m_count;
		for (int i = 0; i < polygonB.m_count; i++)
		{
			polygonB2.vertices[i] = Box2D.NetStandard.Common.Math.Mul(t, polygonB.m_vertices[i]);
			polygonB2.normals[i] = Vector2d.Transform(polygonB.m_normals[i], t.q);
		}
		double radius = polygonB.m_radius + edgeA.m_radius;
		manifold.pointCount = 0;
		EPAxis ePAxis = ComputeEdgeSeparation(flag3, in polygonB2, in normal, in v);
		if (ePAxis.type == EPAxis.AxisType.Unknown || ePAxis.separation > radius)
		{
			return;
		}
		EPAxis ePAxis2 = ComputePolygonSeparation(in normal, in polygonB2, in v, in v2, in radius, in upperLimit, in lowerLimit);
		if (ePAxis2.type != EPAxis.AxisType.Unknown && ePAxis2.separation > radius)
		{
			return;
		}
		EPAxis ePAxis3 = ((ePAxis2.type == EPAxis.AxisType.Unknown) ? ePAxis : ((!(ePAxis2.separation > 0.98f * ePAxis.separation + 0.001f)) ? ePAxis : ePAxis2));
		Span<ClipVertex> vIn = stackalloc ClipVertex[2];
		Span<ClipVertex> clipped = stackalloc ClipVertex[2];
		vIn.Clear();
		ReferenceFace referenceFace = default(ReferenceFace);
		if (ePAxis3.type == EPAxis.AxisType.EdgeA)
		{
			manifold.type = ManifoldType.FaceA;
			int num4 = 0;
			double num5 = Vector2d.Dot(normal, polygonB2.normals[0]);
			for (int j = 1; j < polygonB2.count; j++)
			{
				double num6 = Vector2d.Dot(normal, polygonB2.normals[j]);
				if (num6 < num5)
				{
					num5 = num6;
					num4 = j;
				}
			}
			int num7 = num4;
			int num8 = ((num7 + 1 < polygonB2.count) ? (num7 + 1) : 0);
			vIn[0].v = polygonB2.vertices[num7];
			vIn[0].id.cf.indexA = 0;
			vIn[0].id.cf.indexB = (byte)num7;
			vIn[0].id.cf.typeA = 1;
			vIn[0].id.cf.typeB = 0;
			vIn[1].v = polygonB2.vertices[num8];
			vIn[1].id.cf.indexA = 0;
			vIn[1].id.cf.indexB = (byte)num8;
			vIn[1].id.cf.typeA = 1;
			vIn[1].id.cf.typeB = 0;
			if (flag3)
			{
				referenceFace.i1 = 0;
				referenceFace.i2 = 1;
				referenceFace.v1 = v;
				referenceFace.v2 = v2;
				referenceFace.normal = vector3;
			}
			else
			{
				referenceFace.i1 = 1;
				referenceFace.i2 = 0;
				referenceFace.v1 = v2;
				referenceFace.v2 = v;
				referenceFace.normal = -vector3;
			}
		}
		else
		{
			manifold.type = ManifoldType.FaceB;
			vIn[0].v = v;
			vIn[0].id.cf.indexA = 0;
			vIn[0].id.cf.indexB = (byte)ePAxis3.index;
			vIn[0].id.cf.typeA = 0;
			vIn[0].id.cf.typeB = 1;
			vIn[1].v = v2;
			vIn[1].id.cf.indexA = 0;
			vIn[1].id.cf.indexB = (byte)ePAxis3.index;
			vIn[1].id.cf.typeA = 0;
			vIn[1].id.cf.typeB = 1;
			referenceFace.i1 = ePAxis3.index;
			referenceFace.i2 = ((referenceFace.i1 + 1 < polygonB2.count) ? (referenceFace.i1 + 1) : 0);
			referenceFace.v1 = polygonB2.vertices[referenceFace.i1];
			referenceFace.v2 = polygonB2.vertices[referenceFace.i2];
			referenceFace.normal = polygonB2.normals[referenceFace.i1];
		}
		referenceFace.sideNormal1 = new Vector2d(referenceFace.normal.Y, 0f - referenceFace.normal.X);
		referenceFace.sideNormal2 = -referenceFace.sideNormal1;
		referenceFace.sideOffset1 = Vector2d.Dot(referenceFace.sideNormal1, referenceFace.v1);
		referenceFace.sideOffset2 = Vector2d.Dot(referenceFace.sideNormal2, referenceFace.v2);
		if (Collision.ClipSegmentToLine(clipped, vIn, in referenceFace.sideNormal1, referenceFace.sideOffset1, referenceFace.i1) < 2 ||
			Collision.ClipSegmentToLine(vIn, clipped, in referenceFace.sideNormal2, referenceFace.sideOffset2, referenceFace.i2) < 2)
		{
			return;
		}
		if (ePAxis3.type == EPAxis.AxisType.EdgeA)
		{
			manifold.localNormal = referenceFace.normal;
			manifold.localPoint = referenceFace.v1;
		}
		else
		{
			manifold.localNormal = polygonB.m_normals[referenceFace.i1];
			manifold.localPoint = polygonB.m_vertices[referenceFace.i1];
		}
		int num9 = 0;
		for (int k = 0; k < 2; k++)
		{
			if (Vector2d.Dot(referenceFace.normal, vIn[k].v - referenceFace.v1) <= radius)
			{
				ManifoldPoint manifoldPoint = manifold.InitializePoint(num9);
				if (ePAxis3.type == EPAxis.AxisType.EdgeA)
				{
					manifoldPoint.localPoint = Box2D.NetStandard.Common.Math.MulT(t, vIn[k].v);
					manifoldPoint.id = vIn[k].id;
				}
				else
				{
					manifoldPoint.localPoint = vIn[k].v;
					manifoldPoint.id.cf.typeA = vIn[k].id.cf.typeB;
					manifoldPoint.id.cf.typeB = vIn[k].id.cf.typeA;
					manifoldPoint.id.cf.indexA = vIn[k].id.cf.indexB;
					manifoldPoint.id.cf.indexB = vIn[k].id.cf.indexA;
				}
				num9++;
			}
		}
		manifold.pointCount = num9;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static EPAxis ComputeEdgeSeparation(bool front, in TempPolygon polygonB, in Vector2d normal, in Vector2d v1)
	{
		EPAxis result = default(EPAxis);
		result.type = EPAxis.AxisType.EdgeA;
		result.index = ((!front) ? 1 : 0);
		result.separation = double.MaxValue;
		for (int i = 0; i < polygonB.count; i++)
		{
			double num = Vector2d.Dot(normal, polygonB.vertices[i] - v1);
			if (num < result.separation)
			{
				result.separation = num;
			}
		}
		return result;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static EPAxis ComputePolygonSeparation(in Vector2d normal, in TempPolygon polygonB, in Vector2d v1, in Vector2d v2, in double radius, in Vector2d upperLimit, in Vector2d lowerLimit)
	{
		EPAxis result = default(EPAxis);
		result.type = EPAxis.AxisType.Unknown;
		result.index = -1;
		result.separation = double.MinValue;
		Vector2d value = new Vector2d(0f - normal.Y, normal.X);
		for (int i = 0; i < polygonB.count; i++)
		{
			Vector2d vector = -polygonB.normals[i];
			double x = Vector2d.Dot(vector, polygonB.vertices[i] - v1);
			double y = Vector2d.Dot(vector, polygonB.vertices[i] - v2);
			double num = System.Math.Min(x, y);
			if (num > radius)
			{
				result.type = EPAxis.AxisType.EdgeB;
				result.index = i;
				result.separation = num;
				return result;
			}
			if (Vector2d.Dot(vector, value) >= 0f)
			{
				if (Vector2d.Dot(vector - upperLimit, normal) < -0.03490659f)
				{
					continue;
				}
			}
			else if (Vector2d.Dot(vector - lowerLimit, normal) < -0.03490659f)
			{
				continue;
			}
			if (num > result.separation)
			{
				result.type = EPAxis.AxisType.EdgeB;
				result.index = i;
				result.separation = num;
			}
		}
		return result;
	}
}
