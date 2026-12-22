using System;
using System.Numerics;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Contacts;

namespace NoitaWorld.Core.Physics;

/// <summary>Zero-allocation access to the pinned Box2D fork's contact manifold and world-space contact patch.</summary>
internal static class BodyContact
{
	private static readonly double GroundRadius = new NativePolygonShape().RadiusPrecise;

	internal static double GroundSkin(Fixture body) => body.Shape.RadiusPrecise + GroundRadius;

	internal static bool GroundPatch(Contact contact, Fixture body, Fixture terrain, Vector2d start, Vector2d end,
		int nx, int ny, out (double Min, double Max, double Skin) patch)
	{
		patch = default;
		int count = contact.CurrentManifold.PointCount;
		if (count <= 0 || Math.Abs(nx) + Math.Abs(ny) != 1)
			return false;
		count = contact.GetWorldManifoldData(out Vector2d worldNormal, out Vector2d point0, out double sep0, out Vector2d point1, out double sep1);
		if (count <= 0)
			return false;
		bool first = contact.GetFixtureA() == body;
		Vector2d normal = first ? worldNormal : new(-worldNormal.X, -worldNormal.Y);
		double towardsGround = normal.X * nx + normal.Y * ny;
		double radius = terrain.Shape.RadiusPrecise, skin = radius + body.Shape.RadiusPrecise;
		if (!(towardsGround > 0 && skin > 0 && double.IsFinite(skin)) ||
			terrain.Shape is not PolygonShape polygon)
			return false;
		bool actualStart = false, actualEnd = false;
		int vertexCount = polygon.VertexCount;
		for (int v = 0; v < vertexCount; v++) {
			var world = terrain.Body.GetWorldPointPrecise(polygon.GetVertexPrecise(v));
			actualStart |= world == start;
			actualEnd |= world == end;
		}
		if (!actualStart || !actualEnd)
			return false;

		double along0 = nx != 0 ? start.Y : start.X, along1 = nx != 0 ? end.Y : end.X;
		double minAlong = Math.Min(along0, along1) - radius, maxAlong = Math.Max(along0, along1) + radius;
		double min = double.PositiveInfinity, max = double.NegativeInfinity;
		for (int i = 0; i < count; i++) {
			Vector2d point = i == 0 ? point0 : point1;
			double sep = i == 0 ? sep0 : sep1;
			// WorldManifold reports the midpoint between shape skins. Project back to the bare terrain polygon.
			double toFace = sep / 2 + radius;
			double x = point.X + normal.X * toFace, y = point.Y + normal.Y * toFace;
			double plane = (x - start.X) * nx + (y - start.Y) * ny;
			double along = nx != 0 ? y : x;
			if (!(Math.Abs(plane) <= radius && along >= minAlong && along <= maxAlong))
				continue;
			min = Math.Min(min, along);
			max = Math.Max(max, along);
		}
		if (min > max)
			return false;
		patch = (min, max, skin);
		return true;
	}

	/// <summary>Noita records world point 0 only when GetPointStates says point 0 was added.</summary>
	internal static bool NewPoint(Contact contact, Manifold old, out Vector2 point)
	{
		point = default;
		Manifold current = contact.CurrentManifold;
		if (current.PointCount == 0) return false;
		uint id = current.GetPointKey(0);
		int oldCount = old.PointCount;
		for (int i = 0; i < oldCount; i++)
			if (old.GetPointKey(i) == id) return false;
		if (!contact.TryGetWorldManifoldPoint0(out Vector2d p0))
			return false;
		point = (Vector2)p0;
		return true;
	}
}
