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
	private struct ToiSingleConstraint
	{
		internal Vector2d v0;
		internal Vector2d v1;
		internal Vector2d p0;
		internal Vector2d p1;
		internal double rA;
		internal double rB;
		internal int pointCount;
		internal byte mode;
	}

	private Transform[] _bodyTransforms;
	private int[] _bodyTransformStamps;
	private int _bodyTransformStamp;
	private double[] _rotAngles;
	private Matrix3x2d[] _rotMats;
	private int[] _rotStamps;
	private int _rotStamp;
	private ToiSingleConstraint[] _toiSingleCache;
	private int _bodyCount;

	internal static class PositionSolverManifold
	{
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
		internal static void Solve(in ContactPositionConstraint pc, in Transform xfA, in Transform xfB, int index, out Vector2d normal, out Vector2d point, out double separation)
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
		_bodyCount = def.bodyCount;
		if (_positionConstraints == null || _positionConstraints.Length < _count) {
			int cap = _positionConstraints == null ? System.Math.Max(_count, 16) : System.Math.Max(_count, _positionConstraints.Length * 2);
			Array.Resize(ref _positionConstraints, cap);
			Array.Resize(ref _velocityConstraints, cap);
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
			ref ContactVelocityConstraint contactVelocityConstraint = ref _velocityConstraints[i];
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
			ref ContactPositionConstraint contactPositionConstraint = ref _positionConstraints[i];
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
				ref VelocityConstraintPoint velocityConstraintPoint = ref contactVelocityConstraint.points[j];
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
		int bodyCap = _bodyCount > 0 ? _bodyCount : _positions.Length;
		if (_bodyTransforms == null || _bodyTransforms.Length < bodyCap)
		{
			int cap = _bodyTransforms == null ? System.Math.Max(bodyCap, 64) : System.Math.Max(bodyCap, _bodyTransforms.Length * 2);
			_bodyTransforms = new Transform[cap];
			_bodyTransformStamps = new int[cap];
		}
		int xfStamp = ++_bodyTransformStamp;
		if (xfStamp == 0)
		{
			Array.Clear(_bodyTransformStamps, 0, _bodyTransformStamps.Length);
			xfStamp = (_bodyTransformStamp = 1);
		}
		for (int i = 0; i < _count; i++)
		{
			ref ContactVelocityConstraint contactVelocityConstraint = ref _velocityConstraints[i];
			ref ContactPositionConstraint obj = ref _positionConstraints[i];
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
			Transform xfA;
			if (_bodyTransformStamps[indexA] == xfStamp)
			{
				xfA = _bodyTransforms[indexA];
			}
			else
			{
				xfA.q = Matrex.CreateRotation(a);
				xfA.p = c - Vector2d.Transform(localCenterA, xfA.q);
				_bodyTransforms[indexA] = xfA;
				_bodyTransformStamps[indexA] = xfStamp;
			}
			Transform xfB;
			if (_bodyTransformStamps[indexB] == xfStamp)
			{
				xfB = _bodyTransforms[indexB];
			}
			else
			{
				xfB.q = Matrex.CreateRotation(a2);
				xfB.p = c2 - Vector2d.Transform(localCenterB, xfB.q);
				_bodyTransforms[indexB] = xfB;
				_bodyTransformStamps[indexB] = xfStamp;
			}
			WorldManifold worldManifold = default;
			worldManifold.Initialize(manifold, xfA, radiusA, xfB, radiusB);
			contactVelocityConstraint.normal = worldManifold.normal;
			int pointCount = contactVelocityConstraint.pointCount;
			for (int j = 0; j < pointCount; j++)
			{
				ref VelocityConstraintPoint velocityConstraintPoint = ref contactVelocityConstraint.points[j];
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
				ref VelocityConstraintPoint obj2 = ref contactVelocityConstraint.points[0];
				ref VelocityConstraintPoint velocityConstraintPoint2 = ref contactVelocityConstraint.points[1];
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
			ref ContactVelocityConstraint contactVelocityConstraint = ref _velocityConstraints[i];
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
				ref VelocityConstraintPoint velocityConstraintPoint = ref contactVelocityConstraint.points[j];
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
			ref ContactVelocityConstraint contactVelocityConstraint = ref _velocityConstraints[i];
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
				ref VelocityConstraintPoint velocityConstraintPoint = ref contactVelocityConstraint.points[j];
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
				ref VelocityConstraintPoint velocityConstraintPoint2 = ref contactVelocityConstraint.points[k];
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
			ref ContactVelocityConstraint contactVelocityConstraint = ref _velocityConstraints[i];
			Manifold manifold = _contacts[contactVelocityConstraint.contactIndex].Manifold;
			for (int j = 0; j < contactVelocityConstraint.pointCount; j++)
			{
				manifold.points[j].normalImpulse = contactVelocityConstraint.points[j].normalImpulse;
				manifold.points[j].tangentImpulse = contactVelocityConstraint.points[j].tangentImpulse;
			}
		}
	}

	private void BeginRotationCache(out int stamp)
	{
		int bodyCap = _bodyCount > 0 ? _bodyCount : _positions.Length;
		if (_rotMats == null || _rotMats.Length < bodyCap)
		{
			int cap = _rotMats == null ? System.Math.Max(bodyCap, 64) : System.Math.Max(bodyCap, _rotMats.Length * 2);
			_rotAngles = new double[cap];
			_rotMats = new Matrix3x2d[cap];
			_rotStamps = new int[cap];
		}
		stamp = ++_rotStamp;
		if (stamp == 0)
		{
			Array.Clear(_rotStamps, 0, _rotStamps.Length);
			stamp = (_rotStamp = 1);
		}
	}

	public bool SolvePositionConstraints()
	{
		BeginRotationCache(out int rotStamp);
		double num = 0f;
		for (int i = 0; i < _count; i++)
		{
			ref ContactPositionConstraint contactPositionConstraint = ref _positionConstraints[i];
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
			Matrix3x2d qA;
			if (_rotStamps[indexA] == rotStamp && BitConverter.DoubleToInt64Bits(_rotAngles[indexA]) == BitConverter.DoubleToInt64Bits(num2))
			{
				qA = _rotMats[indexA];
			}
			else
			{
				qA = Matrex.CreateRotation(num2);
				_rotAngles[indexA] = num2;
				_rotMats[indexA] = qA;
				_rotStamps[indexA] = rotStamp;
			}
			Matrix3x2d qB;
			if (_rotStamps[indexB] == rotStamp && BitConverter.DoubleToInt64Bits(_rotAngles[indexB]) == BitConverter.DoubleToInt64Bits(num3))
			{
				qB = _rotMats[indexB];
			}
			else
			{
				qB = Matrex.CreateRotation(num3);
				_rotAngles[indexB] = num3;
				_rotMats[indexB] = qB;
				_rotStamps[indexB] = rotStamp;
			}
			Transform xfA;
			xfA.q = qA;
			xfA.p = c - Vector2d.Transform(localCenterA, qA);
			Transform xfB;
			xfB.q = qB;
			xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
			for (int j = 0; j < pointCount; j++)
			{
				PositionSolverManifold.Solve(in contactPositionConstraint, in xfA, in xfB, j, out var normal, out var point, out var separation);
				num = System.Math.Min(num, separation);
				double num4 = System.Math.Clamp(0.2f * (separation + 0.005f), -0.2f, 0f);
				if (num4 == 0.0)
				{
					continue;
				}
				Vector2d a = point - c;
				Vector2d a2 = point - c2;
				double num5 = Vectex.Cross(a, normal);
				double num6 = Vectex.Cross(a2, normal);
				double num7 = invMassA + invMassB + invIA * num5 * num5 + invIB * num6 * num6;
				Vector2d vector = ((num7 > 0f) ? ((0f - num4) / num7) : 0f) * normal;
				c -= invMassA * vector;
				num2 -= invIA * Vectex.Cross(a, vector);
				c2 += invMassB * vector;
				num3 += invIB * Vectex.Cross(a2, vector);
				if (j + 1 < pointCount)
				{
					if (invIA != 0.0)
					{
						qA = Matrex.CreateRotation(num2);
						_rotAngles[indexA] = num2;
						_rotMats[indexA] = qA;
						_rotStamps[indexA] = rotStamp;
						xfA.q = qA;
						xfA.p = c - Vector2d.Transform(localCenterA, qA);
					}
					else if (invMassA != 0.0)
					{
						xfA.p = c - Vector2d.Transform(localCenterA, qA);
					}
					if (invIB != 0.0)
					{
						qB = Matrex.CreateRotation(num3);
						_rotAngles[indexB] = num3;
						_rotMats[indexB] = qB;
						_rotStamps[indexB] = rotStamp;
						xfB.q = qB;
						xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
					}
					else if (invMassB != 0.0)
					{
						xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
					}
				}
			}
			_positions[indexA].c = c;
			_positions[indexA].a = num2;
			_positions[indexB].c = c2;
			_positions[indexB].a = num3;
		}
		return num >= -0.015f;
	}

	public void SolveTOIPositionLoop(int toiIndexA, int toiIndexB, bool canMoveA, bool canMoveB, double invMassA, double invIA, in Vector2d localCenterA, double invMassB, double invIB, in Vector2d localCenterB, int maxIterations)
	{
		if (canMoveA != canMoveB)
		{
			int moverIndex = canMoveA ? toiIndexA : toiIndexB;
			double moverInvMass = canMoveA ? invMassA : invMassB;
			double moverInvI = canMoveA ? invIA : invIB;
			Vector2d moverLocalCenter = canMoveA ? localCenterA : localCenterB;
			if (TrySolveTOIPositionLoopSingle(moverIndex, moverInvMass, moverInvI, in moverLocalCenter, maxIterations))
			{
				return;
			}
		}
		for (int iter = 0; iter < maxIterations; iter++)
		{
			if (SolveTOIPositionConstraints(toiIndexA, toiIndexB))
			{
				break;
			}
		}
	}

	private bool TrySolveTOIPositionLoopSingle(int moverIndex, double invMass, double invI, in Vector2d localCenter, int maxIterations)
	{
		if (!BuildToiSingleCache(moverIndex, out double fixedOnlyMinSep))
		{
			return false;
		}
		RunToiSingleIterations(moverIndex, invMass, invI, localCenter.X, localCenter.Y, fixedOnlyMinSep, maxIterations);
		return true;
	}

	private bool BuildToiSingleCache(int moverIndex, out double fixedOnlyMinSep)
	{
		fixedOnlyMinSep = 0.0;
		if (_toiSingleCache == null || _toiSingleCache.Length < _count)
		{
			int cap = _toiSingleCache == null ? System.Math.Max(_count, 32) : System.Math.Max(_count, _toiSingleCache.Length * 2);
			_toiSingleCache = new ToiSingleConstraint[cap];
		}
		int bodyCap = _bodyCount > 0 ? _bodyCount : _positions.Length;
		if (_bodyTransforms == null || _bodyTransforms.Length < bodyCap)
		{
			int cap = _bodyTransforms == null ? System.Math.Max(bodyCap, 64) : System.Math.Max(bodyCap, _bodyTransforms.Length * 2);
			_bodyTransforms = new Transform[cap];
			_bodyTransformStamps = new int[cap];
		}
		int xfStamp = ++_bodyTransformStamp;
		if (xfStamp == 0)
		{
			Array.Clear(_bodyTransformStamps, 0, _bodyTransformStamps.Length);
			xfStamp = (_bodyTransformStamp = 1);
		}
		for (int i = 0; i < _count; i++)
		{
			ref ContactPositionConstraint pc = ref _positionConstraints[i];
			bool moverIsA = pc.indexA == moverIndex;
			bool moverIsB = pc.indexB == moverIndex;
			if (moverIsA && moverIsB)
			{
				return false;
			}
			ref ToiSingleConstraint tc = ref _toiSingleCache[i];
			if (!moverIsA && !moverIsB)
			{
				tc.mode = 255;
				Transform xfA = GetOrComputeFixedTransform(pc.indexA, in pc.localCenterA, xfStamp);
				Transform xfB = GetOrComputeFixedTransform(pc.indexB, in pc.localCenterB, xfStamp);
				for (int j = 0; j < pc.pointCount; j++)
				{
					PositionSolverManifold.Solve(in pc, in xfA, in xfB, j, out _, out _, out double sep);
					fixedOnlyMinSep = System.Math.Min(fixedOnlyMinSep, sep);
				}
				continue;
			}
			int fixedIdx = moverIsA ? pc.indexB : pc.indexA;
			Transform xfFixed = moverIsA
				? GetOrComputeFixedTransform(fixedIdx, in pc.localCenterB, xfStamp)
				: GetOrComputeFixedTransform(fixedIdx, in pc.localCenterA, xfStamp);
			tc.pointCount = pc.pointCount;
			tc.rA = pc.radiusA;
			tc.rB = pc.radiusB;
			if (pc.type == ManifoldType.FaceA)
			{
				if (!moverIsA)
				{
					tc.mode = 0;
					tc.v0 = Vector2d.Transform(pc.localNormal, xfFixed.q);
					tc.v1 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoint);
					tc.p0 = pc.localPoints[0];
					if (pc.pointCount > 1) tc.p1 = pc.localPoints[1];
				}
				else
				{
					tc.mode = 1;
					tc.v0 = pc.localNormal;
					tc.v1 = pc.localPoint;
					tc.p0 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoints[0]);
					if (pc.pointCount > 1) tc.p1 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoints[1]);
				}
			}
			else if (pc.type == ManifoldType.FaceB)
			{
				if (moverIsA)
				{
					tc.mode = 0;
					tc.v0 = Vector2d.Transform(pc.localNormal, xfFixed.q);
					tc.v1 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoint);
					tc.p0 = pc.localPoints[0];
					if (pc.pointCount > 1) tc.p1 = pc.localPoints[1];
				}
				else
				{
					tc.mode = 1;
					tc.v0 = pc.localNormal;
					tc.v1 = pc.localPoint;
					tc.p0 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoints[0]);
					if (pc.pointCount > 1) tc.p1 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoints[1]);
				}
			}
			else if (pc.type == ManifoldType.Circles)
			{
				if (!moverIsA)
				{
					tc.mode = 2;
					tc.v1 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoint);
					tc.p0 = pc.localPoints[0];
				}
				else
				{
					tc.mode = 3;
					tc.v1 = pc.localPoint;
					tc.p0 = Box2D.NetStandard.Common.Math.Mul(xfFixed, pc.localPoints[0]);
				}
			}
			else
			{
				tc.mode = 255;
			}
		}
		return true;
	}

	private void RunToiSingleIterations(int moverIndex, double invMass, double invI, double lcx, double lcy, double fixedOnlyMinSep, int maxIterations)
	{
		double cx = _positions[moverIndex].c.X;
		double cy = _positions[moverIndex].c.Y;
		double a = _positions[moverIndex].a;
		double qc, qs;
		if (BitConverter.DoubleToInt64Bits(a) == 0)
		{
			qc = 1.0;
			qs = 0.0;
		}
		else
		{
			qc = System.Math.Cos(a);
			qs = System.Math.Sin(a);
		}
		double m21 = 0f - qs;
		double rcx = lcx * qc + lcy * m21;
		double rcy = lcx * qs + lcy * qc;
		double px = cx - rcx;
		double py = cy - rcy;
		bool dirtyRot = false;
		bool dirtyPos = false;
		int count = _count;
		ToiSingleConstraint[] cache = _toiSingleCache;

		for (int iter = 0; iter < maxIterations; iter++)
		{
			double minSep = fixedOnlyMinSep;
			for (int i = 0; i < count; i++)
			{
				ref ToiSingleConstraint tc = ref cache[i];
				byte mode = tc.mode;
				int pointCount = tc.pointCount;
				if (mode == 0)
				{
					double nx = tc.v0.X;
					double ny = tc.v0.Y;
					double fx = tc.v1.X;
					double fy = tc.v1.Y;
					for (int j = 0; j < pointCount; j++)
					{
						if (dirtyRot)
						{
							if (BitConverter.DoubleToInt64Bits(a) == 0) { qc = 1.0; qs = 0.0; }
							else { qc = System.Math.Cos(a); qs = System.Math.Sin(a); }
							m21 = 0f - qs;
							rcx = lcx * qc + lcy * m21;
							rcy = lcx * qs + lcy * qc;
							px = cx - rcx;
							py = cy - rcy;
							dirtyRot = false;
							dirtyPos = false;
						}
						else if (dirtyPos)
						{
							px = cx - rcx;
							py = cy - rcy;
							dirtyPos = false;
						}
						Vector2d lp = j == 0 ? tc.p0 : tc.p1;
						double ptX = px + (lp.X * qc + lp.Y * m21);
						double ptY = py + (lp.X * qs + lp.Y * qc);
						double sep = (ptX - fx) * nx + (ptY - fy) * ny - tc.rA - tc.rB;
						minSep = System.Math.Min(minSep, sep);
						double C = System.Math.Clamp(0.75f * (sep + 0.005f), -0.2f, 0f);
						if (C == 0.0) continue;
						double rx = ptX - cx;
						double ry = ptY - cy;
						double rn = rx * ny - ry * nx;
						double K = invMass + invI * rn * rn;
						double imp = (K > 0f) ? ((0f - C) / K) : 0f;
						double pX = imp * nx;
						double pY = imp * ny;
						cx += invMass * pX;
						cy += invMass * pY;
						a += invI * (rx * pY - ry * pX);
						if (invI != 0.0) dirtyRot = true;
						else if (invMass != 0.0) dirtyPos = true;
					}
				}
				else if (mode == 1)
				{
					if (dirtyRot)
					{
						if (BitConverter.DoubleToInt64Bits(a) == 0) { qc = 1.0; qs = 0.0; }
						else { qc = System.Math.Cos(a); qs = System.Math.Sin(a); }
						m21 = 0f - qs;
						rcx = lcx * qc + lcy * m21;
						rcy = lcx * qs + lcy * qc;
						px = cx - rcx;
						py = cy - rcy;
						dirtyRot = false;
						dirtyPos = false;
					}
					else if (dirtyPos)
					{
						px = cx - rcx;
						py = cy - rcy;
						dirtyPos = false;
					}
					double nx = tc.v0.X * qc + tc.v0.Y * m21;
					double ny = tc.v0.X * qs + tc.v0.Y * qc;
					double fx = px + (tc.v1.X * qc + tc.v1.Y * m21);
					double fy = py + (tc.v1.X * qs + tc.v1.Y * qc);
					for (int j = 0; j < pointCount; j++)
					{
						if (j > 0 && (dirtyRot || dirtyPos))
						{
							if (dirtyRot)
							{
								if (BitConverter.DoubleToInt64Bits(a) == 0) { qc = 1.0; qs = 0.0; }
								else { qc = System.Math.Cos(a); qs = System.Math.Sin(a); }
								m21 = 0f - qs;
								rcx = lcx * qc + lcy * m21;
								rcy = lcx * qs + lcy * qc;
								px = cx - rcx;
								py = cy - rcy;
								dirtyRot = false;
								dirtyPos = false;
								nx = tc.v0.X * qc + tc.v0.Y * m21;
								ny = tc.v0.X * qs + tc.v0.Y * qc;
							}
							else
							{
								px = cx - rcx;
								py = cy - rcy;
								dirtyPos = false;
							}
							fx = px + (tc.v1.X * qc + tc.v1.Y * m21);
							fy = py + (tc.v1.X * qs + tc.v1.Y * qc);
						}
						Vector2d pt = j == 0 ? tc.p0 : tc.p1;
						double sep = (pt.X - fx) * nx + (pt.Y - fy) * ny - tc.rA - tc.rB;
						minSep = System.Math.Min(minSep, sep);
						double C = System.Math.Clamp(0.75f * (sep + 0.005f), -0.2f, 0f);
						if (C == 0.0) continue;
						double rx = pt.X - cx;
						double ry = pt.Y - cy;
						double rn = rx * ny - ry * nx;
						double K = invMass + invI * rn * rn;
						double imp = (K > 0f) ? ((0f - C) / K) : 0f;
						double pX = imp * nx;
						double pY = imp * ny;
						cx -= invMass * pX;
						cy -= invMass * pY;
						a -= invI * (rx * pY - ry * pX);
						if (invI != 0.0) dirtyRot = true;
						else if (invMass != 0.0) dirtyPos = true;
					}
				}
				else if (mode <= 3)
				{
					SolveToiSingleCircle(in tc, mode == 2, invMass, invI, lcx, lcy, ref cx, ref cy, ref a, ref qc, ref qs, ref m21, ref rcx, ref rcy, ref px, ref py, ref dirtyRot, ref dirtyPos, ref minSep);
				}
			}
			if (minSep >= -0.0075f)
			{
				break;
			}
		}
		_positions[moverIndex].c = new Vector2d(cx, cy);
		_positions[moverIndex].a = a;
	}

	private static void SolveToiSingleCircle(
		in ToiSingleConstraint tc, bool moveB, double invMass, double invI, double lcx, double lcy,
		ref double cx, ref double cy, ref double a, ref double qc, ref double qs, ref double m21,
		ref double rcx, ref double rcy, ref double px, ref double py, ref bool dirtyRot, ref bool dirtyPos, ref double minSep)
	{
		int pointCount = tc.pointCount;
		for (int j = 0; j < pointCount; j++)
		{
			if (dirtyRot)
			{
				if (BitConverter.DoubleToInt64Bits(a) == 0) { qc = 1.0; qs = 0.0; }
				else { qc = System.Math.Cos(a); qs = System.Math.Sin(a); }
				m21 = 0f - qs;
				rcx = lcx * qc + lcy * m21;
				rcy = lcx * qs + lcy * qc;
				px = cx - rcx;
				py = cy - rcy;
				dirtyRot = false;
				dirtyPos = false;
			}
			else if (dirtyPos)
			{
				px = cx - rcx;
				py = cy - rcy;
				dirtyPos = false;
			}
			Vector2d v5, v6;
			if (moveB)
			{
				v5 = tc.v1;
				v6 = new Vector2d(px + (tc.p0.X * qc + tc.p0.Y * m21), py + (tc.p0.X * qs + tc.p0.Y * qc));
			}
			else
			{
				v5 = new Vector2d(px + (tc.v1.X * qc + tc.v1.Y * m21), py + (tc.v1.X * qs + tc.v1.Y * qc));
				v6 = tc.p0;
			}
			Vector2d diff = v6 - v5;
			Vector2d normal = Vector2d.Normalize(diff);
			Vector2d pt = 0.5f * (v5 + v6);
			double sep = Vector2d.Dot(diff, normal) - tc.rA - tc.rB;
			minSep = System.Math.Min(minSep, sep);
			double C = System.Math.Clamp(0.75f * (sep + 0.005f), -0.2f, 0f);
			if (C == 0.0) continue;
			double rx = pt.X - cx;
			double ry = pt.Y - cy;
			double rn = rx * normal.Y - ry * normal.X;
			double K = invMass + invI * rn * rn;
			double imp = (K > 0f) ? ((0f - C) / K) : 0f;
			double pX = imp * normal.X;
			double pY = imp * normal.Y;
			if (moveB)
			{
				cx += invMass * pX;
				cy += invMass * pY;
				a += invI * (rx * pY - ry * pX);
			}
			else
			{
				cx -= invMass * pX;
				cy -= invMass * pY;
				a -= invI * (rx * pY - ry * pX);
			}
			if (invI != 0.0) dirtyRot = true;
			else if (invMass != 0.0) dirtyPos = true;
		}
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private Transform GetOrComputeFixedTransform(int index, in Vector2d localCenter, int stamp)
	{
		if (_bodyTransformStamps[index] == stamp)
		{
			return _bodyTransforms[index];
		}
		Transform xf;
		xf.q = Matrex.CreateRotation(_positions[index].a);
		xf.p = _positions[index].c - Vector2d.Transform(localCenter, xf.q);
		_bodyTransforms[index] = xf;
		_bodyTransformStamps[index] = stamp;
		return xf;
	}

	public bool SolveTOIPositionConstraints(int toiIndexA, int toiIndexB)
	{
		BeginRotationCache(out int rotStamp);
		double num = 0f;
		for (int i = 0; i < _count; i++)
		{
			ref ContactPositionConstraint contactPositionConstraint = ref _positionConstraints[i];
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
			Matrix3x2d qA;
			if (_rotStamps[indexA] == rotStamp && BitConverter.DoubleToInt64Bits(_rotAngles[indexA]) == BitConverter.DoubleToInt64Bits(num6))
			{
				qA = _rotMats[indexA];
			}
			else
			{
				qA = Matrex.CreateRotation(num6);
				_rotAngles[indexA] = num6;
				_rotMats[indexA] = qA;
				_rotStamps[indexA] = rotStamp;
			}
			Matrix3x2d qB;
			if (_rotStamps[indexB] == rotStamp && BitConverter.DoubleToInt64Bits(_rotAngles[indexB]) == BitConverter.DoubleToInt64Bits(num7))
			{
				qB = _rotMats[indexB];
			}
			else
			{
				qB = Matrex.CreateRotation(num7);
				_rotAngles[indexB] = num7;
				_rotMats[indexB] = qB;
				_rotStamps[indexB] = rotStamp;
			}
			Transform xfA;
			xfA.q = qA;
			xfA.p = c - Vector2d.Transform(localCenterA, qA);
			Transform xfB;
			xfB.q = qB;
			xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
			for (int j = 0; j < pointCount; j++)
			{
				PositionSolverManifold.Solve(in contactPositionConstraint, in xfA, in xfB, j, out var normal, out var point, out var separation);
				num = System.Math.Min(num, separation);
				double num8 = System.Math.Clamp(0.75f * (separation + 0.005f), -0.2f, 0f);
				if (num8 == 0.0)
				{
					continue;
				}
				Vector2d a = point - c;
				Vector2d a2 = point - c2;
				double num9 = Vectex.Cross(a, normal);
				double num10 = Vectex.Cross(a2, normal);
				double num11 = num2 + num4 + num3 * num9 * num9 + num5 * num10 * num10;
				Vector2d vector = ((num11 > 0f) ? ((0f - num8) / num11) : 0f) * normal;
				c -= num2 * vector;
				num6 -= num3 * Vectex.Cross(a, vector);
				c2 += num4 * vector;
				num7 += num5 * Vectex.Cross(a2, vector);
				if (j + 1 < pointCount)
				{
					if (num3 != 0.0)
					{
						qA = Matrex.CreateRotation(num6);
						_rotAngles[indexA] = num6;
						_rotMats[indexA] = qA;
						_rotStamps[indexA] = rotStamp;
						xfA.q = qA;
						xfA.p = c - Vector2d.Transform(localCenterA, qA);
					}
					else if (num2 != 0.0)
					{
						xfA.p = c - Vector2d.Transform(localCenterA, qA);
					}
					if (num5 != 0.0)
					{
						qB = Matrex.CreateRotation(num7);
						_rotAngles[indexB] = num7;
						_rotMats[indexB] = qB;
						_rotStamps[indexB] = rotStamp;
						xfB.q = qB;
						xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
					}
					else if (num4 != 0.0)
					{
						xfB.p = c2 - Vector2d.Transform(localCenterB, qB);
					}
				}
			}
			_positions[indexA].c = c;
			_positions[indexA].a = num6;
			_positions[indexB].c = c2;
			_positions[indexB].a = num7;
		}
		return num >= -0.0075f;
	}
}
