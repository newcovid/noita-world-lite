using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

public static class Vectex
{
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static double GetIdx(this in Vector2d candidate, in int n)
	{
		if (n != 0)
		{
			return candidate.Y;
		}
		return candidate.X;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static Vector2d Cross(double s, Vector2d a)
	{
		return new Vector2d((0f - s) * a.Y, s * a.X);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static Vector2d Cross(Vector2d a, double s)
	{
		return new Vector2d(s * a.Y, (0f - s) * a.X);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static double Cross(Vector2d a, Vector2d b)
	{
		return a.X * b.Y - a.Y * b.X;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static bool IsValid(this Vector2d candidate)
	{
		if (Math.IsValid(candidate.X))
		{
			return Math.IsValid(candidate.Y);
		}
		return false;
	}

	[Obsolete("This is now a System.Numerics.Vector2d, and cannot be mutated this way. Please create a new Vector2d and assign it to the property or field you're trying to modify.", true)]
	public static void Set(this Vector2d v, double x, double y)
	{
	}

	[Obsolete("This is now a System.Numerics.Vector2d, and cannot be mutated this way. Please create a new Vector2d and assign it to the property or field you're trying to modify.", true)]
	public static void Set(this Vector2d v, double x)
	{
	}

	[Obsolete("This is now a System.Numerics.Vector2d, and cannot be mutated this way. Please create a new Vector2d and assign it to the property or field you're trying to modify.", true)]
	public static void SetZero(this Vector2d v)
	{
	}
}
