using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

public struct Rot
{
	internal double s;

	internal double c;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Rot(double angle)
	{
		s = System.Math.Sin(angle);
		c = System.Math.Cos(angle);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Set(double angle)
	{
		s = System.Math.Sin(angle);
		c = System.Math.Cos(angle);
	}

	private void SetIdentity()
	{
		s = 0f;
		c = 1f;
	}

	private double GetAnglePrecise()
	{
		return System.Math.Atan2(s, c);
	}

	private Vector2d GetXAxis()
	{
		return new Vector2d(c, s);
	}

	private Vector2d GetYAxis()
	{
		return new Vector2d(0f - s, c);
	}
}
