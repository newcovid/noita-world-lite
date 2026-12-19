using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Joints.Distance;
using Box2D.NetStandard.Dynamics.Joints.Friction;
using Box2D.NetStandard.Dynamics.Joints.Gear;
using Box2D.NetStandard.Dynamics.Joints.Mouse;
using Box2D.NetStandard.Dynamics.Joints.Prismatic;
using Box2D.NetStandard.Dynamics.Joints.Pulley;
using Box2D.NetStandard.Dynamics.Joints.Revolute;
using Box2D.NetStandard.Dynamics.Joints.Weld;
using Box2D.NetStandard.Dynamics.Joints.Wheel;
using Box2D.NetStandard.Dynamics.World;
using Box2D.NetStandard.Dynamics.World.Callbacks;

namespace Box2D.NetStandard.Dynamics.Joints;

public abstract partial class Joint
{
	internal readonly bool m_collideConnected;

	internal readonly JointEdge m_edgeA = new JointEdge();

	internal readonly JointEdge m_edgeB = new JointEdge();

	internal Body m_bodyA;

	internal Body m_bodyB;

	protected double m_invMass1;

	protected double m_invI1;

	protected double m_invMass2;

	protected double m_invI2;

	internal bool m_islandFlag;

	protected Vector2d m_localCenter1;

	protected Vector2d m_localCenter2;

	internal Joint m_next;

	internal Joint m_prev;

	public abstract Vector2d GetAnchorA { get; }

	public abstract Vector2d GetAnchorB { get; }

	public object UserData
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set;
	}

	protected Joint(JointDef def)
	{
		m_prev = null;
		m_next = null;
		m_bodyA = def.bodyA;
		m_bodyB = def.bodyB;
		m_collideConnected = def.collideConnected;
		m_islandFlag = false;
		UserData = def.UserData;
	}

	public static void LinearStiffness(out double stiffness, out double damping, in double frequencyHz, in double dampingRatio, in Body bodyA, in Body bodyB)
	{
		double mass = bodyA.GetMassPrecise();
		double mass2 = bodyB.GetMassPrecise();
		double num = ((mass > 0f && mass2 > 0f) ? (mass * mass2 / (mass + mass2)) : ((!(mass > 0f)) ? mass2 : mass));
		double num2 = System.Math.PI * 2f * frequencyHz;
		stiffness = num * num2 * num2;
		damping = 2f * num * dampingRatio * num2;
	}

	public static void AngularStiffness(out double stiffness, out double damping, in double frequencyHz, in double dampingRatio, in Body bodyA, in Body bodyB)
	{
		double inertia = bodyA.GetInertiaPrecise();
		double inertia2 = bodyB.GetInertiaPrecise();
		double num = ((inertia > 0f && inertia2 > 0f) ? (inertia * inertia2 / (inertia + inertia2)) : ((!(inertia > 0f)) ? inertia2 : inertia));
		double num2 = System.Math.PI * 2f * frequencyHz;
		stiffness = num * num2 * num2;
		damping = 2f * num * dampingRatio * num2;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Body GetBodyA()
	{
		return m_bodyA;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Body GetBodyB()
	{
		return m_bodyB;
	}

	public abstract Vector2d GetReactionForcePrecise(double inv_dt);

	public abstract double GetReactionTorquePrecise(double inv_dt);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Joint GetNext()
	{
		return m_next;
	}

	internal static Joint Create(JointDef def)
	{
		if (!(def is DistanceJointDef def2))
		{
			if (!(def is MouseJointDef def3))
			{
				if (!(def is PrismaticJointDef def4))
				{
					if (!(def is RevoluteJointDef def5))
					{
						if (!(def is PulleyJointDef def6))
						{
							if (!(def is GearJointDef def7))
							{
								if (!(def is WheelJointDef def8))
								{
									if (!(def is WeldJointDef def9))
									{
										FrictionJointDef def10 = def as FrictionJointDef;
										if (def10 != null)
										{
											return new FrictionJoint(in def10);
										}
										throw new NotImplementedException("JointDef '" + def.GetType().Name + "' is not implemented.");
									}
									return new WeldJoint(def9);
								}
								return new WheelJoint(def8);
							}
							return new GearJoint(def7);
						}
						return new PulleyJoint(def6);
					}
					return new RevoluteJoint(def5);
				}
				return new PrismaticJoint(def4);
			}
			return new MouseJoint(def3);
		}
		return new DistanceJoint(def2);
	}

	internal abstract void InitVelocityConstraints(in SolverData data);

	internal abstract void SolveVelocityConstraints(in SolverData data);

	internal abstract bool SolvePositionConstraints(in SolverData data);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void ComputeXForm(ref Transform xf, Vector2d center, Vector2d localCenter, double angle)
	{
		xf.q = Matrex.CreateRotation(angle);
		xf.p = center - Vector2d.Transform(localCenter, xf.q);
	}

	public void Draw(DebugDraw draw)
	{
		Transform transform = m_bodyA.GetTransform();
		Transform transform2 = m_bodyB.GetTransform();
		Vector2d p = transform.p;
		Vector2d p2 = transform2.p;
		Vector2d position = GetAnchorA;
		Vector2d position2 = GetAnchorB;
		Color color = new Color(0.5f, 0.8f, 0.8f);
		if (!(this is DistanceJoint))
		{
			if (!(this is PulleyJoint { GroundAnchorA: var groundAnchorA, GroundAnchorB: var groundAnchorB }))
			{
				if (this is MouseJoint)
				{
					Color color2 = default(Color);
					color2.Set(0f, 1f, 0f);
					draw.DrawPoint(in position, 4f, in color2);
					draw.DrawPoint(in position2, 4f, in color2);
					color2.Set(0.8f, 0.8f, 0.8f);
					draw.DrawSegment((Vec2)position, (Vec2)position2, in color2);
				}
				else
				{
					draw.DrawSegment((Vec2)p, (Vec2)position, in color);
					draw.DrawSegment((Vec2)position, (Vec2)position2, in color);
					draw.DrawSegment((Vec2)p2, (Vec2)position2, in color);
				}
			}
			else
			{
				draw.DrawSegment((Vec2)groundAnchorA, (Vec2)position, in color);
				draw.DrawSegment((Vec2)groundAnchorB, (Vec2)position2, in color);
				draw.DrawSegment((Vec2)groundAnchorA, (Vec2)groundAnchorB, in color);
			}
		}
		else
		{
			draw.DrawSegment((Vec2)position, (Vec2)position2, in color);
		}
	}
}
