using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Box2D.NetStandard.Common;

internal static class Math
{


	internal const ushort USHRT_MAX = ushort.MaxValue;

	internal const byte UCHAR_MAX = byte.MaxValue;

	internal const int RAND_LIMIT = 32767;

	private static readonly Random s_rnd = new Random();

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool IsValid(double x)
	{
		if (!double.IsNaN(x) && !double.IsNegativeInfinity(x))
		{
			return !double.IsPositiveInfinity(x);
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static double InvSqrt(double x) => 1d / System.Math.Sqrt(x);

	[Obsolete("Use System.Math.Sqrt", true)]
	internal static double Sqrt(double x)
	{
		return (double)System.Math.Sqrt(x);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static double Random()
	{
		double num = s_rnd.Next() & 0x7FFF;
		num /= 32767f;
		return 2f * num - 1f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static double Random(double lo, double hi)
	{
		double num = s_rnd.Next() & 0x7FFF;
		num /= 32767f;
		return (hi - lo) * num + lo;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static uint NextPowerOfTwo(uint x)
	{
		x |= x >> 1;
		x |= x >> 2;
		x |= x >> 4;
		x |= x >> 8;
		x |= x >> 16;
		return x + 1;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool IsPowerOfTwo(uint x)
	{
		if (x != 0)
		{
			return (x & (x - 1)) == 0;
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d Transform(in Vector2d a, in Matrix3x2d m)
	{
		return new Vector2d(a.X * m.M11 + a.Y * m.M21 + m.M31, a.X * m.M12 + a.Y * m.M22 + m.M32);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d MulT(in Matrix3x2d A, in Vector2d v)
	{
		Matrex.Invert(in A, out var result);
		return Transform(in v, in result);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Matrix3x2d Mul(in Matrix3x2d A, in Matrix3x2d B)
	{
		return A * B;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Matrix3x2d MulT(in Matrix3x2d A, in Matrix3x2d B)
	{
		Matrex.Invert(in A, out var result);
		return result * B;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d Mul(in Transform T, in Vector2d v)
	{
		return T.p + Transform(in v, in T.q);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d MulT(in Transform T, in Vector2d v)
	{
		Vector2d diff = v - T.p;
		return MulT(in T.q, in diff);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector3d Mul(Mat33 A, Vector3d v)
	{
		return v.X * A.ex + v.Y * A.ey + v.Z * A.ez;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d Mul(Rot q, Vector2d v)
	{
		return new Vector2d(q.c * v.X - q.s * v.Y, q.s * v.X + q.c * v.Y);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d MulT(Rot q, Vector2d v)
	{
		return new Vector2d(q.c * v.X + q.s * v.Y, (0f - q.s) * v.X + q.c * v.Y);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Transform Mul(in Transform A, in Transform B)
	{
		Transform result = default(Transform);
		result.q = Mul(A.q, B.q);
		result.p = A.p + Vector2d.Transform(B.p, A.q);
		return result;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Transform MulT(in Transform A, in Transform B)
	{
		Transform result = default(Transform);
		result.q = MulT(A.q, B.q);
		result.p = MulT(A.q, B.p - A.p);
		return result;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static Vector2d Mul22(in Mat33 A, in Vector2d v)
	{
		return new Vector2d(A.ex.X * v.X + A.ey.X * v.X, A.ex.Y * v.X + A.ey.Y * v.Y);
	}
}
