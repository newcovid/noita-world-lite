using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal struct TOIInput
{
	internal Sweep sweepA;

	internal Sweep sweepB;

	internal DistanceProxy proxyA;

	internal DistanceProxy proxyB;

	internal double tMax;
}
