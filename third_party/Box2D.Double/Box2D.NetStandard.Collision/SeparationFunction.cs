using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal struct SeparationFunction
{
	private enum SeparationFunctionType
	{
		Points,
		FaceA,
		FaceB
	}

	private DistanceProxy m_proxyA;

	private DistanceProxy m_proxyB;

	private Sweep m_sweepA;

	private Sweep m_sweepB;

	private Transform m_staticXfA;

	private Transform m_staticXfB;

	private bool m_staticA;

	private bool m_staticB;

	private SeparationFunctionType m_type;

	private Vector2d m_axis;

	private Vector2d m_localPoint;

	internal double Initialize(in SimplexCache cache, in DistanceProxy proxyA, in Sweep sweepA, in DistanceProxy proxyB, in Sweep sweepB, double t1, in Transform xf, in Transform xf2, bool staticA, bool staticB)
	{
		m_proxyA = proxyA;
		m_proxyB = proxyB;
		ushort count = cache.count;
		m_sweepA = sweepA;
		m_sweepB = sweepB;
		m_staticA = staticA;
		m_staticB = staticB;
		if (m_staticA) m_staticXfA = xf;
		if (m_staticB) m_staticXfB = xf2;
		if (count == 1)
		{
			m_type = SeparationFunctionType.Points;
			Vector2d v = m_proxyA.GetVertex(cache.indexA[0]);
			Vector2d v2 = m_proxyB.GetVertex(cache.indexB[0]);
			Vector2d vector = Math.Mul(xf, v);
			Vector2d vector2 = Math.Mul(xf2, v2);
			m_axis = vector2 - vector;
			double result = m_axis.Length();
			m_axis = Vector2d.Normalize(m_axis);
			return result;
		}
		if (cache.indexA[0] == cache.indexA[1])
		{
			m_type = SeparationFunctionType.FaceB;
			Vector2d vector3 = proxyB.GetVertex(cache.indexB[0]);
			Vector2d vector4 = proxyB.GetVertex(cache.indexB[1]);
			m_axis = Vector2d.Normalize(Vectex.Cross(vector4 - vector3, 1f));
			Vector2d value = Vector2d.Transform(m_axis, xf2.q);
			m_localPoint = 0.5f * (vector3 + vector4);
			Vector2d vector5 = Math.Mul(xf2, m_localPoint);
			Vector2d v3 = proxyA.GetVertex(cache.indexA[0]);
			double num = Vector2d.Dot(Math.Mul(xf, v3) - vector5, value);
			if (num < 0f)
			{
				m_axis = -m_axis;
				num = 0f - num;
			}
			return num;
		}
		m_type = SeparationFunctionType.FaceA;
		Vector2d vector6 = m_proxyA.GetVertex(cache.indexA[0]);
		Vector2d vector7 = m_proxyA.GetVertex(cache.indexA[1]);
		m_axis = Vector2d.Normalize(Vectex.Cross(vector7 - vector6, 1f));
		Vector2d value2 = Vector2d.Transform(m_axis, xf.q);
		m_localPoint = 0.5f * (vector6 + vector7);
		Vector2d vector8 = Math.Mul(xf, m_localPoint);
		Vector2d v4 = m_proxyB.GetVertex(cache.indexB[0]);
		double num2 = Vector2d.Dot(Math.Mul(xf2, v4) - vector8, value2);
		if (num2 < 0f)
		{
			m_axis = -m_axis;
			num2 = 0f - num2;
		}
		return num2;
	}

	internal double Evaluate(int indexA, int indexB, double t)
	{
		Transform xf;
		if (m_staticA) xf = m_staticXfA;
		else m_sweepA.GetTransform(out xf, in t);
		Transform xf2;
		if (m_staticB) xf2 = m_staticXfB;
		else m_sweepB.GetTransform(out xf2, in t);
		if (m_type == SeparationFunctionType.Points)
		{
			Vector2d v = m_proxyA.GetVertex(indexA);
			Vector2d v2 = m_proxyB.GetVertex(indexB);
			Vector2d vector = Math.Mul(xf, v);
			return Vector2d.Dot(Math.Mul(xf2, v2) - vector, m_axis);
		}
		if (m_type == SeparationFunctionType.FaceA)
		{
			Vector2d value = Vector2d.Transform(m_axis, xf.q);
			Vector2d vector2 = Math.Mul(xf, m_localPoint);
			Vector2d v3 = m_proxyB.GetVertex(indexB);
			return Vector2d.Dot(Math.Mul(xf2, v3) - vector2, value);
		}
		if (m_type == SeparationFunctionType.FaceB)
		{
			Vector2d value2 = Vector2d.Transform(m_axis, xf2.q);
			Vector2d vector3 = Math.Mul(xf2, m_localPoint);
			Vector2d v4 = m_proxyA.GetVertex(indexA);
			return Vector2d.Dot(Math.Mul(xf, v4) - vector3, value2);
		}
		return 0f;
	}

	internal double FindMinSeparation(out int indexA, out int indexB, double t)
	{
		Transform xf;
		if (m_staticA) xf = m_staticXfA;
		else m_sweepA.GetTransform(out xf, in t);
		Transform xf2;
		if (m_staticB) xf2 = m_staticXfB;
		else m_sweepB.GetTransform(out xf2, in t);
		Matrex.Invert(in xf.q, out Matrix3x2d invQA);
		Matrex.Invert(in xf2.q, out Matrix3x2d invQB);
		return FindMinSeparationWithInv(out indexA, out indexB, in xf, in invQA, in xf2, in invQB);
	}

	internal double FindMinSeparationWithInv(out int indexA, out int indexB, in Transform xf, in Matrix3x2d invQA, in Transform xf2, in Matrix3x2d invQB)
	{
		switch (m_type)
		{
		case SeparationFunctionType.Points:
		{
			Vector2d d3 = Math.Transform(in m_axis, in invQA);
			Vector2d negAxis = -m_axis;
			Vector2d d4 = Math.Transform(in negAxis, in invQB);
			indexA = m_proxyA.GetSupport(in d3);
			indexB = m_proxyB.GetSupport(in d4);
			Vector2d vertex3 = m_proxyA.GetVertex(indexA);
			Vector2d vertex4 = m_proxyB.GetVertex(indexB);
			Vector2d vector5 = Math.Mul(in xf, in vertex3);
			return Vector2d.Dot(Math.Mul(in xf2, in vertex4) - vector5, m_axis);
		}
		case SeparationFunctionType.FaceA:
		{
			Vector2d vector3 = Math.Transform(in m_axis, in xf.q);
			Vector2d vector4 = Math.Mul(in xf, in m_localPoint);
			Vector2d negV3 = -vector3;
			Vector2d d2 = Math.Transform(in negV3, in invQB);
			indexA = -1;
			indexB = m_proxyB.GetSupport(in d2);
			Vector2d vertex2 = m_proxyB.GetVertex(indexB);
			return Vector2d.Dot(Math.Mul(in xf2, in vertex2) - vector4, vector3);
		}
		case SeparationFunctionType.FaceB:
		{
			Vector2d vector = Math.Transform(in m_axis, in xf2.q);
			Vector2d vector2 = Math.Mul(in xf2, in m_localPoint);
			Vector2d negV = -vector;
			Vector2d d = Math.Transform(in negV, in invQA);
			indexB = -1;
			indexA = m_proxyA.GetSupport(in d);
			Vector2d vertex = m_proxyA.GetVertex(indexA);
			return Vector2d.Dot(Math.Mul(in xf, in vertex) - vector2, vector);
		}
		default:
			indexA = -1;
			indexB = -1;
			return 0f;
		}
	}
}
