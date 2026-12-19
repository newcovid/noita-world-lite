using System;
using System.Collections.Generic;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Microsoft.Xna.Framework;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerBodies
{
	private sealed record FormerFixture(Mirror Owner, Shape Shape, int Child, Transform Before, Transform After,
		AABB Start, AABB End, bool Carries, CastEventKey Source);
	private readonly Dictionary<(int, int),List<FormerFixture>> _movedFixtures = new();
	private readonly List<FormerFixture> _wideFixtures = new();
	private bool HasFormerFixtures => _movedFixtures.Count != 0 || _wideFixtures.Count != 0;
	private void ClearFormerFixtures() { _movedFixtures.Clear(); _wideFixtures.Clear(); }

	// Primitive fixtures have no material pixels. Use Box2D's own old/new fixtures for shots and its
	// actual published contact boxes for normal player movement. Only the former bounds can be vacated.
	private void RememberPrimitivePose(Mirror owner, Transform before, CastEventKey source)
	{
		var after = owner.Body.GetTransform();
		for (var fixture = owner.Body.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
			var shape = fixture.Shape;
			for (int child = 0; child < shape.GetChildCount(); child++) {
				shape.ComputeAABB(out var start, before, child);
				shape.ComputeAABB(out var end, after, child);
				var old = new FormerFixture(owner, shape, child, before, after, start, end, fixture.UserData != PhysicsWorld.PassThrough, source);
				int x0 = FixtureChunk(start.LowerBound.X), y0 = FixtureChunk(start.LowerBound.Y);
				int x1 = FixtureChunk(start.UpperBound.X), y1 = FixtureChunk(start.UpperBound.Y);
				if ((x1 - (long)x0 + 1) * (y1 - (long)y0 + 1) > 64) { _wideFixtures.Add(old); continue; }
				for (int cy = y0; cy <= y1; cy++) for (int cx = x0; cx <= x1; cx++) {
					if (!_movedFixtures.TryGetValue((cx,cy),out var list)) _movedFixtures.Add((cx,cy),list = new());
					list.Add(old);
				}
			}
		}
	}
	private static int FixtureChunk(float metres) => (int)MathF.Floor(metres * PhysicsWorld.PxPerMeter) >> CellChunk.Bits;

	private void ReadFormerFixtures(Vector2 from, Vector2 to, ISet<CastEventKey> reads, bool ray, Func<Mirror,bool> accepts = null)
	{
		if (!HasFormerFixtures) return;
		const float scale = NoitaScale.Px * PhysicsWorld.PxPerMeter;
		var a = from / scale; var b = to / scale;
		var min = Vector2.Min(a, b); var max = Vector2.Max(a, b);
		var input = new RayCastInput { p1 = new(a.X, a.Y), p2 = new(b.X, b.Y), maxFraction = 1 };
		int x0 = FixtureChunk(min.X), y0 = FixtureChunk(min.Y), x1 = FixtureChunk(max.X), y1 = FixtureChunk(max.Y);
		for (int cy = y0; cy <= y1; cy++) for (int cx = x0; cx <= x1; cx++) {
			if (!_movedFixtures.TryGetValue((cx,cy),out var bucket)) continue;
			foreach (var old in bucket) Visit(old);
		}
		foreach (var old in _wideFixtures) Visit(old);
		void Visit(FormerFixture old)
		{
			if (reads.Contains(old.Source) || !Intersects(old.Start)) return;
			if (ray) {
				if (!old.Shape.RayCast(out var prior, input, old.Before, old.Child)) return;
				if (old.Shape.RayCast(out var next, input, old.After, old.Child) && Math.Abs(prior.fraction - next.fraction) < 1e-7) return;
				if (accepts != null && !accepts(old.Owner)) return;
			} else if (!old.Carries || Intersects(old.End)) return;
			reads.Add(old.Source);
		}
		bool Intersects(AABB bounds) => bounds.LowerBound.X <= max.X && bounds.UpperBound.X >= min.X &&
			bounds.LowerBound.Y <= max.Y && bounds.UpperBound.Y >= min.Y;
	}
}
