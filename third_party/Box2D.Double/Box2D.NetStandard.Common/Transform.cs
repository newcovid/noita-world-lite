using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

public struct Transform
{
	public Vector2d p;

	public Matrix3x2d q;

	public static Transform Identity
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return new Transform(Vector2d.Zero, Matrix3x2d.Identity);
		}
	}

	public Transform(Vector2d position, Matrix3x2d rotation)
	{
		p = position;
		q = rotation;
	}

	public void SetIdentity()
	{
		p = Vector2d.Zero;
		q = Matrix3x2d.Identity;
	}

	public void Set(Vector2d p, double angle)
	{
		this.p = p;
		q = Matrex.CreateRotation(angle);
	}

	public double GetAnglePrecise()
	{
		return System.Math.Atan2(q.M21, q.M11);
	}
}
