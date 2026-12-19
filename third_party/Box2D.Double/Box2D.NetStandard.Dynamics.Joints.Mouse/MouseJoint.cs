using System;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Mouse;

public class MouseJoint : Joint
{
	private readonly double m_dampingRatio;

	private readonly double m_frequencyHz;

	private readonly Vector2d m_localAnchor;

	private readonly double m_maxForce;

	private double m_beta;

	private Vector2d m_C;

	private double m_gamma;

	private Vector2d m_impulse;

	private int m_indexB;

	private double m_invIB;

	private double m_invMassB;

	private Vector2d m_localCenterB;

	private Matrix3x2d m_mass;

	private Vector2d m_rB;

	private Vector2d m_targetA;

	public override Vector2d GetAnchorA => m_targetA;

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchor);

	public MouseJoint(MouseJointDef def)
		: base(def)
	{
		m_targetA = def.Target;
		m_localAnchor = Box2D.NetStandard.Common.Math.MulT(m_bodyB.GetTransform(), m_targetA);
		m_maxForce = def.MaxForce;
		m_impulse = Vector2d.Zero;
		m_frequencyHz = def.FrequencyHz;
		m_dampingRatio = def.DampingRatio;
		m_beta = 0f;
		m_gamma = 0f;
	}

	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * m_impulse;
	}

	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return inv_dt * 0f;
	}

	public void SetTarget(Vector2d target)
	{
		if (!m_bodyB.IsAwake())
		{
			m_bodyB.SetAwake(flag: true);
		}
		m_targetA = target;
	}

	internal override void InitVelocityConstraints(in SolverData data)
	{
		m_indexB = m_bodyB.m_islandIndex;
		m_localCenterB = m_bodyB.m_sweep.localCenter;
		m_invMassB = m_bodyB.m_invMass;
		m_invIB = m_bodyB.m_invI;
		Vector2d c = data.positions[m_indexB].c;
		double a = data.positions[m_indexB].a;
		Vector2d v = data.velocities[m_indexB].v;
		double w = data.velocities[m_indexB].w;
		Rot q = new Rot(a);
		double mass = m_bodyB.GetMassPrecise();
		double num = System.Math.PI * 2f * m_frequencyHz;
		double num2 = 2f * mass * m_dampingRatio * num;
		double num3 = mass * (num * num);
		double dt = data.step.dt;
		m_gamma = dt * (num2 + dt * num3);
		if (m_gamma != 0f)
		{
			m_gamma = 1f / m_gamma;
		}
		m_beta = dt * num3 * m_gamma;
		m_rB = Box2D.NetStandard.Common.Math.Mul(q, -m_localCenterB);
		Matrix3x2d matrix = default(Matrix3x2d);
		matrix.M11 = m_invMassB + m_invIB * m_rB.Y * m_rB.Y + m_gamma;
		matrix.M21 = (0f - m_invIB) * m_rB.X * m_rB.Y;
		matrix.M12 = matrix.M21;
		matrix.M22 = m_invMassB + m_invIB * m_rB.X * m_rB.Y + m_gamma;
		Matrex.Invert(in matrix, out m_mass);
		m_C = c + m_rB - m_targetA;
		m_C *= m_beta;
		w *= 0.98f;
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			v += m_invMassB * m_impulse;
			w += m_invIB * Vectex.Cross(m_rB, m_impulse);
		}
		else
		{
			m_impulse = Vector2d.Zero;
		}
		data.velocities[m_indexB].v = v;
		data.velocities[m_indexB].w = w;
	}

	internal override void SolveVelocityConstraints(in SolverData data)
	{
		Vector2d v = data.velocities[m_indexB].v;
		double w = data.velocities[m_indexB].w;
		Vector2d vector = Vector2d.Transform(-(v + Vectex.Cross(w, m_rB) + m_C + m_gamma * m_impulse), m_mass);
		Vector2d impulse = m_impulse;
		m_impulse += vector;
		double num = data.step.dt * m_maxForce;
		if (m_impulse.LengthSquared() > num * num)
		{
			m_impulse *= num / m_impulse.Length();
		}
		vector = m_impulse - impulse;
		v += m_invMassB * vector;
		w += m_invIB * Vectex.Cross(m_rB, vector);
		data.velocities[m_indexB].v = v;
		data.velocities[m_indexB].w = w;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		return true;
	}
}
