using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

public partial struct AABB
{
	internal Vector2d lowerBound;

	internal Vector2d upperBound;

	public Vector2d LowerBoundPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return lowerBound;
		}
	}

	public Vector2d UpperBoundPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return upperBound;
		}
	}

	public Vector2d Size
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return upperBound - lowerBound;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetCenter()
	{
		return 0.5f * (lowerBound + upperBound);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetExtents()
	{
		return 0.5f * (upperBound - lowerBound);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal double GetPerimeter()
	{
		double num = upperBound.X - lowerBound.X;
		double num2 = upperBound.Y - lowerBound.Y;
		return 2f * (num + num2);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Combine(in AABB aabb)
	{
		lowerBound = Vector2d.Min(lowerBound, aabb.lowerBound);
		upperBound = Vector2d.Max(upperBound, aabb.upperBound);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static AABB Combine(in AABB aabb1, in AABB aabb2)
	{
		return new AABB
		{
			lowerBound = Vector2d.Min(aabb1.lowerBound, aabb2.lowerBound),
			upperBound = Vector2d.Max(aabb1.upperBound, aabb2.upperBound)
		};
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal AABB Enlarged(double amount)
	{
		Vector2d vector = new Vector2d(amount);
		return new AABB(lowerBound - vector, upperBound + vector);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool Intersects(in AABB other)
	{
		if (other.lowerBound.Y <= upperBound.Y && other.upperBound.Y >= lowerBound.Y && other.upperBound.X >= lowerBound.X)
		{
			return other.lowerBound.X <= upperBound.X;
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool Contains(in AABB aabb)
	{
		if (true && lowerBound.X <= aabb.lowerBound.X && lowerBound.Y <= aabb.lowerBound.Y && aabb.upperBound.X <= upperBound.X)
		{
			return aabb.upperBound.Y <= upperBound.Y;
		}
		return false;
	}

	private bool RayCast(out RayCastOutput output, in RayCastInput input)
	{
		output = default(RayCastOutput);
		double num = double.MinValue;
		double num2 = double.MaxValue;
		Vector2d candidate = input.p1;
		Vector2d candidate2 = input.p2 - input.p1;
		Vector2d candidate3 = Vector2d.Abs(candidate2);
		Vector2d normal = Vector2d.Zero;
		for (int i = 0; i < 2; i++)
		{
			if (candidate3.GetIdx(in i) < double.Epsilon)
			{
				if (candidate.GetIdx(in i) < lowerBound.GetIdx(in i) || upperBound.GetIdx(in i) < candidate.GetIdx(in i))
				{
					return false;
				}
				continue;
			}
			double num3 = 1f / candidate2.GetIdx(in i);
			double num4 = (lowerBound.GetIdx(in i) - candidate.GetIdx(in i)) * num3;
			double num5 = (upperBound.GetIdx(in i) - candidate.GetIdx(in i)) * num3;
			double num6 = -1f;
			if (num4 > num5)
			{
				double num7 = num4;
				num4 = num5;
				num5 = num7;
				num6 = 1f;
			}
			if (num4 > num)
			{
				normal = new Vector2d((i == 0) ? num6 : 0f, (i == 1) ? num6 : 0f);
				num = num4;
			}
			num2 = System.Math.Min(num2, num5);
			if (num > num2)
			{
				return false;
			}
		}
		if (num < 0f || input.maxFraction < num)
		{
			return false;
		}
		output.fraction = num;
		output.normal = normal;
		return true;
	}

	private bool IsValid()
	{
		Vector2d vector = upperBound - lowerBound;
		if (vector.X >= 0f && vector.Y >= 0f && lowerBound.IsValid())
		{
			return upperBound.IsValid();
		}
		return false;
	}

	public AABB(Vector2d lowerBound, Vector2d upperBound)
	{
		this.lowerBound = lowerBound;
		this.upperBound = upperBound;
	}
}
