using System;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Joints;
using Box2D.NetStandard.Dynamics.World.Callbacks;

namespace Box2D.NetStandard.Dynamics.World;

public class Island
{
	internal int m_bodyCapacity;

	internal int m_contactCapacity;

	private Contact[] m_contacts;

	private Joint[] m_joints;

	private ContactListener m_listener;

	private Position[] m_positions;

	private Velocity[] m_velocities;

	internal Body[] m_bodies;

	internal int m_bodyCount;

	internal int m_contactCount;

	private int m_jointCount;
	private ContactSolver _solver;
	private readonly ContactImpulse _reportImpulse = new ContactImpulse();
	internal int JointCapacity => m_joints.Length;
	internal bool HasListener(ContactListener listener) => ReferenceEquals(m_listener, listener);
	internal void SetListener(ContactListener listener) => m_listener = listener;
	internal void EnsureCapacity(int bodyCapacity, int contactCapacity, int jointCapacity)
	{
		if (bodyCapacity > m_bodyCapacity)
		{
			m_bodyCapacity = bodyCapacity;
			m_bodies = new Body[bodyCapacity];
			m_velocities = new Velocity[bodyCapacity];
			m_positions = new Position[bodyCapacity];
		}
		if (contactCapacity > m_contactCapacity)
		{
			m_contactCapacity = contactCapacity;
			m_contacts = new Contact[contactCapacity];
		}
		if (jointCapacity > m_joints.Length)
		{
			m_joints = new Joint[jointCapacity];
		}
	}
	private ContactSolver Solver(ContactSolverDef def)
	{
		if (_solver == null) _solver = new ContactSolver(def);
		else _solver.Reset(def);
		return _solver;
	}

	public Island(int bodyCapacity, int contactCapacity, int jointCapacity, ContactListener listener)
	{
		m_bodyCapacity = bodyCapacity;
		m_contactCapacity = contactCapacity;
		m_listener = listener;
		m_bodies = new Body[bodyCapacity];
		m_contacts = new Contact[contactCapacity];
		m_joints = new Joint[jointCapacity];
		m_velocities = new Velocity[m_bodyCapacity];
		m_positions = new Position[m_bodyCapacity];
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Clear()
	{
		Array.Clear(m_bodies, 0, m_bodyCount);
		Array.Clear(m_contacts, 0, m_contactCount);
		Array.Clear(m_joints, 0, m_jointCount);
		m_bodyCount = 0;
		m_contactCount = 0;
		m_jointCount = 0;
	}

	internal void Solve(in TimeStep step, in Vector2d gravity, bool allowSleep)
	{
		double dt = step.dt;
		for (int i = 0; i < m_bodyCount; i++)
		{
			Body body = m_bodies[i];
			Vector2d c = body.m_sweep.c;
			double a = body.m_sweep.a;
			Vector2d linearVelocity = body.m_linearVelocity;
			double num = body.m_angularVelocity;
			body.m_sweep.c0 = body.m_sweep.c;
			body.m_sweep.a0 = body.m_sweep.a;
			if (body.m_type == BodyType.Dynamic)
			{
				linearVelocity += dt * body.m_invMass * (body.m_gravityScale * body.m_mass * gravity + body.m_force);
				num += dt * body.m_invI * body.m_torque;
				linearVelocity *= 1f / (1f + dt * body.m_linearDamping);
				num *= 1f / (1f + dt * body.m_angularDamping);
			}
			m_positions[i].c = c;
			m_positions[i].a = a;
			m_velocities[i].v = linearVelocity;
			m_velocities[i].w = num;
		}
		SolverData data = default;
		data.step = step;
		data.positions = m_positions;
		data.velocities = m_velocities;
		ContactSolverDef def = default(ContactSolverDef);
		def.step = step;
		def.contacts = m_contacts;
		def.count = m_contactCount;
		def.bodyCount = m_bodyCount;
		def.positions = m_positions;
		def.velocities = m_velocities;
		ContactSolver contactSolver = Solver(def);
		contactSolver.InitializeVelocityConstraints();
		if (step.warmStarting)
		{
			contactSolver.WarmStart();
		}
		for (int j = 0; j < m_jointCount; j++)
		{
			m_joints[j].InitVelocityConstraints(in data);
		}
		for (int k = 0; k < step.velocityIterations; k++)
		{
			for (int l = 0; l < m_jointCount; l++)
			{
				m_joints[l].SolveVelocityConstraints(in data);
			}
			contactSolver.SolveVelocityConstraints();
		}
		contactSolver.StoreImpulses();
		for (int m = 0; m < m_bodyCount; m++)
		{
			Vector2d c2 = m_positions[m].c;
			double a2 = m_positions[m].a;
			Vector2d v = m_velocities[m].v;
			double num2 = m_velocities[m].w;
			Vector2d vector = dt * v;
			if (Vector2d.Dot(vector, vector) > 4f)
			{
				double num3 = 2f / vector.Length();
				v *= num3;
			}
			double num4 = dt * num2;
			if (num4 * num4 > 2.4674013f)
			{
				double num5 = System.Math.PI / 2f / System.Math.Abs(num4);
				num2 *= num5;
			}
			c2 += dt * v;
			a2 += dt * num2;
			m_positions[m].c = c2;
			m_positions[m].a = a2;
			m_velocities[m].v = v;
			m_velocities[m].w = num2;
		}
		bool flag = false;
		for (int n = 0; n < step.positionIterations; n++)
		{
			bool flag2 = contactSolver.SolvePositionConstraints();
			bool flag3 = true;
			for (int num6 = 0; num6 < m_jointCount; num6++)
			{
				bool flag4 = m_joints[num6].SolvePositionConstraints(in data);
				flag3 = flag3 && flag4;
			}
			if (flag2 && flag3)
			{
				flag = true;
				break;
			}
		}
		for (int num7 = 0; num7 < m_bodyCount; num7++)
		{
			Body obj = m_bodies[num7];
			obj.m_sweep.c = m_positions[num7].c;
			obj.m_sweep.a = m_positions[num7].a;
			obj.m_linearVelocity = m_velocities[num7].v;
			obj.m_angularVelocity = m_velocities[num7].w;
			obj.SynchronizeTransform();
		}
		Report(contactSolver._velocityConstraints);
		if (!allowSleep)
		{
			return;
		}
		double num8 = double.MaxValue;
		for (int num9 = 0; num9 < m_bodyCount; num9++)
		{
			Body body2 = m_bodies[num9];
			if (body2.Type() != BodyType.Static)
			{
				if (!body2.HasFlag(BodyFlags.AutoSleep) || body2.m_angularVelocity * body2.m_angularVelocity > Box2D.NetStandard.Common.Settings.AngularSleepTolerance * Box2D.NetStandard.Common.Settings.AngularSleepTolerance || Vector2d.Dot(body2.m_linearVelocity, body2.m_linearVelocity) > 0.0001f)
				{
					body2.m_sleepTime = 0f;
					num8 = 0f;
				}
				else
				{
					body2.m_sleepTime += dt;
					num8 = System.Math.Min(num8, body2.m_sleepTime);
				}
			}
		}
		if (num8 >= 0.5f && flag)
		{
			for (int num10 = 0; num10 < m_bodyCount; num10++)
			{
				m_bodies[num10].SetAwake(flag: false);
			}
		}
	}

	internal void SolveTOI(in TimeStep subStep, int toiIndexA, int toiIndexB)
	{
		for (int i = 0; i < m_bodyCount; i++)
		{
			Body body = m_bodies[i];
			m_positions[i].c = body.m_sweep.c;
			m_positions[i].a = body.m_sweep.a;
			m_velocities[i].v = body.m_linearVelocity;
			m_velocities[i].w = body.m_angularVelocity;
		}
		ContactSolver contactSolver = Solver(new ContactSolverDef
		{
			contacts = m_contacts,
			count = m_contactCount,
			bodyCount = m_bodyCount,
			step = subStep,
			positions = m_positions,
			velocities = m_velocities
		});
		Body toiBodyA = m_bodies[toiIndexA];
		Body toiBodyB = m_bodies[toiIndexB];
		contactSolver.SolveTOIPositionLoop(
			toiIndexA,
			toiIndexB,
			toiBodyA.m_invMass != 0.0 || toiBodyA.m_invI != 0.0,
			toiBodyB.m_invMass != 0.0 || toiBodyB.m_invI != 0.0,
			toiBodyA.m_invMass,
			toiBodyA.m_invI,
			in toiBodyA.m_sweep.localCenter,
			toiBodyB.m_invMass,
			toiBodyB.m_invI,
			in toiBodyB.m_sweep.localCenter,
			subStep.positionIterations);
		m_bodies[toiIndexA].m_sweep.c0 = m_positions[toiIndexA].c;
		m_bodies[toiIndexA].m_sweep.a0 = m_positions[toiIndexA].a;
		m_bodies[toiIndexB].m_sweep.c0 = m_positions[toiIndexB].c;
		m_bodies[toiIndexB].m_sweep.a0 = m_positions[toiIndexB].a;
		contactSolver.InitializeVelocityConstraints();
		for (int k = 0; k < subStep.velocityIterations; k++)
		{
			contactSolver.SolveVelocityConstraints();
		}
		double dt = subStep.dt;
		for (int l = 0; l < m_bodyCount; l++)
		{
			Vector2d c = m_positions[l].c;
			double a = m_positions[l].a;
			Vector2d v = m_velocities[l].v;
			double num = m_velocities[l].w;
			Vector2d vector = dt * v;
			if (Vector2d.Dot(vector, vector) > 4f)
			{
				double num2 = 2f / vector.Length();
				v *= num2;
			}
			double num3 = dt * num;
			if (num3 * num3 > 2.4674013f)
			{
				double num4 = System.Math.PI / 2f / System.Math.Abs(num3);
				num *= num4;
			}
			c += dt * v;
			a += dt * num;
			m_positions[l].c = c;
			m_positions[l].a = a;
			m_velocities[l].v = v;
			m_velocities[l].w = num;
			Body obj = m_bodies[l];
			obj.m_sweep.c = c;
			obj.m_sweep.a = a;
			obj.m_linearVelocity = v;
			obj.m_angularVelocity = num;
			obj.SynchronizeTransform();
		}
		Report(contactSolver._velocityConstraints);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Add(Body body)
	{
		body.m_islandIndex = m_bodyCount;
		m_bodies[m_bodyCount++] = body;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Add(Contact contact)
	{
		m_contacts[m_contactCount++] = contact;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void Add(Joint joint)
	{
		m_joints[m_jointCount++] = joint;
	}

	public void Report(ContactVelocityConstraint[] constraints)
	{
		if (m_listener == null || !m_listener.WantsPostSolve)
		{
			return;
		}
		bool markRetained = !m_listener.TransientManifold;
		ContactImpulse impulse = _reportImpulse;
		for (int i = 0; i < m_contactCount; i++)
		{
			Contact contact = m_contacts[i];
			ref ContactVelocityConstraint contactVelocityConstraint = ref constraints[i];
			int pointCount = contactVelocityConstraint.pointCount;
			for (int j = 0; j < pointCount; j++)
			{
				impulse.normalImpulses[j] = contactVelocityConstraint.points[j].normalImpulse;
				impulse.tangentImpulses[j] = contactVelocityConstraint.points[j].tangentImpulse;
			}
			for (int j = pointCount; j < 2; j++)
			{
				impulse.normalImpulses[j] = 0.0;
				impulse.tangentImpulses[j] = 0.0;
			}
			if (markRetained)
			{
				contact.MarkManifoldRetained();
			}
			m_listener.PostSolve(in contact, in impulse);
		}
	}
}
