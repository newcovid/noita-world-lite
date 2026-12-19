using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Distance;

public class DistanceJoint : Joint
{
	private readonly double m_length;

	private readonly Vector2d m_localAnchorA;

	private readonly Vector2d m_localAnchorB;

	private double m_bias;

	private double m_gamma;

	private double m_impulse;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	private double m_mass;

	private Vector2d m_rA;

	private Vector2d m_rB;

	private Vector2d m_u;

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

	public DistanceJoint(DistanceJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_length = def.length;
		if (def.frequencyHz.HasValue && def.dampingRatio.HasValue)
		{
			Joint.LinearStiffness(out def.stiffness, out def.damping, def.frequencyHz.Value, def.dampingRatio.Value, in def.bodyA, in def.bodyB);
		}
		Stiffness = def.stiffness;
		Damping = def.damping;
		m_impulse = 0f;
		m_gamma = 0f;
		m_bias = 0f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * m_impulse * m_u;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return 0f;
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
		m_rA = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		m_rB = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		m_u = c2 + m_rB - c - m_rA;
		double num3 = m_u.Length();
		if (num3 > 0.005f)
		{
			m_u *= 1f / num3;
		}
		else
		{
			m_u = Vector2d.Zero;
		}
		double num4 = Vectex.Cross(m_rA, m_u);
		double num5 = Vectex.Cross(m_rB, m_u);
		double num6 = m_invMassA + m_invIA * num4 * num4 + m_invMassB + m_invIB * num5 * num5;
		if (Stiffness > 0f)
		{
			double num7 = num3 - m_length;
			double damping = Damping;
			double stiffness = Stiffness;
			double dt = data.step.dt;
			m_gamma = dt * (damping + dt * stiffness);
			m_gamma = ((m_gamma != 0f) ? (1f / m_gamma) : 0f);
			m_bias = num7 * dt * stiffness * m_gamma;
			num6 += m_gamma;
			m_mass = ((num6 != 0f) ? (1f / num6) : 0f);
		}
		else
		{
			m_gamma = 0f;
			m_bias = 0f;
			m_mass = ((num6 != 0f) ? (1f / num6) : 0f);
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			Vector2d vector = m_impulse * m_u;
			v -= m_invMassA * vector;
			num -= m_invIA * Vectex.Cross(m_rA, vector);
			v2 += m_invMassB * vector;
			num2 += m_invIB * Vectex.Cross(m_rB, vector);
		}
		else
		{
			m_impulse = 0f;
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
		Vector2d vector = v + Vectex.Cross(w, m_rA);
		Vector2d vector2 = v2 + Vectex.Cross(w2, m_rB);
		double num = Vector2d.Dot(m_u, vector2 - vector);
		double num2 = (0f - m_mass) * (num + m_bias + m_gamma * m_impulse);
		m_impulse += num2;
		Vector2d vector3 = num2 * m_u;
		v -= m_invMassA * vector3;
		w -= m_invIA * Vectex.Cross(m_rA, vector3);
		v2 += m_invMassB * vector3;
		w2 += m_invIB * Vectex.Cross(m_rB, vector3);
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = w;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = w2;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		if (Stiffness > 0f)
		{
			return true;
		}
		Vector2d c = data.positions[m_indexA].c;
		double a = data.positions[m_indexA].a;
		Vector2d c2 = data.positions[m_indexB].c;
		double a2 = data.positions[m_indexB].a;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Vector2d value = c2 + vector2 - c - vector;
		double num = value.Length();
		value = Vector2d.Normalize(value);
		double value2 = num - m_length;
		value2 = System.Math.Clamp(value2, -0.2f, 0.2f);
		Vector2d vector3 = (0f - m_mass) * value2 * value;
		c -= m_invMassA * vector3;
		a -= m_invIA * Vectex.Cross(vector, vector3);
		c2 += m_invMassB * vector3;
		a2 += m_invIB * Vectex.Cross(vector2, vector3);
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = a;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = a2;
		return System.Math.Abs(value2) < 0.005f;
	}
}
