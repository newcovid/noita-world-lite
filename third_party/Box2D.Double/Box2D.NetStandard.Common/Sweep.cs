using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

public struct Sweep
{
	public Vector2d localCenter;

	public Vector2d c0;

	public Vector2d c;

	public double a0;

	public double a;

	public double alpha0;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void GetTransform(out Transform xf, in double beta)
	{
		xf.p = c0 + beta * (c - c0);
		double angle = a0 + beta * (a - a0);
		xf.q = Matrex.CreateRotation(angle);
		xf.p -= Vector2d.Transform(localCenter, xf.q);
	}

	public void Advance(double alpha)
	{
		double num = (alpha - alpha0) / (1f - alpha0);
		c0 += num * (c - c0);
		a0 += num * (a - a0);
		alpha0 = alpha;
	}

	public void Normalize()
	{
		double num = System.Math.PI * 2f * System.Math.Floor(a0 / (System.Math.PI * 2f));
		a0 -= num;
		a -= num;
	}
}
