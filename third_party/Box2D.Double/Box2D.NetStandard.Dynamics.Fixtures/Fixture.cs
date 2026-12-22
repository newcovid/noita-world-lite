using System;
using System.Diagnostics;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.World;

namespace Box2D.NetStandard.Dynamics.Fixtures;

[DebuggerDisplay("Fixture of {m_body.UserData}")]
public partial class Fixture
{
	private static int s_nextProxyKey;

	internal readonly int m_proxyKey = System.Threading.Interlocked.Increment(ref s_nextProxyKey);

	internal Body m_body;

	internal double m_density;

	internal Filter m_filter;

	public double m_frictionPrecise;

	internal Fixture m_next;

	internal Fixture m_prev;

	internal int m_contactCount;

	internal Vector2d m_localBoundCenter;

	internal double m_localBoundRadius;

	internal FixtureProxy[] m_proxies;

	internal int m_proxyCount;

	internal double m_restitution;

	public Shape Shape
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	private bool Sensor
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		set; }

	public Filter FilterData
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_filter;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			m_filter = value;
			Refilter();
		}
	}

	public Body Body
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_body;
		}
	}

	public Fixture Next
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_next;
		}
	}

	public double DensityPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_density;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			m_density = value;
		}
	}

	public double RestitutionPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_restitution;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			m_restitution = value;
		}
	}

	public object UserData
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get;
		private set; }

	internal Fixture()
	{
		UserData = null;
		m_proxyCount = 0;
		m_density = 0f;
	}

	public void Create(Body body, FixtureDef def)
	{
		if (def.shape == null)
		{
			throw new ArgumentNullException("def.shape");
		}
		UserData = def.userData;
		m_frictionPrecise = def.friction;
		m_restitution = def.restitution;
		m_body = body;
		m_next = null;
		m_prev = null;
		m_contactCount = 0;
		m_filter = def.filter;
		Sensor = def.isSensor;
		Shape = def.shape.Clone();
		if (Shape is PolygonShape poly)
		{
			Vector2d center = poly.m_centroid;
			double maxDistSq = 0.0;
			int vc = poly.m_count;
			for (int vi = 0; vi < vc; vi++)
			{
				double d2 = Vector2d.DistanceSquared(center, poly.m_vertices[vi]);
				if (d2 > maxDistSq) maxDistSq = d2;
			}
			m_localBoundCenter = center;
			m_localBoundRadius = System.Math.Sqrt(maxDistSq) + poly.m_radius;
		}
		else if (Shape is CircleShape circle)
		{
			m_localBoundCenter = circle.m_p;
			m_localBoundRadius = circle.m_radius;
		}
		else if (Shape is EdgeShape edge)
		{
			m_localBoundCenter = 0.5 * (edge.m_vertex1 + edge.m_vertex2);
			m_localBoundRadius = 0.5 * Vector2d.Distance(edge.m_vertex1, edge.m_vertex2) + edge.m_radius;
		}
		else
		{
			m_localBoundCenter = default;
			m_localBoundRadius = double.PositiveInfinity;
		}
		int childCount = Shape.GetChildCount();
		m_proxies = new FixtureProxy[childCount];
		for (int i = 0; i < childCount; i++)
		{
			m_proxies[i] = new FixtureProxy();
		}
		m_proxyCount = 0;
		m_density = def.density;
	}

	internal void CreateProxies(BroadPhase broadPhase, in Transform xf)
	{
		bool isDynamic = m_body != null && m_body.m_type == BodyType.Dynamic;
		m_proxyCount = Shape.GetChildCount();
		for (int i = 0; i < m_proxyCount; i++)
		{
			FixtureProxy fixtureProxy = m_proxies[i];
			Shape.ComputeAABB(out fixtureProxy.aabb, in xf, i);
			fixtureProxy.proxyId = broadPhase.CreateProxy(in fixtureProxy.aabb, fixtureProxy, isDynamic);
			fixtureProxy.fixture = this;
			fixtureProxy.childIndex = i;
		}
	}

	internal void DestroyProxies(BroadPhase broadPhase)
	{
		for (int i = 0; i < m_proxyCount; i++)
		{
			FixtureProxy fixtureProxy = m_proxies[i];
			broadPhase.DestroyProxy(fixtureProxy.proxyId);
			fixtureProxy.proxyId = -1;
		}
		m_proxyCount = 0;
	}

	internal void Synchronize(BroadPhase broadPhase, in Transform transform1, in Transform transform2)
	{
		if (m_proxyCount != 0)
		{
			for (int i = 0; i < m_proxyCount; i++)
			{
				FixtureProxy fixtureProxy = m_proxies[i];
				Shape.ComputeAABB(out var aabb, in transform1, fixtureProxy.childIndex);
				Shape.ComputeAABB(out var aabb2, in transform2, fixtureProxy.childIndex);
				fixtureProxy.aabb = AABB.Combine(in aabb, in aabb2);
				Vector2d displacement = aabb2.GetCenter() - aabb.GetCenter();
				broadPhase.MoveProxy(fixtureProxy.proxyId, in fixtureProxy.aabb, in displacement);
			}
		}
	}

	private void SetFilterData(in Filter filter)
	{
		m_filter = filter;
		Refilter();
	}

	public void Refilter()
	{
		if (m_body == null)
		{
			return;
		}
		for (ContactEdge contactEdge = m_body.GetContactList(); contactEdge != null; contactEdge = contactEdge.next)
		{
			Contact contact = contactEdge.contact;
			Fixture fixtureA = contact.GetFixtureA();
			Fixture fixtureB = contact.GetFixtureB();
			if (fixtureA == this || fixtureB == this)
			{
				contact.FlagForFiltering();
			}
		}
		Box2D.NetStandard.Dynamics.World.World world = m_body.GetWorld();
		if (world != null)
		{
			BroadPhase broadPhase = world.m_contactManager.m_broadPhase;
			for (int i = 0; i < m_proxyCount; i++)
			{
				broadPhase.TouchProxy(m_proxies[i].proxyId);
			}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsSensor()
	{
		return Sensor;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private Filter GetFilterData()
	{
		return m_filter;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Body GetBody()
	{
		return Body;
	}

	public Fixture GetNext()
	{
		return m_next;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TestPoint(in Vector2d p)
	{
		return Shape.TestPoint(m_body.GetTransform(), in p);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool RayCast(out RayCastOutput output, in RayCastInput input, int childIndex)
	{
		return Shape.RayCast(out output, in input, m_body.GetTransform(), childIndex);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void GetMassData(out MassData massData)
	{
		Shape.ComputeMass(out massData, m_density);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public AABB GetAABB(int childIndex)
	{
		return m_proxies[childIndex].aabb;
	}
}
