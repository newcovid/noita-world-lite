using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision.Shapes;

public class CircleShape : Shape
{
	internal const byte contactMatch = 0;

	internal Vector2d m_p;

	public Vector2d Center
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_p;
		}
		set
		{
			m_p = value;
		}
	}

	public double Radius
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_radius;
		}
		set
		{
			m_radius = value;
		}
	}

	internal override byte ContactMatch => 0;

	public CircleShape()
	{
		m_radius = 0f;
		m_p = Vector2d.Zero;
	}

	public override Shape Clone()
	{
		return (CircleShape)MemberwiseClone();
	}

	public override int GetChildCount()
	{
		return 1;
	}

	public override bool TestPoint(in Transform transform, in Vector2d p)
	{
		Vector2d vector = transform.p + Vector2d.Transform(m_p, transform.q);
		Vector2d vector2 = p - vector;
		return Vector2d.Dot(vector2, vector2) <= m_radius * m_radius;
	}

	public override bool RayCast(out RayCastOutput output, in RayCastInput input, in Transform transform, int childIndex)
	{
		output = default(RayCastOutput);
		Vector2d vector = transform.p + Vector2d.Transform(m_p, transform.q);
		Vector2d vector2 = input.p1 - vector;
		double num = Vector2d.Dot(vector2, vector2) - m_radius * m_radius;
		Vector2d vector3 = input.p2 - input.p1;
		double num2 = Vector2d.Dot(vector2, vector3);
		double num3 = Vector2d.Dot(vector3, vector3);
		double num4 = num2 * num2 - num3 * num;
		if (num4 < 0f || num3 < double.Epsilon)
		{
			return false;
		}
		double num5 = 0f - (num2 + System.Math.Sqrt(num4));
		if (0f <= num5 && num5 <= input.maxFraction * num3)
		{
			output.normal = Vector2d.Normalize(vector2 + (output.fraction = num5 / num3) * vector3);
			return true;
		}
		return false;
	}

	public override void ComputeAABB(out AABB aabb, in Transform transform, int childIndex)
	{
		Vector2d vector = transform.p + Vector2d.Transform(m_p, transform.q);
		aabb.lowerBound = new Vector2d(vector.X - m_radius, vector.Y - m_radius);
		aabb.upperBound = new Vector2d(vector.X + m_radius, vector.Y + m_radius);
	}

	public override void ComputeMass(out MassData massData, double density)
	{
		massData.mass = density * System.Math.PI * m_radius * m_radius;
		massData.center = m_p;
		massData.I = massData.mass * (0.5f * m_radius * m_radius + Vector2d.Dot(m_p, m_p));
	}

	public void Set(in Vector2d center, in double radius)
	{
		m_p = center;
		m_radius = radius;
	}
}
