using System;
using System.Collections.Generic;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Numerics;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Physics;

public sealed partial class PhysicsWorld
{
	internal readonly record struct GroundContact(int X0, int Y0, int X1, int Y1, double Min, double Max, double Skin)
	{
		internal bool Contains(int x, int y, int nx, int ny)
		{
			int dx = Math.Sign(X1 - X0), dy = Math.Sign(Y1 - Y0);
			if (nx != -dy || ny != dx)
				return false;
			return dx != 0
				? y == Y0 + Math.Min(ny, 0) && x >= Math.Min(X0, X1) && x < Math.Max(X0, X1)
				: x == X0 + Math.Min(nx, 0) && y >= Math.Min(Y0, Y1) && y < Math.Max(Y0, Y1);
		}
	}

	private readonly record struct SolvedGround(Contact Contact, Fixture Own, Fixture Ground, Terrain Terrain, int Version, long Chunk,
		int SolidVersion, Vector2d Position, float Angle, GroundContact Surface);
	private sealed class TrackedGround
	{
		internal long Step = -1;
		internal readonly List<SolvedGround> Solved = new();
	}
	private readonly Dictionary<Body, TrackedGround> _groundTracked = new();
	private readonly List<Body> _groundStale = new();
	internal bool HasGroundWatchers => _groundTracked.Count > 0;

	/// <summary>Track one opted-in body's actual post-solve ground contacts; no other body records a patch.</summary>
	internal void WatchGroundContacts(Body body)
	{
		if (body == null) {
			_groundTracked.Clear();
			return;
		}
		if (_groundTracked.Count == 1 && _groundTracked.TryGetValue(body, out var existing)) {
			if (body.IsAwake()) existing.Solved.Clear();
			return;
		}
		TrackedGround keep = _groundTracked.TryGetValue(body, out var prior) ? prior : new TrackedGround();
		_groundTracked.Clear();
		_groundTracked.Add(body, keep);
		if (body.IsAwake()) keep.Solved.Clear();
	}

	/// <summary>Track multiple opted-in bodies' actual post-solve ground contacts simultaneously.</summary>
	internal void WatchGroundContacts(IReadOnlyCollection<Body> bodies)
	{
		if (bodies == null || bodies.Count == 0) {
			_groundTracked.Clear();
			return;
		}
		if (bodies.Count == 1) {
			foreach (Body single in bodies) { WatchGroundContacts(single); return; }
		}
		_groundStale.Clear();
		foreach (Body existing in _groundTracked.Keys)
			if (!ContainsBody(bodies, existing))
				_groundStale.Add(existing);
		foreach (Body stale in _groundStale)
			_groundTracked.Remove(stale);
		_groundStale.Clear();
		foreach (Body body in bodies) {
			if (body == null) continue;
			if (!_groundTracked.TryGetValue(body, out var slot))
				_groundTracked[body] = slot = new TrackedGround();
			if (body.IsAwake())
				slot.Solved.Clear();
		}
	}

	private static bool ContainsBody(IReadOnlyCollection<Body> bodies, Body target)
	{
		foreach (Body b in bodies)
			if (ReferenceEquals(b, target)) return true;
		return false;
	}

	private void RecordGroundContact(Contact contact)
	{
		if (_groundTracked.Count == 0)
			return;
		Fixture a = contact.GetFixtureA(), b = contact.GetFixtureB();
		if (_groundTracked.TryGetValue(a.Body, out var slotA))
			RecordGroundContactFor(contact, a.Body, a, b, slotA);
		if (b.Body != a.Body && _groundTracked.TryGetValue(b.Body, out var slotB))
			RecordGroundContactFor(contact, b.Body, b, a, slotB);
	}

	private void RecordGroundContactFor(Contact contact, Body body, Fixture own, Fixture ground, TrackedGround tracked)
	{
		if (tracked.Step != _step) {
			tracked.Step = _step;
			tracked.Solved.Clear();
		}
		// TOI can report the same contact again in this step. A fresh unqualified report retires its earlier patch.
		for (int i = tracked.Solved.Count - 1; i >= 0; i--)
			if (tracked.Solved[i].Contact == contact)
				tracked.Solved.RemoveAt(i);
		if (!contact.IsEnabled() || !contact.IsTouching() || own.IsSensor() || ground.IsSensor() ||
			own.Shape is not NativePolygonShape || ground.Shape is not NativePolygonShape ||
			ground.Body.Type() != BodyType.Static || ground.FilterData.categoryBits != 1)
			return;
		Vector2d at = ToPixelsPrecise(ground.Body.GetPositionPrecise());
		int cx = (int)Math.Round(at.X / N), cy = (int)Math.Round(at.Y / N);
		long key = Key(cx, cy);
		if (!_terrain.TryGetValue(key, out var terrain) || terrain.Body != ground.Body ||
			_cells.GetChunk(cx, cy) is not { } chunk)
			return;
		if (!terrain.EdgesByFixture.TryGetValue(ground, out var edge) || edge.sand || edge.seam != 0)
			return;
		Vector2d start = ground.Body.GetWorldPointPrecise(TerrainVertex(ground.Body.GetPositionPrecise(), edge.x0, edge.y0));
		Vector2d end = ground.Body.GetWorldPointPrecise(TerrainVertex(ground.Body.GetPositionPrecise(), edge.x1, edge.y1));
		int dx = Math.Sign(edge.x1 - edge.x0), dy = Math.Sign(edge.y1 - edge.y0);
		if (!BodyContact.GroundPatch(contact, own, ground, start, end, -dy, dx, out var patch))
			return;
		var surface = new GroundContact(cx * N + edge.x0, cy * N + edge.y0, cx * N + edge.x1, cy * N + edge.y1,
			patch.Min, patch.Max, patch.Skin);
		tracked.Solved.Add(new(contact, own, ground, terrain, terrain.Version, key, chunk.SolidVersion,
			body.GetPositionPrecise(), body.GetAngle(), surface));
	}

	internal IEnumerable<GroundContact> SolvedGroundContacts(Body body)
	{
		if (body == null || !_groundTracked.TryGetValue(body, out var tracked) || body.IsAwake() && tracked.Step != _step)
			yield break;
		foreach (var row in tracked.Solved) {
			if (row.Position != body.GetPositionPrecise() || row.Angle != body.GetAngle() ||
				row.Own != body.GetFixtureList() || row.Own.GetNext() != null || row.Own.IsSensor() ||
				!_terrain.TryGetValue(row.Chunk, out var terrain) || row.Terrain != terrain || row.Version != terrain.Version ||
				row.SolidVersion != _cells.GetChunk((int)(row.Chunk >> 32), (int)row.Chunk)?.SolidVersion)
				continue;
			for (var link = body.GetContactList(); link != null; link = link.next) {
				if (link.contact != row.Contact || !row.Contact.IsEnabled() || !row.Contact.IsTouching() ||
					row.Ground.IsSensor() || row.Contact.GetFixtureA() != row.Ground && row.Contact.GetFixtureB() != row.Ground)
					continue;
				yield return row.Surface;
				break;
			}
		}
	}

	// The oriented native 1-cell frontier at the given occupied cell, in true Box2D metres.
	internal static Vector2d GroundCellBoundary(int x, int y, int nx, int ny)
	{
		int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
		Vector2d position = TerrainPosition(cx, cy);
		Vector2d local = TerrainVertex(position, (x & CellChunk.Mask) + (nx < 0 ? 1 : 0),
			(y & CellChunk.Mask) + (ny < 0 ? 1 : 0));
		return new(position.X + local.X, position.Y + local.Y);
	}
}
