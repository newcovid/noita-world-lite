using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

[InlineArray(3)]
internal struct SimplexVertices { private SimplexVertex _first; }

internal struct Simplex
{
	internal SimplexVertices m_v;

	internal int m_count;

	private SimplexVertex m_v1
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_v[0];
		}
	}

	private SimplexVertex m_v2
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_v[1];
		}
	}

	private SimplexVertex m_v3
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_v[2];
		}
	}

	public Simplex()
	{
		m_v = default;
		m_count = 0;
	}

	internal void ReadCache(in SimplexCache cache, in DistanceProxy proxyA, in Transform transformA, in DistanceProxy proxyB, in Transform transformB)
	{
		m_count = cache.count;
		System.Span<SimplexVertex> v = m_v;
		for (int i = 0; i < m_count; i++)
		{
			ref SimplexVertex reference = ref v[i];
			reference.indexA = cache.indexA[i];
			reference.indexB = cache.indexB[i];
			Vector2d vertex = proxyA.GetVertex(reference.indexA);
			Vector2d vertex2 = proxyB.GetVertex(reference.indexB);
			reference.wA = Math.Mul(transformA, vertex);
			reference.wB = Math.Mul(transformB, vertex2);
			reference.w = reference.wB - reference.wA;
			reference.a = 0f;
		}
		if (m_count > 1)
		{
			double metric = cache.metric;
			double metric2 = GetMetric();
			if (metric2 < 0.5f * metric || 2f * metric < metric2 || metric2 < double.Epsilon)
			{
				m_count = 0;
			}
		}
		if (m_count == 0)
		{
			ref SimplexVertex reference2 = ref v[0];
			reference2.indexA = 0;
			reference2.indexB = 0;
			Vector2d vertex3 = proxyA.GetVertex(0);
			Vector2d vertex4 = proxyB.GetVertex(0);
			reference2.wA = Math.Mul(transformA, vertex3);
			reference2.wB = Math.Mul(transformB, vertex4);
			reference2.w = reference2.wB - reference2.wA;
			reference2.a = 1f;
			m_count = 1;
		}
	}

	internal void WriteCache(ref SimplexCache cache)
	{
		cache.metric = GetMetric();
		cache.count = (ushort)m_count;
		System.Span<SimplexVertex> v = m_v;
		for (int i = 0; i < m_count; i++)
		{
			cache.indexA[i] = (byte)v[i].indexA;
			cache.indexB[i] = (byte)v[i].indexB;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Vector2d GetSearchDirection()
	{
		switch (m_count)
		{
		case 1:
			return -m_v1.w;
		case 2:
		{
			Vector2d a = m_v2.w - m_v1.w;
			if (!(Vectex.Cross(a, -m_v1.w) > 0f))
			{
				return Vectex.Cross(a, 1f);
			}
			return Vectex.Cross(1f, a);
		}
		default:
			return Vector2d.Zero;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Vector2d GetClosestPoint()
	{
		return m_count switch
		{
			0 => Vector2d.Zero,
			1 => m_v1.w,
			2 => m_v1.a * m_v1.w + m_v2.a * m_v2.w,
			3 => Vector2d.Zero,
			_ => Vector2d.Zero,
		};
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void GetWitnessPoints(out Vector2d pA, out Vector2d pB)
	{
		switch (m_count)
		{
		case 1:
			pA = m_v1.wA;
			pB = m_v1.wB;
			break;
		case 2:
			pA = m_v1.a * m_v1.wA + m_v2.a * m_v2.wA;
			pB = m_v1.a * m_v1.wB + m_v2.a * m_v2.wB;
			break;
		case 3:
			pA = m_v1.a * m_v1.wA + m_v2.a * m_v2.wA + m_v3.a * m_v3.wA;
			pB = pA;
			break;
		default:
			pA = default(Vector2d);
			pB = default(Vector2d);
			break;
		}
	}

	private double GetMetric()
	{
		return m_count switch
		{
			1 => 0f,
			2 => Vector2d.Distance(m_v1.w, m_v2.w),
			3 => Vectex.Cross(m_v2.w - m_v1.w, m_v3.w - m_v1.w),
			_ => 0f,
		};
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Solve2()
	{
		Vector2d w = m_v1.w;
		Vector2d w2 = m_v2.w;
		Vector2d value = w2 - w;
		double num = 0f - Vector2d.Dot(w, value);
		if (num <= 0f)
		{
			m_v[0].a = 1f;
			m_count = 1;
			return;
		}
		double num2 = Vector2d.Dot(w2, value);
		if (num2 <= 0f)
		{
			m_v[1].a = 1f;
			m_count = 1;
			m_v[0] = m_v[1];
		}
		else
		{
			double num3 = 1f / (num2 + num);
			m_v[0].a = num2 * num3;
			m_v[1].a = num * num3;
			m_count = 2;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Solve3()
	{
		Vector2d w = m_v1.w;
		Vector2d w2 = m_v2.w;
		Vector2d w3 = m_v3.w;
		Vector2d vector = w2 - w;
		double num = Vector2d.Dot(w, vector);
		double num2 = Vector2d.Dot(w2, vector);
		double num3 = 0f - num;
		Vector2d vector2 = w3 - w;
		double num4 = Vector2d.Dot(w, vector2);
		double num5 = Vector2d.Dot(w3, vector2);
		double num6 = 0f - num4;
		Vector2d value = w3 - w2;
		double num7 = Vector2d.Dot(w2, value);
		double num8 = Vector2d.Dot(w3, value);
		double num9 = 0f - num7;
		double num10 = Vectex.Cross(vector, vector2);
		double num11 = num10 * Vectex.Cross(w2, w3);
		double num12 = num10 * Vectex.Cross(w3, w);
		double num13 = num10 * Vectex.Cross(w, w2);
		if (num3 <= 0f && num6 <= 0f)
		{
			m_v[0].a = 1f;
			m_count = 1;
		}
		else if (num2 > 0f && num3 > 0f && num13 <= 0f)
		{
			double num14 = 1f / (num2 + num3);
			m_v[0].a = num2 * num14;
			m_v[1].a = num2 * num14;
			m_count = 2;
		}
		else if (num5 > 0f && num6 > 0f && num12 <= 0f)
		{
			double num15 = 1f / (num5 + num6);
			m_v[0].a = num5 * num15;
			m_v[2].a = num6 * num15;
			m_count = 2;
			m_v[1] = m_v[2];
		}
		else if (num2 <= 0f && num9 <= 0f)
		{
			m_v[1].a = 1f;
			m_count = 1;
			m_v[0] = m_v[1];
		}
		else if (num5 <= 0f && num8 <= 0f)
		{
			m_v[2].a = 1f;
			m_count = 1;
			m_v[0] = m_v[2];
		}
		else if (num8 > 0f && num9 > 0f && num11 <= 0f)
		{
			double num16 = 1f / (num8 + num9);
			m_v[1].a = num8 * num16;
			m_v[2].a = num9 * num16;
			m_count = 2;
			m_v[0] = m_v[2];
		}
		else
		{
			double num17 = 1f / (num11 + num12 + num13);
			m_v[0].a = num11 * num17;
			m_v[1].a = num12 * num17;
			m_v[2].a = num13 * num17;
			m_count = 3;
		}
	}
}
