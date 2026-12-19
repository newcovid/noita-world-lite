using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Weld;

public class WeldJoint : Joint
{
	private double m_bias;

	private double m_gamma;

	private Vector3d m_impulse;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Vector2d m_localAnchorA;

	private Vector2d m_localAnchorB;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	private Mat33 m_mass;

	private Vector2d m_rA;

	private Vector2d m_rB;

	private double m_referenceAngle;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	public double Stiffness
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set;
	}

	public double Damping
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set;
	}

	public WeldJoint(WeldJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_referenceAngle = def.referenceAngle;
		Stiffness = def.stiffness;
		Damping = def.damping;
	}

	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * new Vector2d(m_impulse.X, m_impulse.Y);
	}

	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return inv_dt * m_impulse.Z;
	}

	public void Initialize(Body bA, Body bB, in Vector2d anchor)
	{
		m_bodyA = bA;
		m_bodyB = bB;
		m_localAnchorA = m_bodyA.GetLocalPointPrecise(in anchor);
		m_localAnchorB = m_bodyB.GetLocalPointPrecise(in anchor);
		m_referenceAngle = m_bodyB.GetAnglePrecise() - m_bodyA.GetAnglePrecise();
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
		Mat33 mat = default(Mat33);
		mat.ex.X = invMassA + invMassB + m_rA.Y * m_rA.Y * invIA + m_rB.Y * m_rB.Y * invIB;
		mat.ey.X = (0f - m_rA.Y) * m_rA.X * invIA - m_rB.Y * m_rB.X * invIB;
		mat.ez.X = (0f - m_rA.Y) * invIA - m_rB.Y * invIB;
		mat.ex.Y = mat.ey.X;
		mat.ey.Y = invMassA + invMassB + m_rA.X * m_rA.X * invIA + m_rB.X * m_rB.X * invIB;
		mat.ez.Y = m_rA.X * invIA + m_rB.X * invIB;
		mat.ex.Z = mat.ez.X;
		mat.ey.Z = mat.ez.Y;
		mat.ez.Z = invIA + invIB;
		if (Stiffness > 0f)
		{
			m_mass = mat.GetInverse22(m_mass);
			double num3 = invIA + invIB;
			double num4 = a2 - a - m_referenceAngle;
			double damping = Damping;
			double stiffness = Stiffness;
			double dt = data.step.dt;
			m_gamma = dt * (damping + dt * stiffness);
			m_gamma = ((m_gamma != 0f) ? (1f / m_gamma) : 0f);
			m_bias = num4 * dt * stiffness * m_gamma;
			num3 += m_gamma;
			m_mass.ez.Z = ((num3 != 0f) ? (1f / num3) : 0f);
		}
		else if (mat.ez.Z == 0f)
		{
			m_mass = mat.GetInverse22(m_mass);
			m_gamma = 0f;
			m_bias = 0f;
		}
		else
		{
			m_mass = mat.GetSymInverse33(m_mass);
			m_gamma = 0f;
			m_bias = 0f;
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			Vector2d vector = new Vector2d(m_impulse.X, m_impulse.Y);
			v -= invMassA * vector;
			num -= invIA * (Vectex.Cross(m_rA, vector) + m_impulse.Z);
			v2 += invMassB * vector;
			num2 += invIB * (Vectex.Cross(m_rB, vector) + m_impulse.Z);
		}
		else
		{
			m_impulse = Vector3d.Zero;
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
		if (Stiffness > 0f)
		{
			double num = w2 - w;
			double num2 = (0f - m_mass.ez.Z) * (num + m_bias + m_gamma * m_impulse.Z);
			m_impulse.Z += num2;
			w -= invIA * num2;
			w2 += invIB * num2;
			Vector2d v3 = v2 + Vectex.Cross(w2, m_rB) - v - Vectex.Cross(w, m_rA);
			Vector2d vector = -Box2D.NetStandard.Common.Math.Mul22(in m_mass, in v3);
			m_impulse.X += vector.X;
			m_impulse.Y += vector.Y;
			Vector2d vector2 = vector;
			v -= invMassA * vector2;
			w -= invIA * Vectex.Cross(m_rA, vector2);
			v2 += invMassB * vector2;
			w2 += invIB * Vectex.Cross(m_rB, vector2);
		}
		else
		{
			Vector2d vector3 = v2 + Vectex.Cross(w2, m_rB) - v - Vectex.Cross(w, m_rA);
			double z = w2 - w;
			Vector3d vector4 = -Box2D.NetStandard.Common.Math.Mul(v: new Vector3d(vector3.X, vector3.Y, z), A: m_mass);
			m_impulse += vector4;
			Vector2d vector5 = new Vector2d(vector4.X, vector4.Y);
			v -= invMassA * vector5;
			w -= invIA * (Vectex.Cross(m_rA, vector5) + vector4.Z);
			v2 += invMassB * vector5;
			w2 += invIB * (Vectex.Cross(m_rB, vector5) + vector4.Z);
		}
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = w;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = w2;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		Vector2d c = data.positions[m_indexA].c;
		double a = data.positions[m_indexA].a;
		Vector2d c2 = data.positions[m_indexB].c;
		double a2 = data.positions[m_indexB].a;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Mat33 mat = default(Mat33);
		mat.ex.X = invMassA + invMassB + vector.Y * vector.Y * invIA + vector2.Y * vector2.Y * invIB;
		mat.ey.X = (0f - vector.Y) * vector.X * invIA - vector2.Y * vector2.X * invIB;
		mat.ez.X = (0f - vector.Y) * invIA - vector2.Y * invIB;
		mat.ex.Y = mat.ey.X;
		mat.ey.Y = invMassA + invMassB + vector.X * vector.X * invIA + vector2.X * vector2.X * invIB;
		mat.ez.Y = vector.X * invIA + vector2.X * invIB;
		mat.ex.Z = mat.ez.X;
		mat.ey.Z = mat.ez.Y;
		mat.ez.Z = invIA + invIB;
		double num;
		double num2;
		if (Stiffness > 0f)
		{
			Vector2d b = c2 + vector2 - c - vector;
			num = b.Length();
			num2 = 0f;
			Vector2d vector3 = -mat.Solve22(b);
			c -= invMassA * vector3;
			a -= invIA * Vectex.Cross(vector, vector3);
			c2 += invMassB * vector3;
			a2 += invIB * Vectex.Cross(vector2, vector3);
		}
		else
		{
			Vector2d b2 = c2 + vector2 - c - vector;
			double num3 = a2 - a - m_referenceAngle;
			num = b2.Length();
			num2 = System.Math.Abs(num3);
			Vector3d b3 = new Vector3d(b2.X, b2.Y, num3);
			Vector3d vector4;
			if (mat.ez.Z > 0f)
			{
				vector4 = -mat.Solve33(b3);
			}
			else
			{
				Vector2d vector5 = -mat.Solve22(b2);
				vector4 = new Vector3d(vector5.X, vector5.Y, 0f);
			}
			Vector2d vector6 = new Vector2d(vector4.X, vector4.Y);
			c -= invMassA * vector6;
			a -= invIA * (Vectex.Cross(vector, vector6) + vector4.Z);
			c2 += invMassB * vector6;
			a2 += invIB * (Vectex.Cross(vector2, vector6) + vector4.Z);
		}
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = a;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = a2;
		if (num <= 0.005f)
		{
			return num2 <= 0.03490659f;
		}
		return false;
	}
}
