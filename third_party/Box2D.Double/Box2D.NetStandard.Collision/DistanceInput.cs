using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

internal struct DistanceInput
{
	internal Transform transformA;

	internal Transform transformB;

	internal bool useRadii;

	internal DistanceProxy proxyA;

	internal DistanceProxy proxyB;
}
