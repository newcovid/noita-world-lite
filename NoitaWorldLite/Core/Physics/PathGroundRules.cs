using System;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

public static class PathGroundRules
{
	/// <summary>unsupported non-liquid nodes only allow falling from above when the task permits it.</summary>
	public static bool Traverse(Point from, Point to, Func<Point,bool> solid, bool liquid, bool canFall) =>
		liquid || solid(from) || solid(new(from.X,from.Y+4)) || solid(new(to.X,to.Y+4)) || canFall && from == new Point(to.X,to.Y-4);

	/// <summary>a supported node with two clear overhead nodes and supported sides.</summary>
	public static bool CanStand(Point at, Func<Point,bool> solid, bool checkSides = true)
	{
		if (solid(at) || !solid(new(at.X,at.Y+4)) || solid(new(at.X,at.Y-4)) || solid(new(at.X,at.Y-8))) return false;
		if (!checkSides) return true;
		return Side(-4) && Side(4);
		bool Side(int dx) {
			var side = new Point(at.X+dx,at.Y); var below = new Point(side.X,side.Y+4);
			return solid(side) || CanStand(side,solid,false) || solid(below) || CanStand(below,solid,false);
		}
	}
}
