using System.Linq;
using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Contacts;

internal class ContactSolver
{
	private WorldManifold _worldManifold;

	internal static class PositionSolverManifold
	{
		internal static void Solve(ContactPositionConstraint pc, Transform xfA, Transform xfB, int index, out Vector2d normal, out Vector2d point, out double separation)
		{
			switch (pc.type)
			{
			case ManifoldType.Circles:
			{
				Vector2d vector5 = Box2D.NetStandard.Common.Math.Mul(xfA, pc.localPoint);
				Vector2d vector6 = Box2D.NetStandard.Common.Math.Mul(xfB, pc.localPoints[0]);
				normal = Vector2d.Normalize(vector6 - vector5);
				point = 0.5f * (vector5 + vector6);
				separation = Vector2d.Dot(vector6 - vector5, normal) - pc.radiusA - pc.radiusB;
				break;
			}
			case ManifoldType.FaceA:
			{
				normal = Vector2d.Transform(pc.localNormal, xfA.q);
				Vector2d vector3 = Box2D.NetStandard.Common.Math.Mul(xfA, pc.localPoint);
				Vector2d vector4 = Box2D.NetStandard.Common.Math.Mul(xfB, pc.localPoints[index]);
				separation = Vector2d.Dot(vector4 - vector3, normal) - pc.radiusA - pc.radiusB;
				point = vector4;
				break;
			}
			case ManifoldType.FaceB:
			{
				normal = Vector2d.Transform(pc.localNormal, xfB.q);
				Vector2d vector = Box2D.NetStandard.Common.Math.Mul(xfB, pc.localPoint);
				Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(xfA, pc.localPoints[index]);
				separation = Vector2d.Dot(vector2 - vector, normal) - pc.radiusA - pc.radiusB;
				point = vector2;
				normal = -normal;
				break;
			}
			default:
				normal = (point = Vector2d.Zero);
				separation = 0f;
				break;
			}
		}
	}

	private Contact[] _contacts;

	private ContactPositionConstraint[] _positionConstraints;

	private Position[] _positions;

	private Velocity[] _velocities;

	public int _count;

	public TimeStep _step;

	internal ContactVelocityConstraint[] _velocityConstraints;

	public ContactSolver(ContactSolverDef def)
	{
		Reset(def);
	}

	// Reuse only scratch storage. Every used constraint/member below is initialized exactly as for a new solver.
	internal void Reset(ContactSolverDef def)
	{
		_step = def.step;
		_count = def.count;
		if (_positionConstraints == null || _positionConstraints.Length < _count) {
			Array.Resize(ref _positionConstraints, _count);
			Array.Resize(ref _velocityConstraints, _count);
		}
		_positions = def.positions;
		_velocities = def.velocities;
		_contacts = def.contacts;
		for (int i = 0; i < _count; i++)
		{
			Contact contact = _contacts[i];
			Fixture fixtureA = contact.m_fixtureA;
			Fixture fixtureB = contact.m_fixtureB;
			Shape shape = fixtureA.Shape;
			Shape shape2 = fixtureB.Shape;
			double radius = shape.m_radius;
			double radius2 = shape2.m_radius;
			Body body = fixtureA.Body;
			Body body2 = fixtureB.Body;
			Manifold manifold = contact.Manifold;
			int pointCount = manifold.pointCount;
			_velocityConstraints[i] ??= new ContactVelocityConstraint();
			ContactVelocityConstraint contactVelocityConstraint = _velocityConstraints[i];
			contactVelocityConstraint.friction = contact.m_frictionPrecise;
			contactVelocityConstraint.restitution = contact.m_restitution;
			contactVelocityConstraint.tangentSpeed = contact.m_tangentSpeed;
			contactVelocityConstraint.indexA = body.m_islandIndex;
			contactVelocityConstraint.indexB = body2.m_islandIndex;
			contactVelocityConstraint.invMassA = body.m_invMass;
			contactVelocityConstraint.invMassB = body2.m_invMass;
			contactVelocityConstraint.invIA = body.m_invI;
			contactVelocityConstraint.invIB = body2.m_invI;
			contactVelocityConstraint.contactIndex = i;
			contactVelocityConstraint.pointCount = pointCount;
			contactVelocityConstraint.K = default(Matrix3x2d);
			contactVelocityConstraint.normalMass = default(Matrix3x2d);
			_positionConstraints[i] ??= new ContactPositionConstraint();
			ContactPositionConstraint contactPositionConstraint = _positionConstraints[i];
			contactPositionConstraint.indexA = body.m_islandIndex;
			contactPositionConstraint.indexB = body2.m_islandIndex;
			contactPositionConstraint.invMassA = body.m_invMass;
			contactPositionConstraint.invMassB = body2.m_invMass;
			contactPositionConstraint.localCenterA = body.m_sweep.localCenter;
			contactPositionConstraint.localCenterB = body2.m_sweep.localCenter;
			contactPositionConstraint.invIA = body.m_invI;
			contactPositionConstraint.invIB = body2.m_invI;
			contactPositionConstraint.localNormal = manifold.localNormal;
			contactPositionConstraint.localPoint = manifold.localPoint;
			contactPositionConstraint.pointCount = pointCount;
			contactPositionConstraint.radiusA = radius;
			contactPositionConstraint.radiusB = radius2;
			contactPositionConstraint.type = manifold.type;
			for (int j = 0; j < pointCount; j++)
			{
				ManifoldPoint manifoldPoint = manifold.points[j];
				contactVelocityConstraint.points[j] ??= new VelocityConstraintPoint();
				VelocityConstraintPoint velocityConstraintPoint = contactVelocityConstraint.points[j];
				if (_step.warmStarting)
				{
					velocityConstraintPoint.normalImpulse = _step.dtRatio * manifoldPoint.normalImpulse;
					velocityConstraintPoint.tangentImpulse = _step.dtRatio * manifoldPoint.tangentImpulse;
				}
				else
				{
					velocityConstraintPoint.normalImpulse = 0f;
					velocityConstraintPoint.tangentImpulse = 0f;
				}
				velocityConstraintPoint.rA = Vector2d.Zero;
				velocityConstraintPoint.rB = Vector2d.Zero;
				velocityConstraintPoint.normalMass = 0f;
				velocityConstraintPoint.tangentMass = 0f;
				velocityConstraintPoint.velocityBias = 0f;
				contactPositionConstraint.localPoints[j] = manifoldPoint.localPoint;
			}
		}
	}

	public void InitializeVelocityConstraints()
	{
		for (int i = 0; i < _count; i++)
		{
			ContactVelocityConstraint contactVelocityConstraint = _velocityConstraints[i];
			ContactPositionConstraint obj = _positionConstraints[i];
			double radiusA = obj.radiusA;
			double radiusB = obj.radiusB;
			Manifold manifold = _contacts[contactVelocityConstraint.contactIndex].Manifold;
			int indexA = contactVelocityConstraint.indexA;
			int indexB = contactVelocityConstraint.indexB;
			double invMassA = contactVelocityConstraint.invMassA;
			double invMassB = contactVelocityConstraint.invMassB;
			double invIA = contactVelocityConstraint.invIA;
			double invIB = contactVelocityConstraint.invIB;
			Vector2d localCenterA = obj.localCenterA;
			Vector2d localCenterB = obj.localCenterB;
			Vector2d c = _positions[indexA].c;
			double a = _positions[indexA].a;
			Vector2d v = _velocities[indexA].v;
			double w = _velocities[indexA].w;
			Vector2d c2 = _positions[indexB].c;
			double a2 = _positions[indexB].a;
			Vector2d v2 = _velocities[indexB].v;
			double w2 = _velocities[indexB].w;
			Transform xfA = default(Transform);
			Transform xfB = default(Transform);
			xfA.q = Matrex.CreateRotation(a);
			xfB.q = Matrex.CreateRotation(a2);
			xfA.p = c - Vector2d.Transform(localCenterA, xfA.q);
			xfB.p = c2 - Vector2d.Transform(localCenterB, xfB.q);
			WorldManifold worldManifold = (_worldManifold ??= new WorldManifold());
			worldManifold.Initialize(manifold, xfA, radiusA, xfB, radiusB);
			contactVelocityConstraint.normal = worldManifold.normal;
			int pointCount = contactVelocityConstraint.pointCount;
			for (int j = 0; j < pointCount; j++)
			{
				VelocityConstraintPoint velocityConstraintPoint = contactVelocityConstraint.points[j];
				velocityConstraintPoint.rA = worldManifold.points[j] - c;
				velocityConstraintPoint.rB = worldManifold.points[j] - c2;
				double num = Vectex.Cross(velocityConstraintPoint.rA, contactVelocityConstraint.normal);
				double num2 = Vectex.Cross(velocityConstraintPoint.rB, contactVelocityConstraint.normal);
				double num3 = invMassA + invMassB + invIA * num * num + invIB * num2 * num2;
				velocityConstraintPoint.normalMass = ((num3 > 0f) ? (1f / num3) : 0f);
				Vector2d b = Vectex.Cross(contactVelocityConstraint.normal, 1f);
				double num4 = Vectex.Cross(velocityConstraintPoint.rA, b);
				double num5 = Vectex.Cross(velocityConstraintPoint.rB, b);
				double num6 = invMassA + invMassB + invIA * num4 * num4 + invIB * num5 * num5;
				velocityConstraintPoint.tangentMass = ((num6 > 0f) ? (1f / num6) : 0f);
				velocityConstraintPoint.velocityBias = 0f;
				double num7 = Vector2d.Dot(contactVelocityConstraint.normal, v2 + Vectex.Cross(w2, velocityConstraintPoint.rB) - v - Vectex.Cross(w, velocityConstraintPoint.rA));
				if (num7 < -1f)
				{
					velocityConstraintPoint.velocityBias = (0f - contactVelocityConstraint.restitution) * num7;
				}
			}

			if (contactVelocityConstraint.pointCount == -1)
			{
				VelocityConstraintPoint obj2 = contactVelocityConstraint.points[0];
				VelocityConstraintPoint velocityConstraintPoint2 = contactVelocityConstraint.points[1];
				double num8 = Vectex.Cross(obj2.rA, contactVelocityConstraint.normal);
				double num9 = Vectex.Cross(obj2.rB, contactVelocityConstraint.normal);
				double num10 = Vectex.Cross(velocityConstraintPoint2.rA, contactVelocityConstraint.normal);
				double num11 = Vectex.Cross(velocityConstraintPoint2.rB, contactVelocityConstraint.normal);
				double num12 = invMassA + invMassB + invIA * num8 * num8 + invIB * num9 * num9;
				double num13 = invMassA + invMassB + invIA * num10 * num10 + invIB * num11 * num11;
				double num14 = invMassA + invMassB + invIA * num8 * num10 + invIB * num9 * num11;
				if (num12 * num12 < 1000f * (num12 * num13 - num14 * num14))
				{
					contactVelocityConstraint.K = new Matrix3x2d(num12, num14, num14, num13, 0f, 0f);
					Matrex.Invert(in contactVelocityConstraint.K, out var result);
					contactVelocityConstraint.normalMass = result;
				}
				else
				{
					contactVelocityConstraint.pointCount = 1;
				}
			}
		}
	}

	public void WarmStart()
	{
		for (int i = 0; i < _count; i++)
		{
			ContactVelocityConstraint contactVelocityConstraint = _velocityConstraints[i];
			int indexA = contactVelocityConstraint.indexA;
			int indexB = contactVelocityConstraint.indexB;
			double invMassA = contactVelocityConstraint.invMassA;
			double invIA = contactVelocityConstraint.invIA;
			double invMassB = contactVelocityConstraint.invMassB;
			double invIB = contactVelocityConstraint.invIB;
			int pointCount = contactVelocityConstraint.pointCount;
			Vector2d v = _velocities[indexA].v;
			double num = _velocities[indexA].w;
			Vector2d v2 = _velocities[indexB].v;
			double num2 = _velocities[indexB].w;
			Vector2d normal = contactVelocityConstraint.normal;
			Vector2d vector = Vectex.Cross(normal, 1f);
			for (int j = 0; j < pointCount; j++)
			{
				VelocityConstraintPoint velocityConstraintPoint = contactVelocityConstraint.points[j];
				Vector2d vector2 = velocityConstraintPoint.normalImpulse * normal + velocityConstraintPoint.tangentImpulse * vector;
				num -= invIA * Vectex.Cross(velocityConstraintPoint.rA, vector2);
				v -= invMassA * vector2;
				num2 += invIB * Vectex.Cross(velocityConstraintPoint.rB, vector2);
				v2 += invMassB * vector2;
			}
			_velocities[indexA].v = v;
			_velocities[indexA].w = num;
			_velocities[indexB].v = v2;
			_velocities[indexB].w = num2;
		}
	}

	public void SolveVelocityConstraints()
	{
		for (int i = 0; i < _count; i++)
		{
			ContactVelocityConstraint contactVelocityConstraint = _velocityConstraints[i];
			int indexA = contactVelocityConstraint.indexA;
			int indexB = contactVelocityConstraint.indexB;
			double invMassA = contactVelocityConstraint.invMassA;
			double invIA = contactVelocityConstraint.invIA;
			double invMassB = contactVelocityConstraint.invMassB;
			double invIB = contactVelocityConstraint.invIB;
			int pointCount = contactVelocityConstraint.pointCount;
			Vector2d v = _velocities[indexA].v;
			double num = _velocities[indexA].w;
			Vector2d v2 = _velocities[indexB].v;
			double num2 = _velocities[indexB].w;
			Vector2d normal = contactVelocityConstraint.normal;
			Vector2d vector = Vectex.Cross(normal, 1f);
			double friction = contactVelocityConstraint.friction;
			for (int j = 0; j < pointCount; j++)
			{
				VelocityConstraintPoint velocityConstraintPoint = contactVelocityConstraint.points[j];
				double num3 = Vector2d.Dot(v2 + Vectex.Cross(num2, velocityConstraintPoint.rB) - v - Vectex.Cross(num, velocityConstraintPoint.rA), vector) - contactVelocityConstraint.tangentSpeed;
				double num4 = velocityConstraintPoint.tangentMass * (0f - num3);
				double num5 = friction * velocityConstraintPoint.normalImpulse;
				double num6 = System.Math.Clamp(velocityConstraintPoint.tangentImpulse + num4, 0f - num5, num5);
				num4 = num6 - velocityConstraintPoint.tangentImpulse;
				velocityConstraintPoint.tangentImpulse = num6;
				Vector2d vector2 = num4 * vector;
				v -= invMassA * vector2;
				num -= invIA * Vectex.Cross(velocityConstraintPoint.rA, vector2);
				v2 += invMassB * vector2;
				num2 += invIB * Vectex.Cross(velocityConstraintPoint.rB, vector2);
			}
			for (int k = 0; k < pointCount; k++)
			{
				VelocityConstraintPoint velocityConstraintPoint2 = contactVelocityConstraint.points[k];
				double num7 = Vector2d.Dot(v2 + Vectex.Cross(num2, velocityConstraintPoint2.rB) - v - Vectex.Cross(num, velocityConstraintPoint2.rA), normal);
				double num8 = (0f - velocityConstraintPoint2.normalMass) * (num7 - velocityConstraintPoint2.velocityBias);
				double num9 = System.Math.Max(velocityConstraintPoint2.normalImpulse + num8, 0f);
				num8 = num9 - velocityConstraintPoint2.normalImpulse;
				velocityConstraintPoint2.normalImpulse = num9;
				Vector2d vector3 = num8 * normal;
				v -= invMassA * vector3;
				num -= invIA * Vectex.Cross(velocityConstraintPoint2.rA, vector3);
				v2 += invMassB * vector3;
				num2 += invIB * Vectex.Cross(velocityConstraintPoint2.rB, vector3);
			}
			_velocities[indexA].v = v;
			_velocities[indexA].w = num;
			_velocities[indexB].v = v2;
			_velocities[indexB].w = num2;
		}
	}

	public void StoreImpulses()
	{
		for (int i = 0; i < _count; i++)
		{
			ContactVelocityConstraint contactVelocityConstraint = _velocityConstraints[i];
			Manifold manifold = _contacts[contactVelocityConstraint.contactIndex].Manifold;
			for (int j = 0; j < contactVelocityConstraint.pointCount; j++)
			{
				manifold.points[j].normalImpulse = contactVelocityConstraint.points[j].normalImpulse;
				manifold.points[j].tangentImpulse = contactVelocityConstraint.points[j].tangentImpulse;
			}
		}
	}

	public bool SolvePositionConstraints()
	{
		double num = 0f;
		for (int i = 0; i < _count; i++)
		{
			ContactPositionConstraint contactPositionConstraint = _positionConstraints[i];
			int indexA = contactPositionConstraint.indexA;
			int indexB = contactPositionConstraint.indexB;
			Vector2d localCenterA = contactPositionConstraint.localCenterA;
			double invMassA = contactPositionConstraint.invMassA;
			double invIA = contactPositionConstraint.invIA;
			Vector2d localCenterB = contactPositionConstraint.localCenterB;
			double invMassB = contactPositionConstraint.invMassB;
			double invIB = contactPositionConstraint.invIB;
			int pointCount = contactPositionConstraint.pointCount;
			Vector2d c = _positions[indexA].c;
			double num2 = _positions[indexA].a;
			Vector2d c2 = _positions[indexB].c;
			double num3 = _positions[indexB].a;
			for (int j = 0; j < pointCount; j++)
			{
				Transform xfA = default(Transform);
				Transform xfB = default(Transform);
				xfA.q = Matrex.CreateRotation(num2);
				xfB.q = Matrex.CreateRotation(num3);
				xfA.p = c - Vector2d.Transform(localCenterA, xfA.q);
				xfB.p = c2 - Vector2d.Transform(localCenterB, xfB.q);
				PositionSolverManifold.Solve(contactPositionConstraint, xfA, xfB, j, out var normal, out var point, out var separation);
				Vector2d a = point - c;
				Vector2d a2 = point - c2;
				num = System.Math.Min(num, separation);
				double num4 = System.Math.Clamp(0.2f * (separation + 0.005f), -0.2f, 0f);
				double num5 = Vectex.Cross(a, normal);
				double num6 = Vectex.Cross(a2, normal);
				double num7 = invMassA + invMassB + invIA * num5 * num5 + invIB * num6 * num6;
				Vector2d vector = ((num7 > 0f) ? ((0f - num4) / num7) : 0f) * normal;
				c -= invMassA * vector;
				num2 -= invIA * Vectex.Cross(a, vector);
				c2 += invMassB * vector;
				num3 += invIB * Vectex.Cross(a2, vector);
			}
			_positions[indexA].c = c;
			_positions[indexA].a = num2;
			_positions[indexB].c = c2;
			_positions[indexB].a = num3;
		}
		return num >= -0.015f;
	}

	public bool SolveTOIPositionConstraints(int toiIndexA, int toiIndexB)
	{
		double num = 0f;
		for (int i = 0; i < _count; i++)
		{
			ContactPositionConstraint contactPositionConstraint = _positionConstraints[i];
			int indexA = contactPositionConstraint.indexA;
			int indexB = contactPositionConstraint.indexB;
			Vector2d localCenterA = contactPositionConstraint.localCenterA;
			Vector2d localCenterB = contactPositionConstraint.localCenterB;
			int pointCount = contactPositionConstraint.pointCount;
			double num2 = 0f;
			double num3 = 0f;
			if (indexA == toiIndexA || indexA == toiIndexB)
			{
				num2 = contactPositionConstraint.invMassA;
				num3 = contactPositionConstraint.invIA;
			}
			double num4 = 0f;
			double num5 = 0f;
			if (indexB == toiIndexA || indexB == toiIndexB)
			{
				num4 = contactPositionConstraint.invMassB;
				num5 = contactPositionConstraint.invIB;
			}
			Vector2d c = _positions[indexA].c;
			double num6 = _positions[indexA].a;
			Vector2d c2 = _positions[indexB].c;
			double num7 = _positions[indexB].a;
			for (int j = 0; j < pointCount; j++)
			{
				Transform xfA = default(Transform);
				Transform xfB = default(Transform);
				xfA.q = Matrex.CreateRotation(num6);
				xfB.q = Matrex.CreateRotation(num7);
				xfA.p = c - Vector2d.Transform(localCenterA, xfA.q);
				xfB.p = c2 - Vector2d.Transform(localCenterB, xfB.q);
				PositionSolverManifold.Solve(contactPositionConstraint, xfA, xfB, j, out var normal, out var point, out var separation);
				Vector2d a = point - c;
				Vector2d a2 = point - c2;
				num = System.Math.Min(num, separation);
				double num8 = System.Math.Clamp(0.75f * (separation + 0.005f), -0.2f, 0f);
				double num9 = Vectex.Cross(a, normal);
				double num10 = Vectex.Cross(a2, normal);
				double num11 = num2 + num4 + num3 * num9 * num9 + num5 * num10 * num10;
				Vector2d vector = ((num11 > 0f) ? ((0f - num8) / num11) : 0f) * normal;
				c -= num2 * vector;
				num6 -= num3 * Vectex.Cross(a, vector);
				c2 += num4 * vector;
				num7 += num5 * Vectex.Cross(a2, vector);
			}
			_positions[indexA].c = c;
			_positions[indexA].a = num6;
			_positions[indexB].c = c2;
			_positions[indexB].a = num7;
		}
		return num >= -0.0075f;
	}
}
