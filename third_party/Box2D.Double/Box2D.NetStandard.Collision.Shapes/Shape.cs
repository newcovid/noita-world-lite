using System.Runtime.CompilerServices;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision.Shapes;

public abstract class Shape
{
	internal double m_radius;

	public double RadiusPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_radius;
		}
	}

	internal abstract byte ContactMatch { get; }

	public abstract Shape Clone();

	public abstract int GetChildCount();

	public abstract bool TestPoint(in Transform xf, in Vector2d p);

	public abstract bool RayCast(out RayCastOutput output, in RayCastInput input, in Transform transform, int childIndex);

	public abstract void ComputeAABB(out AABB aabb, in Transform xf, int childIndex);

	public abstract void ComputeMass(out MassData massData, double density);
}
