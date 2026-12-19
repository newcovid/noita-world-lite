using System;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Contacts;

namespace Box2D.NetStandard.Collision;

public static class TOI
{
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
		while (true)
		{
			sweepA.GetTransform(out var xf, in beta);
			sweepB.GetTransform(out var xf2, in beta);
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
			separationFunction.Initialize(in cache, in proxyA, in sweepA, in proxyB, in sweepB, beta);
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
