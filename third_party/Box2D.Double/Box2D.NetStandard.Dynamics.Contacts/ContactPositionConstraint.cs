using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class ContactPositionConstraint
{
	internal int indexA;

	internal int indexB;

	internal double invIA;

	internal double invIB;

	internal double invMassA;

	internal double invMassB;

	internal Vector2d localCenterA;

	internal Vector2d localCenterB;

	internal Vector2d localNormal;

	internal Vector2d localPoint;

	internal Vector2d[] localPoints = new Vector2d[2];

	internal int pointCount;

	internal double radiusA;

	internal double radiusB;

	internal ManifoldType type;
}
