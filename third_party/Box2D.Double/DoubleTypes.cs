// SPDX-License-Identifier: GPL-3.0-only
// Double-precision vector and matrix operations for the Noita World rigid-body fork.
using System.Runtime.CompilerServices;
namespace Box2D.NetStandard.Numerics;
public struct Vector2d(double x, double y)
{
 public double X=x,Y=y;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public Vector2d(double value):this(value,value){}
 public static Vector2d Zero=>default;
 public static Vector2d UnitX=>new(1,0);
 public static Vector2d UnitY=>new(0,1);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator Vector2d(System.Numerics.Vector2 v)=>new(v.X,v.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static implicit operator System.Numerics.Vector2(Vector2d v)=>new((float)v.X,(float)v.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public double LengthSquared()=>X*X+Y*Y;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public double Length()=>System.Math.Sqrt(LengthSquared());
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d Normalize(Vector2d a)=>a/a.Length();
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Dot(Vector2d a,Vector2d b)=>a.X*b.X+a.Y*b.Y;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Distance(Vector2d a,Vector2d b)=>(a-b).Length();
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double DistanceSquared(Vector2d a,Vector2d b)=>(a-b).LengthSquared();
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d Min(Vector2d a,Vector2d b)=>new(System.Math.Min(a.X,b.X),System.Math.Min(a.Y,b.Y));
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d Max(Vector2d a,Vector2d b)=>new(System.Math.Max(a.X,b.X),System.Math.Max(a.Y,b.Y));
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d Abs(Vector2d a)=>new(System.Math.Abs(a.X),System.Math.Abs(a.Y));
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d Transform(Vector2d a,Matrix3x2d m)=>new(a.X*m.M11+a.Y*m.M21+m.M31,a.X*m.M12+a.Y*m.M22+m.M32);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator +(Vector2d a,Vector2d b)=>new(a.X+b.X,a.Y+b.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator -(Vector2d a,Vector2d b)=>new(a.X-b.X,a.Y-b.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator -(Vector2d a)=>new(-a.X,-a.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator *(Vector2d a,double b)=>new(a.X*b,a.Y*b);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator *(double b,Vector2d a)=>a*b;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator *(Vector2d a,Vector2d b)=>new(a.X*b.X,a.Y*b.Y);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector2d operator /(Vector2d a,double b)=>new(a.X/b,a.Y/b);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool operator ==(Vector2d a,Vector2d b)=>a.X==b.X&&a.Y==b.Y;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool operator !=(Vector2d a,Vector2d b)=>!(a==b);
 public override bool Equals(object o)=>o is Vector2d v&&this==v;
 public override int GetHashCode()=>System.HashCode.Combine(X,Y);
 public override string ToString()=>$"<{X},{Y}>";
}
public struct Vector3d(double x,double y,double z)
{
 public double X=x,Y=y,Z=z;
 public static Vector3d Zero=>default;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public double LengthSquared()=>X*X+Y*Y+Z*Z;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double Dot(Vector3d a,Vector3d b)=>a.X*b.X+a.Y*b.Y+a.Z*b.Z;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d Cross(Vector3d a,Vector3d b)=>new(a.Y*b.Z-a.Z*b.Y,a.Z*b.X-a.X*b.Z,a.X*b.Y-a.Y*b.X);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator +(Vector3d a,Vector3d b)=>new(a.X+b.X,a.Y+b.Y,a.Z+b.Z);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator -(Vector3d a,Vector3d b)=>new(a.X-b.X,a.Y-b.Y,a.Z-b.Z);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator -(Vector3d a)=>new(-a.X,-a.Y,-a.Z);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator *(Vector3d a,double b)=>new(a.X*b,a.Y*b,a.Z*b);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator *(double b,Vector3d a)=>a*b;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Vector3d operator /(Vector3d a,double b)=>new(a.X/b,a.Y/b,a.Z/b);
}
public struct Matrix3x2d(double a,double b,double c,double d,double e,double f)
{
 public double M11=a,M12=b,M21=c,M22=d,M31=e,M32=f;
 public static Matrix3x2d Identity=>new(1,0,0,1,0,0);
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public double GetDeterminant()=>M11*M22-M12*M21;
 [MethodImpl(MethodImplOptions.AggressiveInlining)] public static Matrix3x2d operator *(Matrix3x2d a,Matrix3x2d b)=>new(
 a.M11*b.M11+a.M12*b.M21,a.M11*b.M12+a.M12*b.M22,
 a.M21*b.M11+a.M22*b.M21,a.M21*b.M12+a.M22*b.M22,
 a.M31*b.M11+a.M32*b.M21+b.M31,a.M31*b.M12+a.M32*b.M22+b.M32);
}
