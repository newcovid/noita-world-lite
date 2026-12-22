using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.World.Callbacks;

namespace Box2D.NetStandard.Dynamics.World;

internal class ContactManager
{
	// Track fixture children for broad-phase duplicate checks. The linked lists still define contact order.
	private readonly HashSet<ContactPair> m_contactPairs = new();

	private readonly struct ContactPair(Fixture fixtureA, int childA, Fixture fixtureB, int childB) : IEquatable<ContactPair>
	{
		private readonly Fixture _fixtureA = fixtureA, _fixtureB = fixtureB;
		private readonly int _childA = childA, _childB = childB;

		public bool Equals(ContactPair other) =>
			(_fixtureA == other._fixtureA && _childA == other._childA && _fixtureB == other._fixtureB && _childB == other._childB) ||
			(_fixtureA == other._fixtureB && _childA == other._childB && _fixtureB == other._fixtureA && _childB == other._childA);

		public override bool Equals(object obj) => obj is ContactPair pair && Equals(pair);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public override int GetHashCode()
		{
			uint a = ((uint)_fixtureA.m_proxyKey * 2654435761u) ^ (uint)(_childA * 2246822519u);
			uint b = ((uint)_fixtureB.m_proxyKey * 2654435761u) ^ (uint)(_childB * 2246822519u);
			uint lo = a < b ? a : b;
			uint hi = a < b ? b : a;
			uint h = (lo * 3266489917u) + (hi * 668265263u);
			h ^= h >> 15;
			h *= 2246822519u;
			h ^= h >> 13;
			return (int)h;
		}
	}

	private readonly World m_world;

	private readonly Action<object, object> _addPairCallback;

	private long m_nextListOrder;

	internal BroadPhase m_broadPhase;

	internal int m_contactCount;

	internal ContactFilter m_contactFilter;

	internal Contact m_contactList;

	internal ContactListener m_contactListener;

	internal ContactManager(World world = null)
	{
		m_world = world;
		m_contactList = null;
		m_contactCount = 0;
		m_contactFilter = new ContactFilter();
		m_contactListener = null;
		m_broadPhase = new BroadPhase();
		_addPairCallback = AddPair;
	}

	internal void Destroy(Contact c)
	{
		Fixture fixtureA = c.FixtureA;
		Fixture fixtureB = c.FixtureB;
		Body body = fixtureA.Body;
		Body body2 = fixtureB.Body;
		if (m_contactListener != null && c.Touching)
		{
			if (!m_contactListener.TransientManifold)
			{
				c.MarkManifoldRetained();
			}
			m_contactListener.EndContact(in c);
		}
		if (c.m_prev != null)
		{
			c.m_prev.m_next = c.m_next;
		}
		if (c.m_next != null)
		{
			c.m_next.m_prev = c.m_prev;
		}
		if (c == m_contactList)
		{
			m_contactList = c.m_next;
		}
		if (c.m_nodeA.prev != null)
		{
			c.m_nodeA.prev.next = c.m_nodeA.next;
		}
		if (c.m_nodeA.next != null)
		{
			c.m_nodeA.next.prev = c.m_nodeA.prev;
		}
		if (c.m_nodeA == body.m_contactList)
		{
			body.m_contactList = c.m_nodeA.next;
		}
		if (c.m_nodeB.prev != null)
		{
			c.m_nodeB.prev.next = c.m_nodeB.next;
		}
		if (c.m_nodeB.next != null)
		{
			c.m_nodeB.next.prev = c.m_nodeB.prev;
		}
		if (c.m_nodeB == body2.m_contactList)
		{
			body2.m_contactList = c.m_nodeB.next;
		}
		m_contactPairs.Remove(new ContactPair(fixtureA, c.ChildIndexA, fixtureB, c.ChildIndexB));
		fixtureA.m_contactCount--;
		fixtureB.m_contactCount--;
		m_contactCount--;
		if (c.m_toiHeapIndex >= 0 && m_world != null)
		{
			m_world.RemoveFromToiHeap(c);
		}
		c.m_inWorld = false;
		Contact.Return(c);
	}

	internal void Collide()
	{
		Contact contact = m_contactList;
		while (contact != null)
		{
			Fixture fixtureA = contact.FixtureA;
			Fixture fixtureB = contact.FixtureB;
			int childIndexA = contact.ChildIndexA;
			int childIndexB = contact.ChildIndexB;
			Body other = fixtureA.Body;
			Body body = fixtureB.Body;
			if ((contact.m_flags & CollisionFlags.Filter) == CollisionFlags.Filter)
			{
				if (!body.ShouldCollide(in other))
				{
					Contact contact2 = contact;
					contact = contact2.GetNext();
					Destroy(contact2);
					continue;
				}
				if (m_contactFilter != null && !m_contactFilter.ShouldCollide(fixtureA, fixtureB))
				{
					Contact contact3 = contact;
					contact = contact3.GetNext();
					Destroy(contact3);
					continue;
				}
				contact.m_flags &= ~CollisionFlags.Filter;
			}
			bool num = other.IsAwake() && other.m_type != BodyType.Static;
			bool flag = body.IsAwake() && body.m_type != BodyType.Static;
			if (!num && !flag)
			{
				contact = contact.GetNext();
				continue;
			}
			int proxyId = fixtureA.m_proxies[childIndexA].proxyId;
			int proxyId2 = fixtureB.m_proxies[childIndexB].proxyId;
			if (!m_broadPhase.TestOverlap(proxyId, proxyId2))
			{
				Contact contact4 = contact;
				contact = contact4.GetNext();
				Destroy(contact4);
			}
			else
			{
				contact.Update(m_contactListener);
				contact = contact.GetNext();
			}
		}
	}

	internal void FindNewContacts()
	{
		m_broadPhase.UpdatePairs(_addPairCallback);
	}

	private void AddPair(object proxyUserDataA, object proxyUserDataB)
	{
		FixtureProxy obj = (FixtureProxy)proxyUserDataA;
		FixtureProxy fixtureProxy = (FixtureProxy)proxyUserDataB;
		Fixture fixture = obj.fixture;
		Fixture fixture2 = fixtureProxy.fixture;
		int childIndex = obj.childIndex;
		int childIndex2 = fixtureProxy.childIndex;
		Body other = fixture.Body;
		Body body = fixture2.Body;
		if (other == body || !body.ShouldCollide(in other))
		{
			return;
		}
		var pair = new ContactPair(fixture, childIndex, fixture2, childIndex2);
		if (m_contactPairs.Contains(pair))
		{
			return;
		}
		if (m_contactFilter != null && !m_contactFilter.ShouldCollide(fixture, fixture2))
		{
			return;
		}
		Contact contact = Contact.Create(fixture, childIndex, fixture2, childIndex2);
		if (contact != null)
		{
			m_contactPairs.Add(pair);
			fixture = contact.GetFixtureA();
			fixture2 = contact.GetFixtureB();
			childIndex = contact.GetChildIndexA();
			childIndex2 = contact.GetChildIndexB();
			other = fixture.GetBody();
			body = fixture2.GetBody();
			contact.m_listOrder = --m_nextListOrder;
			contact.m_inWorld = true;
			contact.m_prev = null;
			contact.m_next = m_contactList;
			if (m_contactList != null)
			{
				m_contactList.m_prev = contact;
			}
			m_contactList = contact;
			contact.m_nodeA.contact = contact;
			contact.m_nodeA.other = body;
			contact.m_nodeA.prev = null;
			contact.m_nodeA.next = other.m_contactList;
			if (other.m_contactList != null)
			{
				other.m_contactList.prev = contact.m_nodeA;
			}
			other.m_contactList = contact.m_nodeA;
			contact.m_nodeB.contact = contact;
			contact.m_nodeB.other = other;
			contact.m_nodeB.prev = null;
			contact.m_nodeB.next = body.m_contactList;
			if (body.m_contactList != null)
			{
				body.m_contactList.prev = contact.m_nodeB;
			}
			body.m_contactList = contact.m_nodeB;
			fixture.m_contactCount++;
			fixture2.m_contactCount++;
			m_contactCount++;
			if (m_world != null && m_world._inSolveToi)
			{
				m_world.OnContactAddedInToi(contact);
			}
		}
	}
}
