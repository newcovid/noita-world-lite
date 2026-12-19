using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision.Shapes;

public class ChainShape : Shape
{
	internal const byte contactMatch = 3;

	internal int m_count;

	internal Vector2d m_prevVertex;

	internal Vector2d m_nextVertex;

	internal Vector2d[] m_vertices;

	public Vector2d[] Vertices
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_vertices;
		}
	}

	internal override byte ContactMatch => 3;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ChainShape()
	{
		m_radius = 0.01f;
	}

	public void CreateLoop(in Vector2d[] vertices)
	{
		int num = vertices.Length;
		if (num >= 3)
		{
			m_count = num + 1;
			m_vertices = new Vector2d[m_count];
			Array.Copy(vertices, m_vertices, num);
			m_vertices[num] = m_vertices[0];
			m_prevVertex = m_vertices[m_count - 2];
			m_nextVertex = m_vertices[1];
		}
	}

	public void CreateChain(in Vector2d[] vertices, in Vector2d prevVertex, in Vector2d nextVertex)
	{
		int count = vertices.Length;
		m_count = count;
		m_vertices = new Vector2d[m_count];
		Array.Copy(vertices, m_vertices, m_count);
		m_prevVertex = prevVertex;
		m_nextVertex = nextVertex;
	}

	public override Shape Clone()
	{
		return (ChainShape)MemberwiseClone();
	}

	public override int GetChildCount()
	{
		return m_count - 1;
	}

	public void GetChildEdge(out EdgeShape edge, int index)
	{
		edge = new EdgeShape
		{
			m_radius = m_radius,
			m_vertex0 = ((index > 0) ? m_vertices[index - 1] : m_prevVertex),
			m_vertex1 = m_vertices[index],
			m_vertex2 = m_vertices[index + 1],
			m_vertex3 = ((index < m_count - 2) ? m_vertices[index + 2] : m_nextVertex),
			m_oneSided = true
		};
	}

	public override bool TestPoint(in Transform xf, in Vector2d p)
	{
		return false;
	}

	public override bool RayCast(out RayCastOutput output, in RayCastInput input, in Transform transform, int childIndex)
	{
		EdgeShape edgeShape = new EdgeShape();
		int num = childIndex + 1;
		if (num == m_count)
		{
			num = 0;
		}
		edgeShape.m_vertex1 = m_vertices[childIndex];
		edgeShape.m_vertex2 = m_vertices[num];
		return edgeShape.RayCast(out output, in input, in transform, 0);
	}

	public override void ComputeAABB(out AABB aabb, in Transform xf, int childIndex)
	{
		int num = childIndex + 1;
		if (num == m_count)
		{
			num = 0;
		}
		Vector2d value = Box2D.NetStandard.Common.Math.Mul(xf, m_vertices[childIndex]);
		Vector2d value2 = Box2D.NetStandard.Common.Math.Mul(xf, m_vertices[num]);
		aabb.lowerBound = Vector2d.Min(value, value2);
		aabb.upperBound = Vector2d.Max(value, value2);
	}

	public override void ComputeMass(out MassData massData, double density)
	{
		massData = default(MassData);
	}
}
