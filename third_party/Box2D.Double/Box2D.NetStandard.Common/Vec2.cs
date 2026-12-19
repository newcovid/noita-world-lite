using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;

namespace Box2D.NetStandard.Common;

[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this will be implictly cast to a Vector2d. It is recommended to change your code to use System.Numerics.Vector2d instead.")]
public struct Vec2
{
	public double X;

	public double Y;

	[Obsolete("Please switch to System.Numerics.Vector2d and use Vector2d.IsValid() instead.")]
	public bool IsValid
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			if (Math.IsValid(X))
			{
				return Math.IsValid(Y);
			}
			return false;
		}
	}

	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 Zero
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return new Vec2(0f, 0f);
		}
	}

	private bool Equals(Vec2 other)
	{
		if (X.Equals(other.X))
		{
			return Y.Equals(other.Y);
		}
		return false;
	}

	public override bool Equals(object obj)
	{
		if (obj is Vec2 other)
		{
			return Equals(other);
		}
		return false;
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(X, Y);
	}

	[Obsolete("Warning: Implicit cast from Vec2 to System.Numerics.Vector2d. You are advised to change your code to expect Vector2d.")]
	public static implicit operator Vector2d(Vec2 src)
	{
		return new Vector2d(src.X, src.Y);
	}

	[Obsolete("Warning: Implicit cast from System.Numerics.Vector2d to Vec2. You are advised to change your code to expect Vector2d.")]
	public static implicit operator Vec2(Vector2d src)
	{
		return new Vec2(src.X, src.Y);
	}

	[Obsolete("Warning: Implicit cast from System.Numerics.Vector2d to Vec2. You are advised to change your code to expect Vector2d.")]
	public static implicit operator Vec2((double, double) src)
	{
		return new Vec2(src.Item1, src.Item2);
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this will be implictly cast to a Vector2d. It is recommended to change your code to use System.Numerics.Vector2d instead.")]
	public Vec2(double x)
	{
		X = x;
		Y = x;
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this will be implictly cast to a Vector2d. It is recommended to change your code to use System.Numerics.Vector2d instead.")]
	public Vec2(double x, double y)
	{
		X = x;
		Y = y;
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this means vectors are now considered immutable. Instead, please create a new Vector2d and assign it.", true)]
	public void SetZero()
	{
		X = 0f;
		Y = 0f;
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this means vectors are now considered immutable. Instead, please create a new Vector2d and assign it.", true)]
	public void Set(double x, double y)
	{
		X = x;
		Y = y;
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this means vectors are now considered immutable. Instead, please create a new Vector2d and assign it.", true)]
	public void Set(double xy)
	{
		X = xy;
		Y = xy;
	}

	[Obsolete("This will still work, but may be removed in a future version. Check the field or property and see if a newer Vector2d is available.")]
	public double Length()
	{
		return (double)System.Math.Sqrt(X * X + Y * Y);
	}

	public double LengthSquared()
	{
		return X * X + Y * Y;
	}

	[Obsolete("Since Vec2 has been replaced with System.Numerics.Vector2d, this won't work any more. If you need the Length, get .Length. If you need to normalize a vector, call Vector2d.Normalize and re-assign the result.", true)]
	public double Normalize()
	{
		double num = Length();
		if (num < double.Epsilon)
		{
			return 0f;
		}
		double num2 = 1f / num;
		X *= num2;
		Y *= num2;
		return num;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 operator -(Vec2 v1)
	{
		return new Vec2(0f - v1.X, 0f - v1.Y);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 operator +(Vec2 v1, Vec2 v2)
	{
		return new Vec2(v1.X + v2.X, v1.Y + v2.Y);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 operator -(Vec2 v1, Vec2 v2)
	{
		return new Vec2(v1.X - v2.X, v1.Y - v2.Y);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 operator *(Vec2 v1, double a)
	{
		return new Vec2(v1.X * a, v1.Y * a);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static Vec2 operator *(double a, Vec2 v1)
	{
		return new Vec2(v1.X * a, v1.Y * a);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static bool operator ==(Vec2 a, Vec2 b)
	{
		if (a.X == b.X)
		{
			return a.Y == b.Y;
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static bool operator !=(Vec2 a, Vec2 b)
	{
		if (a.X == b.X)
		{
			return a.Y != b.Y;
		}
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static double Dot(Vec2 a, Vec2 b)
	{
		return a.X * b.X + a.Y * b.Y;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d.")]
	public static double Cross(Vec2 a, Vec2 b)
	{
		return a.X * b.Y - a.Y * b.X;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d and use Vectex.Cross.")]
	public static Vec2 Cross(Vec2 a, double s)
	{
		return new Vec2(s * a.Y, (0f - s) * a.X);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Please switch to System.Numerics.Vector2d and use Vectex.Cross.")]
	public static Vec2 Cross(double s, Vec2 a)
	{
		return new Vec2((0f - s) * a.Y, s * a.X);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Use Vector2d.Distance instead")]
	public static double Distance(Vec2 a, Vec2 b)
	{
		return (a - b).Length();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	[Obsolete("Use Vector2d.DistanceSquared instead")]
	public static double DistanceSquared(Vec2 a, Vec2 b)
	{
		Vec2 vec = a - b;
		return Dot(vec, vec);
	}

	internal static Vec2[] ConvertArray(Vector2d[] vertices)
	{
		Vec2[] array = new Vec2[vertices.Length];
		for (int i = 0; i < vertices.Length; i++)
		{
			array[i] = vertices[i];
		}
		return array;
	}
}
