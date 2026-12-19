using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;

namespace NoitaWorld.Core.Physics;

public sealed partial class PhysicsWorld
{
	/// <summary>Move pending private bodies to the restored solver at the same presentation phase.
	/// A matched body keeps the server's solver state. An unmatched birth keeps its own motion, constraints,
	/// fixture ordering and contact history. Component and joint handles are returned to the owning world.</summary>
	public void RetainBodies(PhysicsWorld target, IReadOnlyCollection<Body> local, Dictionary<Body, Body> mapped,
		Dictionary<Link, Link> links)
	{
		if (local.Count == 0) return;
		var localSet = local.ToHashSet();
		var cloned = new HashSet<Body>();
		var fixtures = new Dictionary<Fixture, Fixture>();
		using var buffer = new MemoryStream();
		using var write = new BinaryWriter(buffer);
		using var read = new BinaryReader(buffer);

		foreach (var b in local) {
			if (!mapped.TryGetValue(b, out var next)) {
				buffer.SetLength(0);
				IslandSolver.WriteBody(write, b);
				var fs = new List<Fixture>();
				for (var f = b.GetFixtureList(); f != null; f = f.GetNext()) fs.Add(f);
				for (int i = fs.Count - 1; i >= 0; --i) IslandSolver.WriteFixture(write, fs[i]);
				IslandSolver.WriteMotion(write, b);
				buffer.Position = 0;
				next = IslandSolver.ReadBody(read, target.B2);
				for (int i = fs.Count - 1; i >= 0; --i) fixtures[fs[i]] = IslandSolver.ReadFixture(read, next);
				IslandSolver.ReadMotion(read, next);
				target._ownedBodies.Add(next);
				target._ownedBodySet.Add(next);
				target.BodySetVersion++;
				if (next.Type() == BodyType.Dynamic) target._dynamic.Add(next);
				if (_placed.TryGetValue(b, out var at)) target._placed[next] = at;
				if (_forceAreas.Contains(b)) target._forceAreas.Add(next);
				if (_sleepConversion.Contains(b)) target._sleepConversion.Add(next);
				if (_characterImages.TryGetValue(b, out var images)) target._characterImages[next] = images;
				if (_contactSpeed.TryGetValue(b, out var speed)) target._contactSpeed[next] = speed;
				if (_previousContactSpeed.TryGetValue(b, out speed)) target._previousContactSpeed[next] = speed;
				mapped.Add(b, next);
				cloned.Add(b);
			}
			next.SetUserData(b.UserData);
		}

		// Actual worker edges may have changed during flight. Transfer cached contact impulses only when
		// the individual edge or exact ordered shape still exists in the new physical state.
		if (_ground != null) mapped[_ground] = target.Ground;
		var needed = new HashSet<Fixture>();
		foreach (var birth in cloned)
			for (var edge = birth.GetContactList(); edge != null; edge = edge.next) {
				var contact = edge.contact;
				Fixture other = contact.GetFixtureA().Body == birth ? contact.GetFixtureB() : contact.GetFixtureA();
				if (!cloned.Contains(other.Body)) needed.Add(other);
			}
		if (needed.Count != 0) {
			foreach (var (key, t) in _terrain) {
				if (!target._terrain.TryGetValue(key, out var replacement)) continue;
				foreach (var (edge, f) in t.Edges)
					if (needed.Remove(f) && replacement.Edges.TryGetValue(edge, out var other)) fixtures[f] = other;
				if (needed.Count == 0) break;
			}
			foreach (var old in needed.Select(f => f.Body).Distinct()) {
				if (!mapped.TryGetValue(old, out var next)) continue;
				for (Fixture f = old.GetFixtureList(), n = next.GetFixtureList(); f != null && n != null; f = f.GetNext(), n = n.GetNext()) {
					if (!needed.Contains(f)) continue;
					buffer.SetLength(0);
					IslandSolver.WriteFixture(write, f);
					int size = (int)buffer.Length;
					IslandSolver.WriteFixture(write, n);
					var bytes = buffer.GetBuffer();
					if (size * 2 == buffer.Length && bytes.AsSpan(0, size).SequenceEqual(bytes.AsSpan(size, size))) fixtures[f] = n;
				}
			}
		}

		var adopted = new HashSet<Link>();
		foreach (var old in _links) {
			Body fromA = old.Joint.GetBodyA(), fromB = old.Joint.GetBodyB();
			if (!localSet.Contains(fromA) && !localSet.Contains(fromB)) continue;
			if (!mapped.TryGetValue(fromA, out var a) || !mapped.TryGetValue(fromB, out var b)) continue;
			Link next = null;
			if (!cloned.Contains(fromA) && !cloned.Contains(fromB)) {
				next = target._links.FirstOrDefault(l => !adopted.Contains(l) && l.Source == old.Source && l.Weld == old.Weld &&
					l.Joint.GetBodyA() == a && l.Joint.GetBodyB() == b);
				if (next == null) continue; // The confirmed island broke this joint.
			}
			else {
				buffer.SetLength(0);
				WriteIslandJoint(write, old);
				buffer.Position = 0;
				target.ReadIslandJoint(read, a, b, null);
				next = target._links[^1];
			}
			next.Hold = old.Hold; next.UserData = old.UserData;
			links[old] = next;
			adopted.Add(next);
		}
		for (var contact = B2.GetContactList(); contact != null; contact = contact.GetNext()) {
			var f = contact.GetFixtureA(); var g = contact.GetFixtureB();
			if (!cloned.Contains(f.Body) && !cloned.Contains(g.Body)) continue;
			if (!fixtures.TryGetValue(f, out var a) || !fixtures.TryGetValue(g, out var b)) continue;
			buffer.SetLength(0);
			IslandContacts.Write(write, contact);
			buffer.Position = 0;
			IslandContacts.Restore(read, target.B2, a, b);
		}
	}
}
