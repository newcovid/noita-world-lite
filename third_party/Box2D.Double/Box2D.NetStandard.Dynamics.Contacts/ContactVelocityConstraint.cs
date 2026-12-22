using System.Runtime.CompilerServices;
using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Contacts;

[InlineArray(2)]
internal struct VelocityConstraintPoints { private VelocityConstraintPoint _first; }

public struct ContactVelocityConstraint
{
	internal int contactIndex;

	internal double friction;

	internal int indexA;

	internal int indexB;

	internal double invIA;

	internal double invIB;

	internal double invMassA;

	internal double invMassB;

	internal Matrix3x2d K;

	internal Vector2d normal;

	internal Matrix3x2d normalMass;

	internal int pointCount;

	internal VelocityConstraintPoints points;

	internal double restitution;

	internal double tangentSpeed;
}
