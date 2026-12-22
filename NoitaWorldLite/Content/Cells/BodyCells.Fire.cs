using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Box2D.NetStandard.Dynamics.Bodies;

namespace NoitaWorld.Content.Cells;

internal static partial class BodyCells
{
	private record struct FirePixel(int X, int Y, int Ix, int Iy, PhysicsImageShapeBehaviour Shape, FallingGround Loose, RigidCell Cell, uint AppliedColour, ushort AppliedMaterial);
	private static readonly RigidCellGrid FireGrid = new();
	internal static IReadOnlyDictionary<long, RigidCell> FireRigidCells => FireGrid.Cells;
	private static readonly Dictionary<CoordKey, bool> ChemistryTileCache = new();
	private static readonly List<(Body Body, Placed Placed)> FireDirtyPass = new();

	internal static NormalBodyFire FireMapOf(Body body, bool[,] image)
	{
		if (body?.UserData is not Core.Entities.NoitaEntity entity || image == null || MatterSystem.Rules is not { } rules) return null;
		int width = image.GetLength(0);
		if (entity.First<FallingGround>() is { } loose && loose.Body == body)
			return loose.FirePixels.Appearance(image, i => rules.FireColorIndex[loose.MaterialAt(i % width, i / width)]);
		var shape = BodyDamage.Shapes(entity, body).FirstOrDefault(s => ReferenceEquals(s.mask, image)).shape;
		return shape?.FirePixels.Appearance(image, i => rules.FireColorIndex[shape.MaterialAt(i % width, i / width)]);
	}

	private static void RemoveBodyFire(Placed placed)
	{
		if (placed.FireEntries.Count == 0)
			return;
		long lastChunk = long.MinValue;
		int pendingDelta = 0;
		foreach (ref readonly var old in CollectionsMarshal.AsSpan(placed.FireEntries)) {
			long key = Key(old.X, old.Y);
			if (old.Cell.Charge is { } stamp && stamp.X == old.X && stamp.Y == old.Y)
				stamp.Placed = false;
			if (FireGrid.Remove(key, old.Cell, ref lastChunk, ref pendingDelta) && Taken.TryGet(key, out Body exposed, out _) &&
				Bodies.TryGetValue(exposed, out Placed exposedPlaced))
				exposedPlaced.FireDirty = true;
		}
		FireGrid.FlushChunkDelta(ref lastChunk, ref pendingDelta);
		placed.FireEntries.Clear();
		placed.FireHasCharge = false;
	}

	/// <summary>The same retained placement as collision and temperature conversion, fixed before parallel workers.</summary>
	internal static void PrepareFire(CellWorld world)
	{
		world.RigidCells = FireGrid.Cells;
		world.RigidWorkerChunks = FireGrid.Chunks;
		if (!Authority.Write() || MatterSystem.Rules is not { } rules) {
			ClearFire();
			return;
		}
		bool movingCharge = world.Electricity?.HasMovingCharge == true;
		bool burnTick = ((world.Frame + 1) & 31) == 0;
		// Refresh chemistry/building protection periodically so player-built walls near resting bodies are picked up promptly.
		bool periodicChemRefresh = (world.Frame & 15) == 0;
		ChemistryTileCache.Clear();
		FireDirtyPass.Clear();

		foreach (var (body, placed) in Bodies) {
			bool alive = body.UserData is Core.Entities.NoitaEntity { Alive: true } entity;
			bool allowed = alive && TerrainProtection.AllowsSource((Core.Entities.NoitaEntity)body.UserData);
			bool isStatic = body.Type() == BodyType.Static;
			bool needsRebuild = placed.FireDirty || !alive || allowed != placed.FireAllowed ||
				isStatic != placed.FireWasStatic || (burnTick && placed.FireHasBurnExplosive) ||
				(movingCharge && placed.FireHasCharge) || periodicChemRefresh;
			if (!needsRebuild)
				continue;
			RemoveBodyFire(placed);
			placed.FireAllowed = allowed;
			placed.FireWasStatic = isStatic;
			placed.FireDirty = false;
			if (alive && allowed && placed.Pixels.Count != 0)
				FireDirtyPass.Add((body, placed));
		}

		// Rebuild dirty bodies; if removing a body exposed an underlying body's pixel, rebuild it on the follow-up pass.
		for (int pass = 0; pass < 2; pass++) {
			if (pass == 1) {
				FireDirtyPass.Clear();
				foreach (var (body, placed) in Bodies) {
					if (!placed.FireDirty) continue;
					bool alive = body.UserData is Core.Entities.NoitaEntity { Alive: true };
					bool allowed = alive && TerrainProtection.AllowsSource((Core.Entities.NoitaEntity)body.UserData);
					RemoveBodyFire(placed);
					placed.FireAllowed = allowed;
					placed.FireWasStatic = body.Type() == BodyType.Static;
					placed.FireDirty = false;
					if (alive && allowed && placed.Pixels.Count != 0)
						FireDirtyPass.Add((body, placed));
				}
			}
			if (FireDirtyPass.Count == 0)
				break;
			foreach (var (body, placed) in FireDirtyPass)
				RebuildBodyFire(world, rules, body, (Core.Entities.NoitaEntity)body.UserData, placed, burnTick);
		}
		FireDirtyPass.Clear();
	}

	private static void RebuildBodyFire(CellWorld world, NoitaMaterials rules, Body body, Core.Entities.NoitaEntity entity, Placed placed, bool burnTick)
	{
		var loose = entity.First<FallingGround>();
		if (loose?.Body != body) loose = null;
		var shapes = loose == null ? BodyDamage.Shapes(entity, body).ToDictionary(s => s.mask, s => s.shape) : null;
		byte origin = (byte)((loose?.Origin ?? 0) | (TerrainProtection.FromEnemy(entity) ? CellChunk.EnemyMatter : 0));
		bool hasBurnExplosive = false;
		foreach (var pixel in placed.Pixels.Values) {
			if (rules.ExplodesWhenBurnt[pixel.Material]) {
				hasBurnExplosive = true;
				break;
			}
		}
		placed.FireHasBurnExplosive = hasBurnExplosive;

		BodyBurnSource burnSource = null;
		if (burnTick && hasBurnExplosive) {
			// The native bridge list includes hidden/overlapped pixels and every material, with duplicates.
			var members = new List<(int X, int Y)>();
			var anchor = PhysicsWorld.ToPixelsPrecise(placed.PrecisePosition);
			foreach (var (mask, pivot, _) in BodyDamage.Pixels(entity, body, rules)) {
				var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(anchor.X, anchor.Y, placed.PreciseAngle, pivot.X, pivot.Y));
				for (int iy = 0; iy < mask.GetLength(1); iy++)
					for (int ix = 0; ix < mask.GetLength(0); ix++)
						if (mask[ix, iy]) members.Add(transform.Cell(ix, iy));
			}
			burnSource = new(NoitaMass(entity, body), body.Type() == BodyType.Static, members.ToArray());
		}

		bool isStatic = body.Type() == BodyType.Static;
		bool reactions = loose?.CellReactions ?? true;
		bool anyCharge = false;
		if (placed.FireEntries.Capacity < placed.Pixels.Count)
			placed.FireEntries.Capacity = placed.Pixels.Count;

		long lastChunk = long.MinValue;
		int pendingDelta = 0;
		foreach (var (key, pixel) in placed.Pixels) {
			if (!Taken.TryGet(key, out var actual, out _) || actual != body) continue;
			int x = (int)(key >> 32), y = (int)key;
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
			var tileKey = new CoordKey(tx, ty);
			ref bool allowed = ref CollectionsMarshal.GetValueRefOrAddDefault(ChemistryTileCache, tileKey, out bool cached);
			if (!cached) allowed = MatterSystem.ChemistryAllowed(tx, ty);
			if (!allowed) continue;
			PhysicsImageShapeBehaviour shape = null;
			if (loose == null && !shapes.TryGetValue(pixel.Image, out shape)) continue;
			var (ix, iy) = pixel.Position;
			uint colour = shape != null ? shape.ShownColour(ix, iy) : loose.ShownColour(ix, iy);
			var cells = shape != null ? shape.FirePixels : loose.FirePixels;
			var state = cells.Cell(pixel.Index, pixel.Material, colour, origin, rules);
			state.IsStatic = isStatic;
			state.BurnSource = burnSource;
			state.Reactions = reactions;
			if (!FireGrid.TryAdd(key, state, ref lastChunk, ref pendingDelta)) continue;
			if (state.Charge != null) {
				state.Charge.Place(x, y);
				anyCharge = true;
			}
			placed.FireEntries.Add(new(x, y, ix, iy, shape, loose, state, colour, pixel.Material));
		}
		FireGrid.FlushChunkDelta(ref lastChunk, ref pendingDelta);
		placed.FireHasCharge = anyCharge;
	}

	/// <summary>Workers never touch host images or Box2D; the owner applies their actual colour and cell removal here.</summary>
	internal static void FinishFire(CellWorld world)
	{
		if (world == null || !Authority.Write() || FireGrid.Count == 0) return;
		HashSet<object> changed = null, materials = null;
		foreach (var placed in Bodies.Values) {
			if (placed.FireEntries.Count == 0) continue;
			foreach (ref var p in CollectionsMarshal.AsSpan(placed.FireEntries)) {
				var cell = p.Cell;
				// The queued request owns its immutable snapshot now; persistent fire cells must not retain old body lists.
				if (cell.BurnSource != null) cell.BurnSource = null;
				// Fast path: unchanged pixels skip CellOrigin.Enter and TerrainProtection.AllowsSource completely
				// (restoring AppliedMaterial/AppliedColour when nothing changed would be a no-op).
				if (cell.Material == p.AppliedMaterial && cell.Colour == p.AppliedColour &&
					!cell.Removed && !cell.RemoveRequested && cell.ConvertTo == 0)
					continue;
				using var source = CellOrigin.Enter(cell.Origin);
				if (!TerrainProtection.AllowsSource()) {
					cell.Material = p.AppliedMaterial; cell.Colour = p.AppliedColour;
					cell.ConvertTo = 0; cell.RemoveRequested = false; cell.Removed = false;
					continue;
				}
				if (cell.Material != p.AppliedMaterial) {
					if (p.Shape != null) p.Shape.ChangeMaterial(p.Ix, p.Iy, cell.Material, cell.Colour);
					else p.Loose.ChangeMaterial(p.Ix, p.Iy, cell.Material, cell.Colour);
					var owner = (object)p.Shape ?? p.Loose;
					(changed ??= new()).Add(owner);
					(materials ??= new()).Add(owner);
					p.AppliedMaterial = cell.Material; p.AppliedColour = cell.Colour;
				}
				if (cell.Colour != p.AppliedColour) {
					uint colour = cell.Colour;
					bool recoloured = p.Shape != null ? p.Shape.Recolour(p.Ix, p.Iy, (_, _) => colour) : p.Loose.Recolour(p.Ix, p.Iy, (_, _) => colour);
					if (recoloured) (changed ??= new()).Add((object)p.Shape ?? p.Loose);
					p.AppliedColour = cell.Colour;
				}
				if (!cell.Removed && !cell.RemoveRequested && cell.ConvertTo == 0) continue;
				if (!TerrainProtection.AllowsSource()) {
					cell.ConvertTo = 0; cell.RemoveRequested = false; cell.Removed = false;
					continue;
				}
				if (!BodyDamage.ConsumeGridCell(p.X, p.Y, out _)) {
					cell.ConvertTo = 0;
					cell.RemoveRequested = false;
					placed.FireDirty = true;
					continue;
				}
				// The native replacement drain marks the removed point and its northern neighbour for a full scan.
				if (cell.RemoveRequested) world.MarkForced(p.X - 1, p.Y - 2, p.X + 1, p.Y + 1);
				cell.Removed = true;
				if (cell.ConvertTo != 0) world.Set(p.X, p.Y, cell.ConvertTo, overwriteSolids: true);
				cell.ConvertTo = 0;
				cell.RemoveRequested = false;
			}
		}
		if (materials != null)
			foreach (object owner in materials)
				if (owner is PhysicsImageShapeBehaviour shape) shape.CommitMaterialChanges();
				else ((FallingGround)owner).CommitMaterialChanges();
		if (changed != null)
			foreach (object owner in changed)
				if (owner is PhysicsImageShapeBehaviour shape) shape.Redraw();
				else ((FallingGround)owner).Redraw();
	}

	internal static void MaterialChanged(Body body, bool[,] image, Func<int, int, ushort> material)
	{
		if (body != null && Bodies.TryGetValue(body, out var placed)) {
			InvalidateColorsForBody(body, placed);
			foreach (var (key, pixel) in placed.Pixels.ToArray()) {
				if (!ReferenceEquals(pixel.Image, image)) continue;
				var (x, y) = pixel.Position;
				placed.Pixels[key] = pixel with { Material = material(x, y) };
			}
			placed.Dirty = true;
			placed.InvalidatePlacement();
			MarkBodyGridDirty(body, placed);
		}
		else {
			_gridDirty = true; _boundsDirty = true; _gridFullRebuild = true; InvalidateColors();
		}
	}

	private static void ClearFire()
	{
		foreach (var placed in Bodies.Values) {
			placed.FireEntries.Clear();
			placed.FireDirty = true;
			placed.FireHasCharge = false;
			placed.LastStampedCount = -1;
		}
		FireGrid.Clear();
		ChemistryTileCache.Clear();
		FireDirtyPass.Clear();
	}
}
