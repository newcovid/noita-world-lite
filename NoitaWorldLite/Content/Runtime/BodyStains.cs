using System;
using System.Collections.Generic;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// Rigid bodies' pixels take stains and scorch as Noita's body cells do in its grid: a liquid's stain pass reaches a body pixel beside it (the cell is a wall of the body while the matter
/// steps, <see cref="CellWorld.Events"/>), a blast's scorch ring darkens the stainable body pixels it covers
/// (<see cref="CellWorld.RecolourBody"/>). The pixel at a cell is the body pixel whose centre falls in it, laid out once a
/// frame when asked. The server and single player refresh changed pictures in <see cref="Flush"/>.
/// The casting player's private island owns its own image, colour operations and redraws.
/// </summary>
public static class BodyStains
{
	internal enum TintKind : byte { None, Liquid, Scorch, Set }
	internal readonly record struct Tint(TintKind Kind, int Liquid = 0, uint Colour = 0, float Amount = 0)
	{
		internal uint Apply(uint made, uint shown) => Kind switch {
			TintKind.Liquid => CellStains.Next(Liquid, Colour, made, shown),
			TintKind.Scorch => CellStains.Scorch(shown, Amount),
			TintKind.Set => Colour,
			_ => shown
		};
	}

	private readonly struct Pixel(Body body, PhysicsImageShapeBehaviour shape, FallingGround loose, int ix, int iy, ushort material, int order)
	{
		public readonly Body Body = body;
		public readonly PhysicsImageShapeBehaviour Shape = shape;
		public readonly FallingGround Loose = loose;
		public readonly int Ix = ix, Iy = iy;
		public readonly ushort Material = material;
		public readonly int Order = order;
	}

	private struct BodyBox
	{
		public Body Body;
		public NoitaEntity Entity;
		public int Order;
		public int MinX, MinY, MaxX, MaxY;
		public bool Laid;
	}

	private static readonly Dictionary<Core.CoordKey, Pixel> Laid = new();
	private static readonly List<BodyBox> Boxes = new();
	private static readonly HashSet<object> Changed = new();
	private static long _frame = -1;
	private static int _bodySetVersion;
	private static PhysicsWorld _world;

	/// <summary>Body pixels recoloured so far (tests).</summary>
	public static int Recoloured;

	private static Core.CoordKey Key(int x, int y) => new(x, y);

	private static bool EnsureBoxes()
	{
		if (MatterSystem.World is not { } cells || PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pw)
			return false;
		if (cells.Frame != _frame || pw != _world || pw.BodySetVersion != _bodySetVersion)
			BuildBoxes(cells.Frame, pw);
		return Boxes.Count > 0;
	}

	private static void IncludeShapeBounds(Body body, int w, int h, Microsoft.Xna.Framework.Vector2 pivot,
		ref int minX, ref int minY, ref int maxX, ref int maxY, ref bool any)
	{
		if (w <= 0 || h <= 0)
			return;
		float lx0 = (0.5f - pivot.X) / PhysicsWorld.PxPerMeter;
		float ly0 = (0.5f - pivot.Y) / PhysicsWorld.PxPerMeter;
		float lx1 = (w - 0.5f - pivot.X) / PhysicsWorld.PxPerMeter;
		float ly1 = (h - 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter;
		Span<System.Numerics.Vector2> corners = [
			body.GetWorldPoint(new(lx0, ly0)) * PhysicsWorld.PxPerMeter,
			body.GetWorldPoint(new(lx1, ly0)) * PhysicsWorld.PxPerMeter,
			body.GetWorldPoint(new(lx0, ly1)) * PhysicsWorld.PxPerMeter,
			body.GetWorldPoint(new(lx1, ly1)) * PhysicsWorld.PxPerMeter,
		];
		for (int i = 0; i < 4; i++) {
			float px = corners[i].X, py = corners[i].Y;
			if (!float.IsFinite(px) || !float.IsFinite(py))
				continue;
			int x0 = (int)MathF.Floor(px) - 1, x1 = (int)MathF.Ceiling(px) + 1;
			int y0 = (int)MathF.Floor(py) - 1, y1 = (int)MathF.Ceiling(py) + 1;
			if (x0 < minX) minX = x0;
			if (x1 > maxX) maxX = x1;
			if (y0 < minY) minY = y0;
			if (y1 > maxY) maxY = y1;
			any = true;
		}
	}

	private static void BuildBoxes(long frame, PhysicsWorld pw)
	{
		_frame = frame;
		_world = pw;
		_bodySetVersion = pw.BodySetVersion;
		Laid.Clear();
		Boxes.Clear();
		var owned = pw.OwnedBodies;
		for (int i = 0; i < owned.Count; i++) {
			Body body = owned[i];
			if (body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
				continue;
			int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
			bool any = false;
			if (e.First<FallingGround>() is { } loose && loose.Body == body) {
				if (loose.Mask is { } m)
					IncludeShapeBounds(body, m.GetLength(0), m.GetLength(1), loose.Pivot, ref minX, ref minY, ref maxX, ref maxY, ref any);
			}
			else if (BodyRig.Of(e) != null) {
				foreach (PhysicsImageShapeBehaviour s in e.ComponentsOf<PhysicsImageShapeBehaviour>())
					if (s.Body == body && s.Mask is { } m)
						IncludeShapeBounds(body, m.GetLength(0), m.GetLength(1), s.Pivot, ref minX, ref minY, ref maxX, ref maxY, ref any);
			}
			else if (e.First<PhysicsBodyBehaviour>() is { Body: { } b, ImageShape: { Mask: { } mask } } pb && b == body) {
				IncludeShapeBounds(body, mask.GetLength(0), mask.GetLength(1), pb.ImagePivot, ref minX, ref minY, ref maxX, ref maxY, ref any);
			}
			if (any) {
				Boxes.Add(new BodyBox {
					Body = body, Entity = e, Order = i,
					MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Laid = false,
				});
			}
		}
	}

	private static void LayBody(int boxIndex)
	{
		BodyBox box = Boxes[boxIndex];
		box.Laid = true;
		Boxes[boxIndex] = box;
		Body body = box.Body;
		NoitaEntity e = box.Entity;
		if (!e.Alive || e.Host != null)
			return;
		int order = box.Order;
		if (e.First<FallingGround>() is { } loose && loose.Body == body) {
			if (loose.Mask is { } m)
				LayOut(body, m, loose.Pivot, null, loose, Matter.Id(loose.Material), order);
			return;
		}
		if (BodyRig.Of(e) != null) {
			foreach (PhysicsImageShapeBehaviour s in e.ComponentsOf<PhysicsImageShapeBehaviour>())
				if (s.Body == body && s.Mask is { } m)
					LayOut(body, m, s.Pivot, s, null, Matter.Id(s.S("material")), order);
		}
		else if (e.First<PhysicsBodyBehaviour>() is { Body: { } b, ImageShape: { Mask: { } mask } shape } pb && b == body) {
			LayOut(body, mask, pb.ImagePivot, shape, null, Matter.Id(shape.S("material")), order);
		}
	}

	private static bool Find(int x, int y, out Pixel pixel)
	{
		pixel = default;
		if (!EnsureBoxes())
			return false;
		bool any = false;
		for (int i = 0; i < Boxes.Count; i++) {
			BodyBox box = Boxes[i];
			if (x < box.MinX || x > box.MaxX || y < box.MinY || y > box.MaxY)
				continue;
			any = true;
			if (!box.Laid)
				LayBody(i);
		}
		return any && Laid.TryGetValue(Key(x, y), out pixel);
	}

	private static void LayOut(Body body, bool[,] mask, Microsoft.Xna.Framework.Vector2 pivot, PhysicsImageShapeBehaviour shape, FallingGround loose, ushort m, int order)
	{
		int w = mask.GetLength(0), h = mask.GetLength(1);
		for (int iy = 0; iy < h; iy++)
			for (int ix = 0; ix < w; ix++)
				if (mask[ix, iy]) {
					var local = new System.Numerics.Vector2(ix + 0.5f - pivot.X, iy + 0.5f - pivot.Y) / PhysicsWorld.PxPerMeter;
					System.Numerics.Vector2 at = body.GetWorldPoint(local) * PhysicsWorld.PxPerMeter;
					int wx = (int)MathF.Floor(at.X), wy = (int)MathF.Floor(at.Y);
					var key = Key(wx, wy);
					if (!Laid.TryGetValue(key, out Pixel existing) || order >= existing.Order)
						Laid[key] = new Pixel(body, shape, loose, ix, iy, m, order);
				}
	}

	internal static bool HasAnyInBox(int x0, int y0, int x1, int y1)
	{
		if (Multiplayer.TerrainPrediction.Simulating)
			return OwnerBodies.Current != null;
		if (!EnsureBoxes())
			return false;
		for (int i = 0; i < Boxes.Count; i++) {
			BodyBox box = Boxes[i];
			if (x1 >= box.MinX && x0 <= box.MaxX && y1 >= box.MinY && y0 <= box.MaxY)
				return true;
		}
		return false;
	}

	/// <summary>Whether a stainable body pixel is at the cell (a piece of collapsed ground: its own material, or stainable).</summary>
	internal static bool Allows(ushort material) => material == 0 || MatterSystem.Rules is { } rules && material < rules.Stainable.Length && rules.Stainable[material];
	public static bool Stainable(int x, int y) => Multiplayer.TerrainPrediction.Simulating
		? OwnerBodies.Current?.Stainable(x, y) == true : Find(x, y, out var p) && Allows(p.Material);

	/// <summary>Recolours the stainable body pixel at the cell by <paramref name="next"/> (colour as made, colour now); false where none is.</summary>
	public static bool Recolour(int x, int y, Func<uint, uint, uint> next)
	{
		if (Multiplayer.TerrainPrediction.Simulating) return OwnerBodies.Current?.Recolour(x, y, default, next) == true;
		if (!Find(x, y, out Pixel p) || !Allows(p.Material))
			return false;
		bool changed = p.Shape != null ? p.Shape.Recolour(p.Ix, p.Iy, next) : p.Loose.Recolour(p.Ix, p.Iy, next);
		if (changed) {
			Changed.Add((object)p.Shape ?? p.Loose);
			Multiplayer.CastIslandReplica.Mutation(PhysicsSystem.World, p.Body, 6u);
			Recoloured++;
		}
		return true;
	}

	/// <summary>A liquid's stain pass on the body pixel at the cell (liquid_stains <paramref name="kind"/>, the stain colour).</summary>
	public static bool Stain(int x, int y, int kind, uint stain) => Multiplayer.TerrainPrediction.Simulating
		? OwnerBodies.Current?.Recolour(x, y, new(TintKind.Liquid, kind, stain)) == true
		: Recolour(x, y, (made, shown) => CellStains.Next(kind, stain, made, shown));

	internal static void Scorch(int x, int y, float amount) =>
		OwnerBodies.Current?.Recolour(x, y, new(TintKind.Scorch, Amount: amount));

	internal static void SetPixelColour(NoitaComponent component, int x, int y, uint colour)
	{
		bool changed = component switch {
			PhysicsImageShapeBehaviour shape => shape.Recolour(x, y, (_, _) => colour),
			FallingGround ground => ground.Recolour(x, y, (_, _) => colour),
			_ => false
		};
		if (changed) Changed.Add(component);
	}

	/// <summary>The pictures of the bodies whose pixels changed are made again.</summary>
	public static void Flush()
	{
		if (Changed.Count == 0)
			return;
		foreach (object o in Changed)
			if (o is PhysicsImageShapeBehaviour shape)
				shape.Redraw();
			else if (o is FallingGround loose)
				loose.Redraw();
		Changed.Clear();
	}
}
