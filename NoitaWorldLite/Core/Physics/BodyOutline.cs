using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ClipperLib;
using NoitaWorld.Core.Physics.LibTess;

namespace NoitaWorld.Core.Physics;

/// <summary>
/// A rigid body's fixture polygons from its pixel mask built with Noita's pixel-contour rules: the outline traced
/// on cell corners, Douglas-Peucker at 1 px, Clipper 5.1.6 clean / simplify / clean, then libtess2 joins the rings
/// (positive winding, boundary contours) and splits them into convex polygons of at most 6 vertices with the
/// constrained Delaunay pass. Vertices are in image pixels, each polygon in libtess2's face order. A mask whose
/// outline gives no polygon gets boxes, one per rectangle of same-coloured pixels, each a little smaller than its
/// pixels (<see cref="PixelBoxes"/>).
/// </summary>
public static class BodyOutline
{
	/// <summary>Douglas-Peucker tolerance.</summary>
	public const float Tolerance = 1f;

	/// <summary>Clipper CleanPolygons distance.</summary>
	public const double CleanDistance = 1.415;

	/// <summary>The most vertices libtess2 merges into one convex polygon.</summary>
	public const int PolySize = 6;

	private sealed record CachedOutline(int Pixels, ulong ContentHash, FallbackValues Fallback, Vector2[][] Polygons, bool PixelBoxes, float Area);
	private static readonly ConditionalWeakTable<bool[,], CachedOutline> OutlineCache = new();
	private static readonly (int dx, int dy)[] VisitOffsets = [(0, 0), (-1, 0), (0, -1), (-1, -1), (1, 0), (0, 1), (1, 1)];

	private static (int Pixels, ulong Hash) Fingerprint(bool[,] mask)
	{
		int len = mask.Length;
		if (len == 0) return (0, 0);
		ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref mask[0, 0], len));
		ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(bytes);
		int pixels = 0;
		ulong hash = 14695981039346656037UL;
		for (int w = 0; w < words.Length; w++) {
			ulong word = words[w];
			ulong norm = (word & 0x0101010101010101UL) | (((word & 0xFEFEFEFEFEFEFEFEUL) + 0x7E7E7E7E7E7E7E7EUL) >> 7 & 0x0101010101010101UL);
			pixels += BitOperations.PopCount(norm);
			hash = (hash ^ norm) * 1099511628211UL;
		}
		for (int i = words.Length * 8; i < bytes.Length; i++) {
			ulong b = bytes[i] != 0 ? 1UL : 0UL;
			pixels += (int)b;
			hash = (hash ^ b) * 1099511628211UL;
		}
		hash = (hash ^ (uint)mask.GetLength(0)) * 1099511628211UL;
		return (pixels, hash);
	}

	private static CachedOutline ResolveCached(bool[,] mask)
	{
		var (pixels, hash) = Fingerprint(mask);
		FallbackValues fallback = null;
		lock (Values)
			Values.TryGetValue(mask, out fallback);
		lock (OutlineCache) {
			if (OutlineCache.TryGetValue(mask, out var known) && known.Pixels == pixels && known.ContentHash == hash &&
				(!known.PixelBoxes || ReferenceEquals(known.Fallback, fallback)))
				return known;
		}
		var list = ComputePolygons(mask, out bool pixelBoxes);
		Vector2[][] arr = list.ToArray();
		double area = 0;
		for (int pIdx = 0; pIdx < arr.Length; pIdx++) {
			Vector2[] p = arr[pIdx];
			double twice = 0;
			for (int i = 0; i < p.Length; i++) {
				Vector2 a = p[i], b = p[(i + 1) % p.Length];
				twice += (double)a.X * b.Y - (double)b.X * a.Y;
			}
			area += Math.Abs(twice) / 2;
		}
		var entry = new CachedOutline(pixels, hash, fallback, arr, pixelBoxes, (float)area);
		lock (OutlineCache)
			OutlineCache.AddOrUpdate(mask, entry);
		return entry;
	}

	/// <summary>
	/// The area of a mask's fixtures (<see cref="Polygons"/>) in pixels: what Noita's Box2D mass is made of (a 121-pixel
	/// square crate 121, a rounded stone less than its pixels). Kept per mask while its pixels stay unchanged.
	/// </summary>
	public static float Area(bool[,] mask) => ResolveCached(mask).Area;

	internal static Vector2[][] PolygonsCached(bool[,] mask, out bool pixelBoxes)
	{
		var cached = ResolveCached(mask);
		pixelBoxes = cached.PixelBoxes;
		return cached.Polygons;
	}

	public static List<Vector2[]> Polygons(bool[,] mask) => Polygons(mask, out _);

	public static List<Vector2[]> Polygons(bool[,] mask, out bool pixelBoxes)
	{
		var arr = PolygonsCached(mask, out pixelBoxes);
		return new List<Vector2[]>(arr);
	}

	private static List<Vector2[]> ComputePolygons(bool[,] mask, out bool pixelBoxes)
	{
		var (outers, holes) = FindContours(mask);
		for (int i = 0; i < outers.Count; i++)
			outers[i] = DouglasPeucker(outers[i]);
		var hs = new List<List<(int x, int y)>>();
		foreach (var h in holes) {
			// a hole whose ring turns as an outer one is an outer
			var d = DouglasPeucker(h);
			(Orientation(d) ? outers : hs).Add(d);
		}
		var shapes = new List<Vector2[]>();
		foreach (var o in outers) {
			// The native pass gives an outer the holes strictly inside its bounding box
			var ob = Bounds(o);
			var mine = new List<List<(int x, int y)>>();
			foreach (var h in hs) {
				var hb = Bounds(h);
				if (ob.x0 < hb.x0 && hb.x1 < ob.x1 && ob.y0 < hb.y0 && hb.y1 < ob.y1)
					mine.Add(h);
			}
			// the outer alone, then all its holes as one list
			var polys = Simplify(new List<List<(int x, int y)>> { o });
			var ou = new List<List<IntPoint>>();
			var ho = new List<List<IntPoint>>();
			foreach (var p in polys)
				(Orientation(p) ? ho : ou).Add(p);
			ho.AddRange(Simplify(mine));
			shapes.AddRange(Tessellate(ou, ho));
		}
		pixelBoxes = shapes.Count == 0;
		if (pixelBoxes)
			shapes.AddRange(PixelBoxes(mask));
		return shapes;
	}

	// 1. tracer: the native pass driver, tracer (mode 0), direction --------------------------

	private const int Up = 0, Down = 1, Left = 2, Right = 3, None = 4;

	private static bool At(bool[,] mask, int x, int y) =>
		x >= 0 && y >= 0 && x < mask.GetLength(0) && y < mask.GetLength(1) && mask[x, y];

	private static int Direction(bool[,] mask, int x, int y, int prev)
	{
		int b = (At(mask, x - 1, y - 1) ? 1 : 0) | (At(mask, x, y - 1) ? 2 : 0) | (At(mask, x - 1, y) ? 4 : 0) | (At(mask, x, y) ? 8 : 0);
		switch (b) {
			case 1: case 5: case 13: return Up;
			case 2: case 3: case 7: return Right;
			case 4: case 12: case 14: return Left;
			case 6: return prev != Up ? Right : Left;
			case 8: case 10: case 11: return Down;
			case 9: return prev != Right ? Down : Up;
			default: return None;
		}
	}

	/// <summary>The start corner is pushed, then every corner visited, the start again first.</summary>
	private static List<(int x, int y)> Trace(bool[,] mask, bool[,] visited, int sx, int sy)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var pts = new List<(int x, int y)> { (sx, sy) };
		visited[sx, sy] = true;
		int x = sx, y = sy, d = None;
		while (true) {
			int nd = Direction(mask, x, y, d);
			if (x >= 0 && x <= w && y >= 0 && y <= h) {
				if (x < w && y < h) {
					for (int oi = 0; oi < VisitOffsets.Length; oi++) {
						var (dx, dy) = VisitOffsets[oi];
						int px = x + dx, py = y + dy;
						if ((uint)px < (uint)w && (uint)py < (uint)h)
							visited[px, py] = true;
					}
				}
				pts.Add((x, y));
			}
			d = nd;
			switch (d) {
				case Up: y--; break;
				case Down: y++; break;
				case Left: x--; break;
				case Right: x++; break;
				default: throw new InvalidOperationException($"outline tracer stuck at {x},{y}");
			}
			if (x == sx && y == sy)
				return pts;
		}
	}

	/// <summary>Outer and hole contours in scan order.</summary>
	private static (List<List<(int x, int y)>> outers, List<List<(int x, int y)>> holes) FindContours(bool[,] mask)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		var visited = new bool[w, h];
		var outers = new List<List<(int x, int y)>>();
		var holes = new List<List<(int x, int y)>>();
		if (At(mask, 0, 0))
			outers.Add(Trace(mask, visited, 0, 0));
		for (int y = 0; y < h; y++) {
			bool prev = false;
			for (int x = 0; x < w; x++) {
				bool cur = At(mask, x, y);
				if (visited[x, y]) {
					prev = cur;
					continue;
				}
				// prev changes only on visited cells
				if (cur == prev)
					continue;
				if (cur && (x == 0 || y == 0))
					outers.Add(Trace(mask, visited, x, y));
				else if (x > 0 && y > 0) {
					bool left = At(mask, x - 1, y);
					if (left != cur && At(mask, x, y - 1) == left)
						(cur ? outers : holes).Add(Trace(mask, visited, x, y));
				}
			}
		}
		return (outers, holes);
	}

	// 2. Douglas-Peucker (float32) ----------------

	private static float SegDist2((int x, int y) p, (int x, int y) a, (int x, int y) b)
	{
		int dx = b.x - a.x, dy = b.y - a.y;
		float ln = MathF.Sqrt((float)dy * dy + (float)dx * dx);
		float ux = dx, uy = dy;
		if (ln != 0) {
			ux = dx / ln;
			uy = dy / ln;
		}
		float t = (p.y - a.y) * uy + (p.x - a.x) * ux;
		float cx, cy;
		if (0f > t) {
			cx = a.x;
			cy = a.y;
		}
		else if (t > ln) {
			cx = b.x;
			cy = b.y;
		}
		else {
			cx = a.x + t * ux;
			cy = a.y + t * uy;
		}
		float ey = cy - p.y, ex = cx - p.x;
		return ey * ey + ex * ex;
	}

	/// <summary>The point of pts[lo..hi] farthest from segment ab, and its squared distance; none when lo == hi.</summary>
	private static (int idx, float md)? Farthest(List<(int x, int y)> pts, int lo, int hi, (int x, int y) a, (int x, int y) b)
	{
		if (lo == hi)
			return null;
		int idx = lo + (hi - lo) / 2;
		float md = SegDist2(pts[idx], a, b);
		int dx = b.x - a.x, dy = b.y - a.y;
		float ln = MathF.Sqrt((float)dy * dy + (float)dx * dx);
		if (ln == 0) {
			for (int i = lo; i <= hi; i++) {
				float d = (a.y - pts[i].y) * (a.y - pts[i].y) + (a.x - pts[i].x) * (a.x - pts[i].x);
				if (d > md) {
					md = d;
					idx = lo; // preserve endpoint index lo on zero-length spans
				}
			}
			return (idx, md);
		}
		float ux = dx / ln, uy = dy / ln;
		for (int i = lo; i <= hi; i++) {
			if (i == idx)
				continue;
			int vx = pts[i].x - a.x, vy = pts[i].y - a.y;
			float r2 = vx * vx + vy * vy;
			if (md >= r2)
				continue;
			float t = vy * uy + vx * ux;
			if (!(0f < t)) {
				md = r2;
				idx = i;
			}
			else if (!(t < ln)) {
				float d2 = (pts[i].y - b.y) * (pts[i].y - b.y) + (pts[i].x - b.x) * (pts[i].x - b.x);
				if (md >= d2)
					continue;
				md = d2;
				idx = i;
			}
			else {
				float px = t * ux + a.x - pts[i].x;
				float py = t * uy + a.y - pts[i].y;
				float d2 = py * py + px * px;
				if (d2 > md) {
					md = d2;
					idx = i;
				}
			}
		}
		return (idx, md);
	}

	/// <summary>Iterative Douglas-Peucker over the closed trace (first point repeated last), segments taken first in, first out.</summary>
	private static List<(int x, int y)> DouglasPeucker(List<(int x, int y)> pts)
	{
		int n = pts.Count;
		if (n <= 2)
			return new List<(int x, int y)>(pts);
		var keep = new bool[n];
		Array.Fill(keep, true);
		float e2 = Tolerance * Tolerance;
		var queue = new Queue<(int a, int b)>();
		queue.Enqueue((0, n - 1));
		while (queue.Count > 0) {
			var (a, b) = queue.Dequeue();
			if (a + 1 == b)
				continue;
			var (idx, md) = Farthest(pts, a + 1, b - 1, pts[a], pts[b]) ?? (a, e2 - 0.1f);
			if (e2 < md) {
				if (idx - a > 2)
					queue.Enqueue((a, idx));
				else if (idx - a == 2 && !(e2 < SegDist2(pts[a + 1], pts[a], pts[idx])))
					keep[a + 1] = false;
				if (b - idx > 2)
					queue.Enqueue((idx, b));
				else if (b - idx == 2 && !(e2 < SegDist2(pts[idx + 1], pts[idx], pts[b])))
					keep[idx + 1] = false;
			}
			else {
				for (int i = a + 1; i < b; i++)
					keep[i] = false;
			}
		}
		var kept = new List<(int x, int y)>(n);
		for (int i = 0; i < n; i++)
			if (keep[i])
				kept.Add(pts[i]);
		return kept;
	}

	// 3. Clipper 5.1.6: CleanPolygons, SimplifyPolygons --------------------

	private static bool PointsAreClose(IntPoint a, IntPoint b, double distSqrd)
	{
		double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
		return dx * dx + dy * dy <= distSqrd;
	}

	private static double DistanceSqrd(IntPoint a, IntPoint b)
	{
		double dx = (double)a.X - b.X, dy = (double)a.Y - b.Y;
		return dx * dx + dy * dy;
	}

	/// <summary>SlopesNearColinear.</summary>
	private static bool SlopesNearColinear(IntPoint pt1, IntPoint pt2, IntPoint pt3, double distSqrd)
	{
		if (DistanceSqrd(pt1, pt2) > DistanceSqrd(pt1, pt3))
			return false;
		double dx = pt3.X - pt1.X, dy = pt3.Y - pt1.Y;
		double cx = pt1.X, cy = pt1.Y;
		if (dx != 0 || dy != 0) {
			double q = ((pt2.X - pt1.X) * dx + (pt2.Y - pt1.Y) * dy) / (dx * dx + dy * dy);
			cx = (1 - q) * pt1.X + q * pt3.X;
			cy = (1 - q) * pt1.Y + q * pt3.Y;
		}
		double ex = pt2.X - cx, ey = pt2.Y - cy;
		return ex * ex + ey * ey < distSqrd;
	}

	/// <summary>
	/// ClipperLib 5.x CleanPolygon(in, out, distance) as Noita calls it, in place (in == out) through CleanPolygons:
	/// the resize to the input's length at the start is skipped, and the final resize happens only when the cleaned
	/// ring is no longer than the trimmed input (k ≤ highI), so otherwise the input's tail stays in the ring, and a
	/// last point the first loop dropped as close to the first one comes back. The vendored clipper.cs copies into a
	/// new list and so cannot do this.
	/// </summary>
	private static List<IntPoint> CleanInPlace(List<IntPoint> poly, double distance = CleanDistance)
	{
		double distSqrd = distance * distance;
		int highI = poly.Count - 1;
		while (highI > 0 && PointsAreClose(poly[highI], poly[0], distSqrd))
			highI--;
		if (highI < 2)
			return new List<IntPoint>();
		var result = new List<IntPoint>(poly); // the same buffer: writes stay behind the reads
		IntPoint pt = poly[highI];
		int i = 0, k = 0;
		for (;;) {
			while (i < highI && PointsAreClose(pt, poly[i + 1], distSqrd))
				i += 2;
			int i2 = i;
			while (i < highI && (PointsAreClose(poly[i], poly[i + 1], distSqrd) || SlopesNearColinear(pt, poly[i], poly[i + 1], distSqrd)))
				i++;
			if (i >= highI)
				break;
			else if (i != i2)
				continue;
			pt = poly[i++];
			result[k++] = pt;
		}
		if (i <= highI)
			result[k++] = poly[i];
		if (k > 2 && SlopesNearColinear(result[k - 2], result[k - 1], result[0], distSqrd))
			k--;
		if (k < 3)
			return new List<IntPoint>();
		if (k <= highI)
			result.RemoveRange(k, result.Count - k);
		return result;
	}

	/// <summary>CleanPolygons, SimplifyPolygons (union, ForceSimple, even-odd), CleanPolygons.</summary>
	private static List<List<IntPoint>> Simplify(List<List<(int x, int y)>> rings)
	{
		var polys = new List<List<IntPoint>>();
		foreach (var r in rings) {
			var ring = new List<IntPoint>(r.Count);
			foreach (var (x, y) in r)
				ring.Add(new IntPoint(x, y));
			var c = CleanInPlace(ring);
			if (c.Count > 0)
				polys.Add(c);
		}
		var cleaned = new List<List<IntPoint>>();
		foreach (var p in Clipper.SimplifyPolygons(polys, PolyFillType.pftEvenOdd)) {
			var c = CleanInPlace(p);
			if (c.Count > 0)
				cleaned.Add(c);
		}
		return cleaned;
	}

	/// <summary>Σ (x_i − x_prev)(y_i + y_prev) ≥ 0, true for a ring turning as a hole (y down).</summary>
	private static bool Orientation(List<IntPoint> p)
	{
		double s = 0;
		for (int i = 0; i < p.Count; i++) {
			IntPoint q = p[i == 0 ? p.Count - 1 : i - 1];
			s += (double)((p[i].X - q.X) * (p[i].Y + q.Y));
		}
		return !(s < 0);
	}

	private static bool Orientation(List<(int x, int y)> p)
	{
		double s = 0;
		for (int i = 0; i < p.Count; i++) {
			var q = p[i == 0 ? p.Count - 1 : i - 1];
			s += (double)((p[i].x - q.x) * (p[i].y + q.y));
		}
		return !(s < 0);
	}

	private static (int x0, int y0, int x1, int y1) Bounds(List<(int x, int y)> c)
	{
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
		foreach (var (x, y) in c) {
			x0 = Math.Min(x0, x);
			y0 = Math.Min(y0, y);
			x1 = Math.Max(x1, x);
			y1 = Math.Max(y1, y);
		}
		return (x0, y0, x1, y1);
	}

	// 4. libtess2: ---------------------------------------------------------------------------------------

	private static float[] Coords(List<IntPoint> p, bool reverse)
	{
		var c = new float[p.Count * 2];
		for (int i = 0; i < p.Count; i++) {
			IntPoint q = p[reverse ? p.Count - 1 - i : i];
			c[i * 2] = q.X;
			c[i * 2 + 1] = q.Y;
		}
		return c;
	}

	/// <summary>
	/// The outers as given and the holes reversed unless they already turn as holes, joined by one libtess2 pass
	/// (positive winding, boundary contours), whose contours a second pass on the same tesselator splits into convex
	/// polygons. Vanilla's tessNewTess leaves processCDT (tess) unset; on, it gives the measured order.
	/// </summary>
	private static List<Vector2[]> Tessellate(List<List<IntPoint>> outers, List<List<IntPoint>> holes)
	{
		var shapes = new List<Vector2[]>();
		var tess = new Tesselator { processCDT = true };
		foreach (var p in outers)
			tess.AddContour(Coords(p, false), 0, p.Count);
		foreach (var p in holes)
			tess.AddContour(Coords(p, !Orientation(p)), 0, p.Count);
		if (tess.mesh == null || !tess.Tesselate(WindingRule.Positive, ElementType.BoundaryContours, 0))
			return shapes;
		float[] verts = tess.vertices;
		int[] elems = tess.elements;
		for (int i = 0; i < tess.elementCount; i++)
			tess.AddContour(verts, elems[i * 2] * 2, elems[i * 2 + 1]);
		if (tess.mesh == null || !tess.Tesselate(WindingRule.Positive, ElementType.Polygons, PolySize))
			return shapes;
		for (int i = 0; i < tess.elementCount; i++) {
			var poly = new List<Vector2>(PolySize);
			for (int j = 0; j < PolySize; j++) {
				int v = tess.elements[i * PolySize + j];
				if (v == Tesselator.UNDEF)
					break;
				poly.Add(new Vector2(tess.vertices[v * 2], tess.vertices[v * 2 + 1]));
			}
			shapes.Add(poly.ToArray());
		}
		return shapes;
	}

	// 5. no mesh: ------------------------------------------------------------------------

	private sealed record FallbackValues(int Width, int Height, Func<int, int, uint> Read);
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<bool[,], FallbackValues> Values = new();

	/// <summary>Gives a mask its image's pixel values (RGBA, opaque pixels non-zero) for the fallback boxes.</summary>
	public static void SetValues(bool[,] mask, uint[,] values)
		=> RegisterValues(mask, new(values.GetLength(0), values.GetLength(1), (x, y) => values[x, y]));

	/// <summary>Snapshot row-major source bytes for fallback boxes, which only read colours when there is no polygon.</summary>
	internal static void SetRgbaValues(bool[,] mask, ReadOnlySpan<byte> rgba)
	{
		if (rgba.Length != checked(mask.Length * 4)) throw new ArgumentException("RGBA size must match the mask.", nameof(rgba));
		int width = mask.GetLength(0);
		byte[] snapshot = rgba.ToArray();
		RegisterValues(mask, new(width, mask.GetLength(1), (x, y) => {
			int offset = (y * width + x) * 4;
			return snapshot[offset + 3] == 0 ? 0 : BitConverter.ToUInt32(snapshot, offset);
		}));
	}

	private static void RegisterValues(bool[,] mask, FallbackValues values)
	{
		lock (Values)
			Values.AddOrUpdate(mask, values);
	}

	/// <summary>A copy of a mask (pixels taken away from a body) keeps the values of the one it was copied from.</summary>
	public static void ShareValues(bool[,] from, bool[,] to)
	{
		lock (Values)
			if (Values.TryGetValue(from, out var values))
				Values.AddOrUpdate(to, values);
	}

	/// <summary>
	/// The fallback when the outline gives no polygon: scanning rows from the top, each pixel not yet taken grows a
	/// rectangle of pixels of its value (its image colour; a mask without values counts every pixel as its own):
	/// towards the neighbour of that value right (else left) and below (else above); both ways only if the diagonal
	/// pixel matches too, growing both while the whole rectangle matches, then the one way that still does; else along
	/// the one line. Each rectangle is a box from 0.3 px inside its top-left pixel to its far edges (x·1 + 0.3, width
	/// w·1 − 0.3), corners as Box2D SetAsBox orders them: a three-pixel glass shard's three boxes weigh 3 × 0.49
	/// pixels (vanilla 2026-10-30: 1.473).
	/// </summary>
	private static IEnumerable<Vector2[]> PixelBoxes(bool[,] mask)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		FallbackValues known;
		lock (Values)
			Values.TryGetValue(mask, out known);
		if (known != null && (known.Width != w || known.Height != h))
			known = null;
		var v = new uint[w, h];
		uint next = 0;
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++)
				if (mask[x, y]) {
					uint value = known?.Read(x, y) ?? 0;
					v[x, y] = value != 0 ? value : ~next++;
				}
		bool Is(int x, int y, uint value) => x >= 0 && y >= 0 && x < w && y < h && v[x, y] == value;
		bool All(int x0, int y0, int x1, int y1, uint value)
		{
			for (int y = Math.Min(y0, y1); y <= Math.Max(y0, y1); y++)
				for (int x = Math.Min(x0, x1); x <= Math.Max(x0, x1); x++)
					if (!Is(x, y, value))
						return false;
			return true;
		}
		for (int y = 0; y < h; y++)
			for (int x = 0; x < w; x++) {
				uint value = v[x, y];
				if (value == 0)
					continue;
				int dx = Is(x + 1, y, value) ? 1 : Is(x - 1, y, value) ? -1 : 0;
				int dy = Is(x, y + 1, value) ? 1 : Is(x, y - 1, value) ? -1 : 0;
				if (dx != 0 && dy != 0 && !Is(x + dx, y + dy, value))
					dy = 0;
				int x1 = x, y1 = y;
				if (dx != 0 && dy != 0)
					while (true) {
						if (All(x, y, x1 + dx, y1 + dy, value))
							(x1, y1) = (x1 + dx, y1 + dy);
						else if (dx != 0 && All(x, y, x1 + dx, y1, value)) {
							dy = 0;
							x1 += dx;
						}
						else if (dy != 0 && All(x, y, x1, y1 + dy, value)) {
							dx = 0;
							y1 += dy;
						}
						else
							break;
					}
				else
					while ((dx != 0 || dy != 0) && Is(x1 + dx, y1 + dy, value))
						(x1, y1) = (x1 + dx, y1 + dy);
				int rx = Math.Min(x, x1), ry = Math.Min(y, y1), rw = Math.Abs(x1 - x) + 1, rh = Math.Abs(y1 - y) + 1;
				for (int yy = ry; yy < ry + rh; yy++)
					for (int xx = rx; xx < rx + rw; xx++)
						v[xx, yy] = 0;
				float bx = rx + Inset, by = ry + Inset, bw = rw - Inset, bh = rh - Inset;
				yield return new[] { new Vector2(bx, by), new Vector2(bx + bw, by), new Vector2(bx + bw, by + bh), new Vector2(bx, by + bh) };
			}
	}

	/// <summary>How far inside its top-left pixel a fallback box starts (0.3 px).</summary>
	public const float Inset = 0.3f;
}
