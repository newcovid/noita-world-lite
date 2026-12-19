using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Joints.Prismatic;
using Box2D.NetStandard.Dynamics.Joints.Revolute;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Gear;

public class GearJoint : Joint
{
	private readonly Body m_bodyC;

	private readonly Body m_bodyD;

	private readonly double m_constant;

	private readonly Joint m_joint1;

	private readonly Joint m_joint2;

	private readonly Vector2d m_localAnchorA;

	private readonly Vector2d m_localAnchorB;

	private readonly Vector2d m_localAnchorC;

	private readonly Vector2d m_localAnchorD;

	private readonly Vector2d m_localAxisC;

	private readonly Vector2d m_localAxisD;

	private readonly double m_referenceAngleA;

	private readonly double m_referenceAngleB;

	private double m_iA;

	private double m_iB;

	private double m_iC;

	private double m_iD;

	private double m_impulse;

	private int m_indexA;

	private int m_indexB;

	private int m_indexC;

	private int m_indexD;

	private Vector2d m_jvAc;

	private Vector2d m_jvBd;

	private double m_jwA;

	private double m_jwB;

	private double m_jwC;

	private double m_jwD;

	private Vector2d m_lcA;

	private Vector2d m_lcB;

	private Vector2d m_lcC;

	private Vector2d m_lcD;

	private double m_mA;

	private double m_mass;

	private double m_mB;

	private double m_mC;

	private double m_mD;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	public double Ratio
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
	}

	public GearJoint(GearJointDef def)
		: base(def)
	{
		m_joint1 = def.Joint1;
		m_joint2 = def.Joint2;
		m_bodyC = m_joint1.GetBodyA();
		m_bodyA = m_joint1.GetBodyB();
		Transform xf = m_bodyA.m_xf;
		double a = m_bodyA.m_sweep.a;
		Transform xf2 = m_bodyC.m_xf;
		double a2 = m_bodyC.m_sweep.a;
		double num;
		if (m_joint1 is RevoluteJoint revoluteJoint)
		{
			m_localAnchorC = revoluteJoint.m_localAnchorA;
			m_localAnchorA = revoluteJoint.m_localAnchorB;
			m_referenceAngleA = revoluteJoint.m_referenceAngle;
			m_localAxisC = Vector2d.Zero;
			num = a - a2 - m_referenceAngleA;
		}
		else
		{
			PrismaticJoint prismaticJoint = (PrismaticJoint)def.Joint1;
			m_localAnchorC = prismaticJoint.m_localAnchorA;
			m_localAnchorA = prismaticJoint.m_localAnchorB;
			m_referenceAngleA = prismaticJoint.m_referenceAngle;
			m_localAxisC = prismaticJoint.m_localXAxisA;
			Vector2d localAnchorC = m_localAnchorC;
			num = Vector2d.Dot(Math.MulT(xf2.q, Vector2d.Transform(m_localAnchorA, xf.q) + (xf.p - xf2.p)) - localAnchorC, m_localAxisC);
		}
		m_bodyD = m_joint2.GetBodyA();
		m_bodyB = m_joint2.GetBodyB();
		Transform xf3 = m_bodyB.m_xf;
		double a3 = m_bodyB.m_sweep.a;
		Transform xf4 = m_bodyD.m_xf;
		double a4 = m_bodyD.m_sweep.a;
		double num2;
		if (m_joint2 is RevoluteJoint revoluteJoint2)
		{
			m_localAnchorD = revoluteJoint2.m_localAnchorA;
			m_localAnchorB = revoluteJoint2.m_localAnchorB;
			m_referenceAngleB = revoluteJoint2.m_referenceAngle;
			m_localAxisD = Vector2d.Zero;
			num2 = a3 - a4 - m_referenceAngleB;
		}
		else
		{
			PrismaticJoint prismaticJoint2 = (PrismaticJoint)def.Joint2;
			m_localAnchorD = prismaticJoint2.m_localAnchorA;
			m_localAnchorB = prismaticJoint2.m_localAnchorB;
			m_referenceAngleB = prismaticJoint2.m_referenceAngle;
			m_localAxisD = prismaticJoint2.m_localXAxisA;
			Vector2d localAnchorD = m_localAnchorD;
			num2 = Vector2d.Dot(Math.MulT(xf4.q, Vector2d.Transform(m_localAnchorB, xf3.q) + (xf3.p - xf4.p)) - localAnchorD, m_localAxisD);
		}
		Ratio = def.Ratio;
		m_constant = num + Ratio * num2;
		m_impulse = 0f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override Vector2d GetReactionForcePrecise(double invDt)
	{
		return m_impulse * m_jvAc;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override double GetReactionTorquePrecise(double invDt)
	{
		return invDt * m_impulse * m_jwA;
	}

	internal override void InitVelocityConstraints(in SolverData data)
	{
		m_indexA = m_bodyA.m_islandIndex;
		m_indexB = m_bodyB.m_islandIndex;
		m_indexC = m_bodyC.m_islandIndex;
		m_indexD = m_bodyD.m_islandIndex;
		m_lcA = m_bodyA.m_sweep.localCenter;
		m_lcB = m_bodyB.m_sweep.localCenter;
		m_lcC = m_bodyC.m_sweep.localCenter;
		m_lcD = m_bodyD.m_sweep.localCenter;
		m_mA = m_bodyA.m_invMass;
		m_mB = m_bodyB.m_invMass;
		m_mC = m_bodyC.m_invMass;
		m_mD = m_bodyD.m_invMass;
		m_iA = m_bodyA.m_invI;
		m_iB = m_bodyB.m_invI;
		m_iC = m_bodyC.m_invI;
		m_iD = m_bodyD.m_invI;
		double a = data.positions[m_indexA].a;
		Vector2d v = data.velocities[m_indexA].v;
		double num = data.velocities[m_indexA].w;
		double a2 = data.positions[m_indexB].a;
		Vector2d v2 = data.velocities[m_indexB].v;
		double num2 = data.velocities[m_indexB].w;
		double a3 = data.positions[m_indexC].a;
		Vector2d v3 = data.velocities[m_indexC].v;
		double num3 = data.velocities[m_indexC].w;
		double a4 = data.positions[m_indexD].a;
		Vector2d v4 = data.velocities[m_indexD].v;
		double num4 = data.velocities[m_indexD].w;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		Rot q3 = new Rot(a3);
		Rot q4 = new Rot(a4);
		m_mass = 0f;
		if (m_joint1 is RevoluteJoint)
		{
			m_jvAc = Vector2d.Zero;
			m_jwA = 1f;
			m_jwC = 1f;
			m_mass += m_iA + m_iC;
		}
		else
		{
			Vector2d vector = Math.Mul(q3, m_localAxisC);
			Vector2d a5 = Math.Mul(q3, m_localAnchorC - m_lcC);
			Vector2d a6 = Math.Mul(q, m_localAnchorA - m_lcA);
			m_jvAc = vector;
			m_jwC = Vectex.Cross(a5, vector);
			m_jwA = Vectex.Cross(a6, vector);
			m_mass += m_mC + m_mA + m_iC * m_jwC * m_jwC + m_iA * m_jwA * m_jwA;
		}
		if (m_joint2 is RevoluteJoint)
		{
			m_jvBd = Vector2d.Zero;
			m_jwB = Ratio;
			m_jwD = Ratio;
			m_mass += Ratio * Ratio * (m_iB + m_iD);
		}
		else
		{
			Vector2d vector2 = Math.Mul(q4, m_localAxisD);
			Vector2d a7 = Math.Mul(q4, m_localAnchorD - m_lcD);
			Vector2d a8 = Math.Mul(q2, m_localAnchorB - m_lcB);
			m_jvBd = Ratio * vector2;
			m_jwD = Ratio * Vectex.Cross(a7, vector2);
			m_jwB = Ratio * Vectex.Cross(a8, vector2);
			m_mass += Ratio * Ratio * (m_mD + m_mB) + m_iD * m_jwD * m_jwD + m_iB * m_jwB * m_jwB;
		}
		m_mass = ((m_mass > 0f) ? (1f / m_mass) : 0f);
		if (data.step.warmStarting)
		{
			v += m_mA * m_impulse * m_jvAc;
			num += m_iA * m_impulse * m_jwA;
			v2 += m_mB * m_impulse * m_jvBd;
			num2 += m_iB * m_impulse * m_jwB;
			v3 -= m_mC * m_impulse * m_jvAc;
			num3 -= m_iC * m_impulse * m_jwC;
			v4 -= m_mD * m_impulse * m_jvBd;
			num4 -= m_iD * m_impulse * m_jwD;
		}
		else
		{
			m_impulse = 0f;
		}
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = num;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = num2;
		data.velocities[m_indexC].v = v3;
		data.velocities[m_indexC].w = num3;
		data.velocities[m_indexD].v = v4;
		data.velocities[m_indexD].w = num4;
	}

	internal override void SolveVelocityConstraints(in SolverData data)
	{
		Vector2d v = data.velocities[m_indexA].v;
		double w = data.velocities[m_indexA].w;
		Vector2d v2 = data.velocities[m_indexB].v;
		double w2 = data.velocities[m_indexB].w;
		Vector2d v3 = data.velocities[m_indexC].v;
		double w3 = data.velocities[m_indexC].w;
		Vector2d v4 = data.velocities[m_indexD].v;
		double w4 = data.velocities[m_indexD].w;
		double num = Vector2d.Dot(m_jvAc, v - v3) + Vector2d.Dot(m_jvBd, v2 - v4);
		num += m_jwA * w - m_jwC * w3 + (m_jwB * w2 - m_jwD * w4);
		double num2 = (0f - m_mass) * num;
		m_impulse += num2;
		v += m_mA * num2 * m_jvAc;
		w += m_iA * num2 * m_jwA;
		v2 += m_mB * num2 * m_jvBd;
		w2 += m_iB * num2 * m_jwB;
		v3 -= m_mC * num2 * m_jvAc;
		w3 -= m_iC * num2 * m_jwC;
		v4 -= m_mD * num2 * m_jvBd;
		w4 -= m_iD * num2 * m_jwD;
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = w;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = w2;
		data.velocities[m_indexC].v = v3;
		data.velocities[m_indexC].w = w3;
		data.velocities[m_indexD].v = v4;
		data.velocities[m_indexD].w = w4;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		Vector2d c = data.positions[m_indexA].c;
		double a = data.positions[m_indexA].a;
		Vector2d c2 = data.positions[m_indexB].c;
		double a2 = data.positions[m_indexB].a;
		Vector2d c3 = data.positions[m_indexC].c;
		double a3 = data.positions[m_indexC].a;
		Vector2d c4 = data.positions[m_indexD].c;
		double a4 = data.positions[m_indexD].a;
		Rot q = new Rot(a);
		Rot q2 = new Rot(a2);
		Rot q3 = new Rot(a3);
		Rot q4 = new Rot(a4);
		double num = 0f;
		Vector2d vector;
		double num2;
		double num3;
		double num4;
		if (m_joint1 is RevoluteJoint)
		{
			vector = Vector2d.Zero;
			num2 = 1f;
			num3 = 1f;
			num += m_iA + m_iC;
			num4 = a - a3 - m_referenceAngleA;
		}
		else
		{
			Vector2d vector2 = Math.Mul(q3, m_localAxisC);
			Vector2d a5 = Math.Mul(q3, m_localAnchorC - m_lcC);
			Vector2d vector3 = Math.Mul(q, m_localAnchorA - m_lcA);
			vector = vector2;
			num3 = Vectex.Cross(a5, vector2);
			num2 = Vectex.Cross(vector3, vector2);
			num += m_mC + m_mA + m_iC * num3 * num3 + m_iA * num2 * num2;
			Vector2d vector4 = m_localAnchorC - m_lcC;
			num4 = Vector2d.Dot(Math.MulT(q3, vector3 + (c - c3)) - vector4, m_localAxisC);
		}
		Vector2d vector5;
		double num5;
		double num6;
		double num7;
		if (m_joint2 is RevoluteJoint)
		{
			vector5 = Vector2d.Zero;
			num5 = Ratio;
			num6 = Ratio;
			num += Ratio * Ratio * (m_iB + m_iD);
			num7 = a2 - a4 - m_referenceAngleB;
		}
		else
		{
			Vector2d vector6 = Math.Mul(q4, m_localAxisD);
			Vector2d a6 = Math.Mul(q4, m_localAnchorD - m_lcD);
			Vector2d vector7 = Math.Mul(q2, m_localAnchorB - m_lcB);
			vector5 = Ratio * vector6;
			num6 = Ratio * Vectex.Cross(a6, vector6);
			num5 = Ratio * Vectex.Cross(vector7, vector6);
			num += Ratio * Ratio * (m_mD + m_mB) + m_iD * num6 * num6 + m_iB * num5 * num5;
			Vector2d vector8 = m_localAnchorD - m_lcD;
			num7 = Vector2d.Dot(Math.MulT(q4, vector7 + (c2 - c4)) - vector8, m_localAxisD);
		}
		double num8 = num4 + Ratio * num7 - m_constant;
		double num9 = 0f;
		if (num > 0f)
		{
			num9 = (0f - num8) / num;
		}
		c += m_mA * num9 * vector;
		a += m_iA * num9 * num2;
		c2 += m_mB * num9 * vector5;
		a2 += m_iB * num9 * num5;
		c3 -= m_mC * num9 * vector;
		a3 -= m_iC * num9 * num3;
		c4 -= m_mD * num9 * vector5;
		a4 -= m_iD * num9 * num6;
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = a;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = a2;
		data.positions[m_indexC].c = c3;
		data.positions[m_indexC].a = a3;
		data.positions[m_indexD].c = c4;
		data.positions[m_indexD].a = a4;
		return 0f < 0.005f;
	}
}
