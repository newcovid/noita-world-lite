using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Dynamics.World.Callbacks;

public abstract class DebugDraw
{
	protected DrawFlags _drawFlags;

	public DrawFlags Flags
	{
		get
		{
			return _drawFlags;
		}
		set
		{
			_drawFlags = value;
		}
	}

	public DebugDraw()
	{
		_drawFlags = (DrawFlags)0;
	}

	public void AppendFlags(DrawFlags flags)
	{
		_drawFlags |= flags;
	}

	public void ClearFlags(DrawFlags flags)
	{
		_drawFlags &= ~flags;
	}

	public abstract void DrawTransform(in Transform xf);

	public abstract void DrawPoint(in Vector2d position, double size, in Color color);

	[Obsolete("Look out for new calls using Vector2d")]
	public abstract void DrawPolygon(in Vec2[] vertices, int vertexCount, in Color color);

	[Obsolete("Look out for new calls using Vector2d")]
	public abstract void DrawSolidPolygon(in Vec2[] vertices, int vertexCount, in Color color);

	[Obsolete("Look out for new calls using Vector2d")]
	public abstract void DrawCircle(in Vec2 center, double radius, in Color color);

	[Obsolete("Look out for new calls using Vector2d")]
	public abstract void DrawSolidCircle(in Vec2 center, double radius, in Vec2 axis, in Color color);

	[Obsolete("Look out for new calls using Vector2d")]
	public abstract void DrawSegment(in Vec2 p1, in Vec2 p2, in Color color);
}
