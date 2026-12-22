using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Vector2 = System.Numerics.Vector2;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	private static PhysicsWorld _materializationWorld;
	private static readonly Dictionary<int, Vector2> MaterializationCameras = new();
	internal static int MaterializedBodies, MaterializedPixels;
	internal static void ObserveMaterial(Body body, ushort material, bool inherited = false) =>
		PhysicsSystem.World?.RememberSleepConversion(body, inherited || material != 0 && MatterSystem.Rules?.Defs[material].B("solid_on_sleep_convert") == true);
	private readonly record struct MaterialImage(bool[,] Mask, Microsoft.Xna.Framework.Vector2 Pivot, ushort Material,
		Func<int, int, uint> Colour, Func<int, int, ushort> CellMaterial);

	private static IEnumerable<MaterialImage> MaterialImages(NoitaEntity entity, Body body)
	{
		if (entity.First<FallingGround>() is { } piece && piece.Body == body)
			yield return new(piece.Mask, piece.Pivot, Matter.Id(piece.Material), piece.ShownColour, piece.MaterialAt);
		else
			foreach (var (shape, mask, pivot, material) in BodyDamage.Shapes(entity, body))
				yield return new(mask, pivot, shape.BridgeMaterial, shape.ShownColour, shape.MaterialAt);
	}

	/// <summary>Every player's camera protects nearby pieces on the server.</summary>
	internal static void MaterializeDistant(CellWorld cells)
	{
		if (PhysicsSystem.World is not { } physics || TWorld.Instance is not { } runtime) return;
		if (_materializationWorld != physics) {
			_materializationWorld = physics;
			MaterializationCameras.Clear();
			MaterializedBodies = MaterializedPixels = 0;
		}
		var views = MatterSystem.Cameras();
		var (width, height) = MatterSystem.ParticleView();
		// The pinned native camera has a minimum 431 x 242 physics view.
		width = Math.Max(WorldScale.PhysicsViewWidth, width); height = Math.Max(WorldScale.PhysicsViewHeight, height);
		var centers = new List<Vector2>(views.Count);
		bool check = false;
		for (int i = 0; i < views.Count; i++) {
			var center = BodyMaterialization.CameraCenter(views[i].X, views[i].Y, width, height);
			centers.Add(center);
			var previous = MaterializationCameras.GetValueOrDefault(i);
			if (BodyMaterialization.AdvanceCamera(ref previous, center)) {
				MaterializationCameras[i] = previous;
				check = true;
			}
		}
		foreach (int key in MaterializationCameras.Keys.Where(k => k >= views.Count).ToArray()) MaterializationCameras.Remove(key);
		if (!check) return;
		foreach (Body body in physics.OwnedBodies.ToArray()) {
			if (body.UserData is not NoitaEntity { Alive: true, Host: null } entity) continue;
			var images = MaterialImages(entity, body).ToArray();
			if (images.Length == 0) continue;
			ushort material = images[0].Material;
			ObserveMaterial(body, material);
			if (material == 0 || !physics.ConvertsOnSleep(body)) continue;
			var position = PhysicsWorld.ToPixelsPrecise(body.GetPositionPrecise());
			if (!BodyMaterialization.Eligible(body.Type() == BodyType.Static, body.IsAwake(), new((float)position.X, (float)position.Y), centers)) continue;
			ushort target = Matter.Id(cells.Rules.Defs[material].S("solid_break_to_type"));
			if (target == 0) target = Matter.Id("rotten_meat");
			if (target != 0 && Materialize(cells, runtime, body, entity, images, target)) MaterializedBodies++;
		}
	}

	private static bool Materialize(CellWorld cells, TWorld runtime, Body body, NoitaEntity entity, MaterialImage[] images, ushort target)
	{
		if (!Bodies.TryGetValue(body, out var placed)) return false;
		var at = PhysicsWorld.ToPixelsPrecise(placed.PrecisePosition);
		var pixels = new List<BodyMaterialization.Pixel>();
		Dictionary<long, ushort> singleBodies = null;
		using var source = TerrainProtection.Enter(entity);
		var piece = entity.First<FallingGround>();
		using var origin = CellOrigin.Enter((byte)((piece?.Origin ?? 0) | CellOrigin.Flags |
			(TerrainProtection.FromEnemy(entity) ? CellChunk.EnemyMatter : 0)));
		foreach (var image in images) {
			var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(at.X, at.Y, placed.PreciseAngle, image.Pivot.X, image.Pivot.Y));
			int width = image.Mask.GetLength(0);
			for (int y = 0; y < image.Mask.GetLength(1); y++) for (int x = 0; x < width; x++) {
				if (!image.Mask[x, y]) continue;
				var (px, py) = transform.Cell(x, y);
				// Preserve the body if the finite host or building protection disallows the transfer.
				for (int dx = 0; dx <= (body.GetAnglePrecise() != 0 ? 2 : 0); dx++)
					if (!cells.InBounds(px - dx, py) || !TerrainProtection.CanDamageTile((px - dx) >> Core.WorldScale.TileBits, py >> Core.WorldScale.TileBits, entity)) return false;
				bool owns = placed.Pixels.TryGetValue(Key(px, py), out var pixel) && ReferenceEquals(pixel.Image, image.Mask) && pixel.Index == y * width + x &&
					TryCell(px, py, out var owner, out _) && owner == body;
				pixels.Add(new(px, py, image.CellMaterial(x, y), image.Colour(x, y), owns));
			}
		}
		ushort Read(int x, int y) {
			if (singleBodies != null && singleBodies.TryGetValue(Key(x, y), out ushort spawned)) return spawned;
			if (TryCell(x, y, out var owner, out ushort m) && owner != body) return m;
			ushort found = cells.MaterialAt(x, y, out bool occupied);
			return occupied && found == 0 ? ushort.MaxValue : found;
		}
		bool Create(int x, int y, ushort m, uint colour) {
			// The native pass creates a one-pixel bridge for native cell type 3. Its constructor samples its own colour.
			if (cells.M.Rigid[m]) {
				var single = runtime.Register(new NoitaEntity { X = x, Y = y });
				TerrainProtection.Inherit(single, entity);
				uint made = cells.MadeColourOf(m, (uint)(ushort)x | (uint)(ushort)y << 16);
				runtime.AddComponent(single, new FallingGround(new bool[,] { { true } }, new uint[] { made }) {
					Material = cells.M.Name(m), Origin = CellOrigin.Flags,
					InitialType = cells.Rules.Defs[m].F("solid_static_type") > 0 ? BodyType.Static : BodyType.Dynamic
				});
				runtime.Activate(single);
				(singleBodies ??= new())[Key(x, y)] = m;
				Matter.CellsTouched++;
				return true;
			}
			if (!cells.Set(x, y, m)) return false;
			cells.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits).SetMade((y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask), colour);
			Matter.CellsTouched++;
			return true;
		}
		MaterializedPixels += BodyMaterialization.Transfer(pixels, target, body.GetAnglePrecise() != 0, Read, Create);
		if (piece?.Body == body) {
			runtime.Unload(entity);
			if (Bodies.Remove(body, out var removed)) {
				RemoveBodyFire(removed);
				RetireFromGrid(body, removed);
			}
			else {
				_gridDirty = true; _boundsDirty = true; _gridFullRebuild = true; InvalidateColors();
			}
		}
		else {
			DestroyGridBody(PhysicsSystem.World, body, entity);
		}
		return true;
	}
}
