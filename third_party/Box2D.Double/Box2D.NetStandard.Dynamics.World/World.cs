using System;
using System.Collections.Generic;
using Box2D.NetStandard.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints;
using Box2D.NetStandard.Dynamics.Joints.Distance;
using Box2D.NetStandard.Dynamics.Joints.Mouse;
using Box2D.NetStandard.Dynamics.Joints.Pulley;
using Box2D.NetStandard.Dynamics.World.Callbacks;

namespace Box2D.NetStandard.Dynamics.World;

public partial class World
{
	private struct ToiHeapEntry
	{
		internal double Toi;
		internal long ListOrder;
		internal Contact Contact;
	}

	private static readonly Comparison<Contact> CompareContactOrder = static (a, b) => a.m_listOrder.CompareTo(b.m_listOrder);
	private Island _solveIsland, _toiIsland;
	private Body[] _solveStack;
	private readonly Body[] _toiQueue = new Body[2];
	private readonly List<Contact> _toiDirty = new List<Contact>(128);
	private ToiHeapEntry[] _toiHeap = new ToiHeapEntry[64];
	private int _toiHeapCount;
	private int _toiDirtyEpoch;
	private bool _toiDirtySorted;
	internal bool _inSolveToi;
	private Island SolverIsland(ref Island cached, int bodies, int contacts, int joints)
	{
		if (cached == null) {
			cached = new Island(bodies, contacts, joints, m_contactManager.m_contactListener);
		} else {
			if (!cached.HasListener(m_contactManager.m_contactListener)) {
				cached.SetListener(m_contactManager.m_contactListener);
			}
			if (cached.m_bodyCapacity < bodies || cached.m_contactCapacity < contacts || cached.JointCapacity < joints) {
				cached.EnsureCapacity(
					IslandCapacity(bodies, cached.m_bodyCapacity),
					IslandCapacity(contacts, cached.m_contactCapacity),
					IslandCapacity(joints, cached.JointCapacity));
			}
		}
		cached.Clear();
		return cached;
	}

	private static int IslandCapacity(int required, int current) =>
		required <= current ? current : System.Math.Max(required, (int)System.Math.Min(Array.MaxLength, current + current / 2L));
	public delegate bool QueryCallback(Fixture fixture);

	public delegate void RayCastCallbackPrecise(Fixture fixture, Vector2d point, Vector2d normal, double fraction);

	private readonly bool m_clearForces;

	internal readonly ContactManager m_contactManager;

	private readonly bool m_continuousPhysics;

	private readonly bool m_subStepping;

	private readonly bool m_warmStarting;

	private Action DrawDebugDataStub = delegate
	{
	};

	private bool m_allowSleep;

	private int m_bodyCount;

	private Body m_bodyList;

	private DebugDraw m_debugDraw;

	private DestructionListener m_destructionListener;

	private Vector2d m_gravity;

	private double m_inv_dt0;

	private int m_jointCount;

	private Joint m_jointList;

	private bool m_locked;

	internal bool m_newContacts;

	private bool m_stepComplete;

	public Vector2d Gravity
	{
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		get
		{
			return m_gravity;
		}
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		set
		{
			m_gravity = value;
		}
	}

	public World()
		: this(new Vector2d(0f, -10f))
	{
	}

	public World(Vector2d gravity)
	{
		m_destructionListener = null;
		m_debugDraw = null;
		m_bodyList = null;
		m_jointList = null;
		m_bodyCount = 0;
		m_jointCount = 0;
		m_warmStarting = true;
		m_continuousPhysics = true;
		m_subStepping = false;
		m_stepComplete = true;
		m_allowSleep = true;
		m_gravity = gravity;
		m_newContacts = false;
		m_locked = false;
		m_clearForces = true;
		m_inv_dt0 = 0f;
		m_contactManager = new ContactManager(this);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Body GetBodyList()
	{
		return m_bodyList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Joint GetJointList()
	{
		return m_jointList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Contact GetContactList()
	{
		return m_contactManager.m_contactList;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetBodyCount()
	{
		return m_bodyCount;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetJointCount()
	{
		return m_jointCount;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public int GetContactCount()
	{
		return m_contactManager.m_contactCount;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public void SetGravity(in Vector2d gravity)
	{
		m_gravity = gravity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public Vector2d GetGravityPrecise()
	{
		return m_gravity;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool IsLocked()
	{
		return m_locked;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public bool GetAutoClearGorces()
	{
		return m_clearForces;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal ContactManager GetContactManager()
	{
		return m_contactManager;
	}

	public void SetDestructionListener(DestructionListener listener)
	{
		m_destructionListener = listener;
	}

	public void SetContactFilter(ContactFilter filter)
	{
		m_contactManager.m_contactFilter = filter;
	}

	public void SetContactListener(ContactListener listener)
	{
		m_contactManager.m_contactListener = listener;
	}

	public void SetDebugDraw(DebugDraw debugDraw)
	{
		m_debugDraw = debugDraw;
		DrawDebugDataStub = DrawDebugData;
	}

	public Body CreateBody(BodyDef def)
	{
		if (m_locked)
		{
			throw new Box2DException("Cannot create bodies in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		Body body = new Body(def, this);
		body.m_prev = null;
		body.m_next = m_bodyList;
		if (m_bodyList != null)
		{
			m_bodyList.m_prev = body;
		}
		m_bodyList = body;
		m_bodyCount++;
		return body;
	}

	public void DestroyBody(Body b)
	{
		if (m_locked)
		{
			throw new Box2DException("Cannot destroy bodies in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		JointEdge jointEdge = b.m_jointList;
		while (jointEdge != null)
		{
			JointEdge jointEdge2 = jointEdge;
			jointEdge = jointEdge.next;
			m_destructionListener?.SayGoodbye(jointEdge2.joint);
			DestroyJoint(jointEdge2.joint);
			b.m_jointList = jointEdge;
		}
		b.m_jointList = null;
		ContactEdge contactEdge = b.m_contactList;
		while (contactEdge != null)
		{
			ContactEdge contactEdge2 = contactEdge;
			contactEdge = contactEdge.next;
			m_contactManager.Destroy(contactEdge2.contact);
		}
		b.m_contactList = null;
		Fixture fixture = b.m_fixtureList;
		while (fixture != null)
		{
			Fixture fixture2 = fixture;
			fixture = fixture.m_next;
			m_destructionListener?.SayGoodbye(fixture2);
			fixture2.DestroyProxies(m_contactManager.m_broadPhase);
			fixture2.m_body = null;
			fixture2.m_prev = null;
			fixture2.m_next = null;
			b.m_fixtureList = fixture;
			b.m_fixtureCount--;
		}
		b.m_fixtureList = null;
		b.m_fixtureCount = 0;
		if (b.m_prev != null)
		{
			b.m_prev.m_next = b.m_next;
		}
		if (b.m_next != null)
		{
			b.m_next.m_prev = b.m_prev;
		}
		if (b == m_bodyList)
		{
			m_bodyList = b.m_next;
		}
		m_bodyCount--;
		b = null;
	}

	public Joint CreateJoint(JointDef def)
	{
		if (m_locked)
		{
			throw new Box2DException("Cannot create joints in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		Joint joint = Joint.Create(def);
		joint.m_prev = null;
		joint.m_next = m_jointList;
		if (m_jointList != null)
		{
			m_jointList.m_prev = joint;
		}
		m_jointList = joint;
		m_jointCount++;
		joint.m_edgeA.joint = joint;
		joint.m_edgeA.other = joint.m_bodyB;
		joint.m_edgeA.Prev = null;
		joint.m_edgeA.next = joint.m_bodyA.m_jointList;
		if (joint.m_bodyA.m_jointList != null)
		{
			joint.m_bodyA.m_jointList.Prev = joint.m_edgeA;
		}
		joint.m_bodyA.m_jointList = joint.m_edgeA;
		joint.m_edgeB.joint = joint;
		joint.m_edgeB.other = joint.m_bodyA;
		joint.m_edgeB.Prev = null;
		joint.m_edgeB.next = joint.m_bodyB.m_jointList;
		if (joint.m_bodyB.m_jointList != null)
		{
			joint.m_bodyB.m_jointList.Prev = joint.m_edgeB;
		}
		joint.m_bodyB.m_jointList = joint.m_edgeB;
		Body bodyA = def.bodyA;
		Body bodyB = def.bodyB;
		if (!def.collideConnected)
		{
			for (ContactEdge contactEdge = bodyB.m_contactList; contactEdge != null; contactEdge = contactEdge.next)
			{
				if (contactEdge.other == bodyA)
				{
					contactEdge.contact.FlagForFiltering();
				}
			}
		}
		return joint;
	}

	public void DestroyJoint(Joint j)
	{
		if (m_locked)
		{
			throw new Box2DException("Cannot destroy joints in the middle of Step. Has this been spawned from an event such as a ContactListener callback?");
		}
		bool collideConnected = j.m_collideConnected;
		if (j.m_prev != null)
		{
			j.m_prev.m_next = j.m_next;
		}
		if (j.m_next != null)
		{
			j.m_next.m_prev = j.m_prev;
		}
		if (j == m_jointList)
		{
			m_jointList = j.m_next;
		}
		Body bodyA = j.m_bodyA;
		Body bodyB = j.m_bodyB;
		bodyA.SetAwake(flag: true);
		bodyB.SetAwake(flag: true);
		if (j.m_edgeA.Prev != null)
		{
			j.m_edgeA.Prev.next = j.m_edgeA.next;
		}
		if (j.m_edgeA.next != null)
		{
			j.m_edgeA.next.Prev = j.m_edgeA.Prev;
		}
		if (j.m_edgeA == bodyA.m_jointList)
		{
			bodyA.m_jointList = j.m_edgeA.next;
		}
		j.m_edgeA.Prev = null;
		j.m_edgeA.next = null;
		if (j.m_edgeB.Prev != null)
		{
			j.m_edgeB.Prev.next = j.m_edgeB.next;
		}
		if (j.m_edgeB.next != null)
		{
			j.m_edgeB.next.Prev = j.m_edgeB.Prev;
		}
		if (j.m_edgeB == bodyB.m_jointList)
		{
			bodyB.m_jointList = j.m_edgeB.next;
		}
		j.m_edgeB.Prev = null;
		j.m_edgeB.next = null;
		m_jointCount--;
		if (collideConnected)
		{
			return;
		}
		for (ContactEdge contactEdge = bodyB.m_contactList; contactEdge != null; contactEdge = contactEdge.next)
		{
			if (contactEdge.other == bodyA)
			{
				contactEdge.contact.FlagForFiltering();
			}
		}
	}

	public void SetAllowSleeping(bool flag)
	{
		if (flag == m_allowSleep)
		{
			return;
		}
		m_allowSleep = flag;
		if (!m_allowSleep)
		{
			for (Body body = m_bodyList; body != null; body = body.m_next)
			{
				body.SetAwake(flag: true);
			}
		}
	}

	private void Solve(TimeStep step)
	{
		Island island = SolverIsland(ref _solveIsland, m_bodyCount, m_contactManager.m_contactCount, m_jointCount);
		for (Body body = m_bodyList; body != null; body = body.m_next)
		{
			body.UnsetFlag(BodyFlags.Island);
		}
		for (Contact contact = m_contactManager.m_contactList; contact != null; contact = contact.m_next)
		{
			contact.m_flags &= ~CollisionFlags.Island;
		}
		for (Joint joint = m_jointList; joint != null; joint = joint.m_next)
		{
			joint.m_islandFlag = false;
		}
		_ = m_bodyCount;
		if (_solveStack == null || _solveStack.Length < m_bodyCount)
		{
			_solveStack = new Body[System.Math.Max(m_bodyCount, 64)];
		}
		Body[] array = _solveStack;
		for (Body body2 = m_bodyList; body2 != null; body2 = body2.m_next)
		{
			if (!body2.HasFlag(BodyFlags.Island) && body2.IsAwake() && body2.IsEnabled() && body2.m_type != BodyType.Static)
			{
				island.Clear();
				int num = 0;
				array[num++] = body2;
				body2.SetFlag(BodyFlags.Island);
				while (num > 0)
				{
					Body body3 = array[--num];
					island.Add(body3);
					if (body3.m_type == BodyType.Static)
					{
						continue;
					}
					body3.SetFlag(BodyFlags.Awake);
					for (ContactEdge contactEdge = body3.m_contactList; contactEdge != null; contactEdge = contactEdge.next)
					{
						Contact contact2 = contactEdge.contact;
						if ((contact2.m_flags & CollisionFlags.Island) != CollisionFlags.Island && contact2.IsEnabled() && contact2.IsTouching())
						{
							bool num2 = contact2.m_fixtureA.IsSensor();
							bool flag = contact2.m_fixtureB.IsSensor();
							if (!(num2 || flag))
							{
								island.Add(contact2);
								contact2.m_flags |= CollisionFlags.Island;
								Body other = contactEdge.other;
								if (!other.HasFlag(BodyFlags.Island))
								{
									array[num++] = other;
									other.SetFlag(BodyFlags.Island);
								}
							}
						}
					}
					for (JointEdge jointEdge = body3.m_jointList; jointEdge != null; jointEdge = jointEdge.next)
					{
						if (!jointEdge.joint.m_islandFlag)
						{
							Body other2 = jointEdge.other;
							if (other2.IsEnabled())
							{
								island.Add(jointEdge.joint);
								jointEdge.joint.m_islandFlag = true;
								if (!other2.HasFlag(BodyFlags.Island))
								{
									array[num++] = other2;
									other2.SetFlag(BodyFlags.Island);
								}
							}
						}
					}
				}
				island.Solve(in step, in m_gravity, m_allowSleep);
				for (int i = 0; i < island.m_bodyCount; i++)
				{
					Body body4 = island.m_bodies[i];
					if (body4.m_type == BodyType.Static)
					{
						body4.UnsetFlag(BodyFlags.Island);
					}
				}
			}
		}
		Array.Clear(array, 0, m_bodyCount);
		array = null;
		for (Body body5 = m_bodyList; body5 != null; body5 = body5.GetNext())
		{
			if (body5.HasFlag(BodyFlags.Island) && body5.m_type != BodyType.Static)
			{
				body5.SynchronizeFixtures();
			}
		}
		m_contactManager.FindNewContacts();
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool IsToiCandidate(Contact c)
	{
		if ((c.m_flags & CollisionFlags.Toi) == CollisionFlags.Toi)
		{
			return true;
		}
		Fixture fA = c.m_fixtureA;
		Fixture fB = c.m_fixtureB;
		if (fA.IsSensor() || fB.IsSensor())
		{
			return false;
		}
		Body bA = fA.Body;
		Body bB = fB.Body;
		bool awakeA = bA.IsAwake() && bA.m_type != BodyType.Static;
		bool awakeB = bB.IsAwake() && bB.m_type != BodyType.Static;
		if (!awakeA && !awakeB)
		{
			return false;
		}
		bool toiA = bA.IsBullet() || bA.m_type != BodyType.Dynamic;
		bool toiB = bB.IsBullet() || bB.m_type != BodyType.Dynamic;
		return toiA || toiB;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool LessThan(in ToiHeapEntry a, in ToiHeapEntry b)
	{
		return a.Toi < b.Toi || (a.Toi == b.Toi && a.ListOrder < b.ListOrder);
	}

	private void SiftUpToiHeap(int i, ToiHeapEntry entry)
	{
		while (i > 0)
		{
			int parent = (i - 1) >> 1;
			if (!LessThan(in entry, in _toiHeap[parent]))
			{
				break;
			}
			ToiHeapEntry p = _toiHeap[parent];
			_toiHeap[i] = p;
			p.Contact.m_toiHeapIndex = i;
			i = parent;
		}
		_toiHeap[i] = entry;
		entry.Contact.m_toiHeapIndex = i;
	}

	private void SiftDownToiHeap(int i, ToiHeapEntry entry, int count)
	{
		int half = count >> 1;
		while (i < half)
		{
			int left = (i << 1) + 1;
			int right = left + 1;
			int smallest = (right < count && LessThan(in _toiHeap[right], in _toiHeap[left])) ? right : left;
			if (!LessThan(in _toiHeap[smallest], in entry))
			{
				break;
			}
			ToiHeapEntry child = _toiHeap[smallest];
			_toiHeap[i] = child;
			child.Contact.m_toiHeapIndex = i;
			i = smallest;
		}
		_toiHeap[i] = entry;
		entry.Contact.m_toiHeapIndex = i;
	}

	private void PushOrUpdateToiHeap(double toi, long listOrder, Contact contact)
	{
		int idx = contact.m_toiHeapIndex;
		ToiHeapEntry entry = new ToiHeapEntry
		{
			Toi = toi,
			ListOrder = listOrder,
			Contact = contact
		};
		if (idx >= 0)
		{
			ToiHeapEntry old = _toiHeap[idx];
			if (LessThan(in entry, in old))
			{
				SiftUpToiHeap(idx, entry);
			}
			else
			{
				SiftDownToiHeap(idx, entry, _toiHeapCount);
			}
			return;
		}
		int i = _toiHeapCount;
		if (i == _toiHeap.Length)
		{
			Array.Resize(ref _toiHeap, _toiHeap.Length * 2);
		}
		_toiHeapCount = i + 1;
		SiftUpToiHeap(i, entry);
	}

	internal void RemoveFromToiHeap(Contact contact)
	{
		int idx = contact.m_toiHeapIndex;
		if (idx < 0)
		{
			return;
		}
		contact.m_toiHeapIndex = -1;
		int last = --_toiHeapCount;
		if (idx == last)
		{
			_toiHeap[last] = default;
			return;
		}
		ToiHeapEntry item = _toiHeap[last];
		_toiHeap[last] = default;
		if (idx > 0 && LessThan(in item, in _toiHeap[(idx - 1) >> 1]))
		{
			SiftUpToiHeap(idx, item);
		}
		else
		{
			SiftDownToiHeap(idx, item, last);
		}
	}

	private ToiHeapEntry PopToiHeap()
	{
		ToiHeapEntry min = _toiHeap[0];
		min.Contact.m_toiHeapIndex = -1;
		int last = --_toiHeapCount;
		if (last > 0)
		{
			ToiHeapEntry item = _toiHeap[last];
			_toiHeap[last] = default;
			SiftDownToiHeap(0, item, last);
		}
		else
		{
			_toiHeap[0] = default;
		}
		return min;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool ComputeSweptBoundAABB(ref ToiSweepCache cache, in Vector2d localCenter, double localRadius, out AABB aabb)
	{
		if (!double.IsFinite(localRadius))
		{
			aabb = default;
			return false;
		}
		ref readonly Sweep sweep = ref cache.NormSweep;
		double lx = localCenter.X - sweep.localCenter.X;
		double ly = localCenter.Y - sweep.localCenter.Y;
		double p0x, p0y, p1x, p1y, bulge;
		if (lx == 0.0 && ly == 0.0)
		{
			p0x = sweep.c0.X;
			p0y = sweep.c0.Y;
			p1x = sweep.c.X;
			p1y = sweep.c.Y;
			bulge = 0.0;
		}
		else
		{
			double da = sweep.a - sweep.a0;
			double c0 = cache.Xf0.q.M11;
			double s0 = cache.Xf0.q.M12;
			double rx0 = c0 * lx - s0 * ly;
			double ry0 = s0 * lx + c0 * ly;
			p0x = sweep.c0.X + rx0;
			p0y = sweep.c0.Y + ry0;
			if (da == 0.0)
			{
				p1x = sweep.c.X + rx0;
				p1y = sweep.c.Y + ry0;
				bulge = 0.0;
			}
			else
			{
				cache.EnsureXf1();
				double c1 = cache.Xf1.q.M11;
				double s1 = cache.Xf1.q.M12;
				p1x = sweep.c.X + c1 * lx - s1 * ly;
				p1y = sweep.c.Y + s1 * lx + c1 * ly;
				double ada = System.Math.Abs(da);
				double factor = ada < 4.0 ? 0.125 * da * da : 2.0;
				bulge = System.Math.Sqrt(lx * lx + ly * ly) * factor;
			}
		}
		double pad = localRadius + bulge + 0.007;
		aabb.lowerBound = new Vector2d((p0x < p1x ? p0x : p1x) - pad, (p0y < p1y ? p0y : p1y) - pad);
		aabb.upperBound = new Vector2d((p0x > p1x ? p0x : p1x) + pad, (p0y > p1y ? p0y : p1y) + pad);
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool AabbMayOverlap(in AABB a, in AABB b)
	{
		if (a.upperBound.X < b.lowerBound.X || a.lowerBound.X > b.upperBound.X ||
			a.upperBound.Y < b.lowerBound.Y || a.lowerBound.Y > b.upperBound.Y)
		{
			return false;
		}
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int BumpToiDirtyEpoch()
	{
		int epoch = ++_toiDirtyEpoch;
		if (epoch == 0)
		{
			for (Contact contact = m_contactManager.m_contactList; contact != null; contact = contact.m_next)
			{
				contact.m_toiDirtyEpoch = 0;
			}
			epoch = (_toiDirtyEpoch = 1);
		}
		return epoch;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private void EnqueueToiDirty(Contact c)
	{
		if (c.m_inWorld && c.m_toiDirtyEpoch != _toiDirtyEpoch && IsToiCandidate(c))
		{
			c.m_toiDirtyEpoch = _toiDirtyEpoch;
			_toiDirty.Add(c);
			_toiDirtySorted = false;
		}
	}

	private void SortToiDirty()
	{
		int count = _toiDirty.Count;
		if (count <= 32)
		{
			for (int i = 1; i < count; i++)
			{
				Contact key = _toiDirty[i];
				long keyOrder = key.m_listOrder;
				int j = i - 1;
				while (j >= 0 && _toiDirty[j].m_listOrder > keyOrder)
				{
					_toiDirty[j + 1] = _toiDirty[j];
					j--;
				}
				_toiDirty[j + 1] = key;
			}
		}
		else
		{
			_toiDirty.Sort(CompareContactOrder);
		}
		_toiDirtySorted = true;
	}

	internal void OnBodyAwakenedInToi(Body body)
	{
		for (ContactEdge edge = body.m_contactList; edge != null; edge = edge.next)
		{
			Contact c = edge.contact;
			if ((c.m_flags & CollisionFlags.Toi) != CollisionFlags.Toi || (c.m_toi < 1f && c.m_toiHeapIndex < 0))
			{
				EnqueueToiDirty(c);
			}
		}
	}

	internal void OnContactAddedInToi(Contact c)
	{
		EnqueueToiDirty(c);
	}

	public const int MaxToiOuterIterations = 512;
	public const int MaxToiFailedEvaluations = 512;

	public int LastToiIterations { get; private set; }
	public int LastToiFailed { get; private set; }
	public int LastToiEvalCalls { get; private set; }
	public double LastCollideMs { get; private set; }
	public double LastSolveIslandMs { get; private set; }
	public double LastSolveToiMs { get; private set; }

	private void SolveTOI(in TimeStep step)
	{
		Island island = SolverIsland(ref _toiIsland, 64, 32, 0);
		_toiDirty.Clear();
		_toiHeapCount = 0;
		LastToiIterations = 0;
		LastToiFailed = 0;
		LastToiEvalCalls = 0;
		int toiIterations = 0;
		int toiFailed = 0;
		int toiEvals = 0;
		int dirtyEpoch = BumpToiDirtyEpoch();
		if (m_stepComplete)
		{
			for (Body body = m_bodyList; body != null; body = body.m_next)
			{
				body.UnsetFlag(BodyFlags.Island);
				body.m_sweep.alpha0 = 0f;
				body.m_toiIteration = 0;
				body.m_toiCount = 0;
			}
			for (Contact contact = m_contactManager.m_contactList; contact != null; contact = contact.m_next)
			{
				contact.m_flags &= ~(CollisionFlags.Island | CollisionFlags.Toi);
				contact.m_toiCount = 0;
				contact.m_toi = 1f;
				if (IsToiCandidate(contact))
				{
					contact.m_toiDirtyEpoch = dirtyEpoch;
					_toiDirty.Add(contact);
				}
			}
			_toiDirtySorted = true;
		}
		else
		{
			for (Body body = m_bodyList; body != null; body = body.m_next)
			{
				if (body.m_type == BodyType.Static || !body.IsAwake())
				{
					continue;
				}
				for (ContactEdge edge = body.m_contactList; edge != null; edge = edge.next)
				{
					Contact contact = edge.contact;
					if (contact.m_inWorld && contact.m_toiDirtyEpoch != dirtyEpoch && IsToiCandidate(contact))
					{
						contact.m_toiDirtyEpoch = dirtyEpoch;
						if ((contact.m_flags & CollisionFlags.Toi) == CollisionFlags.Toi)
						{
							if (contact.Enabled && contact.m_toiCount <= 8 && contact.m_toi < 1f)
							{
								PushOrUpdateToiHeap(contact.m_toi, contact.m_listOrder, contact);
							}
						}
						else
						{
							_toiDirty.Add(contact);
						}
					}
				}
			}
			_toiDirtySorted = false;
		}
		BumpToiDirtyEpoch();
		DistanceProxy proxyA = default;
		DistanceProxy proxyB = default;
		TimeStep subStep = default(TimeStep);
		_inSolveToi = true;
		bool subStepStopped = false;
		try
		{
			while (toiIterations < MaxToiOuterIterations)
			{
				int dirtyCount = _toiDirty.Count;
				if (dirtyCount > 0)
				{
					if (!_toiDirtySorted && dirtyCount > 1)
					{
						SortToiDirty();
					}
					ToiSweepCache cacheDyn = default;
					ToiSweepCache cacheOther = default;
					Fixture cachedFix = null;
					AABB cachedFixAabb = default;
					bool cachedFixValid = false;
					bool failedCapHit = false;
					for (int cIdx = 0; cIdx < dirtyCount; cIdx++)
					{
						Contact contact3 = _toiDirty[cIdx];
						if (!contact3.m_inWorld || !contact3.Enabled || contact3.m_toiCount > 8)
						{
							continue;
						}
						if ((contact3.m_flags & CollisionFlags.Toi) == CollisionFlags.Toi)
						{
							if (contact3.m_toi < 1f)
							{
								PushOrUpdateToiHeap(contact3.m_toi, contact3.m_listOrder, contact3);
							}
							continue;
						}
						Fixture fixtureA = contact3.FixtureA;
						Fixture fixtureB = contact3.FixtureB;
						if (fixtureA.IsSensor() || fixtureB.IsSensor())
						{
							continue;
						}
						Body body2 = fixtureA.Body;
						Body body3 = fixtureB.Body;
						bool num3 = body2.IsAwake() && body2.m_type != BodyType.Static;
						bool flag = body3.IsAwake() && body3.m_type != BodyType.Static;
						if (!num3 && !flag)
						{
							continue;
						}
						bool num4 = body2.IsBullet() || body2.m_type != BodyType.Dynamic;
						bool flag2 = body3.IsBullet() || body3.m_type != BodyType.Dynamic;
						if (!num4 && !flag2)
						{
							continue;
						}
						double alpha = body2.m_sweep.alpha0;
						if (body2.m_sweep.alpha0 < body3.m_sweep.alpha0)
						{
							body2.m_sweep.Advance(alpha = body3.m_sweep.alpha0);
						}
						else if (body3.m_sweep.alpha0 < body2.m_sweep.alpha0)
						{
							body3.m_sweep.Advance(alpha);
						}
						double num2;
						TOIOutputState toiState = TOIOutputState.Separated;
						if (body2.m_type == BodyType.Static && double.IsFinite(fixtureA.m_localBoundRadius) && (uint)contact3.ChildIndexA < (uint)fixtureA.m_proxyCount)
						{
							if (cacheDyn.Prepare(body3)) cachedFix = null;
							if (cachedFix != fixtureB)
							{
								cachedFix = fixtureB;
								cachedFixValid = ComputeSweptBoundAABB(ref cacheDyn, in fixtureB.m_localBoundCenter, fixtureB.m_localBoundRadius, out cachedFixAabb);
							}
							if (cachedFixValid && !AabbMayOverlap(in cachedFixAabb, in fixtureA.m_proxies[contact3.ChildIndexA].aabb))
							{
								num2 = 1f;
							}
							else
							{
								cacheOther.Prepare(body2);
								proxyA.Set(fixtureA.Shape, contact3.ChildIndexA);
								proxyB.Set(fixtureB.Shape, contact3.ChildIndexB);
								TOI.TimeOfImpactCached(out var output, in proxyA, ref cacheOther, in proxyB, ref cacheDyn, 1f);
								toiEvals++;
								toiState = output.state;
								num2 = ((output.state != TOIOutputState.Touching) ? 1f : System.Math.Min(alpha + (1f - alpha) * output.t, 1f));
							}
						}
						else if (body3.m_type == BodyType.Static && double.IsFinite(fixtureB.m_localBoundRadius) && (uint)contact3.ChildIndexB < (uint)fixtureB.m_proxyCount)
						{
							if (cacheDyn.Prepare(body2)) cachedFix = null;
							if (cachedFix != fixtureA)
							{
								cachedFix = fixtureA;
								cachedFixValid = ComputeSweptBoundAABB(ref cacheDyn, in fixtureA.m_localBoundCenter, fixtureA.m_localBoundRadius, out cachedFixAabb);
							}
							if (cachedFixValid && !AabbMayOverlap(in cachedFixAabb, in fixtureB.m_proxies[contact3.ChildIndexB].aabb))
							{
								num2 = 1f;
							}
							else
							{
								cacheOther.Prepare(body3);
								proxyA.Set(fixtureA.Shape, contact3.ChildIndexA);
								proxyB.Set(fixtureB.Shape, contact3.ChildIndexB);
								TOI.TimeOfImpactCached(out var output, in proxyA, ref cacheDyn, in proxyB, ref cacheOther, 1f);
								toiEvals++;
								toiState = output.state;
								num2 = ((output.state != TOIOutputState.Touching) ? 1f : System.Math.Min(alpha + (1f - alpha) * output.t, 1f));
							}
						}
						else
						{
							if (cacheDyn.Prepare(body2)) cachedFix = null;
							cacheOther.Prepare(body3);
							if (ComputeSweptBoundAABB(ref cacheDyn, in fixtureA.m_localBoundCenter, fixtureA.m_localBoundRadius, out AABB boxA) &&
								ComputeSweptBoundAABB(ref cacheOther, in fixtureB.m_localBoundCenter, fixtureB.m_localBoundRadius, out AABB boxB) &&
								!AabbMayOverlap(in boxA, in boxB))
							{
								num2 = 1f;
							}
							else
							{
								proxyA.Set(fixtureA.Shape, contact3.ChildIndexA);
								proxyB.Set(fixtureB.Shape, contact3.ChildIndexB);
								TOI.TimeOfImpactCached(out var output, in proxyA, ref cacheDyn, in proxyB, ref cacheOther, 1f);
								toiEvals++;
								toiState = output.state;
								num2 = ((output.state != TOIOutputState.Touching) ? 1f : System.Math.Min(alpha + (1f - alpha) * output.t, 1f));
							}
						}
						contact3.m_toi = num2;
						contact3.m_flags |= CollisionFlags.Toi;
						if (num2 < 1f)
						{
							PushOrUpdateToiHeap(num2, contact3.m_listOrder, contact3);
						}
						else if (contact3.m_toiHeapIndex >= 0)
						{
							RemoveFromToiHeap(contact3);
						}
						if (toiState == TOIOutputState.Failed && ++toiFailed > MaxToiFailedEvaluations)
						{
							failedCapHit = true;
							break;
						}
					}
					_toiDirty.Clear();
					_toiDirtySorted = true;
					BumpToiDirtyEpoch();
					if (failedCapHit)
					{
						break;
					}
				}
				Contact contact2 = null;
				double num = 1f;
				while (_toiHeapCount > 0)
				{
					ToiHeapEntry entry = PopToiHeap();
					Contact c = entry.Contact;
					if (!c.m_inWorld || !c.Enabled || c.m_toiCount > 8 || (c.m_flags & CollisionFlags.Toi) != CollisionFlags.Toi)
					{
						continue;
					}
					contact2 = c;
					num = entry.Toi;
					break;
				}
				if (contact2 == null || 1f < num)
				{
					m_stepComplete = true;
					return;
				}
				Fixture fixtureA2 = contact2.m_fixtureA;
				Fixture fixtureB2 = contact2.m_fixtureB;
				Body body4 = fixtureA2.Body;
				Body body5 = fixtureB2.Body;
				toiIterations++;
				body4.m_toiIteration = toiIterations;
				body5.m_toiIteration = toiIterations;
				body4.m_toiCount++;
				body5.m_toiCount++;
				Sweep sweep = body4.m_sweep;
				Sweep sweep2 = body5.m_sweep;
				body4.Advance(num);
				body5.Advance(num);
				contact2.Update(m_contactManager.m_contactListener);
				contact2.m_flags &= ~CollisionFlags.Toi;
				contact2.m_toiCount++;
				if (!contact2.IsEnabled() || !contact2.IsTouching())
				{
					contact2.SetEnabled(flag: false);
					body4.m_sweep = sweep;
					body5.m_sweep = sweep2;
					body4.SynchronizeTransform();
					body5.SynchronizeTransform();
					continue;
				}
				body4.SetAwake(flag: true);
				body5.SetAwake(flag: true);
				island.Clear();
				island.Add(body4);
				island.Add(body5);
				island.Add(contact2);
				body4.SetFlag(BodyFlags.Island);
				body5.SetFlag(BodyFlags.Island);
				contact2.m_flags |= CollisionFlags.Island;
				Body[] array = _toiQueue;
				array[0] = body4;
				array[1] = body5;
				for (int i = 0; i < 2; i++)
				{
					Body body6 = array[i];
					if (body6.m_type != BodyType.Dynamic)
					{
						continue;
					}
					ContactEdge contactEdge = body6.m_contactList;
					while (contactEdge != null && island.m_bodyCount != island.m_bodyCapacity && island.m_contactCount != island.m_contactCapacity)
					{
						Contact contact4 = contactEdge.contact;
						if ((contact4.m_flags & CollisionFlags.Island) != CollisionFlags.Island)
						{
							Body other = contactEdge.other;
							if (other.m_type != BodyType.Dynamic || body6.IsBullet() || other.IsBullet())
							{
								bool num5 = contact4.m_fixtureA.IsSensor();
								bool flag3 = contact4.m_fixtureB.IsSensor();
								if (!(num5 || flag3))
								{
									Sweep sweep3 = other.m_sweep;
									if (!other.HasFlag(BodyFlags.Island))
									{
										other.Advance(num);
									}
									contact4.Update(m_contactManager.m_contactListener);
									if (!contact4.IsEnabled())
									{
										other.m_sweep = sweep3;
										other.SynchronizeTransform();
									}
									else if (!contact4.IsTouching())
									{
										other.m_sweep = sweep3;
										other.SynchronizeTransform();
									}
									else
									{
										contact4.m_flags |= CollisionFlags.Island;
										island.Add(contact4);
										if (!other.HasFlag(BodyFlags.Island))
										{
											other.SetFlag(BodyFlags.Island);
											if (other.m_type != BodyType.Static)
											{
												other.SetAwake(flag: true);
											}
											island.Add(other);
										}
									}
								}
							}
						}
						contactEdge = contactEdge.next;
					}
				}
				subStep.dt = (1f - num) * step.dt;
				subStep.inv_dt = 1f / subStep.dt;
				subStep.dtRatio = 1f;
				subStep.positionIterations = 20;
				subStep.velocityIterations = step.velocityIterations;
				subStep.warmStarting = false;
				island.SolveTOI(in subStep, body4.m_islandIndex, body5.m_islandIndex);
				for (int j = 0; j < island.m_bodyCount; j++)
				{
					Body body7 = island.m_bodies[j];
					body7.UnsetFlag(BodyFlags.Island);
					if (body7.m_type == BodyType.Dynamic)
					{
						body7.SynchronizeFixtures();
						for (ContactEdge contactEdge2 = body7.m_contactList; contactEdge2 != null; contactEdge2 = contactEdge2.next)
						{
							Contact c = contactEdge2.contact;
							c.m_flags &= ~(CollisionFlags.Island | CollisionFlags.Toi);
							if (c.m_toiHeapIndex >= 0)
							{
								RemoveFromToiHeap(c);
							}
							if (c.m_inWorld && c.Enabled && c.m_toiCount <= 8)
							{
								EnqueueToiDirty(c);
							}
						}
					}
				}
				m_contactManager.FindNewContacts();
				if (m_subStepping)
				{
					subStepStopped = true;
					break;
				}
			}
			m_stepComplete = !subStepStopped;
		}
		finally
		{
			LastToiIterations = toiIterations;
			LastToiFailed = toiFailed;
			LastToiEvalCalls = toiEvals;
			_inSolveToi = false;
			_toiDirty.Clear();
			if (_toiHeapCount > 0)
			{
				for (int hi = 0; hi < _toiHeapCount; hi++)
				{
					_toiHeap[hi].Contact.m_toiHeapIndex = -1;
					_toiHeap[hi] = default;
				}
				_toiHeapCount = 0;
			}
			_toiQueue[0] = null;
			_toiQueue[1] = null;
		}
	}

	public void Step(double dt, int velocityIterations, int positionIterations)
	{
		if (m_newContacts)
		{
			m_contactManager.FindNewContacts();
			m_newContacts = false;
		}
		m_locked = true;
		TimeStep step = default(TimeStep);
		step.dt = dt;
		step.velocityIterations = velocityIterations;
		step.positionIterations = positionIterations;
		if (dt > 0f)
		{
			step.inv_dt = 1f / dt;
		}
		else
		{
			step.inv_dt = 0f;
		}
		step.dtRatio = m_inv_dt0 * dt;
		step.warmStarting = m_warmStarting;
		long st0 = System.Diagnostics.Stopwatch.GetTimestamp();
		m_contactManager.Collide();
		long st1 = System.Diagnostics.Stopwatch.GetTimestamp();
		if (m_stepComplete && step.dt > 0f)
		{
			Solve(step);
		}
		long st2 = System.Diagnostics.Stopwatch.GetTimestamp();
		if (m_continuousPhysics && step.dt > 0f)
		{
			SolveTOI(in step);
		}
		long st3 = System.Diagnostics.Stopwatch.GetTimestamp();
		LastCollideMs = System.Diagnostics.Stopwatch.GetElapsedTime(st0, st1).TotalMilliseconds;
		LastSolveIslandMs = System.Diagnostics.Stopwatch.GetElapsedTime(st1, st2).TotalMilliseconds;
		LastSolveToiMs = System.Diagnostics.Stopwatch.GetElapsedTime(st2, st3).TotalMilliseconds;
		if (step.dt > 0f)
		{
			m_inv_dt0 = step.inv_dt;
		}
		if (m_clearForces)
		{
			ClearForces();
		}
		m_locked = false;
	}

	public void ClearForces()
	{
		for (Body body = m_bodyList; body != null; body = body.GetNext())
		{
			body.m_force = Vector2d.Zero;
			body.m_torque = 0f;
		}
	}

	private struct UserQueryCallback : IDynamicTreeQueryCallback
	{
		internal BroadPhase BroadPhase;
		internal QueryCallback Callback;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool QueryCallback(int proxyId)
		{
			FixtureProxy fixtureProxy = (FixtureProxy)BroadPhase.GetUserData(proxyId);
			return Callback(fixtureProxy.fixture);
		}
	}

	private struct BufferQueryCallback : IDynamicTreeQueryCallback
	{
		internal BroadPhase BroadPhase;
		internal Fixture[] Result;
		internal int Count;
		internal int MaxFixtures;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool QueryCallback(int proxyId)
		{
			FixtureProxy fixtureProxy = (FixtureProxy)BroadPhase.GetUserData(proxyId);
			Result[Count++] = fixtureProxy.fixture;
			return Count != MaxFixtures;
		}
	}

	public void QueryAABB(QueryCallback callback, in AABB aabb)
	{
		UserQueryCallback query = new UserQueryCallback
		{
			BroadPhase = m_contactManager.m_broadPhase,
			Callback = callback
		};
		m_contactManager.m_broadPhase.Query(ref query, in aabb);
	}

	public void QueryDynamicAABB(QueryCallback callback, in AABB aabb)
	{
		UserQueryCallback query = new UserQueryCallback
		{
			BroadPhase = m_contactManager.m_broadPhase,
			Callback = callback
		};
		m_contactManager.m_broadPhase.Query(ref query, in aabb, dynamicOnly: true);
	}

	public int QueryAABB(out Fixture[] fixtures, in AABB aabb, int maxFixtures = 256)
	{
		Fixture[] result = new Fixture[maxFixtures];
		BufferQueryCallback query = new BufferQueryCallback
		{
			BroadPhase = m_contactManager.m_broadPhase,
			Result = result,
			Count = 0,
			MaxFixtures = maxFixtures
		};
		m_contactManager.m_broadPhase.Query(ref query, in aabb);
		fixtures = result;
		return query.Count;
	}

	public void RayCastPrecise(RayCastCallbackPrecise callback, in Vector2d point1, in Vector2d point2)
	{
		RayCastInput input = default(RayCastInput);
		input.maxFraction = 1f;
		input.p1 = point1;
		input.p2 = point2;
		m_contactManager.m_broadPhase.RayCast(internalCallback, in input);
		double internalCallback(RayCastInput input2, int proxyId)
		{
			FixtureProxy obj = (FixtureProxy)m_contactManager.m_broadPhase.GetUserData(proxyId);
			Fixture fixture = obj.fixture;
			int childIndex = obj.childIndex;
			if (fixture.RayCast(out var output, in input2, childIndex))
			{
				double fraction = output.fraction;
				Vector2d point3 = (1f - fraction) * input2.p1 + fraction * input2.p2;
				callback(fixture, point3, output.normal, fraction);
			}
			return input2.maxFraction;
		}
	}

	private void DrawJoint(Joint joint)
	{
		Body bodyA = joint.GetBodyA();
		Body bodyB = joint.GetBodyB();
		Transform transform = bodyA.GetTransform();
		Transform transform2 = bodyB.GetTransform();
		Vector2d p = transform.p;
		Vector2d p2 = transform2.p;
		Vector2d getAnchorA = joint.GetAnchorA;
		Vector2d getAnchorB = joint.GetAnchorB;
		Color color = new Color(0.5f, 0.8f, 0.8f);
		if (!(joint is DistanceJoint))
		{
			if (!(joint is PulleyJoint { GroundAnchorA: var groundAnchorA, GroundAnchorB: var groundAnchorB }))
			{
				if (!(joint is MouseJoint))
				{
					m_debugDraw.DrawSegment((Vec2)p, (Vec2)getAnchorA, in color);
					m_debugDraw.DrawSegment((Vec2)getAnchorA, (Vec2)getAnchorB, in color);
					m_debugDraw.DrawSegment((Vec2)p2, (Vec2)getAnchorB, in color);
				}
			}
			else
			{
				m_debugDraw.DrawSegment((Vec2)groundAnchorA, (Vec2)getAnchorA, in color);
				m_debugDraw.DrawSegment((Vec2)groundAnchorB, (Vec2)getAnchorB, in color);
				m_debugDraw.DrawSegment((Vec2)groundAnchorA, (Vec2)groundAnchorB, in color);
			}
		}
		else
		{
			m_debugDraw.DrawSegment((Vec2)getAnchorA, (Vec2)getAnchorB, in color);
		}
	}

	private void DrawFixture(Fixture fixture, Transform xf, Color color)
	{
		Shape shape = fixture.Shape;
		if (!(shape is CircleShape circleShape))
		{
			if (!(shape is PolygonShape { m_count: var count, m_vertices: var vertices }))
			{
				if (shape is EdgeShape edgeShape)
				{
					m_debugDraw.DrawSegment((Vec2)Box2D.NetStandard.Common.Math.Mul(xf, edgeShape.m_vertex1), (Vec2)Box2D.NetStandard.Common.Math.Mul(xf, edgeShape.m_vertex2), in color);
				}
				return;
			}
			Vector2d[] array = new Vector2d[8];
			for (int i = 0; i < count; i++)
			{
				array[i] = Box2D.NetStandard.Common.Math.Mul(xf, vertices[i]);
			}
			m_debugDraw.DrawSolidPolygon(Vec2.ConvertArray(array), count, in color);
		}
		else
		{
			Vector2d vector = Box2D.NetStandard.Common.Math.Mul(xf, circleShape.m_p);
			double radius = circleShape.m_radius;
			Vector2d vector2 = new Vector2d(xf.q.M11, xf.q.M21);
			m_debugDraw.DrawSolidCircle((Vec2)vector, radius, (Vec2)vector2, in color);
		}
	}

	public void DrawDebugData()
	{
		DrawFlags flags = m_debugDraw.Flags;
		if ((flags & DrawFlags.Shape) == DrawFlags.Shape)
		{
			for (Body body = m_bodyList; body != null; body = body.GetNext())
			{
				Transform xf = body.GetTransform();
				for (Fixture fixture = body.GetFixtureList(); fixture != null; fixture = fixture.GetNext())
				{
					if (body.Type() == BodyType.Dynamic && body.m_mass == 0f)
					{
						DrawShape(fixture, in xf, new Color(1f, 0f, 0f));
					}
					else if (!body.IsEnabled())
					{
						DrawShape(fixture, in xf, new Color(0.5f, 0.5f, 0.3f));
					}
					else if (body.Type() == BodyType.Static)
					{
						DrawShape(fixture, in xf, new Color(0.5f, 0.9f, 0.5f));
					}
					else if (body.Type() == BodyType.Kinematic)
					{
						DrawShape(fixture, in xf, new Color(0.5f, 0.5f, 0.9f));
					}
					else if (!body.IsAwake())
					{
						DrawShape(fixture, in xf, new Color(0.6f, 0.6f, 0.6f));
					}
					else
					{
						DrawShape(fixture, in xf, new Color(0.9f, 0.7f, 0.7f));
					}
				}
			}
		}
		if ((flags & DrawFlags.Joint) == DrawFlags.Joint)
		{
			for (Joint joint = m_jointList; joint != null; joint = joint.GetNext())
			{
				joint.Draw(m_debugDraw);
			}
		}
		if ((flags & DrawFlags.Pair) == DrawFlags.Pair)
		{
			Color color = new Color(0.3f, 0.9f, 0.9f);
			for (Contact contact = m_contactManager.m_contactList; contact != null; contact = contact.GetNext())
			{
				Fixture fixtureA = contact.GetFixtureA();
				Fixture fixtureB = contact.GetFixtureB();
				int childIndexA = contact.GetChildIndexA();
				int childIndexB = contact.GetChildIndexB();
				Vector2d center = fixtureA.GetAABB(childIndexA).GetCenter();
				Vector2d center2 = fixtureB.GetAABB(childIndexB).GetCenter();
				m_debugDraw.DrawSegment((Vec2)center, (Vec2)center2, in color);
			}
		}
		if ((flags & DrawFlags.Aabb) == DrawFlags.Aabb)
		{
			Color color2 = new Color(0.9f, 0.3f, 0.9f);
			BroadPhase broadPhase = m_contactManager.m_broadPhase;
			for (Body body2 = m_bodyList; body2 != null; body2 = body2.GetNext())
			{
				if (body2.IsEnabled())
				{
					for (Fixture fixture2 = body2.GetFixtureList(); fixture2 != null; fixture2 = fixture2.GetNext())
					{
						for (int i = 0; i < fixture2.m_proxyCount; i++)
						{
							FixtureProxy fixtureProxy = fixture2.m_proxies[i];
							AABB fatAABB = broadPhase.GetFatAABB(fixtureProxy.proxyId);
							Vec2[] vertices = new Vec2[4]
							{
								new Vec2(fatAABB.lowerBound.X, fatAABB.lowerBound.Y),
								new Vec2(fatAABB.upperBound.X, fatAABB.lowerBound.Y),
								new Vec2(fatAABB.upperBound.X, fatAABB.upperBound.Y),
								new Vec2(fatAABB.lowerBound.X, fatAABB.upperBound.Y)
							};
							m_debugDraw.DrawPolygon(in vertices, 4, in color2);
						}
					}
				}
			}
		}
		if ((flags & DrawFlags.CenterOfMass) == DrawFlags.CenterOfMass)
		{
			for (Body body3 = m_bodyList; body3 != null; body3 = body3.GetNext())
			{
				Transform xf2 = body3.GetTransform();
				xf2.p = body3.GetWorldCenterPrecise();
				m_debugDraw.DrawTransform(in xf2);
			}
		}
	}

	private void DrawShape(Fixture fixture, in Transform xf, in Color color)
	{
		Shape shape = fixture.Shape;
		if (!(shape is CircleShape circleShape))
		{
			if (!(shape is EdgeShape edgeShape))
			{
				if (!(shape is ChainShape { m_count: var count, m_vertices: var vertices }))
				{
					if (shape is PolygonShape { m_count: var count2 } polygonShape)
					{
						Vec2[] vertices2 = new Vec2[8];
						for (int i = 0; i < count2; i++)
						{
							vertices2[i] = Box2D.NetStandard.Common.Math.Mul(xf, polygonShape.m_vertices[i]);
						}
						m_debugDraw.DrawSolidPolygon(in vertices2, count2, in color);
					}
				}
				else
				{
					Vector2d position = Box2D.NetStandard.Common.Math.Mul(xf, vertices[0]);
					m_debugDraw.DrawPoint(in position, 4f, in color);
					for (int j = 1; j < count; j++)
					{
						Vector2d vector = Box2D.NetStandard.Common.Math.Mul(xf, vertices[j]);
						m_debugDraw.DrawSegment((Vec2)position, (Vec2)vector, in color);
						position = vector;
					}
				}
			}
			else
			{
				Vector2d position2 = Box2D.NetStandard.Common.Math.Mul(xf, edgeShape.m_vertex1);
				Vector2d position3 = Box2D.NetStandard.Common.Math.Mul(xf, edgeShape.m_vertex2);
				m_debugDraw.DrawSegment((Vec2)position2, (Vec2)position3, in color);
				if (!edgeShape.m_oneSided)
				{
					m_debugDraw.DrawPoint(in position2, 4f, in color);
					m_debugDraw.DrawPoint(in position3, 4f, in color);
				}
			}
		}
		else
		{
			Vec2 center = Box2D.NetStandard.Common.Math.Mul(xf, circleShape.m_p);
			double radius = circleShape.m_radius;
			Vec2 axis = Vector2d.Transform(new Vector2d(1f, 0f), xf.q);
			m_debugDraw.DrawSolidCircle(in center, radius, in axis, in color);
		}
	}
}
