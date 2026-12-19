using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision.Shapes;

public class EdgeShape : Shape
{
	internal const byte contactMatch = 1;

	internal bool m_oneSided;

	internal Vector2d? m_vertex0;

	internal Vector2d m_vertex1;

	internal Vector2d m_vertex2;

	internal Vector2d? m_vertex3;

	public Vector2d Vertex1
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_vertex1;
		}
	}

	public Vector2d Vertex2
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_vertex2;
		}
	}

	internal override byte ContactMatch => 1;

	public EdgeShape()
	{
		m_radius = 0.01f;
	}

	public EdgeShape(Vector2d v1, Vector2d v2)
		: this()
	{
		SetTwoSided(in v1, in v2);
	}

	public void SetOneSided(in Vector2d v0, in Vector2d v1, in Vector2d v2, in Vector2d v3)
	{
		m_vertex0 = v0;
		m_vertex1 = v1;
		m_vertex2 = v2;
		m_vertex3 = v3;
		m_oneSided = true;
	}

	public void SetTwoSided(in Vector2d v1, in Vector2d v2)
	{
		m_vertex1 = v1;
		m_vertex2 = v2;
		m_oneSided = false;
	}

	[Obsolete("Use SetTwoSided instead", true)]
	public void Set(in Vector2d v1, in Vector2d v2)
	{
		m_vertex1 = v1;
		m_vertex2 = v2;
	}

	public override Shape Clone()
	{
		return (EdgeShape)MemberwiseClone();
	}

	public override int GetChildCount()
	{
		return 1;
	}

	public override bool TestPoint(in Transform xf, in Vector2d p)
	{
		return false;
	}

	public override bool RayCast(out RayCastOutput output, in RayCastInput input, in Transform xf, int childIndex)
	{
		output = default(RayCastOutput);
		Vector2d vector = Box2D.NetStandard.Common.Math.MulT(xf.q, input.p1 - xf.p);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.MulT(xf.q, input.p2 - xf.p) - vector;
		Vector2d vertex = m_vertex1;
		Vector2d vertex2 = m_vertex2;
		Vector2d vector3 = vertex2 - vertex;
		Vector2d vector4 = Vector2d.Normalize(new Vector2d(vector3.Y, 0f - vector3.X));
		double num = Vector2d.Dot(vector4, vertex - vector);
		if (m_oneSided && num > 0f)
		{
			return false;
		}
		double num2 = Vector2d.Dot(vector4, vector2);
		if (num2 == 0f)
		{
			return false;
		}
		double num3 = num / num2;
		if (num3 < 0f || input.maxFraction < num3)
		{
			return false;
		}
		Vector2d vector5 = vector + num3 * vector2;
		Vector2d vector6 = vertex2 - vertex;
		double num4 = Vector2d.Dot(vector6, vector6);
		if (num4 == 0f)
		{
			return false;
		}
		double num5 = Vector2d.Dot(vector5 - vertex, vector6) / num4;
		if (num5 < 0f || 1f < num5)
		{
			return false;
		}
		output.fraction = num3;
		if (num > 0f)
		{
			output.normal = -Vector2d.Transform(vector4, xf.q);
		}
		else
		{
			output.normal = Vector2d.Transform(vector4, xf.q);
		}
		return true;
	}

	public override void ComputeAABB(out AABB aabb, in Transform xf, int childIndex)
	{
		Vector2d value = Box2D.NetStandard.Common.Math.Mul(xf, m_vertex1);
		Vector2d value2 = Box2D.NetStandard.Common.Math.Mul(xf, m_vertex2);
		Vector2d vector = Vector2d.Min(value, value2);
		Vector2d vector2 = Vector2d.Max(value, value2);
		Vector2d vector3 = new Vector2d(m_radius, m_radius);
		aabb.lowerBound = vector - vector3;
		aabb.upperBound = vector2 + vector3;
	}

	public override void ComputeMass(out MassData massData, double density)
	{
		massData.mass = 0f;
		massData.center = 0.5f * (m_vertex1 + m_vertex2);
		massData.I = 0f;
	}

	public void Set(Vector2d v0, Vector2d v1, Vector2d v2, Vector2d v3)
	{
		m_vertex0 = v0;
		m_vertex1 = v1;
		m_vertex2 = v2;
		m_vertex3 = v3;
	}
}
