using System;
using System.Diagnostics;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Bodies;

[DebuggerDisplay("{UserData}")]
public partial class Body
{
	private readonly Box2D.NetStandard.Dynamics.World.World m_world;

	internal double m_angularDamping;

	internal double m_angularVelocity;

	internal ContactEdge m_contactList;

	internal int m_fixtureCount;

	internal Fixture m_fixtureList;

	private BodyFlags m_flags;

	internal Vector2d m_force;

	internal double m_gravityScale;

	private double m_I;

	internal double m_invI;

	internal double m_invMass;

	internal int m_islandIndex;

	internal JointEdge m_jointList;

	internal double m_linearDamping;

	internal Vector2d m_linearVelocity;

	internal double m_mass;

	internal Body m_next;

	internal Body m_prev;

	internal double m_sleepTime;

	internal int m_toiIteration;

	internal int m_toiCount;

	internal Sweep m_sweep;

	internal double m_torque;

	internal BodyType m_type;

	internal Transform m_xf;

	public Transform Transform
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_xf;
		}
	}

	public Vector2d Position
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_xf.p;
		}
	}

	public object UserData
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	public int LastToiIteration
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => m_toiIteration;
	}

	public int LastToiCount
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get => m_toiCount;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ResetToiIteration()
	{
		m_toiIteration = 0;
		m_toiCount = 0;
	}

	private Body()
	{
	}

	private Body(in BodyDef bd, Box2D.NetStandard.Dynamics.World.World world)
	{
	}

	internal Body(BodyDef bd, Box2D.NetStandard.Dynamics.World.World world)
	{
		m_flags = (BodyFlags)0;
		if (bd.bullet)
		{
			SetFlag(BodyFlags.Bullet);
		}
		if (bd.fixedRotation)
		{
			SetFlag(BodyFlags.FixedRotation);
		}
		if (bd.allowSleep)
		{
			SetFlag(BodyFlags.AutoSleep);
		}
		if (bd.awake && bd.type != BodyType.Static)
		{
			SetFlag(BodyFlags.Awake);
		}
		if (bd.enabled)
		{
			SetFlag(BodyFlags.Enabled);
		}
		m_world = world;
		m_xf.p = bd.position;
		m_xf.q = Matrex.CreateRotation(bd.angle);
		m_sweep.localCenter = Vector2d.Zero;
		m_sweep.c0 = m_xf.p;
		m_sweep.c = m_xf.p;
		m_sweep.a0 = bd.angle;
		m_sweep.a = bd.angle;
		m_sweep.alpha0 = 0f;
		m_jointList = null;
		m_contactList = null;
		m_prev = null;
		m_next = null;
		m_linearVelocity = bd.linearVelocity;
		m_angularVelocity = bd.angularVelocity;
		m_linearDamping = bd.linearDamping;
		m_angularDamping = bd.angularDamping;
		m_gravityScale = bd.gravityScale;
		m_force = Vector2d.Zero;
		m_torque = 0f;
		m_sleepTime = 0f;
		m_type = bd.type;
		m_mass = 0f;
		m_invMass = 0f;
		m_I = 0f;
		m_invI = 0f;
		UserData = bd.userData;
		m_fixtureList = null;
		m_fixtureCount = 0;
	}

	public Fixture CreateFixture(in FixtureDef def)
	{
		if (m_world.IsLocked())
		{
			throw new Box2DException("Cannot create fixtures in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		Fixture fixture = new Fixture();
		fixture.Create(this, def);
		if (HasFlag(BodyFlags.Enabled))
		{
			BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
			fixture.CreateProxies(broadPhase, in m_xf);
		}
		fixture.m_prev = null;
		fixture.m_next = m_fixtureList;
		if (m_fixtureList != null)
		{
			m_fixtureList.m_prev = fixture;
		}
		m_fixtureList = fixture;
		m_fixtureCount++;
		fixture.m_body = this;
		if (fixture.m_density > 0f)
		{
			ResetMassData();
		}
		m_world.m_newContacts = true;
		return fixture;
	}

	public Fixture CreateFixture(in Shape shape, double density = 0f)
	{
		FixtureDef def = new FixtureDef();
		def.shape = shape;
		def.density = density;
		return CreateFixture(in def);
	}

	public void DestroyFixture(Fixture fixture)
	{
		if (fixture == null)
		{
			return;
		}
		if (m_world.IsLocked())
		{
			throw new Box2DException("Cannot destroy fixtures in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		if (fixture.m_body != this)
		{
			throw new ArgumentException("Fixture does not belong to this Body.", "fixture");
		}
		if (fixture.m_prev != null)
		{
			fixture.m_prev.m_next = fixture.m_next;
		}
		else
		{
			m_fixtureList = fixture.m_next;
		}
		if (fixture.m_next != null)
		{
			fixture.m_next.m_prev = fixture.m_prev;
		}
		double density = fixture.m_density;
		if (fixture.m_contactCount > 0)
		{
			ContactEdge contactEdge = m_contactList;
			while (contactEdge != null && fixture.m_contactCount > 0)
			{
				Contact contact = contactEdge.contact;
				contactEdge = contactEdge.next;
				Fixture fixtureA = contact.GetFixtureA();
				Fixture fixtureB = contact.GetFixtureB();
				if (fixture == fixtureA || fixture == fixtureB)
				{
					m_world.m_contactManager.Destroy(contact);
				}
			}
		}
		if (HasFlag(BodyFlags.Enabled))
		{
			BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
			fixture.DestroyProxies(broadPhase);
		}
		fixture.m_body = null;
		fixture.m_prev = null;
		fixture.m_next = null;
		m_fixtureCount--;
		if (density > 0f)
		{
			ResetMassData();
		}
	}

	public void SetTransform(in Vector2d position, double angle)
	{
		if (!m_world.IsLocked())
		{
			m_xf.q = Matrex.CreateRotation(angle);
			m_xf.p = position;
			m_sweep.c = Box2D.NetStandard.Common.Math.Mul(m_xf, m_sweep.localCenter);
			m_sweep.a = angle;
			m_sweep.c0 = m_sweep.c;
			m_sweep.a0 = angle;
			BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
			for (Fixture fixture = m_fixtureList; fixture != null; fixture = fixture.m_next)
			{
				fixture.Synchronize(broadPhase, in m_xf, in m_xf);
			}
			m_world.m_newContacts = true;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Transform GetTransform()
	{
		return m_xf;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetPositionPrecise()
	{
		return m_xf.p;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetAnglePrecise()
	{
		return m_sweep.a;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetWorldCenterPrecise()
	{
		return m_sweep.c;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLocalCenterPrecise()
	{
		return m_sweep.localCenter;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetLinearVelocity(in Vector2d v)
	{
		if (m_type != BodyType.Static)
		{
			if (Vector2d.Dot(v, v) > 0f)
			{
				SetAwake(flag: true);
			}
			m_linearVelocity = v;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLinearVelocityPrecise()
	{
		return m_linearVelocity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetAngularVelocity(double omega)
	{
		if (m_type != BodyType.Static)
		{
			if (omega * omega > 0f)
			{
				SetAwake(flag: true);
			}
			m_angularVelocity = omega;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetAngularVelocityPrecise()
	{
		return m_angularVelocity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyForce(in Vector2d force, in Vector2d point, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_force += force;
				m_torque += Vectex.Cross(point - m_sweep.c, force);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyForceToCenter(in Vector2d force, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_force += force;
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyTorque(double torque, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_torque += torque;
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyLinearImpulse(in Vector2d impulse, in Vector2d point, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_linearVelocity += m_invMass * impulse;
				m_torque += m_invI * Vectex.Cross(point - m_sweep.c, impulse);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyLinearImpulseToCenter(in Vector2d impulse, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_linearVelocity += m_invMass * impulse;
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ApplyAngularImpulse(double impulse, bool wake = true)
	{
		if (m_type == BodyType.Dynamic)
		{
			if (wake && !HasFlag(BodyFlags.Awake))
			{
				SetAwake(flag: true);
			}
			if (HasFlag(BodyFlags.Awake))
			{
				m_angularVelocity += m_invI * impulse;
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetMassPrecise()
	{
		return m_mass;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetInertiaPrecise()
	{
		return m_I + m_mass * Vector2d.Dot(m_sweep.localCenter, m_sweep.localCenter);
	}

	public void GetMassData(out MassData data)
	{
		data.mass = m_mass;
		data.I = m_I + m_mass * Vector2d.Dot(m_sweep.localCenter, m_sweep.localCenter);
		data.center = m_sweep.localCenter;
	}

	public void SetMassData(in MassData massData)
	{
		if (!m_world.IsLocked() && m_type == BodyType.Dynamic)
		{
			m_invMass = 0f;
			m_I = 0f;
			m_invI = 0f;
			m_mass = massData.mass;
			if (m_mass <= 0f)
			{
				m_mass = 1f;
			}
			m_invMass = 1f / m_mass;
			if (massData.I > 0f && !HasFlag(BodyFlags.FixedRotation))
			{
				m_I = massData.I - m_mass * Vector2d.Dot(massData.center, massData.center);
				m_invI = 1f / m_I;
			}
			Vector2d c = m_sweep.c;
			m_sweep.localCenter = massData.center;
			m_sweep.c0 = (m_sweep.c = Box2D.NetStandard.Common.Math.Mul(m_xf, m_sweep.localCenter));
			m_linearVelocity += Vectex.Cross(m_angularVelocity, m_sweep.c - c);
		}
	}

	public void ResetMassData()
	{
		m_mass = 0f;
		m_invMass = 0f;
		m_I = 0f;
		m_invI = 0f;
		m_sweep.localCenter = Vector2d.Zero;
		if (m_type == BodyType.Static || m_type == BodyType.Kinematic)
		{
			m_sweep.c0 = m_xf.p;
			m_sweep.c = m_xf.p;
			m_sweep.a0 = m_sweep.a;
			return;
		}
		Vector2d zero = Vector2d.Zero;
		for (Fixture fixture = m_fixtureList; fixture != null; fixture = fixture.m_next)
		{
			if (fixture.m_density != 0f)
			{
				fixture.GetMassData(out var massData);
				m_mass += massData.mass;
				zero += massData.mass * massData.center;
				m_I += massData.I;
			}
		}
		if (m_mass > 0f)
		{
			m_invMass = 1f / m_mass;
			zero *= m_invMass;
		}
		if (m_I > 0f && !HasFlag(BodyFlags.FixedRotation))
		{
			m_I -= m_mass * Vector2d.Dot(zero, zero);
			m_invI = 1f / m_I;
		}
		else
		{
			m_I = 0f;
			m_invI = 0f;
		}
		Vector2d c = m_sweep.c;
		m_sweep.localCenter = zero;
		m_sweep.c0 = (m_sweep.c = Box2D.NetStandard.Common.Math.Mul(m_xf, m_sweep.localCenter));
		m_linearVelocity += Vectex.Cross(m_angularVelocity, m_sweep.c - c);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetWorldPointPrecise(in Vector2d localPoint)
	{
		return Box2D.NetStandard.Common.Math.Mul(m_xf, localPoint);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetWorldVectorPrecise(in Vector2d localVector)
	{
		return Vector2d.Transform(localVector, m_xf.q);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLocalPointPrecise(in Vector2d worldPoint)
	{
		return Box2D.NetStandard.Common.Math.MulT(m_xf, worldPoint);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLocalVectorPrecise(in Vector2d worldVector)
	{
		return Box2D.NetStandard.Common.Math.MulT(m_xf.q, worldVector);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLinearVelocityFromWorldPointPrecise(in Vector2d worldPoint)
	{
		return m_linearVelocity + Vectex.Cross(m_angularVelocity, worldPoint - m_sweep.c);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetLinearVelocityFromLocalPointPrecise(in Vector2d localPoint)
	{
		return GetLinearVelocityFromWorldPointPrecise(GetWorldPointPrecise(in localPoint));
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetLinearDampingPrecise()
	{
		return m_linearDamping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetLinearDampling(double linearDamping)
	{
		m_linearDamping = linearDamping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetAngularDampingPrecise()
	{
		return m_angularDamping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetAngularDamping(double angularDamping)
	{
		m_angularDamping = angularDamping;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetGravityScalePrecise()
	{
		return m_gravityScale;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetGravityScale(double scale)
	{
		m_gravityScale = scale;
	}

	public void SetType(BodyType type)
	{
		if (m_world.IsLocked() || m_type == type)
		{
			return;
		}
		m_type = type;
		ResetMassData();
		if (m_type == BodyType.Static)
		{
			m_linearVelocity = Vector2d.Zero;
			m_angularVelocity = 0f;
			m_sweep.a0 = m_sweep.a;
			m_sweep.c0 = m_sweep.c;
			m_flags &= ~BodyFlags.Awake;
			m_toiIteration = 0;
			m_toiCount = 0;
			SynchronizeFixtures();
		}
		SetAwake(flag: true);
		m_force = Vector2d.Zero;
		m_torque = 0f;
		ContactEdge contactEdge = m_contactList;
		while (contactEdge != null)
		{
			ContactEdge contactEdge2 = contactEdge;
			contactEdge = contactEdge.next;
			m_world.m_contactManager.Destroy(contactEdge2.contact);
		}
		m_contactList = null;
		BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
		bool isDynamic = m_type == BodyType.Dynamic;
		for (Fixture fixture = m_fixtureList; fixture != null; fixture = fixture.m_next)
		{
			int proxyCount = fixture.m_proxyCount;
			for (int i = 0; i < proxyCount; i++)
			{
				int proxyId = fixture.m_proxies[i].proxyId;
				broadPhase.SetDynamic(proxyId, isDynamic);
				broadPhase.TouchProxy(proxyId);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public BodyType Type()
	{
		return m_type;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SetFlag(BodyFlags flag)
	{
		m_flags |= flag;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void UnsetFlag(BodyFlags flag)
	{
		m_flags &= ~flag;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetBullet(bool flag)
	{
		if (flag)
		{
			SetFlag(BodyFlags.Bullet);
		}
		else
		{
			UnsetFlag(BodyFlags.Bullet);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsBullet()
	{
		return HasFlag(BodyFlags.Bullet);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetSleepingAllowed(bool flag)
	{
		if (flag)
		{
			SetFlag(BodyFlags.AutoSleep);
			return;
		}
		UnsetFlag(BodyFlags.AutoSleep);
		SetAwake(flag: true);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsSleepingAllowed()
	{
		return HasFlag(BodyFlags.AutoSleep);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetAwake(bool flag)
	{
		if (m_type != BodyType.Static)
		{
			if (flag)
			{
				bool wasAwake = HasFlag(BodyFlags.Awake);
				SetFlag(BodyFlags.Awake);
				m_sleepTime = 0f;
				if (!wasAwake && m_world != null && m_world._inSolveToi)
				{
					m_world.OnBodyAwakenedInToi(this);
				}
				return;
			}
			UnsetFlag(BodyFlags.Awake);
			m_sleepTime = 0f;
			m_linearVelocity = Vector2d.Zero;
			m_angularVelocity = 0f;
			m_force = Vector2d.Zero;
			m_torque = 0f;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsAwake()
	{
		return HasFlag(BodyFlags.Awake);
	}

	public void SetEnabled(bool flag)
	{
		if (flag == IsEnabled())
		{
			return;
		}
		if (flag)
		{
			SetFlag(BodyFlags.Enabled);
			BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
			for (Fixture fixture = m_fixtureList; fixture != null; fixture = fixture.m_next)
			{
				fixture.CreateProxies(broadPhase, in m_xf);
			}
			m_world.m_newContacts = true;
			return;
		}
		UnsetFlag(BodyFlags.Enabled);
		BroadPhase broadPhase2 = m_world.m_contactManager.m_broadPhase;
		for (Fixture fixture2 = m_fixtureList; fixture2 != null; fixture2 = fixture2.m_next)
		{
			fixture2.DestroyProxies(broadPhase2);
		}
		ContactEdge contactEdge = m_contactList;
		while (contactEdge != null)
		{
			ContactEdge contactEdge2 = contactEdge;
			contactEdge = contactEdge.next;
			m_world.m_contactManager.Destroy(contactEdge2.contact);
		}
		m_contactList = null;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsEnabled()
	{
		return HasFlag(BodyFlags.Enabled);
	}

	public void SetFixedRotation(bool flag)
	{
		if (flag != HasFlag(BodyFlags.FixedRotation))
		{
			if (flag)
			{
				SetFlag(BodyFlags.FixedRotation);
			}
			else
			{
				UnsetFlag(BodyFlags.FixedRotation);
			}
			m_angularVelocity = 0f;
			ResetMassData();
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsFixedRotation()
	{
		return HasFlag(BodyFlags.FixedRotation);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Fixture GetFixtureList()
	{
		return m_fixtureList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public JointEdge GetJointList()
	{
		return m_jointList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public ContactEdge GetContactList()
	{
		return m_contactList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Body GetNext()
	{
		return m_next;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public T GetUserData<T>()
	{
		return (T)UserData;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetUserData(object data)
	{
		UserData = data;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Box2D.NetStandard.Dynamics.World.World GetWorld()
	{
		return m_world;
	}

	public void Dump()
	{
	}

	internal void SynchronizeFixtures()
	{
		BroadPhase broadPhase = m_world.m_contactManager.m_broadPhase;
		if (IsAwake())
		{
			Transform transform = default(Transform);
			transform.q = Matrex.CreateRotation(m_sweep.a0);
			transform.p = m_sweep.c0 - Vector2d.Transform(m_sweep.localCenter, transform.q);
			for (Fixture fixture = m_fixtureList; fixture != null; fixture = fixture.m_next)
			{
				fixture.Synchronize(broadPhase, in transform, in m_xf);
			}
		}
		else
		{
			for (Fixture fixture2 = m_fixtureList; fixture2 != null; fixture2 = fixture2.m_next)
			{
				fixture2.Synchronize(broadPhase, in m_xf, in m_xf);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void SynchronizeTransform()
	{
		m_xf.q = Matrex.CreateRotation(m_sweep.a);
		m_xf.p = m_sweep.c - Vector2d.Transform(m_sweep.localCenter, m_xf.q);
	}

	internal bool ShouldCollide(in Body other)
	{
		if (m_type != BodyType.Dynamic && other.m_type != BodyType.Dynamic)
		{
			return false;
		}
		for (JointEdge jointEdge = m_jointList; jointEdge != null; jointEdge = jointEdge.next)
		{
			if (jointEdge.other == other && !jointEdge.joint.m_collideConnected)
			{
				return false;
			}
		}
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void Advance(double alpha)
	{
		m_sweep.Advance(alpha);
		m_sweep.c = m_sweep.c0;
		m_sweep.a = m_sweep.a0;
		m_xf.q = Matrex.CreateRotation(m_sweep.a);
		m_xf.p = m_sweep.c - Vector2d.Transform(m_sweep.localCenter, m_xf.q);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool HasFlag(BodyFlags flag)
	{
		return (m_flags & flag) == flag;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool IsConnected(Body other)
	{
		for (JointEdge jointEdge = m_jointList; jointEdge != null; jointEdge = jointEdge.next)
		{
			if (jointEdge.other == other)
			{
				return !jointEdge.joint.m_collideConnected;
			}
		}
		return false;
	}
}
