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
		if (BitConverter.DoubleToInt64Bits(angle) == 0)
		{
			return Matrix3x2d.Identity;
		}
		double num = System.Math.Cos(angle);
		double num2 = System.Math.Sin(angle);
		return new Matrix3x2d(num, num2, 0f - num2, num, 0.0, 0.0);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static void Invert(in Matrix3x2d matrix, out Matrix3x2d result)
	{
		if (matrix.M11 == 1.0 && matrix.M22 == 1.0 &&
			BitConverter.DoubleToInt64Bits(matrix.M12) == 0 &&
			BitConverter.DoubleToInt64Bits(matrix.M21) == 0)
		{
			result = Matrix3x2d.Identity;
			return;
		}
		double num = matrix.M11 * matrix.M22 - matrix.M21 * matrix.M12;
		double num2 = 1f / num;
		result.M11 = matrix.M22 * num2;
		result.M12 = (0f - matrix.M12) * num2;
		result.M21 = (0f - matrix.M21) * num2;
		result.M22 = matrix.M11 * num2;
		result.M31 = (result.M32 = 0f);
	}
}
