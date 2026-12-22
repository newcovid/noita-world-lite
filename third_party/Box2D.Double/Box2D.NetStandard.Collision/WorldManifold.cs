using System.Runtime.CompilerServices;
using Box2D.NetStandard.Numerics;
using Box2D.NetStandard.Common;

namespace Box2D.NetStandard.Collision;

[InlineArray(2)]
internal struct WorldManifoldSeparations { private double _first; }

[InlineArray(2)]
internal struct WorldManifoldPoints { private Vector2d _first; }

internal struct WorldManifold
{
	internal WorldManifoldSeparations separations;

	internal Vector2d normal;

	internal WorldManifoldPoints points;

	internal void Initialize(Manifold manifold, Transform xfA, double radiusA, Transform xfB, double radiusB)
	{
		if (manifold.pointCount == 0)
		{
			return;
		}
		switch (manifold.type)
		{
		case ManifoldType.Circles:
		{
			normal = new Vector2d(1f, 0f);
			Vector2d vector9 = Math.Mul(xfA, manifold.localPoint);
			Vector2d vector10 = Math.Mul(xfB, manifold.points[0].localPoint);
			if (Vector2d.DistanceSquared(vector9, vector10) > 0f)
			{
				normal = Vector2d.Normalize(vector10 - vector9);
			}
			Vector2d vector11 = vector9 + radiusA * normal;
			Vector2d vector12 = vector10 - radiusB * normal;
			points[0] = 0.5f * (vector11 + vector12);
			separations[0] = Vector2d.Dot(vector12 - vector11, normal);
			break;
		}
		case ManifoldType.FaceA:
		{
			normal = Vector2d.Transform(manifold.localNormal, xfA.q);
			Vector2d vector5 = Math.Mul(xfA, manifold.localPoint);
			for (int j = 0; j < manifold.pointCount; j++)
			{
				Vector2d vector6 = Math.Mul(xfB, manifold.points[j].localPoint);
				Vector2d vector7 = vector6 + (radiusA - Vector2d.Dot(vector6 - vector5, normal)) * normal;
				Vector2d vector8 = vector6 - radiusB * normal;
				points[j] = 0.5f * (vector7 + vector8);
				separations[j] = Vector2d.Dot(vector8 - vector7, normal);
			}
			break;
		}
		case ManifoldType.FaceB:
		{
			normal = Vector2d.Transform(manifold.localNormal, xfB.q);
			Vector2d vector = Math.Mul(xfB, manifold.localPoint);
			for (int i = 0; i < manifold.pointCount; i++)
			{
				Vector2d vector2 = Math.Mul(xfA, manifold.points[i].localPoint);
				Vector2d vector3 = vector2 + (radiusB - Vector2d.Dot(vector2 - vector, normal)) * normal;
				Vector2d vector4 = vector2 - radiusA * normal;
				points[i] = 0.5f * (vector4 + vector3);
				separations[i] = Vector2d.Dot(vector4 - vector3, normal);
			}
			normal = -normal;
			break;
		}
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static bool TryComputePoint0(Manifold manifold, in Transform xfA, double radiusA, in Transform xfB, double radiusB, out Vector2d point0)
	{
		if (manifold.pointCount == 0)
		{
			point0 = default;
			return false;
		}
		switch (manifold.type)
		{
		case ManifoldType.Circles:
		{
			Vector2d n = new Vector2d(1f, 0f);
			Vector2d vector9 = Math.Mul(xfA, manifold.localPoint);
			Vector2d vector10 = Math.Mul(xfB, manifold.points[0].localPoint);
			if (Vector2d.DistanceSquared(vector9, vector10) > 0f)
			{
				n = Vector2d.Normalize(vector10 - vector9);
			}
			Vector2d vector11 = vector9 + radiusA * n;
			Vector2d vector12 = vector10 - radiusB * n;
			point0 = 0.5f * (vector11 + vector12);
			return true;
		}
		case ManifoldType.FaceA:
		{
			Vector2d n = Vector2d.Transform(manifold.localNormal, xfA.q);
			Vector2d vector5 = Math.Mul(xfA, manifold.localPoint);
			Vector2d vector6 = Math.Mul(xfB, manifold.points[0].localPoint);
			Vector2d vector7 = vector6 + (radiusA - Vector2d.Dot(vector6 - vector5, n)) * n;
			Vector2d vector8 = vector6 - radiusB * n;
			point0 = 0.5f * (vector7 + vector8);
			return true;
		}
		case ManifoldType.FaceB:
		{
			Vector2d n = Vector2d.Transform(manifold.localNormal, xfB.q);
			Vector2d vector = Math.Mul(xfB, manifold.localPoint);
			Vector2d vector2 = Math.Mul(xfA, manifold.points[0].localPoint);
			Vector2d vector3 = vector2 + (radiusB - Vector2d.Dot(vector2 - vector, n)) * n;
			Vector2d vector4 = vector2 - radiusA * n;
			point0 = 0.5f * (vector4 + vector3);
			return true;
		}
		default:
			point0 = default;
			return true;
		}
	}
}
