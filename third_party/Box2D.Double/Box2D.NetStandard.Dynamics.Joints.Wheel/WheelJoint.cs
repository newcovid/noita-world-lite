using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Wheel;

public class WheelJoint : Joint, IMotorisedJoint
{
	private readonly Vector2d m_localAnchorA;

	private readonly Vector2d m_localAnchorB;

	private readonly Vector2d m_localXAxisA;

	private readonly Vector2d m_localYAxisA;

	private Vector2d m_ax;

	private Vector2d m_ay;

	private double m_axialMass;

	private double m_bias;

	private double m_damping;

	private bool m_enableLimit;

	private bool m_enableMotor;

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

	private double m_lowerImpulse;

	private double m_lowerTranslation;

	private double m_mass;

	private double m_maxMotorTorque;

	private double m_motorImpulse;

	private double m_motorMass;

	private double m_motorSpeed;

	private double m_sAx;

	private double m_sBx;

	private double m_sAy;

	private double m_sBy;

	private double m_springImpulse;

	private double m_springMass;

	private double m_stiffness;

	private double m_translation;

	private double m_upperImpulse;

	private double m_upperTranslation;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	public double MotorSpeedPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetMotorSpeed();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetMotorSpeed(value);
		}
	}

	public WheelJoint(WheelJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_localXAxisA = def.localAxisA;
		m_localYAxisA = Vectex.Cross(1f, m_localXAxisA);
		m_mass = 0f;
		m_impulse = 0f;
		m_motorMass = 0f;
		m_motorImpulse = 0f;
		m_springMass = 0f;
		m_springImpulse = 0f;
		m_axialMass = 0f;
		m_lowerImpulse = 0f;
		m_upperImpulse = 0f;
		m_lowerTranslation = def.lowerTranslation;
		m_upperTranslation = def.upperTranslation;
		m_enableLimit = def.enableLimit;
		m_maxMotorTorque = def.maxMotorTorque;
		m_motorSpeed = def.motorSpeed;
		m_enableMotor = def.enableMotor;
		m_bias = 0f;
		m_gamma = 0f;
		m_ax = Vector2d.Zero;
		m_ay = Vector2d.Zero;
		if (def.frequencyHz.HasValue && def.dampingRatio.HasValue)
		{
			Joint.LinearStiffness(out def.stiffness, out def.damping, def.frequencyHz.Value, def.dampingRatio.Value, in def.bodyA, in def.bodyB);
		}
		m_stiffness = def.stiffness;
		m_damping = def.damping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMotorSpeed(double speed)
	{
		if (speed != m_motorSpeed)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_motorSpeed = speed;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMotorSpeed()
	{
		return m_motorSpeed;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * (m_impulse * m_ay + m_springImpulse * m_ax);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return inv_dt * m_motorImpulse;
	}

	public double GetJointTranslation()
	{
		Body bodyA = m_bodyA;
		Body bodyB = m_bodyB;
		Vector2d worldPoint = bodyA.GetWorldPointPrecise(in m_localAnchorA);
		Vector2d value = bodyB.GetWorldPointPrecise(in m_localAnchorB) - worldPoint;
		Vector2d worldVector = bodyA.GetWorldVectorPrecise(in m_localXAxisA);
		return Vector2d.Dot(value, worldVector);
	}

	public double GetJointLinearSpeed()
	{
		Body bodyA = m_bodyA;
		Body bodyB = m_bodyB;
		Vector2d vector = Vector2d.Transform(m_localAnchorA - bodyA.m_sweep.localCenter, bodyA.m_xf.q);
		Vector2d vector2 = Vector2d.Transform(m_localAnchorB - bodyB.m_sweep.localCenter, bodyB.m_xf.q);
		Vector2d vector3 = bodyA.m_sweep.c + vector;
		Vector2d value = bodyB.m_sweep.c + vector2 - vector3;
		Vector2d vector4 = Vector2d.Transform(m_localXAxisA, bodyA.m_xf.q);
		Vector2d linearVelocity = bodyA.m_linearVelocity;
		Vector2d linearVelocity2 = bodyB.m_linearVelocity;
		double angularVelocity = bodyA.m_angularVelocity;
		double angularVelocity2 = bodyB.m_angularVelocity;
		return Vector2d.Dot(value, Vectex.Cross(angularVelocity, vector4)) + Vector2d.Dot(vector4, linearVelocity2 + Vectex.Cross(angularVelocity2, vector2) - linearVelocity - Vectex.Cross(angularVelocity, vector));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetJointAngle()
	{
		return m_bodyB.m_sweep.a - m_bodyA.m_sweep.a;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetJointAngularSpeed()
	{
		return m_bodyB.m_angularVelocity - m_bodyA.m_angularVelocity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsLimitEnabled()
	{
		return m_enableLimit;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void EnableLimit(bool flag)
	{
		if (flag != m_enableLimit)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_enableLimit = flag;
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private double GetLowerLimit()
	{
		return m_lowerTranslation;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private double GetUpperLimit()
	{
		return m_upperTranslation;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SetLimits(double lower, double upper)
	{
		if (lower != m_lowerTranslation || upper != m_upperTranslation)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_lowerTranslation = lower;
			m_upperTranslation = upper;
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsMotorEnabled()
	{
		return m_enableMotor;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void EnableMotor(bool flag)
	{
		if (flag != m_enableMotor)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_enableMotor = flag;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SetMaxMotorTorque(double torque)
	{
		if (torque != m_maxMotorTorque)
		{
			m_bodyA.SetAwake(flag: true);
			m_bodyB.SetAwake(flag: true);
			m_maxMotorTorque = torque;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private double GetMotorTorquePrecise(double inv_dt)
	{
		return inv_dt * m_motorImpulse;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SetStiffness(double stiffness)
	{
		m_stiffness = stiffness;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private double GetStiffness()
	{
		return m_stiffness;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void SetDamping(double damping)
	{
		m_damping = damping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private double GetDamping()
	{
		return m_damping;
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
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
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
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Vector2d vector3 = c2 + vector2 - c - vector;
		m_ay = Box2D.NetStandard.Common.Math.Mul(q, m_localYAxisA);
		m_sAy = Vectex.Cross(vector3 + vector, m_ay);
		m_sBy = Vectex.Cross(vector2, m_ay);
		m_mass = invMassA + invMassB + invIA * m_sAy * m_sAy + invIB * m_sBy * m_sBy;
		if (m_mass > 0f)
		{
			m_mass = 1f / m_mass;
		}
		m_ax = Box2D.NetStandard.Common.Math.Mul(q, m_localXAxisA);
		m_sAx = Vectex.Cross(vector3 + vector, m_ax);
		m_sBx = Vectex.Cross(vector2, m_ax);
		double num3 = invMassA + invMassB + invIA * m_sAx * m_sAx + invIB * m_sBx * m_sBx;
		if (num3 > 0f)
		{
			m_axialMass = 1f / num3;
		}
		else
		{
			m_axialMass = 0f;
		}
		m_springMass = 0f;
		m_bias = 0f;
		m_gamma = 0f;
		if (m_stiffness > 0f && num3 > 0f)
		{
			m_springMass = 1f / num3;
			double num4 = Vector2d.Dot(vector3, m_ax);
			double dt = data.step.dt;
			m_gamma = dt * (m_damping + dt * m_stiffness);
			if (m_gamma > 0f)
			{
				m_gamma = 1f / m_gamma;
			}
			m_bias = num4 * dt * m_stiffness * m_gamma;
			m_springMass = num3 + m_gamma;
			if (m_springMass > 0f)
			{
				m_springMass = 1f / m_springMass;
			}
		}
		else
		{
			m_springImpulse = 0f;
		}
		if (m_enableLimit)
		{
			m_translation = Vector2d.Dot(m_ax, vector3);
		}
		else
		{
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
		if (m_enableMotor)
		{
			m_motorMass = invIA + invIB;
			if (m_motorMass > 0f)
			{
				m_motorMass = 1f / m_motorMass;
			}
		}
		else
		{
			m_motorMass = 0f;
			m_motorImpulse = 0f;
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			m_springImpulse *= data.step.dtRatio;
			m_motorImpulse *= data.step.dtRatio;
			double num5 = m_springImpulse + m_lowerImpulse - m_upperImpulse;
			Vector2d vector4 = m_impulse * m_ay + num5 * m_ax;
			double num6 = m_impulse * m_sAy + num5 * m_sAx + m_motorImpulse;
			double num7 = m_impulse * m_sBy + num5 * m_sBx + m_motorImpulse;
			v -= m_invMassA * vector4;
			num -= m_invIA * num6;
			v2 += m_invMassB * vector4;
			num2 += m_invIB * num7;
		}
		else
		{
			m_impulse = 0f;
			m_springImpulse = 0f;
			m_motorImpulse = 0f;
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = num;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = num2;
	}

	internal override void SolveVelocityConstraints(in SolverData data)
	{
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		Vector2d v = data.velocities[m_indexA].v;
		double w = data.velocities[m_indexA].w;
		Vector2d v2 = data.velocities[m_indexB].v;
		double w2 = data.velocities[m_indexB].w;
		double num = Vector2d.Dot(m_ax, v2 - v) + m_sBx * w2 - m_sAx * w;
		double num2 = (0f - m_springMass) * (num + m_bias + m_gamma * m_springImpulse);
		m_springImpulse += num2;
		Vector2d vector = num2 * m_ax;
		double num3 = num2 * m_sAx;
		double num4 = num2 * m_sBx;
		v -= invMassA * vector;
		w -= invIA * num3;
		v2 += invMassB * vector;
		w2 += invIB * num4;
		double num5 = w2 - w - m_motorSpeed;
		double num6 = (0f - m_motorMass) * num5;
		double motorImpulse = m_motorImpulse;
		double num7 = data.step.dt * m_maxMotorTorque;
		m_motorImpulse = System.Math.Clamp(m_motorImpulse + num6, 0f - num7, num7);
		num6 = m_motorImpulse - motorImpulse;
		w -= invIA * num6;
		w2 += invIB * num6;
		if (m_enableLimit)
		{
			double x = m_translation - m_lowerTranslation;
			double num8 = Vector2d.Dot(m_ax, v2 - v) + m_sBx * w2 - m_sAx * w;
			double num9 = (0f - m_axialMass) * (num8 + System.Math.Max(x, 0f) * data.step.inv_dt);
			double lowerImpulse = m_lowerImpulse;
			m_lowerImpulse = System.Math.Max(m_lowerImpulse + num9, 0f);
			num9 = m_lowerImpulse - lowerImpulse;
			Vector2d vector2 = num9 * m_ax;
			double num10 = num9 * m_sAx;
			double num11 = num9 * m_sBx;
			v -= invMassA * vector2;
			w -= invIA * num10;
			v2 += invMassB * vector2;
			w2 += invIB * num11;
			double x2 = m_upperTranslation - m_translation;
			double num12 = Vector2d.Dot(m_ax, v - v2) + m_sAx * w - m_sBx * w2;
			double num13 = (0f - m_axialMass) * (num12 + System.Math.Max(x2, 0f) * data.step.inv_dt);
			double upperImpulse = m_upperImpulse;
			m_upperImpulse = System.Math.Max(m_upperImpulse + num13, 0f);
			num13 = m_upperImpulse - upperImpulse;
			Vector2d vector3 = num13 * m_ax;
			double num14 = num13 * m_sAx;
			double num15 = num13 * m_sBx;
			v += invMassA * vector3;
			w += invIA * num14;
			v2 -= invMassB * vector3;
			w2 -= invIB * num15;
		}
		double num16 = Vector2d.Dot(m_ay, v2 - v) + m_sBy * w2 - m_sAy * w;
		double num17 = (0f - m_mass) * num16;
		m_impulse += num17;
		Vector2d vector4 = num17 * m_ay;
		double num18 = num17 * m_sAy;
		double num19 = num17 * m_sBy;
		v -= invMassA * vector4;
		w -= invIA * num18;
		v2 += invMassB * vector4;
		w2 += invIB * num19;
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = w;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = w2;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		Vector2d c = data.positions[m_indexA].c;
		double num = data.positions[m_indexA].a;
		Vector2d c2 = data.positions[m_indexB].c;
		double num2 = data.positions[m_indexB].a;
		double x = 0f;
		if (m_enableLimit)
		{
			Rot q = new Rot(num);
			Rot q2 = new Rot(num2);
			Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
			Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
			Vector2d vector3 = c2 - c + vector2 - vector;
			Vector2d vector4 = Box2D.NetStandard.Common.Math.Mul(q, m_localXAxisA);
			double num3 = Vectex.Cross(vector3 + vector, m_ax);
			double num4 = Vectex.Cross(vector2, m_ax);
			double num5 = 0f;
			double num6 = Vector2d.Dot(vector4, vector3);
			if (System.Math.Abs(m_upperTranslation - m_lowerTranslation) < 0.01f)
			{
				num5 = num6;
			}
			else if (num6 <= m_lowerTranslation)
			{
				num5 = System.Math.Min(num6 - m_lowerTranslation, 0f);
			}
			else if (num6 >= m_upperTranslation)
			{
				num5 = System.Math.Max(num6 - m_upperTranslation, 0f);
			}
			if (num5 != 0f)
			{
				double num7 = m_invMassA + m_invMassB + m_invIA * num3 * num3 + m_invIB * num4 * num4;
				double num8 = 0f;
				if (num7 != 0f)
				{
					num8 = (0f - num5) / num7;
				}
				Vector2d vector5 = num8 * vector4;
				double num9 = num8 * num3;
				double num10 = num8 * num4;
				c -= m_invMassA * vector5;
				num -= m_invIA * num9;
				c2 += m_invMassB * vector5;
				num2 += m_invIB * num10;
				x = System.Math.Abs(num5);
			}
		}
		Rot q3 = new Rot(num);
		Rot q4 = new Rot(num2);
		Vector2d vector6 = Box2D.NetStandard.Common.Math.Mul(q3, m_localAnchorA - m_localCenterA);
		Vector2d vector7 = Box2D.NetStandard.Common.Math.Mul(q4, m_localAnchorB - m_localCenterB);
		Vector2d vector8 = c2 - c + vector7 - vector6;
		Vector2d vector9 = Box2D.NetStandard.Common.Math.Mul(q3, m_localYAxisA);
		double num11 = Vectex.Cross(vector8 + vector6, vector9);
		double num12 = Vectex.Cross(vector7, vector9);
		double num13 = Vector2d.Dot(vector8, vector9);
		double num14 = m_invMassA + m_invMassB + m_invIA * m_sAy * m_sAy + m_invIB * m_sBy * m_sBy;
		double num15 = 0f;
		if (num14 != 0f)
		{
			num15 = (0f - num13) / num14;
		}
		Vector2d vector10 = num15 * vector9;
		double num16 = num15 * num11;
		double num17 = num15 * num12;
		c -= m_invMassA * vector10;
		num -= m_invIA * num16;
		c2 += m_invMassB * vector10;
		num2 += m_invIB * num17;
		x = System.Math.Max(x, System.Math.Abs(num13));
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = num;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = num2;
		return x <= 0.005f;
	}
}
