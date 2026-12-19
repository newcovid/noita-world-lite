using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Joints.Prismatic;

public class PrismaticJoint : Joint, IMotorisedJoint
{
	private readonly Vector2d m_localYAxisA;

	internal readonly double m_referenceAngle;

	private double m_a1;

	private double m_a2;

	private double m_axialMass;

	private Vector2d m_axis;

	private Vector2d m_perp;

	private Vector2d m_impulse;

	private int m_indexA;

	private int m_indexB;

	private double m_invIA;

	private double m_invIB;

	private double m_invMassA;

	private double m_invMassB;

	private Matrix3x2d m_k;

	internal Vector2d m_localAnchorA;

	internal Vector2d m_localAnchorB;

	private Vector2d m_localCenterA;

	private Vector2d m_localCenterB;

	internal Vector2d m_localXAxisA;

	private double m_lowerImpulse;

	private double m_maxMotorForce;

	private double m_motorSpeed;

	private double m_s1;

	private double m_s2;

	private double m_translation;

	private double m_upperImpulse;

	public override Vector2d GetAnchorA => m_bodyA.GetWorldPointPrecise(in m_localAnchorA);

	public override Vector2d GetAnchorB => m_bodyB.GetWorldPointPrecise(in m_localAnchorB);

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

	public double MotorForce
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

	public PrismaticJoint(PrismaticJointDef def)
		: base(def)
	{
		m_localAnchorA = def.localAnchorA;
		m_localAnchorB = def.localAnchorB;
		m_localXAxisA = Vector2d.Normalize(def.localAxisA);
		m_localYAxisA = Vectex.Cross(1f, m_localXAxisA);
		m_referenceAngle = def.referenceAngle;
		m_impulse = Vector2d.Zero;
		m_axialMass = 0f;
		MotorForce = 0f;
		m_lowerImpulse = 0f;
		m_upperImpulse = 0f;
		LowerLimit = def.lowerTranslation;
		UpperLimit = def.upperTranslation;
		m_maxMotorForce = def.maxMotorForce;
		m_motorSpeed = def.motorSpeed;
		IsLimitEnabled = def.enableLimit;
		IsMotorEnabled = def.enableMotor;
		m_translation = 0f;
		m_axis = Vector2d.Zero;
		m_perp = Vector2d.Zero;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetMotorSpeed(double speed)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		m_motorSpeed = speed;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMotorSpeed()
	{
		return m_motorSpeed;
	}

	public override Vector2d GetReactionForcePrecise(double inv_dt)
	{
		return inv_dt * (m_impulse.X * m_perp + (MotorForce + m_lowerImpulse + m_upperImpulse) * m_axis);
	}

	public override double GetReactionTorquePrecise(double invDt)
	{
		return invDt * m_impulse.Y;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetJointTranslation()
	{
		Body bodyA = m_bodyA;
		Body bodyB = m_bodyB;
		Vector2d worldPoint = bodyA.GetWorldPointPrecise(in m_localAnchorA);
		Vector2d value = bodyB.GetWorldPointPrecise(in m_localAnchorB) - worldPoint;
		Vector2d worldVector = bodyA.GetWorldVectorPrecise(in m_localXAxisA);
		return Vector2d.Dot(value, worldVector);
	}

	public double JointSpeed()
	{
		Body bodyA = m_bodyA;
		Body bodyB = m_bodyB;
		Vector2d vector = Vector2d.Transform(m_localAnchorA - bodyA.GetLocalCenterPrecise(), bodyA.GetTransform().q);
		Vector2d vector2 = Vector2d.Transform(m_localAnchorB - bodyB.GetLocalCenterPrecise(), bodyB.GetTransform().q);
		Vector2d vector3 = bodyA.m_sweep.c + vector;
		Vector2d value = bodyB.m_sweep.c + vector2 - vector3;
		Vector2d worldVector = bodyA.GetWorldVectorPrecise(in m_localXAxisA);
		Vector2d linearVelocity = bodyA.m_linearVelocity;
		Vector2d linearVelocity2 = bodyB.m_linearVelocity;
		double angularVelocity = bodyA.m_angularVelocity;
		double angularVelocity2 = bodyB.m_angularVelocity;
		return Vector2d.Dot(value, Vectex.Cross(angularVelocity, worldVector)) + Vector2d.Dot(worldVector, linearVelocity2 + Vectex.Cross(angularVelocity2, vector2) - linearVelocity - Vectex.Cross(angularVelocity, vector));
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
	public void SetMaxMotorForce(double force)
	{
		m_bodyA.SetAwake(flag: true);
		m_bodyB.SetAwake(flag: true);
		m_maxMotorForce = Settings.FORCE_SCALE(1f) * force;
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
		Vector2d vector = Box2D.NetStandard.Common.Math.Mul(q, m_localAnchorA - m_localCenterA);
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(q2, m_localAnchorB - m_localCenterB);
		Vector2d vector3 = c2 - c + vector2 - vector;
		double invMassA = m_invMassA;
		double invMassB = m_invMassB;
		double invIA = m_invIA;
		double invIB = m_invIB;
		m_axis = Box2D.NetStandard.Common.Math.Mul(q, m_localXAxisA);
		m_a1 = Vectex.Cross(vector3 + vector, m_axis);
		m_a2 = Vectex.Cross(vector2, m_axis);
		m_axialMass = invMassA + invMassB + invIA * m_a1 * m_a1 + invIB * m_a2 * m_a2;
		if (m_axialMass > 0f)
		{
			m_axialMass = 1f / m_axialMass;
		}
		m_perp = Box2D.NetStandard.Common.Math.Mul(q, m_localYAxisA);
		m_s1 = Vectex.Cross(vector3 + vector, m_perp);
		m_s2 = Vectex.Cross(vector2, m_perp);
		double m = invMassA + invMassB + invIA * m_s1 * m_s1 + invIB * m_s2 * m_s2;
		double num3 = invIA * m_s1 + invIB * m_s2;
		double num4 = invIA + invIB;
		if (num4 == 0f)
		{
			num4 = 1f;
		}
		m_k = new Matrix3x2d(m, num3, num3, num4, 0f, 0f);
		if (IsLimitEnabled)
		{
			m_translation = Vector2d.Dot(m_axis, vector3);
		}
		else
		{
			m_lowerImpulse = 0f;
			m_upperImpulse = 0f;
		}
		if (!IsMotorEnabled)
		{
			MotorForce = 0f;
		}
		if (data.step.warmStarting)
		{
			m_impulse *= data.step.dtRatio;
			MotorForce *= data.step.dtRatio;
			m_lowerImpulse *= data.step.dtRatio;
			m_upperImpulse *= data.step.dtRatio;
			double num5 = MotorForce + m_lowerImpulse - m_upperImpulse;
			Vector2d vector4 = m_impulse.X * m_perp + num5 * m_axis;
			double num6 = m_impulse.X * m_s1 + m_impulse.Y + num5 * m_a1;
			double num7 = m_impulse.X * m_s2 + m_impulse.Y + num5 * m_a2;
			v -= invMassA * vector4;
			num -= invIA * num6;
			v2 += invMassB * vector4;
			num2 += invIB * num7;
		}
		else
		{
			m_impulse = Vector2d.Zero;
			MotorForce = 0f;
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
		if (IsMotorEnabled)
		{
			double num3 = Vector2d.Dot(m_axis, v2 - v) + m_a2 * num2 - m_a1 * num;
			double num4 = m_axialMass * (m_motorSpeed - num3);
			double motorForce = MotorForce;
			double num5 = data.step.dt * m_maxMotorForce;
			MotorForce = System.Math.Clamp(MotorForce + num4, 0f - num5, num5);
			num4 = MotorForce - motorForce;
			Vector2d vector = num4 * m_axis;
			double num6 = num4 * m_a1;
			double num7 = num4 * m_a2;
			v -= invMassA * vector;
			num -= invIA * num6;
			v2 += invMassB * vector;
			num2 += invIB * num7;
		}
		if (IsLimitEnabled)
		{
			double x = m_translation - LowerLimit;
			double num8 = Vector2d.Dot(m_axis, v2 - v) + m_a2 * num2 - m_a1 * num;
			double num9 = (0f - m_axialMass) * (num8 + System.Math.Max(x, 0f) * data.step.inv_dt);
			double lowerImpulse = m_lowerImpulse;
			m_lowerImpulse = System.Math.Max(m_lowerImpulse + num9, 0f);
			num9 = m_lowerImpulse - lowerImpulse;
			Vector2d vector2 = num9 * m_axis;
			double num10 = num9 * m_a1;
			double num11 = num9 * m_a2;
			v -= invMassA * vector2;
			num -= invIA * num10;
			v2 += invMassB * vector2;
			num2 += invIB * num11;
			double x2 = UpperLimit - m_translation;
			double num12 = Vector2d.Dot(m_axis, v - v2) + m_a1 * num - m_a2 * num2;
			double num13 = (0f - m_axialMass) * (num12 + System.Math.Max(x2, 0f) * data.step.inv_dt);
			double upperImpulse = m_upperImpulse;
			m_upperImpulse = System.Math.Max(m_upperImpulse + num13, 0f);
			num13 = m_upperImpulse - upperImpulse;
			Vector2d vector3 = num13 * m_axis;
			double num14 = num13 * m_a1;
			double num15 = num13 * m_a2;
			v += invMassA * vector3;
			num += invIA * num14;
			v2 -= invMassB * vector3;
			num2 -= invIB * num15;
		}
		Vector2d vector4 = Matrex.Solve(b: -new Vector2d
		{
			X = Vector2d.Dot(m_perp, v2 - v) + m_s2 * num2 - m_s1 * num,
			Y = num2 - num
		}, m: m_k);
		m_impulse += vector4;
		Vector2d vector5 = vector4.X * m_perp;
		double num16 = vector4.X * m_s1 + vector4.Y;
		double num17 = vector4.X * m_s2 + vector4.Y;
		v -= invMassA * vector5;
		num -= invIA * num16;
		v2 += invMassB * vector5;
		num2 += invIB * num17;
		data.velocities[m_indexA].v = v;
		data.velocities[m_indexA].w = num;
		data.velocities[m_indexB].v = v2;
		data.velocities[m_indexB].w = num2;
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
		Vector2d vector3 = c2 + vector2 - c - vector;
		Vector2d vector4 = Box2D.NetStandard.Common.Math.Mul(q, m_localXAxisA);
		double num = Vectex.Cross(vector3 + vector, vector4);
		double num2 = Vectex.Cross(vector2, vector4);
		Vector2d vector5 = Box2D.NetStandard.Common.Math.Mul(q, m_localYAxisA);
		double num3 = Vectex.Cross(vector3 + vector, vector5);
		double num4 = Vectex.Cross(vector2, vector5);
		Vector2d vector6 = new Vector2d
		{
			X = Vector2d.Dot(vector5, vector3),
			Y = a2 - a - m_referenceAngle
		};
		double num5 = System.Math.Abs(vector6.X);
		double num6 = System.Math.Abs(vector6.Y);
		bool flag = false;
		double z = 0f;
		if (IsLimitEnabled)
		{
			double num7 = Vector2d.Dot(vector4, vector3);
			if (System.Math.Abs(UpperLimit - LowerLimit) < 0.01f)
			{
				z = num7;
				num5 = System.Math.Max(num5, System.Math.Abs(num7));
				flag = true;
			}
			else if (num7 <= LowerLimit)
			{
				z = System.Math.Min(num7 - LowerLimit, 0f);
				num5 = System.Math.Max(num5, LowerLimit - num7);
				flag = true;
			}
			else if (num7 >= UpperLimit)
			{
				z = System.Math.Max(num7 - UpperLimit, 0f);
				num5 = System.Math.Max(num5, num7 - UpperLimit);
				flag = true;
			}
		}
		Vector3d vector7 = default(Vector3d);
		if (flag)
		{
			double x = invMassA + invMassB + invIA * num3 * num3 + invIB * num4 * num4;
			double num8 = invIA * num3 + invIB * num4;
			double num9 = invIA * num3 * num + invIB * num4 * num2;
			double num10 = invIA + invIB;
			if (num10 == 0f)
			{
				num10 = 1f;
			}
			double num11 = invIA * num + invIB * num2;
			double z2 = invMassA + invMassB + invIA * num * num + invIB * num2 * num2;
			vector7 = new Mat33
			{
				ex = new Vector3d(x, num8, num9),
				ey = new Vector3d(num8, num10, num11),
				ez = new Vector3d(num9, num11, z2)
			}.Solve33(-new Vector3d
			{
				X = vector6.X,
				Y = vector6.Y,
				Z = z
			});
		}
		else
		{
			double m = invMassA + invMassB + invIA * num3 * num3 + invIB * num4 * num4;
			double num12 = invIA * num3 + invIB * num4;
			double num13 = invIA + invIB;
			if (num13 == 0f)
			{
				num13 = 1f;
			}
			Vector2d vector8 = new Matrix3x2d(m, num12, num12, num13, 0f, 0f).Solve(-vector6);
			vector7.X = vector8.X;
			vector7.Y = vector8.Y;
			vector7.Z = 0f;
		}
		Vector2d vector9 = vector7.X * vector5 + vector7.Z * vector4;
		double num14 = vector7.X * num3 + vector7.Y + vector7.Z * num;
		double num15 = vector7.X * num4 + vector7.Y + vector7.Z * num2;
		c -= invMassA * vector9;
		a -= invIA * num14;
		c2 += invMassB * vector9;
		a2 += invIB * num15;
		data.positions[m_indexA].c = c;
		data.positions[m_indexA].a = a;
		data.positions[m_indexB].c = c2;
		data.positions[m_indexB].a = a2;
		if (num5 <= 0.005f)
		{
			return num6 <= 0.03490659f;
		}
		return false;
	}
}
