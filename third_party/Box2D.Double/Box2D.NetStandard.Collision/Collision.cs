using System;
using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

public class Collision
{
	public static bool TestOverlap(in AABB a, in AABB b)
	{
		Vector2d vector = b.lowerBound - a.upperBound;
		Vector2d vector2 = a.lowerBound - b.upperBound;
		if (vector.X > 0f || vector.Y > 0f)
		{
			return false;
		}
		if (vector2.X > 0f || vector2.Y > 0f)
		{
			return false;
		}
		return true;
	}

	internal static int ClipSegmentToLine(Span<ClipVertex> vOut, ReadOnlySpan<ClipVertex> vIn, in Vector2d normal, double offset, int vertexIndexA)
	{
		int num = 0;
		double num2 = Vector2d.Dot(normal, vIn[0].v) - offset;
		double num3 = Vector2d.Dot(normal, vIn[1].v) - offset;
		if (num2 <= 0f)
		{
			vOut[num++] = vIn[0];
		}
		if (num3 <= 0f)
		{
			vOut[num++] = vIn[1];
		}
		if (num2 * num3 < 0f)
		{
			double num4 = num2 / (num2 - num3);
			vOut[num] = default;
			vOut[num].v = vIn[0].v + num4 * (vIn[1].v - vIn[0].v);
			vOut[num].id.cf.indexA = (byte)vertexIndexA;
			vOut[num].id.cf.indexB = vIn[0].id.cf.indexB;
			vOut[num].id.cf.typeA = 0;
			vOut[num].id.cf.typeB = 1;
			num++;
		}
		return num;
	}
}
