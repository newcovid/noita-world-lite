using System;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision;
using Box2D.NetStandard.Dynamics.Contacts;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.World;
using Box2D.NetStandard.Numerics;

namespace NoitaWorld.Core.Physics;
internal static class IslandContacts
{
	private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	private static readonly Action<World, Fixture, Fixture> AddPair = MakePair();
	private readonly record struct Point(uint Id, Vector2d Local, double Normal, double Tangent);
	private static readonly Func<Manifold, int, Point> ReadPoint = PointReader();
	private static readonly Action<Manifold, int, Point> AssignPoint = PointWriter();
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_manifold")]
	private static extern ref Manifold ManifoldOf(Contact c);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pointCount")]
	private static extern ref int Count(Manifold m);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "localPoint")]
	private static extern ref Vector2d Local(Manifold m);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "localNormal")]
	private static extern ref Vector2d Normal(Manifold m);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "type")]
	private static extern ref ManifoldType Type(Manifold m);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_flags")]
	private static extern ref CollisionFlags Flags(Contact c);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_toi")]
	private static extern ref double Toi(Contact c);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_toiCount")]
	private static extern ref int ToiCount(Contact c);
	private static MemberExpression Field(Expression e, string name) => Expression.Field(e, e.Type.GetField(name, Members)!);
	private static Action<World, Fixture, Fixture> MakePair()
	{
		var w = Expression.Parameter(typeof(World));
		var a = Expression.Parameter(typeof(Fixture));
		var b = Expression.Parameter(typeof(Fixture));
		var manager = Field(w, "m_contactManager");
		var zero = Expression.Constant(0);
		return Expression.Lambda<Action<World, Fixture, Fixture>>(Expression.Call(manager, manager.Type.GetMethod("AddPair", Members)!, Expression.ArrayIndex(Field(a, "m_proxies"), zero), Expression.ArrayIndex(Field(b, "m_proxies"), zero)), w, a, b).Compile();
	}

	private static Func<Manifold, int, Point> PointReader()
	{
		var m = Expression.Parameter(typeof(Manifold));
		var i = Expression.Parameter(typeof(int));
		var p = Expression.ArrayIndex(Field(m, "points"), i);
		return Expression.Lambda<Func<Manifold, int, Point>>(Expression.New(typeof(Point).GetConstructor([typeof(uint), typeof(Vector2d), typeof(double), typeof(double)])!, Field(Field(p, "id"), "key"), Field(p, "localPoint"), Field(p, "normalImpulse"), Field(p, "tangentImpulse")), m, i).Compile();
	}

	private static Action<Manifold, int, Point> PointWriter()
	{
		var m = Expression.Parameter(typeof(Manifold));
		var i = Expression.Parameter(typeof(int));
		var s = Expression.Parameter(typeof(Point));
		var p = Expression.ArrayAccess(Field(m, "points"), i);
		return Expression.Lambda<Action<Manifold, int, Point>>(Expression.Block(Expression.Assign(p, Expression.New(p.Type)), Expression.Assign(Field(Field(p, "id"), "key"), Expression.Property(s, nameof(Point.Id))), Expression.Assign(Field(p, "localPoint"), Expression.Property(s, nameof(Point.Local))), Expression.Assign(Field(p, "normalImpulse"), Expression.Property(s, nameof(Point.Normal))), Expression.Assign(Field(p, "tangentImpulse"), Expression.Property(s, nameof(Point.Tangent)))), m, i, s).Compile();
	}

	internal static void Write(BinaryWriter w, Contact c)
	{
		w.Write((byte)Flags(c));
		w.Write(Toi(c));
		w.Write(ToiCount(c));
		w.Write(c.GetFriction());
		w.Write(c.GetRestitution());
		w.Write(c.GetTangentSpeed());
		var m = ManifoldOf(c);
		w.Write((byte)Type(m));
		w.V(Local(m));
		w.V(Normal(m));
		w.Write((byte)Count(m));
		for (int i = 0; i < Count(m); i++)
		{
			var p = ReadPoint(m, i);
			w.Write(p.Id);
			w.V(p.Local);
			w.Write(p.Normal);
			w.Write(p.Tangent);
		}
	}

	internal static void Restore(BinaryReader r, World world, Fixture a, Fixture b)
	{
		AddPair(world, a, b);
		var c = world.GetContactList();
		if (c == null || c.GetFixtureA() != a || c.GetFixtureB() != b)
			throw new InvalidDataException("rigid contact changed orientation");
		Flags(c) = (CollisionFlags)r.ReadByte();
		Toi(c) = IslandSolver.D(r);
		ToiCount(c) = r.ReadInt32();
		c.SetFriction(IslandSolver.D(r));
		c.SetRestitution(IslandSolver.D(r));
		c.SetTangentSpeed(IslandSolver.D(r));
		var m = ManifoldOf(c);
		Type(m) = (ManifoldType)r.ReadByte();
		Local(m) = r.V();
		Normal(m) = r.V();
		int n = r.ReadByte();
		if (n > 2)
			throw new InvalidDataException("rigid contact manifold count");
		Count(m) = n;
		for (int i = 0; i < n; i++)
			AssignPoint(m, i, new(r.ReadUInt32(), r.V(), IslandSolver.D(r), IslandSolver.D(r)));
	}
}
