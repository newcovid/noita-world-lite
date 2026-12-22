using System.Runtime.CompilerServices;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;

namespace Box2D.NetStandard.Dynamics.Contacts;

[InlineArray(2)]
internal struct ContactLocalPoints { private Vector2d _first; }

internal struct ContactPositionConstraint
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

	internal ContactLocalPoints localPoints;

	internal int pointCount;

	internal double radiusA;

	internal double radiusB;

	internal ManifoldType type;
}
