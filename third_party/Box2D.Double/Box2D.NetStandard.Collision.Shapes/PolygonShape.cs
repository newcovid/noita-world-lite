using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision.Shapes;

public partial class PolygonShape : Shape
{
	internal const byte contactMatch = 2;

	internal Vector2d m_centroid;

	internal int m_count;

	internal Vector2d[] m_normals = new Vector2d[8];

	internal Vector2d[] m_vertices = new Vector2d[8];

	internal override byte ContactMatch => 2;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public PolygonShape()
	{
		m_radius = 0.01f;
		m_count = 0;
		m_centroid = Vector2d.Zero;
	}

	public PolygonShape(params Vector2d[] vectors)
		: this()
	{
		Set(in vectors);
	}

	public PolygonShape(double hX, double hY)
		: this()
	{
		SetAsBox(hX, hY);
	}

	public override Shape Clone()
	{
		return (Shape)MemberwiseClone();
	}

	public void SetAsBox(double hx, double hy)
	{
		m_count = 4;
		m_vertices[0] = new Vector2d(0f - hx, 0f - hy);
		m_vertices[1] = new Vector2d(hx, 0f - hy);
		m_vertices[2] = new Vector2d(hx, hy);
		m_vertices[3] = new Vector2d(0f - hx, hy);
		m_normals[0] = new Vector2d(0f, -1f);
		m_normals[1] = new Vector2d(1f, 0f);
		m_normals[2] = new Vector2d(0f, 1f);
		m_normals[3] = new Vector2d(-1f, 0f);
		m_centroid = Vector2d.Zero;
	}

	public void SetAsBox(double hx, double hy, in Vector2d center, double angle)
	{
		SetAsBox(hx, hy);
		m_centroid = center;
		Transform t = new Transform
		{
			p = center,
			q = Matrex.CreateRotation(angle)
		};
		for (int i = 0; i < m_count; i++)
		{
			m_vertices[i] = Box2D.NetStandard.Common.Math.Mul(t, m_vertices[i]);
			m_normals[i] = Vector2d.Transform(m_normals[i], t.q);
		}
	}

	public override int GetChildCount()
	{
		return 1;
	}

	private static Vector2d ComputeCentroid(in Vector2d[] vs, int count)
	{
		Vector2d zero = Vector2d.Zero;
		double num = 0f;
		Vector2d vector = vs[0];
		for (int i = 0; i < count; i++)
		{
			Vector2d vector2 = vs[0] - vector;
			Vector2d vector3 = vs[i] - vector;
			Vector2d vector4 = ((i + 1 < count) ? (vs[i + 1] - vector) : (vs[0] - vector));
			Vector2d a = vector3 - vector2;
			Vector2d b = vector4 - vector2;
			double num2 = Vectex.Cross(a, b);
			double num3 = 0.5f * num2;
			num += num3;
			zero += num3 * (1f / 3f) * (vector2 + vector3 + vector4);
		}
		return 1f / num * zero + vector;
	}

	public void Set(in Vector2d[] vertices) => Set((ReadOnlySpan<Vector2d>)vertices);

	public void Set(ReadOnlySpan<Vector2d> vertices)
	{
		int num = vertices.Length;
		if (num < 3)
		{
			SetAsBox(1f, 1f);
			return;
		}
		int num2 = System.Math.Min(num, 8);
		Span<Vector2d> array = stackalloc Vector2d[8];
		int num3 = 0;
		for (int i = 0; i < num2; i++)
		{
			Vector2d vector = vertices[i];
			bool flag = true;
			for (int j = 0; j < num3; j++)
			{
				if (Vector2d.DistanceSquared(vector, array[j]) < 6.25E-06f)
				{
					flag = false;
					break;
				}
			}
			if (flag)
			{
				array[num3++] = vector;
			}
		}
		num2 = num3;
		if (num2 < 3)
		{
			SetAsBox(1f, 1f);
			return;
		}
		int num4 = 0;
		double num5 = array[0].X;
		for (int k = 1; k < num2; k++)
		{
			double x = array[k].X;
			if (x > num5 || (x == num5 && array[k].Y < array[num4].Y))
			{
				num4 = k;
				num5 = x;
			}
		}
		Span<int> array2 = stackalloc int[8];
		int num6 = 0;
		int num7 = num4;
		int num8;
		do
		{
			array2[num6] = num7;
			num8 = 0;
			for (int l = 1; l < num2; l++)
			{
				if (num8 == num7)
				{
					num8 = l;
					continue;
				}
				Vector2d a = array[num8] - array[array2[num6]];
				Vector2d b = array[l] - array[array2[num6]];
				double num9 = Vectex.Cross(a, b);
				if (num9 < 0f)
				{
					num8 = l;
				}
				if (num9 == 0f && b.LengthSquared() > a.LengthSquared())
				{
					num8 = l;
				}
			}
			num6++;
			num7 = num8;
		}
		while (num8 != num4);
		if (num6 < 3)
		{
			SetAsBox(1f, 1f);
			return;
		}
		m_count = num6;
		for (int m = 0; m < num6; m++)
		{
			m_vertices[m] = array[array2[m]];
		}
		for (int n = 0; n < num6; n++)
		{
			int num10 = n;
			int num11 = ((n + 1 < num6) ? (n + 1) : 0);
			Vector2d a2 = m_vertices[num11] - m_vertices[num10];
			m_normals[n] = Vector2d.Normalize(Vectex.Cross(a2, 1f));
		}
		m_centroid = ComputeCentroid(in m_vertices, num6);
	}

	public override bool TestPoint(in Transform xf, in Vector2d p)
	{
		Vector2d vector = Box2D.NetStandard.Common.Math.MulT(xf.q, p - xf.p);
		for (int i = 0; i < m_count; i++)
		{
			if (Vector2d.Dot(m_normals[i], vector - m_vertices[i]) > 0f)
			{
				return false;
			}
		}
		return true;
	}

	public override bool RayCast(out RayCastOutput output, in RayCastInput input, in Transform xf, int childIndex)
	{
		output = default(RayCastOutput);
		Vector2d vector = Box2D.NetStandard.Common.Math.MulT(xf.q, input.p1 - xf.p);
		Vector2d value = Box2D.NetStandard.Common.Math.MulT(xf.q, input.p2 - xf.p) - vector;
		double num = 0f;
		double num2 = input.maxFraction;
		int num3 = -1;
		for (int i = 0; i < m_count; i++)
		{
			double num4 = Vector2d.Dot(m_normals[i], m_vertices[i] - vector);
			double num5 = Vector2d.Dot(m_normals[i], value);
			if (num5 == 0f)
			{
				if (num4 < 0f)
				{
					return false;
				}
			}
			else if (num5 < 0f && num4 < num * num5)
			{
				num = num4 / num5;
				num3 = i;
			}
			else if (num5 > 0f && num4 < num2 * num5)
			{
				num2 = num4 / num5;
			}
			if (num2 < num)
			{
				return false;
			}
		}
		if (num3 >= 0)
		{
			output.fraction = num;
			output.normal = Vector2d.Transform(m_normals[num3], xf.q);
			return true;
		}
		return false;
	}

	public override void ComputeAABB(out AABB aabb, in Transform xf, int childIndex)
	{
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(xf, m_vertices[0]);
		Vector2d vector2 = vector;
		for (int i = 1; i < m_count; i++)
		{
			Vector2d value = Box2D.NetStandard.Common.Math.Mul(xf, m_vertices[i]);
			vector = Vector2d.Min(vector, value);
			vector2 = Vector2d.Max(vector2, value);
		}
		Vector2d vector3 = new Vector2d(m_radius, m_radius);
		aabb.lowerBound = vector - vector3;
		aabb.upperBound = vector2 + vector3;
	}

	public override void ComputeMass(out MassData massData, double density)
	{
		Vector2d zero = Vector2d.Zero;
		double num = 0f;
		double num2 = 0f;
		Vector2d vector = Vector2d.Zero;
		for (int i = 0; i < m_count; i++) vector += m_vertices[i];
		vector *= (double)(1f / m_count);
		for (int i = 0; i < m_count; i++)
		{
			Vector2d vector2 = m_vertices[i] - vector;
			Vector2d vector3 = ((i + 1 < m_count) ? (m_vertices[i + 1] - vector) : (m_vertices[0] - vector));
			double num3 = Vectex.Cross(vector2, vector3);
			double num4 = 0.5f * num3;
			num += num4;
			zero += num4 * (1f / 3f) * (vector2 + vector3);
			double x = vector2.X;
			double y = vector2.Y;
			double x2 = vector3.X;
			double y2 = vector3.Y;
			double num5 = x * x + x2 * x + x2 * x2;
			double num6 = y * y + y2 * y + y2 * y2;
			num2 += 1f / 12f * num3 * (num5 + num6);
		}
		massData.mass = density * num;
		zero *= 1f / num;
		massData.center = zero + vector;
		massData.I = density * num2;
		massData.I += massData.mass * (Vector2d.Dot(massData.center, massData.center) - Vector2d.Dot(zero, zero));
	}

	public int VertexCount
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_count;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetVertexPrecise(int index)
	{
		return m_vertices[index];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d[] GetVerticesPrecise()
	{
		return m_vertices[..m_count];
	}
}
