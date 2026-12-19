using System;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Contacts;

namespace NoitaWorld.Core.Physics;

/// <summary>Access to the pinned Box2D port's internal manifold, compiled once rather than reflected per contact.</summary>
internal static class BodyContact
{
	private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	private static readonly Func<Contact, Manifold> ManifoldOf = MakeManifold();
	private static readonly Func<Manifold, int> Count = MakeCount();
	private static readonly Func<Manifold, int, uint> Id = MakeId();
	private static readonly Func<Contact, Vector2> Point = MakePoint();
	private static readonly Func<Contact, SolverPatch> WorldPatch = MakeWorldPatch();
	private static readonly Func<Shape, double> Radius = MakeRadius();
	private static readonly double GroundRadius = Radius(new NativePolygonShape());

	private readonly record struct SolverPatch(Vector2d Normal, Vector2d[] Points, double[] Separations);

	internal static double GroundSkin(Fixture body) => Radius(body.Shape) + GroundRadius;

	internal static bool GroundPatch(Contact contact, Fixture body, Fixture terrain, Vector2d start, Vector2d end,
		int nx, int ny, out (double Min, double Max, double Skin) patch)
	{
		patch = default;
		int count = Count(ManifoldOf(contact));
		if (count <= 0 || Math.Abs(nx) + Math.Abs(ny) != 1)
			return false;
		var manifold = WorldPatch(contact);
		bool first = contact.GetFixtureA() == body;
		Vector2d normal = first ? manifold.Normal : new(-manifold.Normal.X, -manifold.Normal.Y);
		double towardsGround = normal.X * nx + normal.Y * ny;
		double radius = Radius(terrain.Shape), skin = radius + Radius(body.Shape);
		if (!(towardsGround > 0 && skin > 0 && double.IsFinite(skin)) ||
			terrain.Shape is not PolygonShape polygon)
			return false;
		bool actualStart = false, actualEnd = false;
		foreach (Vector2d vertex in polygon.GetVerticesPrecise()) {
			var world = terrain.Body.GetWorldPointPrecise(vertex);
			actualStart |= world == start;
			actualEnd |= world == end;
		}
		if (!actualStart || !actualEnd)
			return false;

		double along0 = nx != 0 ? start.Y : start.X, along1 = nx != 0 ? end.Y : end.X;
		double min = double.PositiveInfinity, max = double.NegativeInfinity;
		for (int i = 0; i < count; i++) {
			Vector2d point = manifold.Points[i];
			// WorldManifold reports the midpoint between shape skins. Project back to the bare terrain polygon.
			double toFace = manifold.Separations[i] / 2 + radius;
			double x = point.X + normal.X * toFace, y = point.Y + normal.Y * toFace;
			double plane = (x - start.X) * nx + (y - start.Y) * ny;
			double along = nx != 0 ? y : x;
			if (!(Math.Abs(plane) <= radius && along >= Math.Min(along0, along1) - radius &&
				along <= Math.Max(along0, along1) + radius))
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
		Manifold current = ManifoldOf(contact);
		if (Count(current) == 0) return false;
		uint id = Id(current, 0);
		for (int i = 0; i < Count(old); i++)
			if (Id(old, i) == id) return false;
		point = Point(contact);
		return true;
	}

	private static Func<Contact, Manifold> MakeManifold()
	{
		var c = Expression.Parameter(typeof(Contact));
		return Expression.Lambda<Func<Contact, Manifold>>(Expression.Field(c, typeof(Contact).GetField("m_manifold", Fields)!), c).Compile();
	}

	private static Func<Manifold, int> MakeCount()
	{
		var m = Expression.Parameter(typeof(Manifold));
		return Expression.Lambda<Func<Manifold, int>>(Expression.Field(m, typeof(Manifold).GetField("pointCount", Fields)!), m).Compile();
	}

	private static Func<Manifold, int, uint> MakeId()
	{
		var m = Expression.Parameter(typeof(Manifold));
		var i = Expression.Parameter(typeof(int));
		var points = Expression.Field(m, typeof(Manifold).GetField("points", Fields)!);
		var p = Expression.ArrayIndex(points, i);
		var id = Expression.Field(p, p.Type.GetField("id", Fields)!);
		return Expression.Lambda<Func<Manifold, int, uint>>(Expression.Field(id, id.Type.GetField("key", Fields)!), m, i).Compile();
	}

	private static Func<Contact, SolverPatch> MakeWorldPatch()
	{
		var c = Expression.Parameter(typeof(Contact));
		MethodInfo get = typeof(Contact).GetMethod("GetWorldManifold", Fields)!;
		var m = Expression.Variable(get.GetParameters()[0].ParameterType.GetElementType()!);
		var result = Expression.New(typeof(SolverPatch).GetConstructor([typeof(Vector2d), typeof(Vector2d[]), typeof(double[])])!,
			Expression.Field(m, m.Type.GetField("normal", Fields)!),
			Expression.Field(m, m.Type.GetField("points", Fields)!),
			Expression.Field(m, m.Type.GetField("separations", Fields)!));
		return Expression.Lambda<Func<Contact, SolverPatch>>(Expression.Block([m], Expression.Call(c, get, m), result), c).Compile();
	}

	private static Func<Shape, double> MakeRadius()
	{
		var shape = Expression.Parameter(typeof(Shape));
		return Expression.Lambda<Func<Shape, double>>(
			Expression.Field(shape, typeof(Shape).GetField("m_radius", Fields)!), shape).Compile();
	}

	private static Func<Contact, Vector2> MakePoint()
	{
		var c = Expression.Parameter(typeof(Contact));
		MethodInfo get = typeof(Contact).GetMethod("GetWorldManifold", Fields)!;
		var m = Expression.Variable(get.GetParameters()[0].ParameterType.GetElementType()!);
		var point = Expression.ArrayIndex(Expression.Field(m, m.Type.GetField("points", Fields)!), Expression.Constant(0));
		return Expression.Lambda<Func<Contact, Vector2>>(Expression.Block(new[] { m }, Expression.Call(c, get, m), Expression.Convert(point, typeof(Vector2))), c).Compile();
	}
}
