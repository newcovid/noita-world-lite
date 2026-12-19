using Box2D.NetStandard.Numerics;

namespace Box2D.NetStandard.Dynamics.Contacts;

public class ContactVelocityConstraint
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

	internal VelocityConstraintPoint[] points = new VelocityConstraintPoint[2];

	internal double restitution;

	internal double tangentSpeed;
}
