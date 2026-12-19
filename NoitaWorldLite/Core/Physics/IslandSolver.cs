using System;
using System.IO;
using System.Runtime.CompilerServices;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Common;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using Box2D.NetStandard.Dynamics.Joints.Revolute;
using Box2D.NetStandard.Dynamics.Joints.Weld;
using Box2D.NetStandard.Dynamics.World;
using Box2D.NetStandard.Numerics;

namespace NoitaWorld.Core.Physics;
/// <summary>Exact checkpoint fields of the repository's pinned double-precision Box2D solver.
/// Preserves native polygon feature indices and the warm-start impulses used in the next step.</summary>
internal static class IslandSolver
{
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_sleepTime")]
	private static extern ref double SleepTime(Body b);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_sweep")]
	private static extern ref Sweep SweepOf(Body b);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_force")]
	private static extern ref Vector2d Force(Body b);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_torque")]
	private static extern ref double Torque(Body b);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_inv_dt0")]
	internal static extern ref double PreviousInverseStep(World w);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_vertices")]
	private static extern ref Vector2d[] Vertices(PolygonShape s);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_normals")]
	private static extern ref Vector2d[] Normals(PolygonShape s);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_centroid")]
	private static extern ref Vector2d Centroid(PolygonShape s);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_count")]
	private static extern ref int VertexCount(PolygonShape s);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_impulse")]
	private static extern ref Vector3d Impulse(WeldJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_impulse")]
	private static extern ref Vector2d Impulse(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_lowerImpulse")]
	private static extern ref double Lower(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_upperImpulse")]
	private static extern ref double Upper(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_localAnchorA")]
	internal static extern ref Vector2d AnchorA(WeldJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_localAnchorB")]
	internal static extern ref Vector2d AnchorB(WeldJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_referenceAngle")]
	internal static extern ref double Angle(WeldJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_localAnchorA")]
	internal static extern ref Vector2d AnchorA(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_localAnchorB")]
	internal static extern ref Vector2d AnchorB(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_referenceAngle")]
	internal static extern ref double Angle(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "<MotorTorque>k__BackingField")]
	private static extern ref double Motor(RevoluteJoint j);
	[UnsafeAccessor(UnsafeAccessorKind.Field, Name = "m_maxMotorTorque")]
	internal static extern ref double MaxMotor(RevoluteJoint j);
	internal static void V(this BinaryWriter w, Vector2d v)
	{
		w.Write(v.X);
		w.Write(v.Y);
	}

	internal static Vector2d V(this BinaryReader r) => new(D(r), D(r));
	internal static double D(BinaryReader r) => r.ReadDouble()is var v && double.IsFinite(v) ? v : throw new InvalidDataException("rigid state coordinate");
	internal static int Count(BinaryReader r, int max)
	{
		int n = r.Read7BitEncodedInt();
		return n >= 0 && n <= max ? n : throw new InvalidDataException("rigid state count");
	}

	internal static void WriteBody(BinaryWriter w, Body b)
	{
		w.Write((byte)b.Type());
		w.V(b.GetPositionPrecise());
		w.Write(b.GetAnglePrecise());
		w.V(b.GetLinearVelocityPrecise());
		w.Write(b.GetAngularVelocityPrecise());
		w.Write(b.GetLinearDampingPrecise());
		w.Write(b.GetAngularDampingPrecise());
		w.Write(b.GetGravityScalePrecise());
		w.Write(b.IsSleepingAllowed());
		w.Write(b.IsAwake());
		w.Write(b.IsEnabled());
		w.Write(b.IsBullet());
		w.Write(b.IsFixedRotation());
	}

	internal static Body ReadBody(BinaryReader r, World world)
	{
		var def = new BodyDef
		{
			type = (BodyType)r.ReadByte(),
			position = r.V(),
			angle = D(r),
			linearVelocity = r.V(),
			angularVelocity = D(r),
			linearDamping = D(r),
			angularDamping = D(r),
			gravityScale = D(r),
			allowSleep = r.ReadBoolean(),
			awake = r.ReadBoolean(),
			enabled = r.ReadBoolean(),
			bullet = r.ReadBoolean(),
			fixedRotation = r.ReadBoolean()
		};
		if (def.type is not (BodyType.Static or BodyType.Dynamic or BodyType.Kinematic))
			throw new InvalidDataException("rigid motion type");
		return world.CreateBody(def);
	}

	internal static void WriteMotion(BinaryWriter w, Body b)
	{
		var s = SweepOf(b);
		w.V(s.localCenter);
		w.V(s.c0);
		w.V(s.c);
		w.Write(s.a0);
		w.Write(s.a);
		w.Write(s.alpha0);
		b.GetMassData(out var m);
		w.Write(m.mass);
		w.Write(m.I);
		w.V(m.center);
		w.V(b.GetLinearVelocityPrecise());
		w.Write(b.GetAngularVelocityPrecise());
		w.V(Force(b));
		w.Write(Torque(b));
		w.Write(SleepTime(b));
		w.Write(b.IsAwake());
	}

	internal static void ReadMotion(BinaryReader r, Body b)
	{
		var s = new Sweep
		{
			localCenter = r.V(),
			c0 = r.V(),
			c = r.V(),
			a0 = D(r),
			a = D(r),
			alpha0 = D(r)
		};
		var m = new MassData
		{
			mass = D(r),
			I = D(r),
			center = r.V()
		};
		if (b.Type() == BodyType.Dynamic)
			b.SetMassData(m);
		b.SetLinearVelocity(r.V());
		b.SetAngularVelocity(D(r));
		var force = r.V();
		double torque = D(r), sleep = D(r);
		b.SetAwake(r.ReadBoolean());
		SweepOf(b) = s;
		Force(b) = force;
		Torque(b) = torque;
		SleepTime(b) = sleep;
	}

	internal static void WriteFixture(BinaryWriter w, Fixture f)
	{
		w.Write(f.DensityPrecise);
		w.Write(f.m_frictionPrecise);
		w.Write(f.RestitutionPrecise);
		w.Write(f.FilterData.categoryBits);
		w.Write(f.FilterData.maskBits);
		w.Write(f.FilterData.groupIndex);
		w.Write(f.IsSensor());
		w.Write(f.UserData == PhysicsWorld.PassThrough);
		if (f.Shape is CircleShape c)
		{
			w.Write((byte)0);
			w.V(c.Center);
			w.Write(c.Radius);
			return;
		}

		if (f.Shape is not PolygonShape p)
			throw new InvalidDataException("unknown owned rigid fixture");
		int count = VertexCount(p);
		w.Write((byte)count);
		w.V(Centroid(p));
		for (int i = 0; i < count; i++)
		{
			w.V(Vertices(p)[i]);
			w.V(Normals(p)[i]);
		}
	}

	internal static Fixture ReadFixture(BinaryReader r, Body b)
	{
		var def = new FixtureDef
		{
			density = D(r),
			friction = D(r),
			restitution = D(r)
		};
		def.filter.categoryBits = r.ReadUInt16();
		def.filter.maskBits = r.ReadUInt16();
		def.filter.groupIndex = r.ReadInt16();
		def.isSensor = r.ReadBoolean();
		def.userData = r.ReadBoolean() ? PhysicsWorld.PassThrough : null;
		int n = r.ReadByte();
		if (n == 0)
			def.shape = new CircleShape
			{
				Center = r.V(),
				Radius = D(r)
			};
		else
		{
			if (n < 3 || n > 8)
				throw new InvalidDataException("rigid polygon size");
			var p = new NativePolygonShape();
			VertexCount(p) = n;
			Centroid(p) = r.V();
			for (int i = 0; i < n; i++)
			{
				Vertices(p)[i] = r.V();
				Normals(p)[i] = r.V();
			}

			def.shape = p;
		}

		return b.CreateFixture(def);
	}

	internal static void WriteJoint(BinaryWriter w, WeldJoint j)
	{
		var v = Impulse(j);
		w.Write(v.X);
		w.Write(v.Y);
		w.Write(v.Z);
	}

	internal static void ReadJoint(BinaryReader r, WeldJoint j) => Impulse(j) = new(D(r), D(r), D(r));
	internal static void WriteJoint(BinaryWriter w, RevoluteJoint j)
	{
		w.V(Impulse(j));
		w.Write(Lower(j));
		w.Write(Upper(j));
		w.Write(Motor(j));
	}

	internal static void ReadJoint(BinaryReader r, RevoluteJoint j)
	{
		Impulse(j) = r.V();
		Lower(j) = D(r);
		Upper(j) = D(r);
		Motor(j) = D(r);
	}
}
