using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Pulley;

public class PulleyJoint : Joint
{
	public static readonly double MinPulleyLength = 2f;

	private readonly double m_constant;

	private readonly Vector2d m_localAnchorA;

	private readonly Vector2d m_localAnchorB;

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

	private Vector2d m_uA;

	private Vector2d m_uB;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	public Vector2d GroundAnchorA
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public Vector2d GroundAnchorB
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public double LengthA
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public double LengthB
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public double Ratio
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public PulleyJoint(PulleyJointDef def)
		: base(def)
	{
		GroundAnchorA = def.GroundAnchorA;
		GroundAnchorB = def.GroundAnchorB;
		m_localAnchorA = def.LocalAnchorA;
		m_localAnchorB = def.LocalAnchorB;
		LengthA = def.LengthA;
		LengthB = def.LengthB;
		Ratio = def.Ratio;
		m_constant = def.LengthA + Ratio * def.LengthB;
		m_impulse = 0f;
	}

	public override Vector2d GetReactionForcePrecise(double invDt)
	{
		return invDt * m_impulse * m_uB;
	}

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
		m_uA = c + m_rA - GroundAnchorA;
		m_uB = c2 + m_rB - GroundAnchorB;
		double num3 = m_uA.Length();
		double num4 = m_uB.Length();
		if (num3 > 0.049999997f)
		{
			m_uA *= 1f / num3;
		}
		else
		{
			m_uA = Vector2d.Zero;
		}
		if (num4 > 0.049999997f)
		{
			m_uB *= 1f / num4;
		}
		else
		{
			m_uB = Vector2d.Zero;
		}
		double num5 = Vectex.Cross(m_rA, m_uA);
		double num6 = Vectex.Cross(m_rB, m_uB);
		double num7 = m_invMassA + m_invIA * num5 * num5;
		double num8 = m_invMassB + m_invIB * num6 * num6;
		m_mass = num7 + Ratio * Ratio * num8;
		if (m_mass > 0f)
		{
			m_mass = 1f / m_mass;
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			Vector2d vector = (0f - m_impulse) * m_uA;
			Vector2d vector2 = (0f - Ratio) * m_impulse * m_uB;
			v += m_invMassA * vector;
			num += m_invIA * Vectex.Cross(m_rA, vector);
			v2 += m_invMassB * vector2;
			num2 += m_invIB * Vectex.Cross(m_rB, vector2);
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
		Vector2d value = v + Vectex.Cross(w, m_rA);
		Vector2d value2 = v2 + Vectex.Cross(w2, m_rB);
		double num = 0f - Vector2d.Dot(m_uA, value) - Ratio * Vector2d.Dot(m_uB, value2);
		double num2 = (0f - m_mass) * num;
		m_impulse += num2;
		Vector2d vector = (0f - num2) * m_uA;
		Vector2d vector2 = (0f - Ratio) * num2 * m_uB;
		v += m_invMassA * vector;
		w += m_invIA * Vectex.Cross(m_rA, vector);
		v2 += m_invMassB * vector2;
		w2 += m_invIB * Vectex.Cross(m_rB, vector2);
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
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Vector2d vector3 = c + vector - GroundAnchorA;
		Vector2d vector4 = c2 + vector2 - GroundAnchorB;
		double num = vector3.Length();
		double num2 = vector4.Length();
		if (num > 0.049999997f)
		{
			vector3 *= 1f / num;
		}
		else
		{
			vector3 = Vector2d.Zero;
		}
		if (num2 > 0.049999997f)
		{
			vector4 *= 1f / num2;
		}
		else
		{
			vector4 = Vector2d.Zero;
		}
		double num3 = Vectex.Cross(vector, vector3);
		double num4 = Vectex.Cross(vector2, vector4);
		double num5 = m_invMassA + m_invIA * num3 * num3;
		double num6 = m_invMassB + m_invIB * num4 * num4;
		double num7 = num5 + Ratio * Ratio * num6;
		if (num7 > 0f)
		{
			num7 = 1f / num7;
		}
		double num8 = m_constant - num - Ratio * num2;
		double num9 = System.Math.Abs(num8);
		double num10 = (0f - num7) * num8;
		Vector2d vector5 = (0f - num10) * vector3;
		Vector2d vector6 = (0f - Ratio) * num10 * vector4;
		c += m_invMassA * vector5;
		a += m_invIA * Vectex.Cross(vector, vector5);
		c2 += m_invMassB * vector6;
		a2 += m_invIB * Vectex.Cross(vector2, vector6);
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = a;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = a2;
		return num9 < 0.005f;
	}
}
