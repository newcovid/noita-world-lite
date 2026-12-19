using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

public static class Matrex
{
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static Vector2d Solve(this Matrix3x2d m, Vector2d b)
	{
		double num = 1f / m.GetDeterminant();
		return new Vector2d(num * (m.M22 * b.X - m.M12 * b.Y), num * (m.M11 * b.Y - m.M21 * b.X));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static Matrix3x2d CreateRotation(double angle)
	{
		double num = System.Math.Cos(angle);
		double num2 = System.Math.Sin(angle);
		Matrix3x2d identity = Matrix3x2d.Identity;
		identity.M11 = num;
		identity.M12 = num2;
		identity.M21 = 0f - num2;
		identity.M22 = num;
		return identity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Invert(in Matrix3x2d matrix, out Matrix3x2d result)
	{
		double num = matrix.M11 * matrix.M22 - matrix.M21 * matrix.M12;
		double num2 = 1f / num;
		result.M11 = matrix.M22 * num2;
		result.M12 = (0f - matrix.M12) * num2;
		result.M21 = (0f - matrix.M21) * num2;
		result.M22 = matrix.M11 * num2;
		result.M31 = (result.M32 = 0f);
	}
}
