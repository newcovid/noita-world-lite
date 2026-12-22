using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints.Revolute;
using Box2D.NetStandard.Dynamics.Joints.Weld;
using Box2D.NetStandard.Numerics;

namespace NoitaWorld.Core.Physics;
public sealed partial class PhysicsWorld
{
	private sealed class BodyIdentity(int value)
	{
		public readonly int Value = value;
	}

	private readonly ConditionalWeakTable<Body, BodyIdentity> _publishedBodies = new();
	private int _nextBodyIdentity;
	private readonly HashSet<Body> _islandSelected = new();
	private readonly Queue<Body> _islandQueue = new();
	private readonly HashSet<Body> _islandWriteOwned = new();
	private readonly Dictionary<Body, (long Key, Terrain Worker)> _islandWriteTerrain = new();
	private readonly List<Body> _islandWriteMembers = new();
	private readonly Dictionary<Body, int> _islandWriteIds = new();
	private readonly Dictionary<Fixture, int> _islandWriteFixtureIds = new();
	private readonly List<Fixture> _islandWriteFixtures = new();
	private readonly List<Link> _islandWriteJoints = new();
	private readonly List<Contact> _islandWriteContacts = new();

	public int PublishedId(Body b) => _publishedBodies.GetValue(b, _ => new(checked(++_nextBodyIdentity))).Value;
	/// <summary>Choose complete connected components. Ground alone never links every island standing on it.</summary>
	public IReadOnlyList<Body> IslandBodies(Func<Body, bool> inView)
	{
		_islandSelected.Clear();
		_islandQueue.Clear();
		for (int i = 0; i < _ownedBodies.Count; i++) {
			Body ob = _ownedBodies[i];
			if (inView(ob) && _islandSelected.Add(ob))
				_islandQueue.Enqueue(ob);
		}
		if (_islandSelected.Count == 0)
			return Array.Empty<Body>();
		while (_islandQueue.TryDequeue(out var b))
		{
			void Include(Body other)
			{
				if (_ownedBodySet.Contains(other) && _islandSelected.Add(other))
					_islandQueue.Enqueue(other);
			}

			for (var j = b.GetJointList(); j != null; j = j.next)
				Include(j.other);
			for (var c = b.GetContactList(); c != null; c = c.next)
				if (c.contact.IsTouching())
					Include(c.other);
		}

		var result = new Body[_islandSelected.Count];
		int count = 0;
		for (int i = 0; i < _ownedBodies.Count; i++) {
			Body ob = _ownedBodies[i];
			if (_islandSelected.Contains(ob))
				result[count++] = ob;
		}
		_islandSelected.Clear();
		return count == result.Length ? result : result[..count];
	}

	/// <summary>Body masks and actor identity belong to the caller. The solver records fixture order, worker
	/// occupancy, poses, two generations of contact speed, joint and contact warm starts at one completed step.</summary>
	public void WriteIsland(BinaryWriter w, IReadOnlyList<Body> bodies, Action<BinaryWriter, Body> owner = null)
	{
		var owned = _islandWriteOwned;
		var terrain = _islandWriteTerrain;
		var members = _islandWriteMembers;
		var ids = _islandWriteIds;
		var fixtureIds = _islandWriteFixtureIds;
		var fixtures = _islandWriteFixtures;
		var joints = _islandWriteJoints;
		var contacts = _islandWriteContacts;
		owned.Clear();
		terrain.Clear();
		members.Clear();
		ids.Clear();
		fixtureIds.Clear();
		fixtures.Clear();
		joints.Clear();
		contacts.Clear();
		try {
			for (int i = 0; i < bodies.Count; i++)
				owned.Add(bodies[i]);
			for (int i = 0; i < bodies.Count; i++)
			{
				var b = bodies[i];
				var area = CoveredChunks(b, 2);
				for (int y = area.y0; y <= area.y1; y++)
					for (int x = area.x0; x <= area.x1; x++)
						if (_terrain.TryGetValue(Key(x, y), out var t))
							terrain.TryAdd(t.Body, (Key(x, y), t));
			}

			// Include a recently moved body's preceding workers when one still owns a live contact.
			for (int i = 0; i < bodies.Count; i++)
			{
				var b = bodies[i];
				for (var c = b.GetContactList(); c != null; c = c.next)
					if (!owned.Contains(c.other) && !terrain.ContainsKey(c.other) && c.other != _ground &&
						_terrainKeyByBody.TryGetValue(c.other, out long tk) && _terrain.TryGetValue(tk, out Terrain tw))
						terrain[c.other] = (tk, tw);
			}

			w.Write(_step);
			w.Write(IslandSolver.PreviousInverseStep(B2));
			w.V(B2.GetGravityPrecise());
			for (var b = B2.GetBodyList(); b != null; b = b.GetNext())
				if (owned.Contains(b) || terrain.ContainsKey(b) || b == _ground)
					members.Add(b);
			members.Reverse(); // Box2D prepends bodies and fixtures.
			w.Write7BitEncodedInt(members.Count);
			for (int mIdx = 0; mIdx < members.Count; mIdx++)
			{
				var b = members[mIdx];
				ids.Add(b, ids.Count);
				bool worker = terrain.TryGetValue(b, out var descriptor);
				w.Write((byte)(worker ? 2 : b == _ground ? 0 : 1));
				IslandSolver.WriteBody(w, b);
				fixtures.Clear();
				for (var f = b.GetFixtureList(); f != null; f = f.GetNext())
					fixtures.Add(f);
				w.Write7BitEncodedInt(fixtures.Count);
				for (int i = fixtures.Count - 1; i >= 0; i--)
				{
					fixtureIds.Add(fixtures[i], fixtureIds.Count);
					IslandSolver.WriteFixture(w, fixtures[i]);
				}

				IslandSolver.WriteMotion(w, b);
				if (worker)
					WriteWorker(w, descriptor.Key, descriptor.Worker, fixtureIds);
				else if (b != _ground)
				{
					w.Write(PublishedId(b));
					w.Write(_forceAreas.Contains(b));
					w.Write(_sleepConversion.Contains(b));
					w.Write(_placed.ContainsKey(b));
					if (_placed.TryGetValue(b, out var placed))
					{
						w.Write(placed.at.X);
						w.Write(placed.at.Y);
						w.Write(placed.angle);
					}

					w.Write(ContactSpeed(b));
					w.Write(PreviousContactSpeed(b));
					_characterImages.TryGetValue(b, out var images);
					w.Write7BitEncodedInt(images?.Count ?? 0);
					if (images != null)
						foreach (var polygon in images)
						{
							w.Write7BitEncodedInt(polygon.Length);
							foreach (var v in polygon)
								w.V(v);
						}

					owner?.Invoke(w, b);
				}
			}

			for (int i = 0; i < _links.Count; i++) {
				var l = _links[i];
				if (ids.ContainsKey(l.Joint.GetBodyA()) && ids.ContainsKey(l.Joint.GetBodyB()))
					joints.Add(l);
			}
			w.Write7BitEncodedInt(joints.Count);
			for (int i = 0; i < joints.Count; i++)
			{
				var j = joints[i];
				w.Write7BitEncodedInt(ids[j.Joint.GetBodyA()]);
				w.Write7BitEncodedInt(ids[j.Joint.GetBodyB()]);
				WriteIslandJoint(w, j);
			}

			for (var c = B2.GetContactList(); c != null; c = c.GetNext())
				if (fixtureIds.ContainsKey(c.GetFixtureA()) && fixtureIds.ContainsKey(c.GetFixtureB()))
					contacts.Add(c);
			w.Write7BitEncodedInt(contacts.Count);
			for (int i = contacts.Count - 1; i >= 0; i--)
			{
				var c = contacts[i];
				w.Write7BitEncodedInt(fixtureIds[c.GetFixtureA()]);
				w.Write7BitEncodedInt(fixtureIds[c.GetFixtureB()]);
				IslandContacts.Write(w, c);
			}
		}
		finally {
			owned.Clear();
			terrain.Clear();
			members.Clear();
			ids.Clear();
			fixtureIds.Clear();
			fixtures.Clear();
			joints.Clear();
			contacts.Clear();
		}
	}

	/// <summary>Restore into a fresh private world and publish only after the complete payload validates.</summary>
	public void ReadIsland(BinaryReader r, Action<BinaryReader, int, Body> owner = null, Func<float, float, float, float, bool> hook = null)
	{
		if (_ownedBodies.Count != 0 || _terrain.Count != 0 || _ground != null)
			throw new InvalidOperationException("rigid restore requires a fresh solver");
		_step = r.ReadInt64();
		IslandSolver.PreviousInverseStep(B2) = IslandSolver.D(r);
		B2.SetGravity(r.V());
		var bodies = new Body[IslandSolver.Count(r, 65536)];
		var fixtures = new List<Fixture>();
		var labels = new HashSet<int>();
		for (int k = 0; k < bodies.Length; k++)
		{
			byte kind = r.ReadByte();
			if (kind > 2)
				throw new InvalidDataException("rigid member type");
			var b = bodies[k] = IslandSolver.ReadBody(r, B2);
			int count = IslandSolver.Count(r, 65536);
			for (int i = 0; i < count; i++)
				fixtures.Add(IslandSolver.ReadFixture(r, b));
			IslandSolver.ReadMotion(r, b);
			if (kind == 0)
			{
				if (_ground != null)
					throw new InvalidDataException("duplicate joint ground");
				_ground = b;
			}
			else if (kind == 2)
				ReadWorker(r, b, fixtures);
			else
			{
				int id = r.ReadInt32();
				if (id <= 0 || !labels.Add(id))
					throw new InvalidDataException("duplicate rigid body");
				_publishedBodies.Add(b, new(id));
				_nextBodyIdentity = Math.Max(_nextBodyIdentity, id);
				_ownedBodies.Add(b);
				_ownedBodySet.Add(b);
				BodySetVersion++;
				if (b.Type() == BodyType.Dynamic)
					_dynamic.Add(b);
				if (r.ReadBoolean())
					_forceAreas.Add(b);
				if (r.ReadBoolean())
					_sleepConversion.Add(b);
				if (r.ReadBoolean())
					_placed[b] = (new(r.ReadSingle(), r.ReadSingle()), r.ReadSingle());
				float speed = r.ReadSingle(), previous = r.ReadSingle();
				if (speed != 0)
					_contactSpeed[b] = speed;
				if (previous != 0)
					_previousContactSpeed[b] = previous;
				int images = IslandSolver.Count(r, 65536);
				if (images > 0)
				{
					var list = _characterImages[b] = new(images);
					for (int i = 0; i < images; i++)
					{
						var v = new Vector2d[IslandSolver.Count(r, 65536)];
						for (int n = 0; n < v.Length; n++)
							v[n] = r.V();
						list.Add(v);
					}
				}

				owner?.Invoke(r, id, b);
			}
		}

		int joints = IslandSolver.Count(r, 65536);
		for (int i = 0; i < joints; i++)
			ReadIslandJoint(r, bodies[IslandSolver.Count(r, bodies.Length - 1)], bodies[IslandSolver.Count(r, bodies.Length - 1)], hook);
		int contacts = IslandSolver.Count(r, 524288);
		for (int i = 0; i < contacts; i++)
			IslandContacts.Restore(r, B2, fixtures[IslandSolver.Count(r, fixtures.Count - 1)], fixtures[IslandSolver.Count(r, fixtures.Count - 1)]);
	}

	private static void WriteWorker(BinaryWriter w, long key, Terrain t, Dictionary<Fixture, int> ids)
	{
		w.Write(key);
		w.Write(t.Version);
		w.Write(t.BuiltAt);
		w.Write(t.UsedAt);
		w.Write(t.Pending);
		w.Write(t.LastFull);
		w.Write(t.LastRan);
		w.Write(t.Changed);
		foreach (ushort m in t.Material)
			w.Write(m);
		w.Write(t.Values);
		w.Write7BitEncodedInt(t.Edges.Count);
		foreach (var(e, f)in t.Edges)
		{
			w.Write((short)e.x0);
			w.Write((short)e.y0);
			w.Write((short)e.x1);
			w.Write((short)e.y1);
			w.Write(e.thin);
			w.Write(e.sand);
			w.Write(e.seam);
			w.Write7BitEncodedInt(ids[f]);
		}
	}

	private void ReadWorker(BinaryReader r, Body body, List<Fixture> fixtures)
	{
		long key = r.ReadInt64();
		var t = new Terrain
		{
			Body = body,
			Order = ++_nextTerrainOrder,
			Version = r.ReadInt32(),
			BuiltAt = r.ReadInt64(),
			UsedAt = r.ReadInt64(),
			Pending = r.ReadBoolean(),
			LastFull = r.ReadInt64(),
			LastRan = r.ReadInt64(),
			Changed = r.ReadBoolean()
		};
		for (int i = 0; i < t.Material.Length; i++)
			t.Material[i] = r.ReadUInt16();
		r.BaseStream.ReadExactly(t.Values);
		int edges = IslandSolver.Count(r, 65536);
		for (int i = 0; i < edges; i++)
		{
			var e = new TerrainEdge(r.ReadInt16(), r.ReadInt16(), r.ReadInt16(), r.ReadInt16(), r.ReadBoolean(), r.ReadBoolean(), r.ReadByte());
			var f = fixtures[IslandSolver.Count(r, fixtures.Count - 1)];
			if (f.Body != body || !t.Edges.TryAdd(e, f) || !t.EdgesByFixture.TryAdd(f, e))
				throw new InvalidDataException("rigid terrain edge");
		}

		if (!_terrain.TryAdd(key, t))
			throw new InvalidDataException("duplicate rigid worker");
		_terrainEdgeCount += t.Edges.Count;
		_terrainKeyByBody[body] = key;
		if (t.Pending && !t.InPendingQueue) {
			t.InPendingQueue = true;
			_pendingTerrain.Add(key);
		}
		if (t.Changed && !t.InChangedQueue) {
			t.InChangedQueue = true;
			_changedTerrain.Add((t.Order, key));
		}
	}

	private static void WriteIslandJoint(BinaryWriter w, Link l)
	{
		w.Write(l.Weld);
		w.Write(l.Limit);
		w.Write(l.BreakDistance);
		w.Write(l.BreakShear);
		w.Write(l.PeakForce);
		w.Write(l.HookX);
		w.Write(l.HookY);
		w.Write(l.HookRayX);
		w.Write(l.HookRayY);
		w.Write(l.Source);
		w.Write(l.MotorSpeed);
		w.Write(l.MotorTorque);
		w.Write(l.ReferenceAngle);
		if (l.Joint is WeldJoint weld)
		{
			w.V(IslandSolver.AnchorA(weld));
			w.V(IslandSolver.AnchorB(weld));
			w.Write(IslandSolver.Angle(weld));
			w.Write(weld.Stiffness);
			w.Write(weld.Damping);
			IslandSolver.WriteJoint(w, weld);
		}
		else if (l.Joint is RevoluteJoint pin)
		{
			w.V(IslandSolver.AnchorA(pin));
			w.V(IslandSolver.AnchorB(pin));
			w.Write(IslandSolver.Angle(pin));
			w.Write(pin.IsMotorEnabled);
			w.Write(pin.MotorSpeedPrecise);
			w.Write(IslandSolver.MaxMotor(pin));
			w.Write(pin.IsLimitEnabled);
			w.Write(pin.LowerLimit);
			w.Write(pin.UpperLimit);
			IslandSolver.WriteJoint(w, pin);
		}
		else
			throw new InvalidDataException("unknown rigid joint");
	}

	private void ReadIslandJoint(BinaryReader r, Body a, Body b, Func<float, float, float, float, bool> hook)
	{
		var l = new Link
		{
			Weld = r.ReadBoolean(),
			Limit = r.ReadSingle(),
			BreakDistance = r.ReadSingle(),
			BreakShear = r.ReadSingle(),
			PeakForce = r.ReadSingle(),
			HookX = r.ReadSingle(),
			HookY = r.ReadSingle(),
			HookRayX = r.ReadSingle(),
			HookRayY = r.ReadSingle(),
			Source = r.ReadInt32(),
			MotorSpeed = r.ReadSingle(),
			MotorTorque = r.ReadSingle(),
			ReferenceAngle = r.ReadSingle()
		};
		if (hook != null && (l.HookRayX != 0 || l.HookRayY != 0))
			l.Hold = () => hook(l.HookX, l.HookY, l.HookRayX, l.HookRayY);
		var aa = r.V();
		var bb = r.V();
		double reference = IslandSolver.D(r);
		if (l.Weld)
		{
			var def = new WeldJointDef
			{
				bodyA = a,
				bodyB = b,
				localAnchorA = aa,
				localAnchorB = bb,
				referenceAngle = reference,
				stiffness = IslandSolver.D(r),
				damping = IslandSolver.D(r)
			};
			var j = (WeldJoint)B2.CreateJoint(def);
			l.Joint = j;
			IslandSolver.ReadJoint(r, j);
		}
		else
		{
			var def = new RevoluteJointDef
			{
				bodyA = a,
				bodyB = b,
				localAnchorA = aa,
				localAnchorB = bb,
				referenceAngle = reference,
				enableMotor = r.ReadBoolean(),
				motorSpeed = IslandSolver.D(r),
				maxMotorTorque = IslandSolver.D(r),
				enableLimit = r.ReadBoolean(),
				lowerAngle = IslandSolver.D(r),
				upperAngle = IslandSolver.D(r)
			};
			var j = (RevoluteJoint)B2.CreateJoint(def);
			j.SetMaxMotorTorque(def.maxMotorTorque);
			l.Joint = j;
			IslandSolver.ReadJoint(r, j);
		}

		_links.Add(l);
	}
}
