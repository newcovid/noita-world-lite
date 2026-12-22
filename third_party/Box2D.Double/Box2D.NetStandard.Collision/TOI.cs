using System;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Collision;

internal struct ToiSweepCache
{
	internal Body Body;
	internal Vector2d RawC0;
	internal Vector2d RawC;
	internal double RawA0;
	internal double RawA;
	internal Sweep NormSweep;
	internal Transform Xf0;
	internal Transform Xf1;
	internal Matrix3x2d InvQ0;
	internal Matrix3x2d InvQ1;
	internal bool IsStatic;
	internal bool HasXf1;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool Prepare(Body body)
	{
		ref readonly Sweep s = ref body.m_sweep;
		if (Body == body &&
			RawC0.X == s.c0.X && RawC0.Y == s.c0.Y &&
			RawC.X == s.c.X && RawC.Y == s.c.Y &&
			BitConverter.DoubleToInt64Bits(RawA0) == BitConverter.DoubleToInt64Bits(s.a0) &&
			BitConverter.DoubleToInt64Bits(RawA) == BitConverter.DoubleToInt64Bits(s.a))
		{
			return false;
		}
		Body = body;
		RawC0 = s.c0;
		RawC = s.c;
		RawA0 = s.a0;
		RawA = s.a;
		NormSweep = s;
		NormSweep.Normalize();
		IsStatic = NormSweep.c0 == NormSweep.c && NormSweep.a0 == NormSweep.a;
		double zero = 0.0;
		NormSweep.GetTransform(out Xf0, in zero);
		Matrex.Invert(in Xf0.q, out InvQ0);
		if (IsStatic)
		{
			Xf1 = Xf0;
			InvQ1 = InvQ0;
			HasXf1 = true;
		}
		else
		{
			HasXf1 = false;
		}
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void EnsureXf1()
	{
		if (!HasXf1)
		{
			double one = 1.0;
			NormSweep.GetTransform(out Xf1, in one);
			Matrex.Invert(in Xf1.q, out InvQ1);
			HasXf1 = true;
		}
	}
}

public static class TOI
{
	internal static void TimeOfImpactCached(out TOIOutput output, in DistanceProxy proxyA, ref ToiSweepCache cacheA, in DistanceProxy proxyB, ref ToiSweepCache cacheB, double tMax)
	{
		output.t = tMax;
		output.state = TOIOutputState.Unknown;
		double num = proxyA._radius + proxyB._radius;
		double num2 = System.Math.Max(0.005f, num - 0.015f);
		double num3 = 0.00125f;
		double beta = 0f;
		int num4 = 0;
		SimplexCache cache = default;
		SeparationFunction separationFunction = default(SeparationFunction);
		bool staticA = cacheA.IsStatic;
		bool staticB = cacheB.IsStatic;
		while (true)
		{
			Transform xf;
			Matrix3x2d invQA;
			if (staticA || beta == 0.0)
			{
				xf = cacheA.Xf0;
				invQA = cacheA.InvQ0;
			}
			else if (beta == 1.0)
			{
				cacheA.EnsureXf1();
				xf = cacheA.Xf1;
				invQA = cacheA.InvQ1;
			}
			else
			{
				cacheA.NormSweep.GetTransform(out xf, in beta);
				Matrex.Invert(in xf.q, out invQA);
			}
			Transform xf2;
			Matrix3x2d invQB;
			if (staticB || beta == 0.0)
			{
				xf2 = cacheB.Xf0;
				invQB = cacheB.InvQ0;
			}
			else if (beta == 1.0)
			{
				cacheB.EnsureXf1();
				xf2 = cacheB.Xf1;
				invQB = cacheB.InvQ1;
			}
			else
			{
				cacheB.NormSweep.GetTransform(out xf2, in beta);
				Matrex.Invert(in xf2.q, out invQB);
			}
			Contact.DistanceWithInv(out var output2, ref cache, in proxyA, in xf, in invQA, in proxyB, in xf2, in invQB, useRadii: false);
			if (output2.distance <= 0f)
			{
				output.state = TOIOutputState.Overlapped;
				output.t = 0f;
				break;
			}
			if (output2.distance < num2 + num3)
			{
				output.state = TOIOutputState.Touching;
				output.t = beta;
				break;
			}
			separationFunction.Initialize(in cache, in proxyA, in cacheA.NormSweep, in proxyB, in cacheB.NormSweep, beta, in xf, in xf2, staticA, staticB);
			bool flag = false;
			double num5 = tMax;
			int num6 = 0;
			do
			{
				int indexA;
				int indexB;
				double num7;
				if (num5 == 1.0)
				{
					cacheA.EnsureXf1();
					cacheB.EnsureXf1();
					num7 = separationFunction.FindMinSeparationWithInv(out indexA, out indexB, in cacheA.Xf1, in cacheA.InvQ1, in cacheB.Xf1, in cacheB.InvQ1);
				}
				else
				{
					num7 = separationFunction.FindMinSeparation(out indexA, out indexB, num5);
				}
				if (num7 > num2 + num3)
				{
					output.state = TOIOutputState.Separated;
					output.t = tMax;
					flag = true;
					break;
				}
				if (num7 > num2 - num3)
				{
					beta = num5;
					break;
				}
				double num8 = separationFunction.Evaluate(indexA, indexB, beta);
				if (num8 < num2 - num3)
				{
					output.state = TOIOutputState.Failed;
					output.t = beta;
					flag = true;
					break;
				}
				if (num8 <= num2 + num3)
				{
					output.state = TOIOutputState.Touching;
					output.t = beta;
					flag = true;
					break;
				}
				double num9 = beta;
				double num10 = num5;
				for (int i = 0; i < 50; i++)
				{
					double num11 = (((i & 1) <= 0) ? (0.5f * (num9 + num10)) : (num9 + (num2 - num8) * (num10 - num9) / (num7 - num8)));
					double num12 = separationFunction.Evaluate(indexA, indexB, num11);
					if (System.Math.Abs(num12 - num2) < num3)
					{
						num5 = num11;
						break;
					}
					if (num12 > num2)
					{
						num9 = num11;
						num8 = num12;
					}
					else
					{
						num10 = num11;
						num7 = num12;
					}
				}
				num6++;
			}
			while (num6 != 8);
			num4++;
			if (!flag)
			{
				if (num4 == 20)
				{
					output.state = TOIOutputState.Failed;
					output.t = beta;
					break;
				}
				continue;
			}
			break;
		}
	}

	internal static void TimeOfImpact(out TOIOutput output, in TOIInput input)
	{
		output.t = input.tMax;
		output.state = TOIOutputState.Unknown;
		DistanceProxy proxyA = input.proxyA;
		DistanceProxy proxyB = input.proxyB;
		Sweep sweepA = input.sweepA;
		Sweep sweepB = input.sweepB;
		sweepA.Normalize();
		sweepB.Normalize();
		double tMax = input.tMax;
		double num = proxyA._radius + proxyB._radius;
		double num2 = System.Math.Max(0.005f, num - 0.015f);
		double num3 = 0.00125f;
		double beta = 0f;
		int num4 = 0;
		SimplexCache cache = default;
		DistanceInput input2 = default(DistanceInput);
		input2.proxyA = input.proxyA;
		input2.proxyB = input.proxyB;
		input2.useRadii = false;
		SeparationFunction separationFunction = default(SeparationFunction);
		bool staticA = sweepA.c0 == sweepA.c && sweepA.a0 == sweepA.a;
		bool staticB = sweepB.c0 == sweepB.c && sweepB.a0 == sweepB.a;
		Transform staticXfA = default;
		Transform staticXfB = default;
		if (staticA) sweepA.GetTransform(out staticXfA, in beta);
		if (staticB) sweepB.GetTransform(out staticXfB, in beta);
		while (true)
		{
			Transform xf;
			if (staticA) xf = staticXfA;
			else sweepA.GetTransform(out xf, in beta);
			Transform xf2;
			if (staticB) xf2 = staticXfB;
			else sweepB.GetTransform(out xf2, in beta);
			input2.transformA = xf;
			input2.transformB = xf2;
			Contact.Distance(out var output2, ref cache, in input2);
			if (output2.distance <= 0f)
			{
				output.state = TOIOutputState.Overlapped;
				output.t = 0f;
				break;
			}
			if (output2.distance < num2 + num3)
			{
				output.state = TOIOutputState.Touching;
				output.t = beta;
				break;
			}
			separationFunction.Initialize(in cache, in proxyA, in sweepA, in proxyB, in sweepB, beta, in xf, in xf2, staticA, staticB);
			bool flag = false;
			double num5 = tMax;
			int num6 = 0;
			do
			{
				int indexA;
				int indexB;
				double num7 = separationFunction.FindMinSeparation(out indexA, out indexB, num5);
				if (num7 > num2 + num3)
				{
					output.state = TOIOutputState.Separated;
					output.t = tMax;
					flag = true;
					break;
				}
				if (num7 > num2 - num3)
				{
					beta = num5;
					break;
				}
				double num8 = separationFunction.Evaluate(indexA, indexB, beta);
				if (num8 < num2 - num3)
				{
					output.state = TOIOutputState.Failed;
					output.t = beta;
					flag = true;
					break;
				}
				if (num8 <= num2 + num3)
				{
					output.state = TOIOutputState.Touching;
					output.t = beta;
					flag = true;
					break;
				}
				double num9 = beta;
				double num10 = num5;
				for (int i = 0; i < 50; i++)
				{
					double num11 = (((i & 1) <= 0) ? (0.5f * (num9 + num10)) : (num9 + (num2 - num8) * (num10 - num9) / (num7 - num8)));
					double num12 = separationFunction.Evaluate(indexA, indexB, num11);
					if (System.Math.Abs(num12 - num2) < num3)
					{
						num5 = num11;
						break;
					}
					if (num12 > num2)
					{
						num9 = num11;
						num8 = num12;
					}
					else
					{
						num10 = num11;
						num7 = num12;
					}
				}
				num6++;
			}
			while (num6 != 8);
			num4++;
			if (!flag)
			{
				if (num4 == 20)
				{
					output.state = TOIOutputState.Failed;
					output.t = beta;
					break;
				}
				continue;
			}
			break;
		}
	}
}
