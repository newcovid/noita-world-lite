using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision.Shapes;

namespace Box2D.NetStandard.Collision;

public struct DistanceProxy
{
	private Vector2d _v0;

	private Vector2d _v1;

	internal Vector2d[] _vertices;

	internal int _count;

	internal double _radius;

	public int VertexCount
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return _count;
		}
	}

	private void Set(in Vector2d[] vertices, int count, double radius)
	{
		_vertices = vertices;
		_count = count;
		_radius = radius;
	}

	internal void Set(in Shape shape, in int index)
	{
		Shape shape2 = shape;
		if (!(shape2 is CircleShape circleShape))
		{
			if (!(shape2 is PolygonShape polygonShape))
			{
				if (!(shape2 is ChainShape chainShape))
				{
					if (!(shape2 is EdgeShape edgeShape))
					{
						throw new ArgumentOutOfRangeException();
					}
					_vertices = null;
					_v0 = edgeShape.m_vertex1;
					_v1 = edgeShape.m_vertex2;
					_count = 2;
					_radius = edgeShape.m_radius;
				}
				else
				{
					_vertices = null;
					_v0 = chainShape.m_vertices[index];
					_v1 = ((index + 1 < chainShape.m_count) ? chainShape.m_vertices[index + 1] : chainShape.m_vertices[0]);
					_count = 2;
					_radius = chainShape.m_radius;
				}
			}
			else
			{
				_vertices = polygonShape.m_vertices;
				_count = polygonShape.m_count;
				_radius = polygonShape.m_radius;
			}
		}
		else
		{
			_vertices = null;
			_v0 = circleShape.m_p;
			_count = 1;
			_radius = circleShape.m_radius;
		}
	}

	public int GetSupport(Vector2d d)
	{
		return GetSupport(in d);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetVertexCount()
	{
		return _count;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public readonly Vector2d GetVertex(int index)
	{
		if (_vertices != null)
		{
			return _vertices[index];
		}
		return (index == 0) ? _v0 : _v1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public readonly int GetSupport(in Vector2d d)
	{
		if (_vertices != null)
		{
			int result = 0;
			double num = Vector2d.Dot(_vertices[0], d);
			for (int i = 1; i < _count; i++)
			{
				double num2 = Vector2d.Dot(_vertices[i], d);
				if (num2 > num)
				{
					result = i;
					num = num2;
				}
			}
			return result;
		}
		if (_count == 2 && Vector2d.Dot(_v1, d) > Vector2d.Dot(_v0, d))
		{
			return 1;
		}
		return 0;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public readonly Vector2d GetSupportVertex(in Vector2d d)
	{
		if (_vertices != null)
		{
			int num = 0;
			double num2 = Vector2d.Dot(_vertices[0], d);
			for (int i = 1; i < _count; i++)
			{
				double num3 = Vector2d.Dot(_vertices[i], d);
				if (num3 > num2)
				{
					num = i;
					num2 = num3;
				}
			}
			return _vertices[num];
		}
		if (_count == 2 && Vector2d.Dot(_v1, d) > Vector2d.Dot(_v0, d))
		{
			return _v1;
		}
		return _v0;
	}
}
