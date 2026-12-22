using System;
using System.Collections.Generic;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.World.Callbacks;

namespace Box2D.NetStandard.Dynamics.Contacts;

public abstract class Contact
{
	private const byte CircleCircle = 0;

	private const byte CircleEdge = 1;

	private const byte CirclePolygon = 2;

	private const byte CircleChain = 3;

	private const byte EdgeCircle = 4;

	private const byte EdgeEdge = 5;

	private const byte EdgePolygon = 6;

	private const byte EdgeChain = 7;

	private const byte PolygonCircle = 8;

	private const byte PolygonEdge = 9;

	private const byte PolygonPolygon = 10;

	private const byte PolygonChain = 11;

	private const byte ChainCircle = 12;

	private const byte ChainEdge = 13;

	private const byte ChainPolygon = 14;

	private const byte ChainChain = 15;

	private const int MaxPoolPerKind = 16384;

	[ThreadStatic]
	private static Stack<Contact>[] t_pools;

	internal byte m_poolKind = 255;

	internal long m_listOrder;

	internal int m_toiDirtyEpoch;

	internal int m_toiHeapIndex = -1;

	internal bool m_inWorld;

	internal Fixture m_fixtureA;

	internal Fixture m_fixtureB;

	private int m_indexA;

	private int m_indexB;

	internal readonly ContactEdge m_nodeA;

	internal readonly ContactEdge m_nodeB;

	internal CollisionFlags m_flags;

	internal double m_frictionPrecise;

	internal Manifold m_manifold = new Manifold();
	private Manifold _spareManifold;
	private bool _currentManifoldRetained;

	internal Contact m_next;

	internal Contact m_prev;

	internal double m_restitution;

	internal double m_tangentSpeed;

	internal double m_toi;

	internal int m_toiCount;

	internal Manifold Manifold
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_manifold;
		}
	}

	public Manifold CurrentManifold
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_manifold;
		}
	}

	public bool Enabled
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return IsEnabled();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetEnabled(value);
		}
	}

	public bool Touching
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return IsTouching();
		}
	}

	public Contact Next
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetNext();
		}
	}

	public Fixture FixtureA
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_fixtureA;
		}
	}

	public Fixture FixtureB
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_fixtureB;
		}
	}

	public double Friction
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetFriction();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetFriction(value);
		}
	}

	public double RestitutionPrecise
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetRestitution();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetRestitution(value);
		}
	}

	public double TangentSpeed
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetTangentSpeed();
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			SetTangentSpeed(value);
		}
	}

	public int ChildIndexA
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetChildIndexA();
		}
	}

	public int ChildIndexB
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return GetChildIndexB();
		}
	}

	public Contact(Fixture fA, int indexA, Fixture fB, int indexB)
	{
		m_nodeA = new ContactEdge();
		m_nodeB = new ContactEdge();
		InitBase(fA, indexA, fB, indexB);
	}

	private void InitBase(Fixture fA, int indexA, Fixture fB, int indexB)
	{
		m_flags = CollisionFlags.Enabled;
		m_fixtureA = fA;
		m_fixtureB = fB;
		m_indexA = indexA;
		m_indexB = indexB;
		if (!_currentManifoldRetained)
		{
			m_manifold.Reset();
		}
		else
		{
			m_manifold = new Manifold();
			_spareManifold = null;
			_currentManifoldRetained = false;
		}
		m_prev = null;
		m_next = null;
		m_nodeA.contact = null;
		m_nodeA.other = null;
		m_nodeA.prev = null;
		m_nodeA.next = null;
		m_nodeB.contact = null;
		m_nodeB.other = null;
		m_nodeB.prev = null;
		m_nodeB.next = null;
		m_toiCount = 0;
		m_toi = 0.0;
		m_listOrder = 0;
		m_toiDirtyEpoch = 0;
		m_toiHeapIndex = -1;
		m_inWorld = false;
		m_frictionPrecise = Settings.MixFriction(m_fixtureA.m_frictionPrecise, m_fixtureB.m_frictionPrecise);
		m_restitution = Settings.MixRestitution(m_fixtureA.RestitutionPrecise, m_fixtureB.RestitutionPrecise);
		m_tangentSpeed = 0f;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void MarkManifoldRetained()
	{
		_currentManifoldRetained = true;
		_spareManifold = null;
	}

	internal void Reset(Fixture fA, int indexA, Fixture fB, int indexB)
	{
		InitBase(fA, indexA, fB, indexB);
		ResetShapeCache();
	}

	protected virtual void ResetShapeCache()
	{
	}

	protected virtual void ClearShapeCache()
	{
	}

	private static Contact Rent(byte kind, Fixture fA, int indexA, Fixture fB, int indexB)
	{
		Stack<Contact>[] pools = t_pools;
		if (pools != null)
		{
			Stack<Contact> stack = pools[kind];
			if (stack != null && stack.TryPop(out Contact pooled))
			{
				pooled.Reset(fA, indexA, fB, indexB);
				return pooled;
			}
		}
		Contact created = kind switch
		{
			0 => new CircleContact(fA, indexA, fB, indexB),
			1 => new EdgeAndCircleContact(fA, indexA, fB, indexB),
			2 => new PolyAndCircleContact(fA, indexA, fB, indexB),
			3 => new ChainAndCircleContact(fA, indexA, fB, indexB),
			4 => new EdgeAndPolygonContact(fA, indexA, fB, indexB),
			5 => new PolygonContact(fA, indexA, fB, indexB),
			6 => new ChainAndPolygonContact(fA, indexA, fB, indexB),
			_ => null
		};
		if (created != null)
		{
			created.m_poolKind = kind;
		}
		return created;
	}

	internal static void Return(Contact c)
	{
		byte kind = c.m_poolKind;
		if (kind > 6)
		{
			return;
		}
		c.m_inWorld = false;
		c.m_toiDirtyEpoch = 0;
		c.m_toiHeapIndex = -1;
		c.m_fixtureA = null;
		c.m_fixtureB = null;
		c.m_prev = null;
		c.m_next = null;
		c.m_nodeA.contact = null;
		c.m_nodeA.other = null;
		c.m_nodeA.prev = null;
		c.m_nodeA.next = null;
		c.m_nodeB.contact = null;
		c.m_nodeB.other = null;
		c.m_nodeB.prev = null;
		c.m_nodeB.next = null;
		c.ClearShapeCache();
		Stack<Contact>[] pools = (t_pools ??= new Stack<Contact>[7]);
		Stack<Contact> stack = (pools[kind] ??= new Stack<Contact>(64));
		if (stack.Count < MaxPoolPerKind)
		{
			stack.Push(c);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal Manifold GetManifold()
	{
		return m_manifold;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal void GetWorldManifold(out WorldManifold worldManifold)
	{
		Body body = m_fixtureA.Body;
		Body body2 = m_fixtureB.Body;
		Shape shape = m_fixtureA.Shape;
		Shape shape2 = m_fixtureB.Shape;
		worldManifold = default;
		worldManifold.Initialize(m_manifold, body.GetTransform(), shape.m_radius, body2.GetTransform(), shape2.m_radius);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool TryGetWorldManifoldPoint0(out Vector2d point)
	{
		Body body = m_fixtureA.Body;
		Body body2 = m_fixtureB.Body;
		Shape shape = m_fixtureA.Shape;
		Shape shape2 = m_fixtureB.Shape;
		return WorldManifold.TryComputePoint0(m_manifold, in body.m_xf, shape.m_radius, in body2.m_xf, shape2.m_radius, out point);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetWorldManifoldData(out Vector2d normal, out Vector2d point0, out double separation0, out Vector2d point1, out double separation1)
	{
		int count = m_manifold.pointCount;
		if (count == 0)
		{
			normal = default;
			point0 = default;
			separation0 = 0.0;
			point1 = default;
			separation1 = 0.0;
			return 0;
		}
		GetWorldManifold(out WorldManifold wm);
		normal = wm.normal;
		point0 = wm.points[0];
		separation0 = wm.separations[0];
		point1 = wm.points[1];
		separation1 = wm.separations[1];
		return count;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetEnabled(bool flag)
	{
		if (flag)
		{
			m_flags |= CollisionFlags.Enabled;
		}
		else
		{
			m_flags &= ~CollisionFlags.Enabled;
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsEnabled()
	{
		return (m_flags & CollisionFlags.Enabled) == CollisionFlags.Enabled;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsTouching()
	{
		return (m_flags & CollisionFlags.Touching) == CollisionFlags.Touching;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Contact GetNext()
	{
		return m_next;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Fixture GetFixtureA()
	{
		return FixtureA;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Fixture GetFixtureB()
	{
		return FixtureB;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void FlagForFiltering()
	{
		m_flags |= CollisionFlags.Filter;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetFriction()
	{
		return m_frictionPrecise;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetFriction(double friction)
	{
		m_frictionPrecise = friction;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ResetFriction()
	{
		m_frictionPrecise = Settings.MixFriction(m_fixtureA.m_frictionPrecise, m_fixtureB.m_frictionPrecise);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetRestitution(double restitution)
	{
		m_restitution = restitution;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetRestitution()
	{
		return m_restitution;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void ResetRestitution()
	{
		m_restitution = Settings.MixRestitution(m_fixtureA.m_restitution, m_fixtureB.m_restitution);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetTangentSpeed(double speed)
	{
		m_tangentSpeed = speed;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public double GetTangentSpeed()
	{
		return m_tangentSpeed;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetChildIndexA()
	{
		return m_indexA;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetChildIndexB()
	{
		return m_indexB;
	}

	internal abstract void Evaluate(Manifold manifold, in Transform xfA, in Transform xfB);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static Contact Create(Fixture fixtureA, int indexA, Fixture fixtureB, int indexB)
	{
		return ((fixtureA.Shape.ContactMatch << 2) + fixtureB.Shape.ContactMatch) switch
		{
			0 => Rent(0, fixtureA, indexA, fixtureB, indexB),
			1 => Rent(1, fixtureB, indexB, fixtureA, indexA),
			2 => Rent(2, fixtureB, indexB, fixtureA, indexA),
			3 => Rent(3, fixtureB, indexB, fixtureA, indexA),
			4 => Rent(1, fixtureA, indexA, fixtureB, indexB),
			5 => null,
			6 => Rent(4, fixtureA, indexA, fixtureB, indexB),
			7 => null,
			8 => Rent(2, fixtureA, indexA, fixtureB, indexB),
			9 => Rent(4, fixtureB, indexB, fixtureA, indexA),
			10 => Rent(5, fixtureA, indexA, fixtureB, indexB),
			11 => Rent(6, fixtureB, indexB, fixtureA, indexA),
			12 => Rent(3, fixtureA, indexA, fixtureB, indexB),
			13 => null,
			14 => Rent(6, fixtureA, indexA, fixtureB, indexB),
			15 => null,
			_ => null,
		};
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool BoundsMayOverlap(Fixture fixtureA, Body bodyA, int indexA, in Transform xfA, Fixture fixtureB, Body bodyB, int indexB, in Transform xfB)
	{
		double rA = fixtureA.m_localBoundRadius;
		double rB = fixtureB.m_localBoundRadius;
		if (!double.IsFinite(rA) || !double.IsFinite(rB))
		{
			return true;
		}
		if (bodyA.m_type == BodyType.Static && (uint)indexA < (uint)fixtureA.m_proxyCount)
		{
			ref readonly AABB boxA = ref fixtureA.m_proxies[indexA].aabb;
			Vector2d cB = Box2D.NetStandard.Common.Math.Mul(xfB, fixtureB.m_localBoundCenter);
			double pad = rB + 1e-6;
			if (cB.X + pad < boxA.lowerBound.X || cB.X - pad > boxA.upperBound.X ||
				cB.Y + pad < boxA.lowerBound.Y || cB.Y - pad > boxA.upperBound.Y)
			{
				return false;
			}
			return true;
		}
		if (bodyB.m_type == BodyType.Static && (uint)indexB < (uint)fixtureB.m_proxyCount)
		{
			ref readonly AABB boxB = ref fixtureB.m_proxies[indexB].aabb;
			Vector2d cA = Box2D.NetStandard.Common.Math.Mul(xfA, fixtureA.m_localBoundCenter);
			double pad = rA + 1e-6;
			if (cA.X + pad < boxB.lowerBound.X || cA.X - pad > boxB.upperBound.X ||
				cA.Y + pad < boxB.lowerBound.Y || cA.Y - pad > boxB.upperBound.Y)
			{
				return false;
			}
			return true;
		}
		Vector2d pA = Box2D.NetStandard.Common.Math.Mul(xfA, fixtureA.m_localBoundCenter);
		Vector2d pB = Box2D.NetStandard.Common.Math.Mul(xfB, fixtureB.m_localBoundCenter);
		double rSum = rA + rB + 1e-6;
		double dx = pB.X - pA.X;
		double dy = pB.Y - pA.Y;
		if (dx * dx + dy * dy > rSum * rSum)
		{
			return false;
		}
		return true;
	}

	public void Update(ContactListener listener)
	{
		Manifold oldManifold = m_manifold;
		bool canReuseManifold = listener == null || listener.TransientManifold;
		if (!canReuseManifold)
			_spareManifold = null;
		m_flags |= CollisionFlags.Enabled;
		bool flag = (m_flags & CollisionFlags.Touching) != 0;
		bool num = m_fixtureA.IsSensor();
		bool flag2 = m_fixtureB.IsSensor();
		bool flag3 = num || flag2;
		Body body = m_fixtureA.Body;
		Body body2 = m_fixtureB.Body;
		Transform xfA = body.Transform;
		Transform xfB = body2.Transform;
		bool flag4;
		if (flag3)
		{
			Shape shapeA = m_fixtureA.Shape;
			Shape shapeB = m_fixtureB.Shape;
			flag4 = TestOverlap(in shapeA, m_indexA, in shapeB, m_indexB, in xfA, in xfB);
			if (_currentManifoldRetained)
			{
				m_manifold = new Manifold();
				_spareManifold = null;
			}
			else
			{
				m_manifold.Reset();
			}
		}
		else if (!BoundsMayOverlap(m_fixtureA, body, m_indexA, in xfA, m_fixtureB, body2, m_indexB, in xfB))
		{
			if (!flag && canReuseManifold && !_currentManifoldRetained && m_manifold.pointCount == 0)
			{
				m_manifold.Reset();
				m_flags &= ~CollisionFlags.Touching;
				return;
			}
			Manifold next = _spareManifold ?? new Manifold();
			next.Reset();
			m_manifold = next;
			_spareManifold = canReuseManifold && !_currentManifoldRetained ? oldManifold : null;
			flag4 = false;
			if (flag)
			{
				body.SetAwake(flag: true);
				body2.SetAwake(flag: true);
			}
		}
		else
		{
			Manifold next = _spareManifold ?? new Manifold();
			next.Reset();
			Evaluate(next, in xfA, in xfB);
			m_manifold = next;
			// A listener using the default storage contract can retain either manifold.
			_spareManifold = canReuseManifold && !_currentManifoldRetained ? oldManifold : null;
			flag4 = m_manifold.pointCount > 0;
			for (int i = 0; i < m_manifold.pointCount; i++)
			{
				ManifoldPoint manifoldPoint = m_manifold.points[i];
				manifoldPoint.normalImpulse = 0f;
				manifoldPoint.tangentImpulse = 0f;
				ContactID id = manifoldPoint.id;
				for (int j = 0; j < oldManifold.pointCount; j++)
				{
					ManifoldPoint manifoldPoint2 = oldManifold.points[j];
					if (manifoldPoint2.id.key == id.key)
					{
						manifoldPoint.normalImpulse = manifoldPoint2.normalImpulse;
						manifoldPoint.tangentImpulse = manifoldPoint2.tangentImpulse;
						break;
					}
				}
			}
			if (flag4 != flag)
			{
				body.SetAwake(flag: true);
				body2.SetAwake(flag: true);
			}
		}
		if (flag4)
		{
			m_flags |= CollisionFlags.Touching;
		}
		else
		{
			m_flags &= ~CollisionFlags.Touching;
		}
		_currentManifoldRetained = !canReuseManifold;
		if (listener != null)
		{
			if (flag4 && !flag)
			{
				listener.BeginContact(this);
			}
			if (!flag4 && flag)
			{
				listener.EndContact(this);
			}
			if (flag4 && !flag3)
			{
				listener.PreSolve(this, in oldManifold);
			}
		}
	}

	private bool TestOverlap(in Shape shapeA, int indexA, in Shape shapeB, int indexB, in Transform xfA, in Transform xfB)
	{
		DistanceInput input = default(DistanceInput);
		input.proxyA.Set(in shapeA, in indexA);
		input.proxyB.Set(in shapeB, in indexB);
		input.transformA = xfA;
		input.transformB = xfB;
		input.useRadii = true;
		SimplexCache simplexCache = default;
		Distance(out var output, ref simplexCache, in input);
		return output.distance < 1.4E-44f;
	}

	internal static void Distance(out DistanceOutput output, ref SimplexCache cache, in DistanceInput input)
	{
		Matrex.Invert(in input.transformA.q, out Matrix3x2d invQA);
		Matrex.Invert(in input.transformB.q, out Matrix3x2d invQB);
		DistanceWithInv(out output, ref cache, in input.proxyA, in input.transformA, in invQA, in input.proxyB, in input.transformB, in invQB, input.useRadii);
	}

	internal static void DistanceWithInv(
		out DistanceOutput output,
		ref SimplexCache cache,
		in DistanceProxy proxyA,
		in Transform transformA,
		in Matrix3x2d invQA,
		in DistanceProxy proxyB,
		in Transform transformB,
		in Matrix3x2d invQB,
		bool useRadii)
	{
		output = default(DistanceOutput);
		Simplex simplex = default;
		simplex.ReadCache(in cache, in proxyA, in transformA, in proxyB, in transformB);
		Span<SimplexVertex> v = simplex.m_v;
		int sA0 = 0, sA1 = 0, sA2 = 0;
		int sB0 = 0, sB1 = 0, sB2 = 0;
		int num = 0;
		int num2 = 0;
		while (num2 < 20)
		{
			num = simplex.m_count;
			if (num > 0) { sA0 = v[0].indexA; sB0 = v[0].indexB; }
			if (num > 1) { sA1 = v[1].indexA; sB1 = v[1].indexB; }
			if (num > 2) { sA2 = v[2].indexA; sB2 = v[2].indexB; }
			switch (num)
			{
			case 2:
				simplex.Solve2();
				break;
			case 3:
				simplex.Solve3();
				break;
			}
			if (simplex.m_count == 3)
			{
				break;
			}
			Vector2d searchDirection = simplex.GetSearchDirection();
			if (searchDirection.LengthSquared() < 0f)
			{
				break;
			}
			ref SimplexVertex reference = ref v[simplex.m_count];
			Vector2d negDir = -searchDirection;
			Vector2d dirA = Box2D.NetStandard.Common.Math.Transform(in negDir, in invQA);
			reference.indexA = proxyA.GetSupport(in dirA);
			Vector2d vertA = proxyA.GetVertex(reference.indexA);
			reference.wA = Box2D.NetStandard.Common.Math.Mul(in transformA, in vertA);
			Vector2d dirB = Box2D.NetStandard.Common.Math.Transform(in searchDirection, in invQB);
			reference.indexB = proxyB.GetSupport(in dirB);
			Vector2d vertB = proxyB.GetVertex(reference.indexB);
			reference.wB = Box2D.NetStandard.Common.Math.Mul(in transformB, in vertB);
			reference.w = reference.wB - reference.wA;
			num2++;
			int idxA = reference.indexA;
			int idxB = reference.indexB;
			if ((num > 0 && idxA == sA0 && idxB == sB0) ||
				(num > 1 && idxA == sA1 && idxB == sB1) ||
				(num > 2 && idxA == sA2 && idxB == sB2))
			{
				break;
			}
			simplex.m_count++;
		}
		simplex.GetWitnessPoints(out output.pointA, out output.pointB);
		output.distance = Vector2d.Distance(output.pointA, output.pointB);
		output.iterations = num2;
		simplex.WriteCache(ref cache);
		if (useRadii)
		{
			double radius = proxyA._radius;
			double radius2 = proxyB._radius;
			if (output.distance > radius + radius2 && output.distance > double.Epsilon)
			{
				output.distance -= radius + radius2;
				Vector2d value = output.pointB - output.pointA;
				value = Vector2d.Normalize(value);
				output.pointA += radius * value;
				output.pointB -= radius2 * value;
			}
			else
			{
				output.pointB = (output.pointA = 0.5f * (output.pointA + output.pointB));
				output.distance = 0f;
			}
		}
	}

	public bool ShapeCast(out ShapeCastOutput output, in ShapeCastInput input)
	{
		output.iterations = 0;
		output.lambda = 1f;
		output.normal = Vector2d.Zero;
		output.point = Vector2d.Zero;
		DistanceProxy proxyA = input.proxyA;
		DistanceProxy proxyB = input.proxyB;
		double num = System.Math.Max(proxyA._radius, 0.01f);
		double num2 = System.Math.Max(proxyB._radius, 0.01f);
		double num3 = num + num2;
		Transform transformA = input.transformA;
		Transform transformB = input.transformB;
		Vector2d translationB = input.translationB;
		Vector2d vector = Vector2d.Zero;
		double num4 = 0f;
		Simplex simplex = new Simplex();
		simplex.m_count = 0;
		Span<SimplexVertex> v = simplex.m_v;
		int support = proxyA.GetSupport(Box2D.NetStandard.Common.Math.MulT(transformA.q, -translationB));
		Vector2d vector2 = Box2D.NetStandard.Common.Math.Mul(transformA, proxyA.GetVertex(support));
		int support2 = proxyB.GetSupport(Box2D.NetStandard.Common.Math.MulT(transformB.q, translationB));
		Vector2d vector3 = Box2D.NetStandard.Common.Math.Mul(transformB, proxyB.GetVertex(support2));
		Vector2d vector4 = vector2 - vector3;
		double num5 = System.Math.Max(0.01f, num3 - 0.01f);
		int i;
		for (i = 0; i < 20; i++)
		{
			if (!(System.Math.Abs(vector4.Length() - num5) > 0.0025f))
			{
				break;
			}
			output.iterations++;
			support = proxyA.GetSupport(Box2D.NetStandard.Common.Math.MulT(transformA.q, -vector4));
			vector2 = Box2D.NetStandard.Common.Math.Mul(transformA, proxyA.GetVertex(support));
			support2 = proxyB.GetSupport(Box2D.NetStandard.Common.Math.MulT(transformB.q, vector4));
			vector3 = Box2D.NetStandard.Common.Math.Mul(transformB, proxyB.GetVertex(support2));
			Vector2d value = vector2 - vector3;
			vector4 = Vector2d.Normalize(vector4);
			double num6 = Vector2d.Dot(vector4, value);
			double num7 = Vector2d.Dot(vector4, translationB);
			if (num6 - num5 > num4 * num7)
			{
				if (num7 <= 0f)
				{
					return false;
				}
				num4 = (num6 - num5) / num7;
				if (num4 > 1f)
				{
					return false;
				}
				vector = -vector4;
				simplex.m_count = 0;
			}
			SimplexVertex simplexVertex = v[simplex.m_count];
			simplexVertex.indexA = support2;
			simplexVertex.wA = vector3 + num4 * translationB;
			simplexVertex.indexB = support;
			simplexVertex.wB = vector2;
			simplexVertex.w = simplexVertex.wB - simplexVertex.wA;
			simplexVertex.a = 1f;
			simplex.m_count++;
			switch (simplex.m_count)
			{
			case 2:
				simplex.Solve2();
				break;
			case 3:
				simplex.Solve3();
				break;
			}
			if (simplex.m_count == 3)
			{
				return false;
			}
			vector4 = simplex.GetClosestPoint();
		}
		simplex.GetWitnessPoints(out var _, out var pB);
		if (vector4.LengthSquared() > 0f)
		{
			vector = -vector4;
			vector = Vector2d.Normalize(vector);
		}
		output.point = pB + num * vector;
		output.normal = vector;
		output.lambda = num4;
		output.iterations = i;
		return true;
	}
}
