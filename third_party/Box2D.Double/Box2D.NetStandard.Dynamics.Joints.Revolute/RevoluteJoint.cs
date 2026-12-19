using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Revolute;

public partial class RevoluteJoint : Joint, IMotorisedJoint
{
	internal readonly double m_referenceAngle;

	private double m_angle;

	private double m_axialMass;

	private Vector2d m_impulse;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Matrix3x2d m_K;

	internal Vector2d m_localAnchorA;

	internal Vector2d m_localAnchorB;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	private double m_lowerImpulse;

	private double m_maxMotorTorque;

	private double m_motorSpeed;

	private Vector2d m_rA;

	private Vector2d m_rB;

	private double m_upperImpulse;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

	public double JointAngle
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			Body bodyA = m_bodyA;
			return m_bodyB.m_sweep.a - bodyA.m_sweep.a - m_referenceAngle;
		}
	}

	public double JointSpeed
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			Body bodyA = m_bodyA;
			return m_bodyB.m_angularVelocity - bodyA.m_angularVelocity;
		}
	}

	public bool IsLimitEnabled
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public double LowerLimit
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public double UpperLimit
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public bool IsMotorEnabled
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public double MotorTorque
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public double MotorSpeedPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_motorSpeed;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetMotorSpeed(value);
		}
	}

	public RevoluteJoint(RevoluteJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_referenceAngle = def.referenceAngle;
		m_impulse = Vector2d.Zero;
		m_axialMass = 0f;
		MotorTorque = 0f;
		m_lowerImpulse = 0f;
		m_upperImpulse = 0f;
		LowerLimit = def.lowerAngle;
		UpperLimit = def.upperAngle;
		m_maxMotorTorque = def.maxMotorTorque;
		m_motorSpeed = def.motorSpeed;
		IsLimitEnabled = def.enableLimit;
		IsMotorEnabled = def.enableMotor;
		m_angle = 0f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMotorSpeed()
	{
		return m_motorSpeed;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMotorSpeed(double speed)
	{
		m_motorSpeed = speed;
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		m_motorSpeed = speed;
	}

	public override Vector2d GetReactionForcePrecise(double invDt)
	{
		return invDt * new Vector2d(m_impulse.X, m_impulse.Y);
	}

	public override double GetReactionTorquePrecise(double inv_dt)
	{
		return inv_dt * (m_lowerImpulse + m_upperImpulse);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void EnableLimit(bool flag)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		IsLimitEnabled = flag;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetLimits(double lower, double upper)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		LowerLimit = lower;
		UpperLimit = upper;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void EnableMotor(bool flag)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		IsMotorEnabled = flag;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMaxMotorTorque(double torque)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		m_maxMotorTorque = torque;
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
		m_K.M11 = invMassA + invMassB + m_rA.Y * m_rA.Y * invIA + m_rB.Y * m_rB.Y * invIB;
		m_K.M12 = (0f - m_rA.Y) * m_rA.X * invIA - m_rB.Y * m_rB.X * invIB;
		m_K.M21 = m_K.M12;
		m_K.M22 = invMassA + invMassB + m_rA.X * m_rA.X * invIA + m_rB.X * m_rB.X * invIB;
		m_axialMass = invIA + invIB;
		bool flag = true;
		if (m_axialMass > 0f)
		{
			m_axialMass = 1f / m_axialMass;
			flag = false;
		}
		if (!IsMotorEnabled || flag)
		{
			MotorTorque = 0f;
		}
		else
		{
			flag = false;
		}
		m_angle = a2 - a - m_referenceAngle;
		if (!IsLimitEnabled || flag)
		{
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
		if (!IsMotorEnabled || flag)
		{
			MotorTorque = 0f;
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			MotorTorque *= data.step.dtRatio;
			m_lowerImpulse *= data.step.dtRatio;
			m_upperImpulse *= data.step.dtRatio;
			double num3 = MotorTorque + m_lowerImpulse - m_upperImpulse;
			Vector2d vector = new Vector2d(m_impulse.X, m_impulse.Y);
			v -= invMassA * vector;
			num -= invIA * (Vectex.Cross(m_rA, vector) + num3);
			v2 += invMassB * vector;
			num2 += invIB * (Vectex.Cross(m_rB, vector) + num3);
		}
		else
		{
			m_impulse = Vector2d.Zero;
			MotorTorque = 0f;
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
		Vector2d v = data.velocities[m_indexA].v;
		double num = data.velocities[m_indexA].w;
		Vector2d v2 = data.velocities[m_indexB].v;
		double num2 = data.velocities[m_indexB].w;
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		bool flag = invIA + invIB == 0f;
		if (IsMotorEnabled && !flag)
		{
			double num3 = num2 - num - m_motorSpeed;
			double num4 = (0f - m_axialMass) * num3;
			double motorTorque = MotorTorque;
			double num5 = data.step.dt * m_maxMotorTorque;
			MotorTorque = NativeMotorClamp(MotorTorque + num4, 0f - num5, num5);
			num4 = MotorTorque - motorTorque;
			num -= invIA * num4;
			num2 += invIB * num4;
		}
		if (IsLimitEnabled && !flag)
		{
			double x = m_angle - LowerLimit;
			double num6 = num2 - num;
			double num7 = (0f - m_axialMass) * (num6 + System.Math.Max(x, 0f) * data.step.inv_dt);
			double lowerImpulse = m_lowerImpulse;
			m_lowerImpulse = System.Math.Max(m_lowerImpulse + num7, 0f);
			num7 = m_lowerImpulse - lowerImpulse;
			num -= invIA * num7;
			num2 += invIB * num7;
			double x2 = UpperLimit - m_angle;
			double num8 = num - num2;
			double num9 = (0f - m_axialMass) * (num8 + System.Math.Max(x2, 0f) * data.step.inv_dt);
			double upperImpulse = m_upperImpulse;
			m_upperImpulse = System.Math.Max(m_upperImpulse + num9, 0f);
			num9 = m_upperImpulse - upperImpulse;
			num += invIA * num9;
			num2 -= invIB * num9;
		}
		Vector2d vector = v2 + Vectex.Cross(num2, m_rB) - v - Vectex.Cross(num, m_rA);
		Vector2d vector2 = m_K.Solve(-vector);
		m_impulse.X += vector2.X;
		m_impulse.Y += vector2.Y;
		v -= invMassA * vector2;
		num -= invIA * Vectex.Cross(m_rA, vector2);
		v2 += invMassB * vector2;
		num2 += invIB * Vectex.Cross(m_rB, vector2);
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = num;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = num2;
	}

	internal override bool SolvePositionConstraints(in SolverData data)
	{
		Vector2d c = data.positions[m_indexA].c;
		double num = data.positions[m_indexA].a;
		Vector2d c2 = data.positions[m_indexB].c;
		double num2 = data.positions[m_indexB].a;
		Rot q = new Rot(num);
		Rot q2 = new Rot(num2);
		double num3 = 0f;
		bool flag = m_invIA + m_invIB == 0f;
		if (IsLimitEnabled && !flag)
		{
			double num4 = num2 - num - m_referenceAngle;
			double num5 = 0f;
			if (System.Math.Abs(UpperLimit - LowerLimit) < 0.06981318f)
			{
				num5 = System.Math.Clamp(num4 - LowerLimit, -0.13962635f, 0.13962635f);
			}
			else if (num4 < LowerLimit)
			{
				num5 = System.Math.Clamp(num4 - LowerLimit + 0.03490659f, -0.13962635f, 0f);
			}
			else if (num4 >= UpperLimit)
			{
				num5 = System.Math.Clamp(num4 - UpperLimit - 0.03490659f, 0f, 0.13962635f);
			}
			double num6 = (0f - m_axialMass) * num5;
			num -= m_invIA * num6;
			num2 += m_invIB * num6;
			num3 = System.Math.Abs(num5);
		}
		q.Set(num);
		q2.Set(num2);
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Vector2d b = c2 + vector2 - c - vector;
		double num7 = b.Length();
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		Matrix3x2d m = default(Matrix3x2d);
		m.M11 = invMassA + invMassB + invIA * vector.Y * vector.Y + invIB * vector2.Y * vector2.Y;
		m.M21 = (0f - invIA) * vector.X * vector.Y - invIB * vector2.X * vector2.Y;
		m.M12 = m.M21;
		m.M22 = invMassA + invMassB + invIA * vector.X * vector.X + invIB * vector2.X * vector2.X;
		Vector2d vector3 = -m.Solve(b);
		c -= invMassA * vector3;
		num -= invIA * Vectex.Cross(vector, vector3);
		c2 += invMassB * vector3;
		num2 += invIB * Vectex.Cross(vector2, vector3);
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = num;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = num2;
		if (num7 <= 0.005f)
		{
			return num3 <= 0.03490659f;
		}
		return false;
	}

	private static double NativeMotorClamp(double value, double low, double high)
	{
		return System.Math.Max(low, System.Math.Min(value, high));
	}
}
