using System;
using System.Collections.Generic;
using System.Numerics;
using Point = NoitaWorld.Core.Physics.FlyingPathSearch.Point;

namespace NoitaWorld.Core.Physics;

/// <summary>Noita's persistent herd markers and the player rays' frame stamps.</summary>
public sealed class PathTargetField
{
	private readonly Dictionary<int, Point> _handles = new();
	private readonly Dictionary<Point, sbyte> _herds = new();
	private readonly Dictionary<Point, int> _visibility = new();

	public int HerdAt(Point point) => _herds.TryGetValue(point, out sbyte herd) ? herd : -1;
	public bool VisibleAt(Point point, int frame) => _visibility.TryGetValue(point, out int stamp) && stamp == frame;
	public void ClearMarker(int id)
	{
		// Native clears the old handle even if another marker has since written the same node.
		if (_handles.Remove(id, out Point old)) _herds.Remove(old);
	}
	public void Mark(int id, Point point, int? herd)
	{
		ClearMarker(id);
		_handles[id] = point;
		if (herd.HasValue) _herds[point] = unchecked((sbyte)herd.Value);
	}
	public void MarkPlayerSight(int x, int y, float radius, int frame, Func<Point, bool> solid,
		Func<Point, bool> available = null)
	{
		if (!(radius > 0)) return;
		float phase = (frame % 60) * .01745329238474369f;
		for (int ray = 0; ray < 12; ray++) {
			float angle = ray * .5235987901687622f + phase;
			float cosine = (float)Math.Cos(angle), sine = (float)Math.Sin(angle);
			Vector2 end = new(x + (int)(cosine * 0 - sine * radius), y + (int)(cosine * radius + sine * 0));
			PathGridRay.Trace(new(x, y), end, solid, available, p => _visibility[p] = unchecked(frame + 1));
		}
	}
	/// <summary>Expired stamps cannot match a current or future worker; bound storage to the two live generations.</summary>
	public void ExpireSight(int frame)
	{
		foreach (Point p in new List<Point>(_visibility.Keys))
			if (_visibility[p] != frame && _visibility[p] != unchecked(frame + 1)) _visibility.Remove(p);
	}
	/// <summary>a different hostile herd or this worker's player sight, within the home circle.</summary>
	public bool Accept(Point point, int ownHerd, float aggression, Func<int, int, float> relation,
		bool considerSight, int frame, Vector2 home, float homeRadius)
	{
		if (!InHome(point, home, homeRadius)) return false;
		int herd = HerdAt(point);
		return herd >= 0 && herd != ownHerd && relation(ownHerd, herd) < aggression || considerSight && VisibleAt(point, frame);
	}

	/// <summary>The native pass accepts a reachable node near the prey's horizontal position inside the home circle.</summary>
	public static bool NearTarget(Point point, Vector2 target, Vector2 home, float homeRadius) =>
		InHome(point, home, homeRadius) && MathF.Abs(target.X - point.X) < 8 && MathF.Abs(target.Y - point.Y) < 256;

	private static bool InHome(Point point, Vector2 home, float radius) =>
		radius <= 0 || Vector2.DistanceSquared(new(point.X, point.Y), home) <= radius * radius;
}
