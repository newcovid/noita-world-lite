using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Friction;

public class FrictionJoint : Joint
{
	private readonly Vector2d m_localAnchorA;

	private readonly Vector2d m_localAnchorB;

	private double m_angularImpulse;

	private double m_angularMass;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Vector2d m_linearImpulse;

	private Matrix3x2d m_linearMass;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	private double m_maxForce;

	private double m_maxTorque;

	private Vector2d m_rA;

	private Vector2d m_rB;

	public Vector2d GetLocalAnchorA
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_localAnchorA;
		}
	}

	public Vector2d GetLocalAnchorB
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_localAnchorB;
		}
	}

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	internal FrictionJoint(in FrictionJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_maxForce = def.maxForce;
		m_maxTorque = def.maxTorque;
	}

	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * m_linearImpulse;
	}

	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return inv_dt * m_angularImpulse;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMaxForce(double force)
	{
		m_maxForce = force;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMaxForce()
	{
		return m_maxForce;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMaxTorque(double torque)
	{
		m_maxTorque = torque;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMaxTorque()
	{
		return m_maxTorque;
	}

	internal override void InitVelocityConstraints(in SolverData data)
	{
		m_indexA = m_bodyA.m_islandIndex;
		m_indexB = m_bodyB.m_islandIndex;
		m_localCenterA = m_bodyA.m_sweep.localCenter;
		m_localCenterB = m_bodyB.m_sweep.localCenter;
		m_invMassA = m_bodyA.m_invMass;
		m_invMassB = m_bodyB.m_invMass;
		m_invIA = m_bodyA.m_invI;
		m_invIB = m_bodyB.m_invI;
		double a = data.positions[m_indexA].a;
		Vector2d v = data.velocities[m_indexA].v;
		double num = data.velocities[m_indexA].w;
		double a2 = data.positions[m_indexB].a;
		Vector2d v2 = data.velocities[m_indexB].v;
		double num2 = data.velocities[m_indexB].w;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		m_rA = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		m_rB = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		Matrix3x2d matrix = default(Matrix3x2d);
		matrix.M11 = invMassA + invMassB + invIA * m_rA.Y * m_rA.Y + invIB * m_rB.Y * m_rB.Y;
		matrix.M21 = (0f - invIA) * m_rA.X * m_rA.Y - invIB * m_rB.X * m_rB.Y;
		matrix.M12 = matrix.M21;
		matrix.M22 = invMassA + invMassB + invIA * m_rA.X * m_rA.X + invIB * m_rB.X * m_rB.X;
		Matrex.Invert(in matrix, out m_linearMass);
		m_angularMass = invIA + invIB;
		if (m_angularMass > 0f)
		{
			m_angularMass = 1f / m_angularMass;
		}
		if (data.step.warmStarting)
		{
			m_linearImpulse *= data.step.dtRatio;
			m_angularImpulse *= data.step.dtRatio;
			Vector2d vector = new Vector2d(m_linearImpulse.X, m_linearImpulse.Y);
			v -= invMassA * vector;
			num -= invIA * (Vectex.Cross(m_rA, vector) + m_angularImpulse);
			v2 += invMassB * vector;
			num2 += invIB * (Vectex.Cross(m_rB, vector) + m_angularImpulse);
		}
		else
		{
			m_linearImpulse = Vector2d.Zero;
			m_angularImpulse = 0f;
		}
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = num;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = num2;
	}

	internal override void SolveVelocityConstraints(in SolverData data)
	{
		Vector2d v = data.velocities[m_indexA].v;
		double w = data.velocities[m_indexA].w;
		Vector2d v2 = data.velocities[m_indexB].v;
		double w2 = data.velocities[m_indexB].w;
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		double dt = data.step.dt;
		double num = w2 - w;
		double num2 = (0f - m_angularMass) * num;
		double angularImpulse = m_angularImpulse;
		double num3 = dt * m_maxTorque;
		m_angularImpulse = System.Math.Clamp(m_angularImpulse + num2, 0f - num3, num3);
		num2 = m_angularImpulse - angularImpulse;
		w -= invIA * num2;
		w2 += invIB * num2;
		Vector2d vector = -Vector2d.Transform(v2 + Vectex.Cross(w2, m_rB) - v - Vectex.Cross(w, m_rA), m_linearMass);
		Vector2d linearImpulse = m_linearImpulse;
		m_linearImpulse += vector;
		double num4 = dt * m_maxForce;
		if (m_linearImpulse.LengthSquared() > num4 * num4)
		{
			m_linearImpulse = Vector2d.Normalize(m_linearImpulse);
			m_linearImpulse *= num4;
		}
		vector = m_linearImpulse - linearImpulse;
		v -= invMassA * vector;
		w -= invIA * Vectex.Cross(m_rA, vector);
		v2 += invMassB * vector;
		w2 += invIB * Vectex.Cross(m_rB, vector);
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = w;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = w2;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		return true;
	}
}
