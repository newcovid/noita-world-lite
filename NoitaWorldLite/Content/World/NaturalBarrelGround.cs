using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Numerics;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Cold admission for the named barrel's genuine shallow contacts with Terraria terrain.</summary>
internal static class NaturalBarrelGround
{
	private const int Cell = WorldScale.NoitaPixelsPerTile;
	private const int CellPixels = WorldScale.WorldPixelsPerNoitaPixel;
	private const int ProofLimit = WorldScale.TileArea * WorldScale.TileArea;
	private const string Key = "body2Ground";

	private readonly record struct TileShape(int Type, int Shape, ulong Mask);
	private readonly record struct Slice(double Left, double Top, double Right, double Bottom);
	private readonly record struct Foot(int X, int Y, TileShape Tile, int NX, int NY, double Min, double Max);
	private sealed record Evidence(PhysicsWorld World, Body Body, Vector2d Pose, float Angle, Foot[] Feet);
	private static readonly Dictionary<Body, Evidence> Latest = new();

	internal static void Clear() => Latest.Clear();

	internal static void Observe(PhysicsWorld world, IReadOnlyCollection<Body> bodies)
	{
		if (bodies == null || bodies.Count == 0) {
			Latest.Clear();
			return;
		}
		foreach (Body stale in Latest.Keys.ToArray())
			if (!bodies.Contains(stale))
				Latest.Remove(stale);
		foreach (Body body in bodies)
			ObserveSingle(world, body);
	}

	internal static void Observe(PhysicsWorld world, Body body)
	{
		Latest.Clear();
		ObserveSingle(world, body);
	}

	private static void ObserveSingle(PhysicsWorld world, Body body)
	{
		if (body == null)
			return;
		Latest.Remove(body);
		var supports = world.SolvedGroundContacts(body).ToArray();
		if (supports.Length == 0 || ReadPolygon(body) is not { } polygon)
			return;

		int polygonLeft = (int)Math.Floor(polygon.Min(p => p.X));
		int polygonRight = (int)Math.Ceiling(polygon.Max(p => p.X));
		int polygonTop = (int)Math.Floor(polygon.Min(p => p.Y));
		int polygonBottom = (int)Math.Ceiling(polygon.Max(p => p.Y));
		var feet = new List<Foot>();
		foreach (var support in supports) {
			int nx = -Math.Sign(support.Y1 - support.Y0), ny = Math.Sign(support.X1 - support.X0);
			int left = Math.Max(polygonLeft, Math.Min(support.X0, support.X1) + Math.Min(nx, 0));
			int right = Math.Min(polygonRight, Math.Max(support.X0, support.X1) + Math.Max(nx, 0));
			int top = Math.Max(polygonTop, Math.Min(support.Y0, support.Y1) + Math.Min(ny, 0));
			int bottom = Math.Min(polygonBottom, Math.Max(support.Y0, support.Y1) + Math.Max(ny, 0));
			for (int y = top; y < bottom; y++)
				for (int x = left; x < right; x++) {
					if (!support.Contains(x, y, nx, ny) || !TryNative(x, y, out var tile) ||
						!OpenSide(x, y, nx, ny) || !Clip(polygon, x, y, x + 1, y + 1, out var clip))
						continue;
					var foot = new Foot(x, y, tile, nx, ny, support.Min, support.Max);
					if (WithinPatch(foot, clip, support.Skin))
						feet.Add(foot);
				}
		}
		if (feet.Count is > 0 and <= ProofLimit)
			Latest[body] = new(world, body, body.GetPositionPrecise(), body.GetAngle(), feet.ToArray());
	}

	internal static void Capture(TagCompound state, Body body)
	{
		if (body == null || !Latest.TryGetValue(body, out var saved) || saved.World != PhysicsSystem.World || saved.Body != body ||
			saved.Pose != body.GetPositionPrecise() || saved.Angle != body.GetAngle())
			return;
		var current = saved.World.SolvedGroundContacts(body).ToArray();
		if (current.Length == 0)
			return;

		var rows = new List<TagCompound>();
		foreach (var foot in saved.Feet)
			if (StillMatches(foot) && current.Any(face => face.Contains(foot.X, foot.Y, foot.NX, foot.NY) &&
				face.Min == foot.Min && face.Max == foot.Max))
				rows.Add(new() {
					["x"] = foot.X, ["y"] = foot.Y, ["type"] = foot.Tile.Type, ["shape"] = foot.Tile.Shape,
					["mask"] = (long)foot.Tile.Mask, ["nx"] = foot.NX, ["ny"] = foot.NY, ["min"] = foot.Min, ["max"] = foot.Max,
				});
		if (rows.Count != 0)
			state[Key] = rows;
	}

	internal static bool ClearToRestore(Body body, Rectangle bounds, TagCompound state)
	{
		if (ReadPolygon(body) is not { } polygon)
			return false;
		int x0 = bounds.Left / CellPixels, y0 = bounds.Top / CellPixels;
		int x1 = (bounds.Right - 1) / CellPixels, y1 = (bounds.Bottom - 1) / CellPixels;
		var matter = MatterSystem.World;
		var rows = state.GetList<TagCompound>(Key);
		if (rows.Count > ProofLimit)
			return false;
		bool resting = false;
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++) {
				bool occupied = matter.Occupied(x, y);
				bool raw = Solid(x, y, out _);
				if (!occupied && !raw)
					continue;
				if (matter.Get(x, y) != 0 || !TryNative(x, y, out _))
					return false;
				if (!Clip(polygon, x, y, x + 1, y + 1, out var clip))
					continue;
				if (!rows.Any(row => Accepts(row, x, y, clip, body)))
					return false;
				resting = true;
			}
		if (!resting)
			return true;

		// Current actual footprint and supporting fixtures are protected independently of saved evidence.
		for (int ty = y0 / Cell; ty <= y1 / Cell; ty++)
			for (int tx = x0 / Cell; tx <= x1 / Cell; tx++)
				if (Clip(polygon, tx * Cell, ty * Cell, (tx + 1) * Cell, (ty + 1) * Cell, out _) &&
					(TerrainProtection.IsBuilding(tx, ty) || TerrainProtection.ProtectsMechanism(tx, ty) ||
					TerrainProtection.IsProtectedTile(tx, ty)))
					return false;
		return true;
	}

	private static bool Accepts(TagCompound row, int x, int y, Slice clip, Body body)
	{
		if (row.GetInt("x") != x || row.GetInt("y") != y)
			return false;
		int nx = row.GetInt("nx"), ny = row.GetInt("ny");
		if (!(nx is >= -1 and <= 1 && ny is >= -1 and <= 1 && Math.Abs(nx) + Math.Abs(ny) == 1))
			return false;
		var foot = new Foot(x, y, new(row.GetInt("type"), row.GetInt("shape"), (ulong)row.GetLong("mask")),
			nx, ny, row.GetDouble("min"), row.GetDouble("max"));
		return StillMatches(foot) && WithinPatch(foot, clip, BodyContact.GroundSkin(body.GetFixtureList()));
	}

	private static bool StillMatches(Foot foot)
	{
		int tx = foot.X / Cell, ty = foot.Y / Cell;
		return TryNative(foot.X, foot.Y, out var tile) && tile == foot.Tile && OpenSide(foot.X, foot.Y, foot.NX, foot.NY) &&
			!TerrainProtection.IsBuilding(tx, ty) && !TerrainProtection.ProtectsMechanism(tx, ty) && !TerrainProtection.IsProtectedTile(tx, ty);
	}

	private static bool WithinPatch(Foot foot, Slice clip, double skin)
	{
		if (!(skin > 0 && double.IsFinite(skin) && double.IsFinite(foot.Min) && double.IsFinite(foot.Max) && foot.Min <= foot.Max))
			return false;
		Vector2d boundary = PhysicsWorld.GroundCellBoundary(foot.X, foot.Y, foot.NX, foot.NY);
		if (foot.NX != 0) {
			double deep = (foot.NX > 0 ? clip.Right : clip.Left) / NormalImageProjection.RateX;
			return (deep - boundary.X) * foot.NX <= skin &&
				clip.Top / NormalImageProjection.RateY >= foot.Min - skin && clip.Bottom / NormalImageProjection.RateY <= foot.Max + skin;
		}
		double low = (foot.NY > 0 ? clip.Bottom : clip.Top) / NormalImageProjection.RateY;
		return (low - boundary.Y) * foot.NY <= skin &&
			clip.Left / NormalImageProjection.RateX >= foot.Min - skin && clip.Right / NormalImageProjection.RateX <= foot.Max + skin;
	}

	private static bool TryNative(int x, int y, out TileShape shape)
	{
		shape = default;
		if (!WorldGen.InWorld(x >> WorldScale.TileBits, y >> WorldScale.TileBits, 1) || !Solid(x, y, out ulong mask))
			return false;
		Tile tile = Main.tile[x / Cell, y / Cell];
		if (tile.TileType >= TileID.Count || Main.tileFrameImportant[tile.TileType])
			return false;
		shape = new(tile.TileType, tile.IsHalfBlock ? -1 : (int)tile.Slope, mask);
		return true;
	}

	private static bool OpenSide(int x, int y, int nx, int ny)
	{
		int ox = x - nx, oy = y - ny;
		return !Solid(ox, oy, out _) && MatterSystem.World.Get(ox, oy) == 0;
	}

	private static bool Solid(int x, int y, out ulong mask)
	{
		mask = TileSolids.SolidMask(x >> WorldScale.TileBits, y >> WorldScale.TileBits, out _);
		int bit = (y & WorldScale.TileMask) * Cell + (x & WorldScale.TileMask);
		return (mask & (1UL << bit)) != 0;
	}

	private static Vector2d[] ReadPolygon(Body body)
	{
		var fixture = body.GetFixtureList();
		if (fixture?.Shape is not NativePolygonShape polygon || fixture.GetNext() != null || fixture.IsSensor())
			return null;
		var vertices = polygon.GetVerticesPrecise();
		if (vertices.Length != 4)
			return null;
		var result = new Vector2d[vertices.Length];
		for (int i = 0; i < vertices.Length; i++)
			result[i] = PhysicsWorld.ToPixelsPrecise(body.GetWorldPointPrecise(vertices[i]));
		return result;
	}

	private static bool Clip(Vector2d[] polygon, int left, int top, int right, int bottom, out Slice bounds)
	{
		bounds = default;
		Span<Vector2d> a = stackalloc Vector2d[8], b = stackalloc Vector2d[8];
		polygon.AsSpan().CopyTo(a);
		int n = ClipSide(a[..polygon.Length], b, left, horizontal: true, sign: 1);
		n = ClipSide(b[..n], a, right, horizontal: true, sign: -1);
		n = ClipSide(a[..n], b, top, horizontal: false, sign: 1);
		n = ClipSide(b[..n], a, bottom, horizontal: false, sign: -1);
		if (n < 3)
			return false;
		double area = 0, x0 = a[0].X, y0 = a[0].Y, x1 = x0, y1 = y0;
		for (int i = 1; i < n; i++) {
			Vector2d p = a[i];
			x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y);
			x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
			Vector2d previous = a[i - 1];
			area += (previous.X - a[0].X) * (p.Y - a[0].Y) - (previous.Y - a[0].Y) * (p.X - a[0].X);
		}
		bounds = new(x0, y0, x1, y1);
		return area != 0;
	}

	private static int ClipSide(ReadOnlySpan<Vector2d> from, Span<Vector2d> to, double limit, bool horizontal, int sign)
	{
		if (from.IsEmpty)
			return 0;
		int n = 0;
		Vector2d previous = from[^1];
		double prev = (horizontal ? previous.X : previous.Y) - limit;
		foreach (var p in from) {
			double here = (horizontal ? p.X : p.Y) - limit;
			if (here * prev < 0) {
				double t = prev / (prev - here);
				to[n++] = horizontal ? new(limit, previous.Y + t * (p.Y - previous.Y)) :
					new(previous.X + t * (p.X - previous.X), limit);
			}
			if (here * sign >= 0)
				to[n++] = p;
			previous = p;
			prev = here;
		}
		return n;
	}
}
