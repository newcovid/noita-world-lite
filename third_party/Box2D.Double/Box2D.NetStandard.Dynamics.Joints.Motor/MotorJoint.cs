using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Motor;

internal class MotorJoint : Joint
{
	private double m_angularError;

	private double m_angularImpulse;

	private double m_angularMass;

	private double m_angularOffset;

	private double m_correctionFactor;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Vector2d m_linearError;

	private Vector2d m_linearImpulse;

	private Matrix3x2d m_linearMass;

	private Vector2d m_linearOffset;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	private double m_maxForce;

	private double m_maxTorque;

	private Vector2d m_rA;

	private Vector2d m_rB;

	public override Vector2d GetAnchorA => m_bodyA.GetPositionPrecise();

	public override Vector2d GetAnchorB => m_bodyB.GetPositionPrecise();

	internal MotorJoint(in MotorJointDef def)
		: base(def)
	{
		m_linearOffset = def.linearOffset;
		m_angularOffset = def.angularOffset;
		m_maxForce = def.maxForce;
		m_maxTorque = def.maxTorque;
		m_correctionFactor = def.correctionFactor;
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
	public void SetLinearOffset(in Vector2d linearOffset)
	{
		if (linearOffset.X != m_linearOffset.X || linearOffset.Y != m_linearOffset.Y)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_linearOffset = linearOffset;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLinearOffset()
	{
		return m_linearOffset;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetAngularOffset(double angularOffset)
	{
		if (angularOffset != m_angularOffset)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_angularOffset = angularOffset;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetAngularOffset()
	{
		return m_angularOffset;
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

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetCorrectionFactor(double factor)
	{
		m_correctionFactor = factor;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetCorrectionFactor()
	{
		return m_correctionFactor;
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
		Vector2d c = data.positions[m_indexA].c;
		double a = data.positions[m_indexA].a;
		Vector2d v = data.velocities[m_indexA].v;
		double num = data.velocities[m_indexA].w;
		Vector2d c2 = data.positions[m_indexB].c;
		double a2 = data.positions[m_indexB].a;
		Vector2d v2 = data.velocities[m_indexB].v;
		double num2 = data.velocities[m_indexB].w;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		m_rA = Box2D.NetStandard.Common.Math.Mul(q, m_linearOffset - m_localCenterA);
		m_rB = Box2D.NetStandard.Common.Math.Mul(q2, -m_localCenterB);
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
		m_linearError = c2 + m_rB - c - m_rA;
		m_angularError = a2 - a - m_angularOffset;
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
		double inv_dt = data.step.inv_dt;
		double num = w2 - w + inv_dt * m_correctionFactor * m_angularError;
		double num2 = (0f - m_angularMass) * num;
		double angularImpulse = m_angularImpulse;
		double num3 = dt * m_maxTorque;
		m_angularImpulse = System.Math.Clamp(m_angularImpulse + num2, 0f - num3, num3);
		num2 = m_angularImpulse - angularImpulse;
		w -= invIA * num2;
		w2 += invIB * num2;
		Vector2d vector = -Vector2d.Transform(v2 + Vectex.Cross(w2, m_rB) - v - Vectex.Cross(w, m_rA) + inv_dt * m_correctionFactor * m_linearError, m_linearMass);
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
