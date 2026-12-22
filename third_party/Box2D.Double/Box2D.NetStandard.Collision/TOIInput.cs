using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal struct TOIInput
{
	internal Sweep sweepA;

	internal Sweep sweepB;

	internal DistanceProxy proxyA;

	internal DistanceProxy proxyB;

	internal double tMax;

	internal TOIInput(in Sweep sweepA, in Sweep sweepB, in DistanceProxy proxyA, in DistanceProxy proxyB, double tMax)
	{
		this.sweepA = sweepA;
		this.sweepB = sweepB;
		this.proxyA = proxyA;
		this.proxyB = proxyB;
		this.tMax = tMax;
	}
}
