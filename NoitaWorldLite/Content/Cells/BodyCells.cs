using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Moving rigid bodies' pixels in the matter layer while it steps: each pixel's centre takes its cell as a wall, so
/// falling matter piles on a body, liquids flow round it and particles stop at it. A body that moved places its
/// pixels again by Noita's rule (<see cref="BodyCellRule"/>): what a pixel finds is kept, thrown up as a copy, or
/// replaced; one that didn't takes the cells it had. The walls go again after the step, before anything that builds
/// the bodies' own terrain looks at the chunks.
/// </summary>
internal static partial class BodyCells
{
	private sealed class PlacedImage(NoitaComponent component, bool[,] mask, Microsoft.Xna.Framework.Vector2 pivot)
	{
		public readonly NoitaComponent Component = component;
		public readonly bool[,] Mask = mask;
		public readonly int Width = mask.GetLength(0);
		public readonly Microsoft.Xna.Framework.Vector2 Pivot = pivot;

		public Box2D.NetStandard.Numerics.Vector2d LocalPoint(int x, int y) =>
			PhysicsWorld.ImageToMeters(x + 0.5f - Pivot.X, y + 0.5f - Pivot.Y);
	}

	private readonly record struct PlacedPixel(PlacedImage Source, int Index, ushort Material)
	{
		public bool[,] Image => Source.Mask;
		public Microsoft.Xna.Framework.Vector2 Pivot => Source.Pivot;
		public (int X, int Y) Position
		{
			get {
				int y = Math.DivRem(Index, Source.Width, out int x);
				return (x, y);
			}
		}
		public Box2D.NetStandard.Numerics.Vector2d Local
		{
			get {
				var (x, y) = Position;
				return Source.LocalPoint(x, y);
			}
		}
	}

	private sealed class Placed
	{
		public float X, Y, Angle;
		public Box2D.NetStandard.Numerics.Vector2d PrecisePosition;
		public double PreciseAngle;
		public bool Teleported, HasStepTarget;
		public bool Dirty, Clipped, PendingBirth;
		public readonly Dictionary<long, PlacedPixel> Pixels = new(CoordinateKeyComparer.Instance);
		public readonly Dictionary<bool[,], NormalBodyVisibility> Visibility = new();
		public int Width, Height;
		public int LocalLeft, LocalTop, Members;
		public ushort BridgeMaterial;
		/// <summary>The cells it held at its last placement.</summary>
		public readonly HashSet<long> Before = new(CoordinateKeyComparer.Instance);
		/// <summary>Cached chunk-row and tile bitmasks for unmoved wall stamping and batch Grid rebuilds.</summary>
		public readonly BodyWallCache WallCache = new();
		/// <summary>Incremental fire/reaction rigid-cell entries retained across frames while the body does not move.</summary>
		public readonly List<FirePixel> FireEntries = new();
		public bool FireDirty = true;
		public bool FireAllowed;
		public bool FireWasStatic;
		public bool FireHasBurnExplosive;
		public bool FireHasCharge;
		public bool InFireDirtyPass;
		public ulong FireChemSignature;
		public int LastStampedCount = -1;
		public ulong LastStampedHash;
		public ulong LastPlacedCellHash;
		public int LastPlacedCellCount = -1;
		public bool PlacementChangedThisStamp;
		public bool AllPixelsOwnedInTaken;
		public readonly List<PlacedImage> CachedImages = new(2);
		public bool HasWorldBounds;
		public int WorldX0, WorldY0, WorldX1, WorldY1;
		public readonly List<long> ActiveGridTiles = new();
		public int GridTileX0, GridTileY0, GridTileX1, GridTileY1;
		public bool InReplaySet;
		public bool HadIgnoredInGrid;
		public bool IsCorpse;
		public bool ColorDirty = true;
		public bool HasColorBounds;
		public int ColorX0, ColorY0, ColorX1, ColorY1;
		public bool ColorRotated;
		public readonly List<bool[,]> ColorMapImages = new(2);
		public readonly List<(int X, int Y, ushort Material)> ColorWatchedNeighbours = new();

		public PlacedImage GetOrCreateImage(NoitaComponent component, bool[,] mask, Microsoft.Xna.Framework.Vector2 pivot)
		{
			for (int i = 0; i < CachedImages.Count; i++) {
				PlacedImage existing = CachedImages[i];
				if (ReferenceEquals(existing.Component, component) && ReferenceEquals(existing.Mask, mask) && existing.Pivot == pivot)
					return existing;
			}
			var created = new PlacedImage(component, mask, pivot);
			CachedImages.Add(created);
			return created;
		}

		public void RecomputeWorldBoundsFromPixels()
		{
			if (Pixels.Count == 0) {
				HasWorldBounds = false;
				WorldX0 = WorldY0 = WorldX1 = WorldY1 = 0;
				return;
			}
			int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
			foreach (long key in Pixels.Keys) {
				int x = (int)(key >> 32), y = (int)key;
				if (x < x0) x0 = x;
				if (x > x1) x1 = x;
				if (y < y0) y0 = y;
				if (y > y1) y1 = y;
			}
			WorldX0 = x0; WorldY0 = y0; WorldX1 = x1; WorldY1 = y1;
			HasWorldBounds = true;
		}

		public void InvalidatePlacement()
		{
			WallCache.Invalidate();
			FireDirty = true;
			LastStampedCount = -1;
			LastStampedHash = 0;
			LastPlacedCellHash = 0;
			LastPlacedCellCount = -1;
			AllPixelsOwnedInTaken = false;
		}
	}

	private static readonly Dictionary<Body, Placed> Bodies = new();
	private sealed record ImageKinds(ushort[] Values);
	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ushort[], ImageKinds> MaterialKinds = new();
	private static readonly BodyTileIndex<Body> Grid = new();
	private static readonly HashSet<CoordKey> SurfaceEffectPixels = new();
	private static readonly HashSet<CoordKey> SurfaceEffectTiles = new();
	private static bool _hasCorpseCells;
	private static bool _gridDirty = true;
	private static bool _boundsDirty = true;
	private static bool _gridFullRebuild = true;
	private static bool _gridRefreshAfterCellRemoval;
	private static readonly HashSet<Body> DirtyGridBodies = new();
	private static readonly HashSet<CoordKey> DirtyGridTiles = new();
	private static readonly List<(NoitaComponent Component, bool[,] Mask, Microsoft.Xna.Framework.Vector2 Pivot, Stuff Uniform, ushort[] Pixels)> PlaceStuff = new();
	private static readonly SandPush ScratchPush = new();

	private static void MarkBodyGridDirty(Body body, Placed placed)
	{
		_gridDirty = true;
		_boundsDirty = true;
		if (!_gridFullRebuild && body != null && placed != null) {
			DirtyGridBodies.Add(body);
			for (int i = 0; i < placed.ActiveGridTiles.Count; i++)
				DirtyGridTiles.Add(CoordKey.FromPackedXHigh(placed.ActiveGridTiles[i]));
		}
		InvalidateColorsForBody(body, placed);
	}

	private static void RetireFromGrid(Body body, Placed removed)
	{
		_gridDirty = true;
		_boundsDirty = true;
		if (removed != null) {
			DirtyGridBodies.Remove(body);
			if (!_gridFullRebuild) {
				for (int i = 0; i < removed.ActiveGridTiles.Count; i++)
					DirtyGridTiles.Add(CoordKey.FromPackedXHigh(removed.ActiveGridTiles[i]));
			}
		}
		RetireBodyColors(body, removed);
	}
	private sealed class WallRows(int version)
	{
		public int Version = version;
		public readonly ulong[] Bits = ArrayPool<ulong>.Shared.Rent(CellChunk.Size);
	}

	private static readonly Dictionary<CellChunk, WallRows> Walls = new();
	private static CellChunk _lastWallChunk;
	private static WallRows _lastWallRows;
	private static readonly BodyTileIndex<Body> Taken = new();
	private static readonly Dictionary<Body, int> PlacingKeys = new();
	private static readonly Box2D.NetStandard.Dynamics.World.Callbacks.ContactFilter BodyFilter = new();
	private static readonly HashSet<Body> Seen = new();
	private static readonly List<Body> Gone = new();
	private static readonly List<NoitaEntity> CleanedEntities = new();
	private static readonly List<(int Key, Body Body, NoitaEntity Entity, Placed Placed, bool Birth, bool CanKeepPlacement)> Moved = new();
	private static readonly Dictionary<CoordKey, (int X0, int Y0, int X1, int Y1)> BirthMarks = new();
	private static uint _rng = 1;
	private static readonly HashSet<string> Noted = new();
	private static readonly List<(int x, int y, ushort material, float radius, byte source)> Blasts = new();

	/// <summary>Last step: body pixels in the grid, copies thrown, cells replaced, cells sent back up, cells gone through.</summary>
	public static int LastPixels, LastCopies, LastReplaced, LastDisplaced, LastGoneThrough;

	/// <summary>Explosions bodies set off by hitting ground or resting sand, so far, and the last one's radius (tests).</summary>
	public static int Exploded;
	public static float LastBlastRadius;

	private static long Key(int x, int y) => (long)x << 32 | (uint)y;

	private static float U() => NoitaRandom.EngineUnit(ref _rng);

	private static int Roll101() => (TWorld.Instance?.RollEngine15() ?? NoitaRandom.EngineRoll15(ref _rng)) % 101;
	private static float GridPushUnit() => TWorld.Instance?.RollEngineUnit() ?? U();

	internal static void Note(string key, string what)
	{
		if (Noted.Add(key))
			NoitaWorldMod.Instance?.Logger.Warn($"BodyCells [{key}]: {what}.");
	}

	public static void Clear()
	{
		ClearFire();
		_materializationWorld = null;
		MaterializationCameras.Clear();
		MaterializedBodies = MaterializedPixels = 0;
		ImpactDrops = ImpactTransfers = 0;
		ImpactObserved = null;
		ClearGridTargets();
		Bodies.Clear();
		Grid.Clear();
		SurfaceEffectPixels.Clear();
		SurfaceEffectTiles.Clear();
		DirtyGridBodies.Clear();
		DirtyGridTiles.Clear();
		BirthMarks.Clear();
		BodyBoxIndexes[0].Clear();
		BodyBoxIndexes[1].Clear();
		_activeBodyBoxIndex = 0;
		Volatile.Write(ref _publishedBodyBoxIndex, IntBoxSpatialIndex.Empty);
		_gridRefreshAfterCellRemoval = false;
		_gridDirty = true;
		_boundsDirty = true;
		_gridFullRebuild = true;
		InvalidateColors();
		ResetWalls();
		Taken.Clear();
		PlacingKeys.Clear();
		Blasts.Clear();
		CleanedEntities.Clear();
	}

	/// <summary>the cell grid's occasional bridge cleanup, after its cell workers. The host owns its complete finite
	/// map, so availability is its map bounds, not a native camera chunk window.</summary>
	internal static void Cleanup(CellWorld world, Func<int> roll101 = null)
	{
		roll101 ??= Roll101;
		if (roll101() != 0 || MatterSystem.Rules is not { } rules || PhysicsSystem.World is not { } physics) return;
		foreach (var pair in Bodies.ToArray()) {
			Body body = pair.Key;
			if (body.UserData is not NoitaEntity { Alive: true } entity || !physics.Dynamic.Contains(body)) continue;
			var images = BodyDamage.Pixels(entity, body, rules).ToArray();
			if (images.Length == 0) continue; // primitives without a pixel bridge are not in the native grid-body list
			BodyRig rig = BodyRig.Of(entity);
			var owners = entity.Components.OfType<PhysicsBodyBehaviour>().Where(c =>
				c.TypeName == "PhysicsBody2Component" ? rig?.Root == body || c.Body == body : c.OwnedBody == body).ToArray();
			var config = owners.FirstOrDefault() ?? entity.Components.OfType<PhysicsBodyBehaviour>().FirstOrDefault(c => c.TypeName == "PhysicsBody2Component");
			if (config?.TypeName == "PhysicsBodyComponent" && !config.B("gridworld_box2d", true)) continue;
			bool autoClean = config?.BridgeAutoClean == true && entity.First("PhysicsKeepInWorldComponent") == null;
			if (!BodyCellRule.Clean(images.Sum(i => BodyDamage.Count(i.mask)), autoClean, pair.Value.Pixels.Count > 0, roll101)) continue;
			Note("cleanup_world", "auto_clean follows bridge size and placement; the host supplies its full finite map rather than Noita's camera-loaded chunks");
			DestroyGridBody(physics, body, entity, owners, notifyDestroyed: true);
			if (entity.First<FallingGround>() is { } loose && loose.Body == body) {
				loose.Cleaned();
				CleanedEntities.Add(entity);
			}
		}
	}

	/// <summary>The native pass removes the bridge; its watched component handles kills_entity on its next update.</summary>
	private static void DestroyGridBody(PhysicsWorld physics, Body body, NoitaEntity entity, PhysicsBodyBehaviour[] owners = null,
		bool notifyDestroyed = false)
	{
		BodyRig rig = BodyRig.Of(entity);
		owners ??= entity.Components.OfType<PhysicsBodyBehaviour>().Where(c =>
			c.TypeName == "PhysicsBody2Component" ? rig?.Root == body || c.Body == body : c.OwnedBody == body).ToArray();
		var shapes = BodyDamage.Shapes(entity, body).ToArray();
		foreach (var (shape, mask, _, _) in shapes)
			shape.Keep(new bool[mask.GetLength(0), mask.GetLength(1)]);
		foreach (var owner in owners) owner.Cleaned(body, notifyDestroyed);
		if (rig != null) rig.RemovePart(body, killLast: false);
		else {
			foreach (var (shape, _, _, _) in shapes) { shape.Body = null; shape.Enabled = false; }
			physics.Destroy(body);
		}
		if (Bodies.Remove(body, out var removed)) {
			RemoveBodyFire(removed);
			RetireFromGrid(body, removed);
		}
		else {
			_gridDirty = true; _boundsDirty = true; _gridFullRebuild = true; InvalidateColors();
		}
	}

	internal static void DispatchCleaned()
	{
		foreach (var entity in CleanedEntities) TWorld.Instance?.Kill(entity);
		CleanedEntities.Clear();
	}

	/// <summary>Before the matter layer's step: retained image bodies, including static ones, occupy their world cells.</summary>
	public static void Stamp(CellWorld w, bool newBody1Only = false)
	{
		if (newBody1Only) {
			if (PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pwCheck || MatterSystem.Rules == null)
				return;
			bool anyNewBody1 = false;
			foreach (Body b in pwCheck.OwnedBodies) {
				if (!Bodies.ContainsKey(b) && b.UserData is NoitaEntity { Alive: true, Host: null } ent &&
					ent.First("PhysicsBodyComponent") != null) {
					anyNewBody1 = true;
					break;
				}
			}
			if (!anyNewBody1)
				return;
		}
		RecheckColorInputs();
		if (_gridRefreshAfterCellRemoval) {
			_gridDirty = true;
			_boundsDirty = true;
			_gridRefreshAfterCellRemoval = false;
		}
		ResetWalls();
		Taken.Clear();
		PlacingKeys.Clear();
		Blasts.Clear();
		LastPixels = LastCopies = LastReplaced = LastDisplaced = LastGoneThrough = 0;
		if (PhysicsSystem.World is not { OwnedBodies.Count: > 0 } pw || MatterSystem.Rules is not { } rules) {
			if (Bodies.Count != 0 || FireGrid.Count != 0) {
				ClearFire();
				Bodies.Clear();
				DirtyGridBodies.Clear();
				DirtyGridTiles.Clear();
				_gridDirty = true; _boundsDirty = true; _gridFullRebuild = true; InvalidateColors();
			}
			return;
		}
		_rng = (uint)w.Frame * 2654435761u + 1;
		w.Particles.RefreshViews();
		Seen.Clear();
		Moved.Clear();
		int walk = 0;
		foreach (Body body in pw.OwnedBodies) {
			if (body.UserData is not NoitaEntity { Alive: true } e || e.Host != null)
				continue;
			// New Body1 bodies can occupy their cells before the first step.
			if (newBody1Only && (Bodies.ContainsKey(body) || e.First("PhysicsBodyComponent") == null))
				continue;
			GridTarget target = TargetFor(body, justCaptured: newBody1Only);
			Seen.Add(body);
			int index = walk++;
			int key = PlacingKey(index, e, body);
			PlacingKeys[body] = key;
			var precise = target.Position;
			float angle = (float)target.Angle;
			double preciseAngle = target.Angle;
			if (!Bodies.TryGetValue(body, out Placed placed))
				Bodies[body] = placed = new Placed { X = float.NaN, PendingBirth = true };
			bool birth = placed.PendingBirth;
			placed.HasStepTarget |= target.BeforeStep;
			bool samePose = placed.PrecisePosition == precise && placed.PreciseAngle == preciseAngle &&
				placed.X == (float)precise.X && placed.Y == (float)precise.Y && placed.Angle == angle;
			// A queued cut has already changed the projection. The image mask follows at the next physics step.
			if (samePose && ((!birth && !placed.Dirty) || BodyDamage.HasPendingGridCut(body))) {
				if (placed.Pixels.Count != 0) {
					if (!placed.WallCache.IsValid)
						placed.WallCache.Build(placed.Pixels, static p => p.Material);
					int stamped = placed.WallCache.StampUnmoved(w, body, Taken, GetWallBits, out ulong stampedHash);
					LastPixels += stamped;
					bool allOwned = stamped == placed.Pixels.Count;
					placed.AllPixelsOwnedInTaken = allOwned;
					if (placed.LastStampedCount < 0) {
						placed.LastStampedCount = stamped;
						placed.LastStampedHash = stampedHash;
						if (!allOwned)
							placed.FireDirty = true;
					}
					else if (stamped != placed.LastStampedCount || stampedHash != placed.LastStampedHash) {
						placed.LastStampedCount = stamped;
						placed.LastStampedHash = stampedHash;
						placed.FireDirty = true;
					}
					if (!allOwned) {
						placed.LastPlacedCellHash = 0;
						placed.LastPlacedCellCount = -1;
					}
				}
				continue;
			}
			placed.PendingBirth = false;
			bool canKeepPlacement = !birth && !placed.Dirty && !placed.Teleported && !placed.FireDirty &&
				placed.LastPlacedCellHash != 0 && placed.LastPlacedCellCount == placed.Pixels.Count;
			// The native pass marks the old and new AABBs for redraw. A changed pose alone does not schedule the surrounding
			// cells for a material update.
			placed.X = (float)precise.X;
			placed.Y = (float)precise.Y;
			placed.Angle = angle;
			placed.PrecisePosition = precise; placed.PreciseAngle = preciseAngle;
			placed.Before.Clear();
			if (!birth && !placed.Teleported) placed.Before.UnionWith(placed.Pixels.Keys);
			placed.Teleported = false;
			placed.Dirty = placed.Clipped = false;
			placed.Visibility.Clear();
			placed.Pixels.Clear();
			placed.PlacementChangedThisStamp = false;
			placed.AllPixelsOwnedInTaken = false;
			if (!canKeepPlacement)
				placed.InvalidatePlacement();
			Moved.Add((key, body, e, placed, birth, canKeepPlacement));
		}
		// Native ascending placement; the native pass lets the larger key replace an earlier body's cell.
		if (Moved.Count != 0) {
			Moved.Sort((a, b) => a.Key.CompareTo(b.Key));
			using (w.BatchHostLiquid()) {
				foreach (var (_, body, e, placed, birth, canKeepPlacement) in Moved)
					Place(w, rules, body, e, placed, birth, canKeepPlacement);
			}
			foreach (var (x0, y0, x1, y1) in BirthMarks.Values)
				w.QueueForcedPoints(x0, y0, x1, y1);
			BirthMarks.Clear();
			for (int mi = 0; mi < Moved.Count; mi++) {
				var m = Moved[mi];
				if (m.Placed.PlacementChangedThisStamp || m.Placed.FireDirty)
					MarkBodyGridDirty(m.Body, m.Placed);
			}
		}
		if (newBody1Only)
			return;
		Gone.Clear();
		foreach (Body b in Bodies.Keys)
			if (!Seen.Contains(b))
				Gone.Add(b);
		foreach (Body b in Gone) {
			if (Bodies.Remove(b, out var gone)) {
				if (gone.Pixels.Count > 0)
					WakeOld(w, gone);
				RemoveBodyFire(gone);
				RetireFromGrid(b, gone);
			}
		}
	}

	/// <summary>
	/// After the step: the bodies' walls go (a chunk whose walls were read again since keeps what it read), then the
	/// explosions bodies set off this frame go off (Noita queues them through the worker at the cell).
	/// </summary>
	public static void Unstamp()
	{
		foreach (var (chunk, rows) in Walls)
			if (chunk.SolidRebuildVersion == rows.Version)
				for (int row = 0; row < CellChunk.Size; row++)
					if (rows.Bits[row] != 0)
						chunk.UnstampTempSolid(row, rows.Bits[row]);
		ResetWalls();
		foreach (var (x, y, material, radius, source) in Blasts) {
			using var origin = CellOrigin.Enter(source);
			MatterSystem.Explode(x, y, material, radius);
			Exploded++;
			LastBlastRadius = radius;
		}
		Blasts.Clear();
	}

	/// <summary>
	/// A body's Box2D mass as Noita has it (<see cref="BodyCellRule.Mass"/>): the area of its fixtures, the polygons
	/// traced round each image (<see cref="BodyOutline.Area"/>) or an is_circle image's circle, in units of 10 px, times
	/// the fixture's density (the material's × <see cref="BodyCellRule.DensityScale"/>, a circle's 1): the square crate's
	/// 121 pixels 0.726, a rounded body less than its pixels. Our fixtures weigh against the density our 1 stands for
	/// (<see cref="BodyRig.StandsFor"/>), so the body's own mass gives it.
	/// </summary>
	internal static float NoitaMass(NoitaEntity e, Body body)
	{
		// The shared density basis also covers primitive shapes, shapeless bodies and loose pieces.
		float perMeter = PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit;
		return body.GetMass() * perMeter * perMeter * BodyRig.ReferenceDensity * BodyCellRule.DensityScale;
	}

	/// <summary>What one image of a body is made of, for the rule: its material and the flags read off it.</summary>
	private readonly struct Stuff(ushort material, bool goesThrough, bool explodes)
	{
		public readonly ushort Material = material;
		/// <summary>solid_go_through_sand: ground and resting sand are darkened and replaced.</summary>
		public readonly bool GoesThrough = goesThrough;
		/// <summary>solid_on_collision_explode, with an ExplosionConfig to go off with.</summary>
		public readonly bool Explodes = explodes;
	}

	/// <summary>Native bridge is_in_grid: at least one of this body's pixels was placed.</summary>
	internal static bool IsInGrid(Body body) => body != null && Bodies.TryGetValue(body, out Placed p) && p.Pixels.Count > 0;

	/// <summary>A teleport moves the existing collision projection immediately; normal stamping handles material placement.</summary>
	internal static void Relocated(Body body)
	{
		if ((body?.UserData as NoitaEntity)?.First<FallingGround>() is { } loose && loose.Body == body)
			loose.ResetPoseTracking();
		// The explicit teleport moves collision immediately; its later stamp must use the same destination.
		UseTargetWorld(PhysicsSystem.World);
		if (_targetFrame != Terraria.Main.GameUpdateCount) GridTargets.Clear();
		var target = CurrentTarget(body);
		GridTargets[body] = target;
		_targetFrame = Terraria.Main.GameUpdateCount;
		if (!Bodies.TryGetValue(body, out var placed)) return;
		InvalidateColorsForBody(body, placed);
		if (MatterSystem.World is { } world && placed.Pixels.Count > 0) WakeOld(world, placed);
		var pixels = placed.Pixels.Values.ToArray();
		placed.Pixels.Clear(); placed.Before.Clear(); placed.Visibility.Clear();
		placed.PrecisePosition = target.Position; placed.PreciseAngle = target.Angle;
		placed.Angle = (float)target.Angle;
		var anchor = PhysicsWorld.ToPixelsPrecise(target.Position);
		int wx0 = int.MaxValue, wy0 = int.MaxValue, wx1 = int.MinValue, wy1 = int.MinValue;
		foreach (var pixel in pixels) {
			var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(anchor.X, anchor.Y,
				target.Angle, pixel.Pivot.X, pixel.Pivot.Y));
			var (ix, iy) = pixel.Position;
			var (x, y) = transform.Cell(ix, iy);
			if (x < wx0) wx0 = x;
			if (x > wx1) wx1 = x;
			if (y < wy0) wy0 = y;
			if (y > wy1) wy1 = y;
			long key = Key(x, y);
			placed.Pixels[key] = pixel;
		}
		if (placed.Pixels.Count > 0) {
			placed.WorldX0 = wx0; placed.WorldY0 = wy0; placed.WorldX1 = wx1; placed.WorldY1 = wy1;
			placed.HasWorldBounds = true;
		}
		else {
			placed.HasWorldBounds = false;
		}
		// The destination is already the recorded pose; its material rules still run at the next stamp.
		placed.X = (float)target.Position.X; placed.Y = (float)target.Position.Y;
		placed.Dirty = true; placed.Teleported = true; placed.HasStepTarget = true;
		placed.InvalidatePlacement();
		MarkBodyGridDirty(body, placed);
	}

	/// <summary>The cells a body's pixels went into when it was last placed (tests).</summary>
	internal static HashSet<(int x, int y)> CellsOf(Body body) =>
		Bodies.TryGetValue(body, out Placed p) ? p.Pixels.Keys.Select(k => ((int)(k >> 32), (int)k)).ToHashSet() : new();

	/// <summary>Source pixels actually owned by this image at the retained grid pose, shared by colour and glow.</summary>
	internal static NormalBodyVisibility VisibilityOf(Body body, bool[,] image)
	{
		if (body == null || image == null) return null;
		if (!Bodies.TryGetValue(body, out Placed p) || !p.Clipped) return null;
		if (p.Visibility.TryGetValue(image, out var cached)) return cached;
		var bits = new byte[(image.Length + 7) / 8];
		foreach (var pixel in p.Pixels.Values)
			if (ReferenceEquals(pixel.Image, image)) {
				int i = pixel.Index;
				bits[i >> 3] |= (byte)(1 << (i & 7));
			}
		return p.Visibility[image] = new(image.Length, bits);
	}

	internal static bool HasCells { get { RefreshGrid(); return Grid.HasCells; } }
	private static readonly object GridSync = new();
	private static readonly IntBoxSpatialIndex[] BodyBoxIndexes = [new(), new()];
	private static int _activeBodyBoxIndex;
	private static IntBoxSpatialIndex _publishedBodyBoxIndex = IntBoxSpatialIndex.Empty;

	private static void EnsureBoundsFresh()
	{
		if (!Volatile.Read(ref _gridDirty) && !Volatile.Read(ref _boundsDirty))
			return;
		lock (GridSync) {
			if (_gridDirty)
				RefreshGridCore();
			if (_boundsDirty)
				RefreshBodyBoundsCache();
		}
	}

	internal static IntBoxSpatialIndex GetBodyBoxIndex()
	{
		EnsureBoundsFresh();
		return Volatile.Read(ref _publishedBodyBoxIndex);
	}

	internal static bool AnyInBoxFast(int x0, int y0, int x1, int y1)
	{
		EnsureBoundsFresh();
		return Volatile.Read(ref _publishedBodyBoxIndex).Overlaps(x0, y0, x1, y1);
	}

	internal static int CopyWorldBounds(ref (int X0, int Y0, int X1, int Y1)[] buffer, out int minX, out int minY, out int maxX, out int maxY)
	{
		EnsureBoundsFresh();
		return Volatile.Read(ref _publishedBodyBoxIndex).CopyBoxes(ref buffer, out minX, out minY, out maxX, out maxY);
	}

	private static void RefreshBodyBoundsCache()
	{
		if (Bodies.Count == 0) {
			Volatile.Write(ref _publishedBodyBoxIndex, IntBoxSpatialIndex.Empty);
			Volatile.Write(ref _boundsDirty, false);
			return;
		}
		int nextSlot = _activeBodyBoxIndex ^ 1;
		IntBoxSpatialIndex next = BodyBoxIndexes[nextSlot];
		next.BeginBuild(Bodies.Count);
		foreach (Placed placed in Bodies.Values) {
			if (!placed.HasWorldBounds || placed.Pixels.Count == 0)
				continue;
			next.Add(placed.WorldX0, placed.WorldY0, placed.WorldX1, placed.WorldY1);
		}
		next.EndBuild();
		_activeBodyBoxIndex = nextSlot;
		Volatile.Write(ref _publishedBodyBoxIndex, next.Count == 0 ? IntBoxSpatialIndex.Empty : next);
		Volatile.Write(ref _boundsDirty, false);
	}
	internal static bool AnyInBox(int x0, int y0, int x1, int y1)
	{
		EnsureBoundsFresh();
		return Grid.HasCells && Volatile.Read(ref _publishedBodyBoxIndex).Overlaps(x0, y0, x1, y1);
	}
	internal static bool HasCorpseCells { get { RefreshGrid(); return _hasCorpseCells; } }
	internal static (ulong Mask, ushort UniformMaterial) TileCoverage(int x, int y)
	{
		RefreshGrid();
		return Grid.Coverage(x, y);
	}

	private static void InsertBodyIntoGrid(Body body, Placed placed, object[] effects)
	{
		placed.ActiveGridTiles.Clear();
		placed.HadIgnoredInGrid = false;
		placed.IsCorpse = false;
		if (placed.Pixels.Count == 0) {
			placed.GridTileX0 = placed.GridTileY0 = 1;
			placed.GridTileX1 = placed.GridTileY1 = 0;
			return;
		}
		placed.IsCorpse = IsCorpseBody(body);
		if (!placed.WallCache.IsValid)
			placed.WallCache.Build(placed.Pixels, static p => p.Material);
		bool prevIgnored = Grid.HasIgnoredAdditions;
		Grid.ResetIgnoredAdditions(false);
		int tx0 = int.MaxValue, ty0 = int.MaxValue, tx1 = int.MinValue, ty1 = int.MinValue;
		var tiles = placed.WallCache.Tiles;
		for (int ti = 0; ti < tiles.Count; ti++) {
			long tk = tiles[ti].TileKey;
			placed.ActiveGridTiles.Add(tk);
			int tx = (int)(tk >> 32), ty = (int)tk;
			if (tx < tx0) tx0 = tx;
			if (tx > tx1) tx1 = tx;
			if (ty < ty0) ty0 = ty;
			if (ty > ty1) ty1 = ty;
		}
		placed.GridTileX0 = tx0; placed.GridTileY0 = ty0;
		placed.GridTileX1 = tx1; placed.GridTileY1 = ty1;
		placed.WallCache.AddToTileIndex(Grid, body);
		placed.HadIgnoredInGrid = Grid.HasIgnoredAdditions;
		Grid.ResetIgnoredAdditions(prevIgnored | placed.HadIgnoredInGrid);
		if (effects != null) {
			for (int ti = 0; ti < tiles.Count; ti++) {
				var tile = tiles[ti];
				if (!tile.HasMixedMaterials) {
					if (effects[tile.UniformMaterial] == null) continue;
					var tileCoord = CoordKey.FromPackedXHigh(tile.TileKey);
					SurfaceEffectTiles.Add(tileCoord);
					int tx = tileCoord.X << WorldScale.TileBits;
					int ty = tileCoord.Y << WorldScale.TileBits;
					for (ulong bits = tile.Mask; bits != 0; bits &= bits - 1) {
						int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
						SurfaceEffectPixels.Add(new CoordKey(tx + (bit & WorldScale.TileMask), ty + (bit >> WorldScale.TileBits)));
					}
				}
			}
			var mixed = placed.WallCache.MixedTilePixels;
			for (int mi = 0; mi < mixed.Count; mi++) {
				var (key, mat) = mixed[mi];
				if (effects[mat] != null) {
					int x = (int)(key >> 32), y = (int)key;
					SurfaceEffectTiles.Add(new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits));
					SurfaceEffectPixels.Add(new CoordKey(x, y));
				}
			}
		}
	}

	private static void RefreshGrid()
	{
		if (!Volatile.Read(ref _gridDirty))
			return;
		lock (GridSync) {
			if (!_gridDirty)
				return;
			RefreshGridCore();
		}
	}

	private static void RefreshGridCore()
	{
		if (!_gridDirty)
			return;
		var effects = MatterSystem.Rules?.SurfaceEffects;
		if (_gridFullRebuild || Bodies.Count == 0 || DirtyGridBodies.Count * 2 >= Bodies.Count) {
			Grid.Clear();
			SurfaceEffectPixels.Clear();
			SurfaceEffectTiles.Clear();
			_hasCorpseCells = false;
			foreach (var (body, placed) in Bodies) {
				placed.InReplaySet = false;
				InsertBodyIntoGrid(body, placed, effects);
				_hasCorpseCells |= placed.IsCorpse;
			}
			DirtyGridBodies.Clear();
			DirtyGridTiles.Clear();
			RefreshBodyBoundsCache();
			_gridFullRebuild = false;
			Volatile.Write(ref _gridDirty, false);
			return;
		}
		if (DirtyGridBodies.Count == 0 && DirtyGridTiles.Count == 0) {
			if (_boundsDirty || (Bodies.Count > 0 && Volatile.Read(ref _publishedBodyBoxIndex).Count == 0))
				RefreshBodyBoundsCache();
			Volatile.Write(ref _gridDirty, false);
			return;
		}
		foreach (Body db in DirtyGridBodies) {
			if (!Bodies.TryGetValue(db, out Placed dp))
				continue;
			dp.InReplaySet = true;
			if (dp.Pixels.Count == 0)
				continue;
			if (!dp.WallCache.IsValid)
				dp.WallCache.Build(dp.Pixels, static p => p.Material);
			var newTiles = dp.WallCache.Tiles;
			for (int ti = 0; ti < newTiles.Count; ti++)
				DirtyGridTiles.Add(CoordKey.FromPackedXHigh(newTiles[ti].TileKey));
		}
		if (DirtyGridTiles.Count > 0) {
			int minTX = int.MaxValue, minTY = int.MaxValue, maxTX = int.MinValue, maxTY = int.MinValue;
			foreach (CoordKey tk in DirtyGridTiles) {
				if (tk.X < minTX) minTX = tk.X;
				if (tk.X > maxTX) maxTX = tk.X;
				if (tk.Y < minTY) minTY = tk.Y;
				if (tk.Y > maxTY) maxTY = tk.Y;
			}
			bool addedAny;
			do {
				addedAny = false;
				foreach (var (body, placed) in Bodies) {
					if (placed.InReplaySet || placed.ActiveGridTiles.Count == 0)
						continue;
					if (placed.GridTileX1 < minTX || placed.GridTileX0 > maxTX ||
						placed.GridTileY1 < minTY || placed.GridTileY0 > maxTY)
						continue;
					bool overlaps = false;
					for (int i = 0; i < placed.ActiveGridTiles.Count; i++) {
						if (DirtyGridTiles.Contains(CoordKey.FromPackedXHigh(placed.ActiveGridTiles[i]))) {
							overlaps = true;
							break;
						}
					}
					if (!overlaps)
						continue;
					placed.InReplaySet = true;
					DirtyGridBodies.Add(body);
					for (int i = 0; i < placed.ActiveGridTiles.Count; i++) {
						CoordKey tk = CoordKey.FromPackedXHigh(placed.ActiveGridTiles[i]);
						if (DirtyGridTiles.Add(tk)) {
							if (tk.X < minTX) minTX = tk.X;
							if (tk.X > maxTX) maxTX = tk.X;
							if (tk.Y < minTY) minTY = tk.Y;
							if (tk.Y > maxTY) maxTY = tk.Y;
							addedAny = true;
						}
					}
				}
			} while (addedAny);

			if (DirtyGridBodies.Count * 2 >= Bodies.Count) {
				_gridFullRebuild = true;
				RefreshGrid();
				return;
			}

			foreach (CoordKey tk in DirtyGridTiles) {
				Grid.RemoveTile(tk);
				if (SurfaceEffectTiles.Remove(tk)) {
					int baseX = tk.X << WorldScale.TileBits;
					int baseY = tk.Y << WorldScale.TileBits;
					for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++)
						for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++)
							SurfaceEffectPixels.Remove(new CoordKey(baseX + dx, baseY + dy));
				}
			}
		}

		bool anyCorpse = false;
		bool anyIgnored = false;
		foreach (var (body, placed) in Bodies) {
			if (placed.InReplaySet) {
				placed.InReplaySet = false;
				InsertBodyIntoGrid(body, placed, effects);
			}
			anyCorpse |= placed.IsCorpse && placed.Pixels.Count != 0;
			anyIgnored |= placed.HadIgnoredInGrid;
		}
		_hasCorpseCells = anyCorpse;
		Grid.ResetIgnoredAdditions(anyIgnored);
		DirtyGridBodies.Clear();
		DirtyGridTiles.Clear();
		RefreshBodyBoundsCache();
		Volatile.Write(ref _gridDirty, false);
	}

	internal static void CollectMaterialSurfaces(CellWorld world)
	{
		RefreshGrid();
		foreach (CoordKey p in SurfaceEffectPixels) {
			if (Grid.TryGet(p.PackedXHigh, out _, out ushort material) && world.Rules.SurfaceEffects[material] != null && world.Get(p.X, p.Y) == 0)
				MaterialSurfaceParticles.Collect(p.X, p.Y, material);
		}
	}

	internal static bool TryCell(int x, int y, out Body body, out ushort material)
	{
		RefreshGrid();
		return Grid.TryGet(Key(x, y), out body, out material);
	}

	internal static bool IsCorpseBody(Body body) => body.UserData is NoitaEntity { Alive: true } entity &&
		entity.First<FallingGround>() is { IsCorpse: true } corpse && corpse.Body == body;

	internal static bool TryCorpseCell(int x, int y, out Body body, out ushort material) =>
		TryCell(x, y, out body, out material) && IsCorpseBody(body);

	/// <summary>A native image that has already been built can occupy open pixels before the next physics step.</summary>
	internal static void PublishImageBirth(Body body, NoitaComponent source, bool[,] mask, Microsoft.Xna.Framework.Vector2 pivot, ushort material)
	{
		if (material == 0 || MatterSystem.World is not { } world || Bodies.ContainsKey(body)) return;
		RefreshGrid();
		var position = body.GetPositionPrecise();
		double angle = body.GetAnglePrecise();
		var anchor = PhysicsWorld.ToPixelsPrecise(position);
		// Retain the birth pose for queries during this update. The next stamp still performs material placement.
		var placed = new Placed {
			X = (float)position.X, Y = (float)position.Y, Angle = (float)angle,
			PendingBirth = true, PrecisePosition = position, PreciseAngle = angle,
		};
		var image = placed.GetOrCreateImage(source, mask, pivot);
		var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(anchor.X, anchor.Y, angle, image.Pivot.X, image.Pivot.Y));
		bool surface = MatterSystem.Rules?.SurfaceEffects[material] != null;
		int wx0 = int.MaxValue, wy0 = int.MaxValue, wx1 = int.MinValue, wy1 = int.MinValue;
		for (int y = 0; y < image.Mask.GetLength(1); y++) {
			var row = transform.RowTerms(y);
			for (int x = 0; x < image.Width; x++) {
				if (!image.Mask[x, y]) continue;
				var (gx, gy) = transform.Cell(transform.ColumnTerms(x), row);
				long key = Key(gx, gy);
				if (!world.InBounds(gx, gy) || (Grid.TryGet(key, out var existing, out _) && existing != body) ||
					world.MaterialAt(gx, gy, out bool occupied) != 0 || occupied) {
					placed.Clipped = true;
					continue;
				}
				if (gx < wx0) wx0 = gx;
				if (gx > wx1) wx1 = gx;
				if (gy < wy0) wy0 = gy;
				if (gy > wy1) wy1 = gy;
				placed.Pixels[key] = new(image, y * image.Width + x, material);
				Grid.Set(key, body, material);
				if (surface) {
					SurfaceEffectTiles.Add(new CoordKey(gx >> WorldScale.TileBits, gy >> WorldScale.TileBits));
					SurfaceEffectPixels.Add(new CoordKey(gx, gy));
				}
			}
		}
		if (placed.Pixels.Count != 0) {
			placed.WorldX0 = wx0; placed.WorldY0 = wy0; placed.WorldX1 = wx1; placed.WorldY1 = wy1;
			placed.HasWorldBounds = true;
			placed.WallCache.Build(placed.Pixels, static p => p.Material);
			int tx0 = int.MaxValue, ty0 = int.MaxValue, tx1 = int.MinValue, ty1 = int.MinValue;
			var tiles = placed.WallCache.Tiles;
			for (int ti = 0; ti < tiles.Count; ti++) {
				long tk = tiles[ti].TileKey;
				placed.ActiveGridTiles.Add(tk);
				int tx = (int)(tk >> 32), ty = (int)tk;
				if (tx < tx0) tx0 = tx;
				if (tx > tx1) tx1 = tx;
				if (ty < ty0) ty0 = ty;
				if (ty > ty1) ty1 = ty;
			}
			placed.GridTileX0 = tx0; placed.GridTileY0 = ty0;
			placed.GridTileX1 = tx1; placed.GridTileY1 = ty1;
			placed.IsCorpse = IsCorpseBody(body);
			_hasCorpseCells |= placed.IsCorpse;
		}
		Bodies.Add(body, placed);
		if (placed.HasWorldBounds)
			Volatile.Write(ref _boundsDirty, true);
		InvalidateColorsForBody(body, placed);
	}

	internal static bool TryImagePixel(int x, int y, out Body body, out NoitaComponent source, out (int X, int Y) local, out ushort material)
	{
		source = null;
		local = default;
		if (!TryCell(x, y, out body, out material) || !Bodies.TryGetValue(body, out var placed) ||
			!placed.Pixels.TryGetValue(Key(x, y), out var pixel)) return false;
		source = pixel.Source.Component;
		local = pixel.Position;
		return true;
	}

	internal static bool TryCorpsePixel(int x, int y, out FallingGround corpse, out int ix, out int iy)
	{
		corpse = null;
		ix = iy = 0;
		if (!TryCell(x, y, out var body, out _) || body.UserData is not NoitaEntity { Alive: true } entity ||
			entity.First<FallingGround>() is not { } part || part.Body != body || !EdibleRagdolls.IsCorpse(part) ||
			!Bodies.TryGetValue(body, out var placed) || !placed.Pixels.TryGetValue(Key(x, y), out var pixel)) return false;
		var (px, py) = pixel.Position;
		if (!part.Mask[px, py]) return false;
		corpse = part;
		(ix, iy) = (px, py);
		return true;
	}

	internal static void RetainCorpsePixels(Body body, bool[,] retained)
	{
		if (!Bodies.TryGetValue(body, out Placed placed)) return;
		InvalidateColorsForBody(body, placed);
		foreach (var (key, pixel) in placed.Pixels.ToArray()) {
			var (ix, iy) = pixel.Position;
			if (retained != null && retained[ix, iy]) continue;
			placed.Pixels.Remove(key);
		}
		placed.RecomputeWorldBoundsFromPixels();
		placed.X = float.NaN;
		placed.Clipped = true; placed.Visibility.Clear();
		placed.InvalidatePlacement();
		MarkBodyGridDirty(body, placed);
	}

	internal static void RemoveCell(Body body, int x, int y)
	{
		if (!Bodies.TryGetValue(body, out Placed placed)) return;
		long key = Key(x, y);
		placed.Pixels.Remove(key);
		placed.Clipped = true; placed.Visibility.Clear();
		placed.InvalidatePlacement();
		if (!_gridDirty) {
			Grid.Remove(key);
			SurfaceEffectPixels.Remove(new CoordKey(x, y));
		}
		// The next stamp can expose a different owner and rebuild tile coverage.
		_gridRefreshAfterCellRemoval = true;
		if (!_gridFullRebuild) {
			DirtyGridBodies.Add(body);
			DirtyGridTiles.Add(new CoordKey(x >> WorldScale.TileBits, y >> WorldScale.TileBits));
			for (int i = 0; i < placed.ActiveGridTiles.Count; i++)
				DirtyGridTiles.Add(CoordKey.FromPackedXHigh(placed.ActiveGridTiles[i]));
		}
		InvalidateColorsAtCell(body, placed, x, y);
	}

	/// <summary>Retire one whole body outside the matter worker's temporary wall pass.</summary>
	internal static bool RetireUnstampedBody(Body body)
	{
		if (Walls.Count != 0) return false;
		if (Bodies.Remove(body, out var placed)) {
			if (placed.Pixels.Count > 0 && MatterSystem.World is { } world)
				WakeOld(world, placed);
			RemoveBodyFire(placed);
			RetireFromGrid(body, placed);
		}
		return true;
	}

	/// <summary>A reshaped image keeps the surviving grid cells at their recorded pose, under its current mask.</summary>
	internal static void ImageChanged(Body body, NoitaComponent component, bool[,] before, bool[,] after)
	{
		if (body == null || ReferenceEquals(before, after) || !Bodies.TryGetValue(body, out Placed placed)) return;
		InvalidateColorsForBody(body, placed);
		var replacements = new Dictionary<PlacedImage, PlacedImage>();
		foreach (var (key, pixel) in placed.Pixels.ToArray()) {
			if (!ReferenceEquals(pixel.Source.Component, component) || !ReferenceEquals(pixel.Image, before)) continue;
			var (ix, iy) = pixel.Position;
			if ((uint)ix < (uint)after.GetLength(0) && (uint)iy < (uint)after.GetLength(1) && after[ix, iy]) {
				if (!replacements.TryGetValue(pixel.Source, out var replacement))
					replacements.Add(pixel.Source, replacement = placed.GetOrCreateImage(component, after, pixel.Pivot));
				placed.Pixels[key] = new(replacement, iy * replacement.Width + ix, pixel.Material);
			}
			else placed.Pixels.Remove(key);
		}
		placed.RecomputeWorldBoundsFromPixels();
		placed.Clipped = true; placed.Visibility.Clear();
		placed.InvalidatePlacement();
		MarkBodyGridDirty(body, placed);
	}

	/// <summary>The actual pixel point's velocity, in native physical units/s, and the bridge's local pixel bounds.</summary>
	internal static bool DamagePixel(Body body, int x, int y, out System.Numerics.Vector2 velocity, out int width, out int height)
	{
		if (Bodies.TryGetValue(body, out Placed placed) && placed.Pixels.TryGetValue(Key(x, y), out var pixel)) {
			velocity = body.GetLinearVelocityFromWorldPointPrecise(body.GetWorldPointPrecise(pixel.Local)) * (PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit);
			width = placed.Width; height = placed.Height; return true;
		}
		velocity = default; width = height = 0; return false;
	}

	internal delegate void BossHitboxPixelVisitor<TState>(ref TState state, int x, int y, System.Numerics.Vector2 velocity, int width, int height);

	/// <summary>Allocation-free state-passing visit over solid character-contact pixels overlapping a hitbox in Noita pixel coordinates.</summary>
	internal static void VisitBossHitboxPixels<TState>(Body body, int minX, int minY, int maxX, int maxY,
		ref TState state, BossHitboxPixelVisitor<TState> onPixel)
	{
		if (MatterSystem.Rules is not { } rules || !Bodies.TryGetValue(body, out Placed placed) || placed.Pixels.Count == 0)
			return;
		System.Numerics.Vector2 center = PhysicsWorld.ToPixels(body.GetWorldCenterPrecise());
		float radius = MathF.Max(placed.Width, placed.Height);
		if (center.X + radius < minX || center.X - radius > maxX || center.Y + radius < minY || center.Y - radius > maxY)
			return;
		float scale = PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit;
		foreach (var (key, pixel) in placed.Pixels) {
			int px = (int)(key >> 32), py = (int)key;
			if (px < minX || px > maxX || py < minY || py > maxY) continue;
			if (BodyPlatform.Type(rules.Defs[pixel.Material]) != 1) continue;
			System.Numerics.Vector2 velocity = body.GetLinearVelocityFromWorldPointPrecise(body.GetWorldPointPrecise(pixel.Local)) * scale;
			onPixel(ref state, px, py, velocity, placed.Width, placed.Height);
		}
	}

	/// <summary>The pose whose pixels are currently recorded in the grid, before the next physics move.</summary>
	internal static bool Placement(Body body, out System.Numerics.Vector2 position, out float angle)
	{
		if (Bodies.TryGetValue(body, out Placed p) && !float.IsNaN(p.X)) {
			position = new(p.X, p.Y); angle = p.Angle; return true;
		}
		position = default; angle = 0; return false;
	}

	/// <summary>Bridge's last grid placement; the current physical pose can already be one step ahead at rendering.</summary>
	internal static bool PrecisePlacement(Body body, out Box2D.NetStandard.Numerics.Vector2d position, out double angle)
	{
		if (body != null && Bodies.TryGetValue(body, out Placed placed) && !float.IsNaN(placed.X)) {
			position = placed.PrecisePosition; angle = placed.PreciseAngle; return true;
		}
		position = default; angle = 0; return false;
	}

	/// <summary>The cells under a body's pixel centres where it is now (tests).</summary>
	internal static HashSet<(int x, int y)> Covered(NoitaEntity e, Body body)
	{
		var cells = new HashSet<(int x, int y)>();
		if (MatterSystem.Rules is not { } rules)
			return cells;
		var anchor = PhysicsWorld.ToPixelsPrecise(body.GetPositionPrecise());
		foreach (var (mask, pivot, _) in BodyDamage.Pixels(e, body, rules)) {
			var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(anchor.X, anchor.Y, body.GetAnglePrecise(), pivot.X, pivot.Y));
			for (int iy = 0; iy < mask.GetLength(1); iy++)
				for (int ix = 0; ix < mask.GetLength(0); ix++)
					if (mask[ix, iy]) cells.Add(transform.Cell(ix, iy));
		}
		return cells;
	}

	/// <summary>
	/// A moved body's place in Noita's placing order: its index among the bodies walked this frame less its image
	/// shape's z (PhysicsImageShapeComponent z, Noita's physics bridge z-order) × 1000, truncated. Collapsed ground
	/// and bodies made by script have z 0.
	/// </summary>
	internal static bool TryPlacedWorldBounds(Body body, out Box2D.NetStandard.Numerics.Vector2d position, out double angle,
		out int x0, out int y0, out int x1, out int y1)
	{
		if (body != null && Bodies.TryGetValue(body, out Placed placed) && !float.IsNaN(placed.X) && placed.HasWorldBounds) {
			position = placed.PrecisePosition;
			angle = placed.PreciseAngle;
			x0 = placed.WorldX0; y0 = placed.WorldY0;
			x1 = placed.WorldX1; y1 = placed.WorldY1;
			return true;
		}
		position = default; angle = 0;
		x0 = y0 = 1; x1 = y1 = 0;
		return false;
	}

	internal static int PlacingKey(int index, NoitaEntity e, Body body)
	{
		float z = 0;
		if (e.First<FallingGround>() is not { } loose || loose.Body != body) {
			if (BodyRig.Of(e) != null) {
				foreach (var s in e.ComponentsOf<PhysicsImageShapeBehaviour>()) {
					if (s.Body == body && s.Mask != null) {
						z = s.F("z");
						break;
					}
				}
			}
			else if (e.First<PhysicsBodyBehaviour>() is { Body: { } pbBody, ImageShape: { Mask: not null } shape } && pbBody == body) {
				z = shape.F("z");
			}
		}
		return index - (int)(z * 1000f);
	}

	/// <summary>A body's frame at ground and resting sand (Noita's static-sand branch): the push summed and whether it went off.</summary>
	private sealed class SandPush
	{
		public float Ax, Ay, Alpha, Speed, Mass;
		public bool Pushed, Armed;
	}

	private static void Place(CellWorld w, NoitaMaterials rules, Body body, NoitaEntity e, Placed placed, bool birth, bool canKeepPlacement)
	{
		bool hadOldBounds = placed.HasWorldBounds;
		int oldX0 = placed.WorldX0, oldY0 = placed.WorldY0, oldX1 = placed.WorldX1, oldY1 = placed.WorldY1;
		ulong prevCellHash = placed.LastPlacedCellHash;
		int prevCellCount = placed.LastPlacedCellCount;
		ulong cellHash = 14695981039346656037UL ^ (placed.PreciseAngle != 0 ? 1UL : 2UL);
		cellHash *= 1099511628211UL;
		using var terrainSource = TerrainProtection.Enter(e);
		var centre = body.GetWorldCenterPrecise();
		var linear = body.GetLinearVelocity();
		float spin = body.GetAngularVelocity();
		float unitsPerMeterSecond = PhysicsWorld.PxPerMeter / BodyCellRule.PxPerUnit;
		float linearUnits = linear.Length() * unitsPerMeterSecond;
		float linearX = linear.X * unitsPerMeterSecond, linearY = linear.Y * unitsPerMeterSecond;
		// Native bridge telekinesis last-held frame starts at INT_MIN. Telekinesis pass writes it while holding; the
		// native pass records creation frame separately on the bridge. Fresh XML bodies have no birth grace.
		bool settled = BodyCellRule.EnvironmentForcesAllowed(w.Frame);
		// the pixel masks' materials, in the order BodyDamage.Pixels gives the masks
		PlaceStuff.Clear();
		bool anyExplodes = false;
		const int maxCachedColumns = 1024;
		int cachedColumnCount = 0;
		placed.BridgeMaterial = 0;
		if (e.First<FallingGround>() is { } loose && loose.Body == body) {
			placed.BridgeMaterial = Matter.Id(loose.Material);
			if (loose.Mask is { } looseMask)
				AddStuff(loose, looseMask, loose.Pivot, Matter.Id(loose.Material), loose.PixelMaterials);
		}
		else if (BodyRig.Of(e) != null) {
			foreach (var shape in e.ComponentsOf<PhysicsImageShapeBehaviour>()) {
				if (shape.Body == body && shape.Mask is { } mask) {
					if (PlaceStuff.Count == 0) placed.BridgeMaterial = shape.BridgeMaterial;
					AddStuff(shape, mask, shape.Pivot, Matter.Id(shape.S("material")), shape.PixelMaterials);
				}
			}
		}
		else if (e.First<PhysicsBodyBehaviour>() is { Body: { } pbBody, ImageShape: { Mask: { } pbMask } pbShape } pb && pbBody == body) {
			placed.BridgeMaterial = pbShape.BridgeMaterial;
			AddStuff(pbShape, pbMask, pb.ImagePivot, Matter.Id(pbShape.S("material")), pbShape.PixelMaterials);
		}
		void AddStuff(NoitaComponent component, bool[,] mask, Microsoft.Xna.Framework.Vector2 pivot, ushort primary, ushort[] materials) {
			var uniform = StuffOf(rules, primary);
			PlaceStuff.Add((component, mask, pivot, uniform, materials));
			anyExplodes |= uniform.Explodes || materials != null &&
				MaterialKinds.GetValue(materials, values => new(values.Where(m => m != 0).Distinct().ToArray())).Values.Any(m => StuffOf(rules, m).Explodes);
			if (mask != null && mask.GetLength(1) > 1 && mask.GetLength(0) <= maxCachedColumns)
				cachedColumnCount = Math.Max(cachedColumnCount, mask.GetLength(0));
		}
		// The body component's go_through_sand flag also takes the body into the branch
		bool bridgeGoesThrough = e.First("PhysicsBodyComponent")?.B("go_through_sand") == true || e.First("PhysicsBody2Component")?.B("go_through_sand") == true;
		SandPush push = null;
		if (bridgeGoesThrough || anyExplodes) {
			float mass = NoitaMass(e, body);
			push = ScratchPush;
			push.Ax = 0; push.Ay = 0; push.Alpha = 0;
			push.Mass = mass; push.Speed = linearUnits;
			push.Pushed = false;
			push.Armed = BodyCellRule.Armed(linearX, linearY, mass);
		}
		int members = 0;
		int worldX0 = int.MaxValue, worldY0 = int.MaxValue, worldX1 = int.MinValue, worldY1 = int.MinValue;
		float minX = float.PositiveInfinity, minY = float.PositiveInfinity, maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
		var anchor = PhysicsWorld.ToPixelsPrecise(placed.PrecisePosition);
		CellChunk placementChunk = null;
		var drag = default(BodyDragAccumulator);
		double bodyPosX = 0, bodyPosY = 0, bodyCos = 1, bodySin = 0;
		if (spin != 0) {
			var bodyPos = body.GetPositionPrecise();
			bodyPosX = bodyPos.X - centre.X;
			bodyPosY = bodyPos.Y - centre.Y;
			(bodySin, bodyCos) = Math.SinCos(body.GetAnglePrecise());
		}
		Span<(double Cos, double Sin)> columns = stackalloc (double, double)[cachedColumnCount];
		for (int k = 0; k < PlaceStuff.Count; k++) {
			var (component, mask, pivot, uniform, materials) = PlaceStuff[k];
			var source = placed.GetOrCreateImage(component, mask, pivot);
			var transform = new ImageGridTransform(NormalImageProjection.FromAnchor(anchor.X, anchor.Y, placed.PreciseAngle, pivot.X, pivot.Y));
			int width = source.Width, height = mask.GetLength(1);
			int minSide = Math.Min(width, height);
			int initialPixels = placed.Pixels.Count;
			int sampleRows = height >= 4 && mask.Length >= 64 * 1024 && placed.Pixels.EnsureCapacity(0) < mask.Length ? height / 4 : -1;
			int earlyRows = sampleRows >= 8 ? sampleRows / 8 : -1;
			int denseRows = mask.Length is >= 4096 and <= 16384 && height >= 8 && placed.Pixels.EnsureCapacity(0) == 0
				? Math.Max(1, height / 16) : -1;
			bool cacheColumns = height > 1 && width <= columns.Length;
			if (cacheColumns)
				for (int ix = 0; ix < width; ix++)
					columns[ix] = transform.ColumnTerms(ix);
			for (int iy = 0; iy < height; iy++) {
				if (iy == denseRows && 8 * placed.Pixels.Count >= 7 * width * denseRows &&
					BodyDamage.Count(mask) == mask.Length) {
					// Use this bounded upper limit only after a cold, fully opaque image has started filling the grid.
					placed.Pixels.EnsureCapacity(mask.Length);
				}
				else if (iy == earlyRows && 8L * (placed.Pixels.Count - initialPixels) >= 7L * width * earlyRows) {
					// A dense start can skip intermediate resizes. Reserve only through the first-quarter check
					// because later rows can still be clipped.
					long capacity = initialPixels + (long)width * sampleRows;
					if (capacity <= int.MaxValue) placed.Pixels.EnsureCapacity((int)capacity);
				}
				else if (iy == sampleRows) {
					// Use actual retained cells from the first quarter so a mostly blocked or sparse stamp grows normally.
					int retained = placed.Pixels.Count - initialPixels;
					if (retained >= width * sampleRows / 2) {
						long capacity = initialPixels + Math.Min(mask.Length, 4L * retained);
						if (capacity <= int.MaxValue) placed.Pixels.EnsureCapacity((int)capacity);
					}
				}
				var row = transform.RowTerms(iy);
				double localYm = spin != 0 ? (iy + 0.5f - pivot.Y) / NormalImageProjection.RateX : 0;
				for (int ix = 0; ix < width; ix++) {
					if (!mask[ix, iy])
						continue;
					members++;
					int index = iy * width + ix;
					Stuff what = materials == null ? uniform : StuffOf(rules, materials[index]);
					SandPush branch = bridgeGoesThrough || what.Explodes ? push : null;
					// The native pass measures all bridge pixels in local coordinates, including pixels whose current grid cell is occupied.
					float lx = ix - pivot.X, ly = iy - pivot.Y;
					minX = MathF.Min(minX, lx); maxX = MathF.Max(maxX, lx);
					minY = MathF.Min(minY, ly); maxY = MathF.Max(maxY, ly);
					var column = cacheColumns ? columns[ix] : transform.ColumnTerms(ix);
					var (x, y) = transform.Cell(column, row);
					// The native pass marks every opaque birth pixel, even when the cell slot rejects the image.
					if (birth && w.InBounds(x, y)) {
						var key = new CoordKey(x >> CellChunk.Bits, y >> CellChunk.Bits);
						ref var mark = ref CollectionsMarshal.GetValueRefOrAddDefault(BirthMarks, key, out bool marked);
						mark = marked ? (Math.Min(mark.X0, x), Math.Min(mark.Y0, y), Math.Max(mark.X1, x), Math.Max(mark.Y1, y))
							: (x, y, x, y);
					}
					// the body's velocity at the pixel, in Noita's Box2D units
					float vx = linearX, vy = linearY;
					if (spin != 0) {
						double localXm = (ix + 0.5f - pivot.X) / NormalImageProjection.RateX;
						double relX = bodyPosX + bodyCos * localXm - bodySin * localYm;
						double relY = bodyPosY + bodySin * localXm + bodyCos * localYm;
						vx = (float)((linear.X - spin * relY) * unitsPerMeterSecond);
						vy = (float)((linear.Y + spin * relX) * unitsPerMeterSecond);
					}
					if (PlaceOne(w, rules, body, x, y, vx, vy, minSide, linearUnits, settled, branch, what, placed.Before, ref placementChunk, ref drag, centre.X, centre.Y)) {
						if (x < worldX0) worldX0 = x;
						if (x > worldX1) worldX1 = x;
						if (y < worldY0) worldY0 = y;
						if (y > worldY1) worldY1 = y;
						long cellKey = Key(x, y);
						ref var pixel = ref CollectionsMarshal.GetValueRefOrAddDefault(placed.Pixels, cellKey, out bool previous);
						if (previous && !ReferenceEquals(pixel.Image, mask)) placed.Clipped = true;
						pixel = new(source, index, what.Material);
						cellHash = (cellHash ^ (ulong)cellKey ^ ((ulong)(uint)index << 17) ^ ((ulong)what.Material << 48) ^ ((ulong)(uint)k << 33)) * 1099511628211UL;
					}
					else placed.Clipped = true;
				}
			}
		}
		PlaceStuff.Clear();
		cellHash = (cellHash ^ (placed.Clipped ? 3UL : 4UL)) * 1099511628211UL;
		if (cellHash == 0) cellHash = 1UL;
		if (placed.Pixels.Count != 0) {
			placed.WorldX0 = worldX0; placed.WorldY0 = worldY0;
			placed.WorldX1 = worldX1; placed.WorldY1 = worldY1;
			placed.HasWorldBounds = true;
		}
		else {
			placed.HasWorldBounds = false;
		}
		bool sameCells = canKeepPlacement && !placed.FireDirty && placed.Pixels.Count == prevCellCount && cellHash == prevCellHash;
		if (!sameCells) {
			if (hadOldBounds && !_colorFullInvalid)
				AddDirtyColorBox(oldX0, oldY0, oldX1, oldY1);
			placed.InvalidatePlacement();
			placed.LastPlacedCellHash = cellHash;
			placed.LastPlacedCellCount = placed.Pixels.Count;
			placed.PlacementChangedThisStamp = true;
		}
		placed.AllPixelsOwnedInTaken = true;
		placed.Width = float.IsFinite(minX) ? (int)MathF.Floor(maxX) - (int)MathF.Floor(minX) + 1 : 0;
		placed.Height = float.IsFinite(minY) ? (int)MathF.Floor(maxY) - (int)MathF.Floor(minY) + 1 : 0;
		placed.LocalLeft = members != 0 ? (int)MathF.Floor(minX) : 0;
		placed.LocalTop = members != 0 ? (int)MathF.Floor(minY) : 0;
		placed.Members = members;
		drag.Flush(body);
		if (push is { Pushed: true })
			Shove(body, push);
	}

	private static Stuff StuffOf(NoitaMaterials rules, ushort m) =>
		m == 0 || m >= rules.CollisionExplode.Length ? new Stuff(m, false, false)
			: new Stuff(m, rules.GoThroughSand[m], rules.CollisionExplode[m] && rules.ExplodesWhenBurnt[m]);

	/// <summary>The body's moment of inertia about its centre of mass (Box2D gives it about the body origin).</summary>
	private static float CentralInertia(Body body) => body.GetInertia() - body.GetMass() * body.GetLocalCenter().LengthSquared();

	/// <summary>
	/// The push of ground and resting sand on a body (Noita: −0.05 × mass × |v| × the point's velocity at each cell, at the
	/// cell), held to a linear acceleration of 5000 units/s² and an angular one of 2000 rad/s²; Noita holds the body's whole
	/// force after each cell, here the frame's sum of these pushes is held once.
	/// </summary>
	private static void Shove(Body body, SandPush push)
	{
		var (ax, ay) = BodyCellRule.ClampAcceleration(push.Ax, push.Ay);
		float alpha = BodyCellRule.ClampAngular(push.Alpha);
		if (ax == 0f && ay == 0f && alpha == 0f)
			return;
		float toMeters = BodyCellRule.PxPerUnit / PhysicsWorld.PxPerMeter;
		if (ax != 0f || ay != 0f)
			body.ApplyForceToCenter(new System.Numerics.Vector2(ax, ay) * body.GetMass() * toMeters, true);
		if (alpha != 0f && CentralInertia(body) is var inertia and > 0)
			body.ApplyTorque(alpha * inertia, true);
		Note("sand_push", "a body's push from ground and resting sand is held to Noita's limits once over the frame's sum (Noita: the body's whole force after each cell)");
	}

	/// <summary>
	/// One pixel by Noita's rule; true when it went into the grid. <paramref name="push"/> is set when the pixel's body
	/// takes Noita's static-sand branch (its component's go_through_sand or its material's solid_on_collision_explode):
	/// at ground or resting sand it is pushed back, a solid_go_through_sand material darkens and replaces the cell, and an
	/// armed solid_on_collision_explode body whose pixel goes in sets off its material's explosion there.
	/// </summary>
	private static bool PlaceOne(CellWorld w, NoitaMaterials rules, Body body, int x, int y, float vx, float vy, int minSide, float linearUnits,
		bool settled, SandPush push, Stuff what, HashSet<long> before, ref CellChunk placementChunk,
		ref BodyDragAccumulator drag, double centreX, double centreY)
	{
		if (!w.InBounds(x, y)) return false;
		int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
		// The cell world retires chunks during its step, outside this placement pass.
		if (placementChunk == null || placementChunk.CX != cx || placementChunk.CY != cy)
			placementChunk = w.GetOrCreateWallChunk(cx, cy);
		if (placementChunk is not { } c)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		ushort m = c.ReadMaterial(i);
		long key = Key(x, y);
		bool tile = c.IsSolidAt(lx, ly);
		// Terraria's still liquid counts by the cells it fills, as blasts and beams take it: the pixel going into one
		// takes that cell's worth out of the tile as a cell of the same liquid, which the rule then pushes away. Where the
		// body was already, Terraria's liquid flowed in under it (it doesn't see bodies; Noita's body cells keep liquid
		// out), so that stays the host's.
		if (m == 0 && !tile && c.HostMat[CellChunk.BlockOf(lx, ly)] is var host and not 0
			&& (c.HostCells[CellChunk.BlockOf(lx, ly)] >> ((y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask) & 1) != 0
			&& !before.Contains(key)
			&& w.TakeHostCell(x, y)) {
			// Host liquid is always Liquid-class (Soft -> Replace): displace directly without a Set+Lift round-trip.
			ReplaceHostLiquid(w, x, y, host, body, vx, vy, minSide, linearUnits, settled, ref drag, centreX, centreY);
			LastReplaced++;
			WriteWall(c, lx, ly, key, body);
			return true;
		}
		if (m == 0 && !tile) {
			WriteWall(c, lx, ly, key, body);
			return true;
		}
		BodyCellOccupant occupant = Occupant(rules, c, i, key, m, tile, out Body other);
		if (other != null) {
			if (other == body) return true; // the later source cell of this body replaces the earlier one
			if (PlacingKeys[body] < PlacingKeys[other]) return false;
			if (Bodies.TryGetValue(other, out Placed displaced)) {
				int dx = (int)(key >> 32), dy = (int)key;
				displaced.Pixels.Remove(key);
				// The native pass marks the bridge static/filtered flag only for a static body or a filtered-out pair. Colliding bodies move via Box2D.
				if (other.Type() == Box2D.NetStandard.Dynamics.Bodies.BodyType.Static ||
					body.GetFixtureList() is { } incoming && other.GetFixtureList() is { } occupied && !BodyFilter.ShouldCollide(incoming, occupied))
					displaced.Dirty = true;
				displaced.Clipped = true; displaced.Visibility.Clear();
				displaced.InvalidatePlacement();
				if (!_gridFullRebuild) {
					DirtyGridBodies.Add(other);
					DirtyGridTiles.Add(new CoordKey(dx >> WorldScale.TileBits, dy >> WorldScale.TileBits));
				}
				InvalidateColorsAtCell(other, displaced, dx, dy);
			}
			Taken.Set(key, body, 0);
			return true;
		}
		bool branch = push != null && occupant is BodyCellOccupant.Ground or BodyCellOccupant.LongRestingSand && !tile;
		if (push != null && tile && occupant == BodyCellOccupant.Ground)
			Note("tile_sand_branch", "Terraria's and Noita's tile pixels stop a body that goes through sand or explodes on a hit as plain ground (they stay the host's)");
		if (branch) {
			var (ax, ay) = BodyCellRule.Drag(1f, linearUnits, vx, vy);
			push.Ax += ax;
			push.Ay += ay;
			// the turn this push gives, in rad/s² (the same in either unit system)
			var arm = new System.Numerics.Vector2(x + 0.5f, y + 0.5f) / PhysicsWorld.PxPerMeter - body.GetWorldCenter();
			if (CentralInertia(body) is var inertia and > 0) {
				float toMeters = BodyCellRule.PxPerUnit / PhysicsWorld.PxPerMeter;
				push.Alpha += (arm.X * ay - arm.Y * ax) * toMeters * body.GetMass() / inertia;
			}
			push.Pushed = true;
		}
		bool through = branch && what.GoesThrough;
		BodyCellAction action = BodyCellRule.Decide(occupant, vx * vx + vy * vy, minSide, Roll101, through);
		switch (action) {
			case BodyCellAction.Keep:
				return false;
			case BodyCellAction.Copy: {
				ushort copied = tile ? c.SolidMatAt(i) : m;
				if (copied != 0 && w.Particles is { } particles) {
					var (px, py, lift) = BodyCellRule.CopyVelocity(vx, vy, GridPushUnit);
					if (particles.AddBodyDebris(x, y - lift, px / NoitaScale.TicksPerSecondF, py / NoitaScale.TicksPerSecondF, copied, thrown: false))
						LastCopies++;
				}
				return false;
			}
			case BodyCellAction.Replace:
				if (through) {
					// the cell the body goes through is darkened before it goes: colour × (1 − t)
					uint made = w.MadeColourAt(c, i), shown = c.ColourStainAt(i) is var st and not 0 ? st : made;
					c.SetStain(i, CellStains.Mix(0, shown, BodyCellRule.GoThroughDarkening(U())));
					LastGoneThrough++;
				}
				Replace(w, c, lx, ly, i, x, y, m, occupant, body, vx, vy, minSide, linearUnits, settled, ref drag, centreX, centreY);
				LastReplaced++;
				if (branch && push.Armed && what.Explodes
					&& BodyCellRule.CollisionExplosionRadius(push.Speed, push.Mass, rules.ExplosionPower[what.Material], rules.ExplosionRadiusMin[what.Material],
						rules.ExplosionRadiusMax[what.Material], rules.ExplosionVelocityMin[what.Material]) is float r) {
					Blasts.Add((x, y, what.Material, r, CellOrigin.Flags));
				}
				break;
		}
		if (c.IsSolidAt(lx, ly) || c.ReadMaterial(i) != 0)
			return false;
		WriteWall(c, lx, ly, key, body);
		return true;
	}

	private static void ReplaceHostLiquid(CellWorld w, int x, int y, ushort hostMat, Body body, float vx, float vy,
		int minSide, float linearUnits, bool settled, ref BodyDragAccumulator drag, double centreX, double centreY)
	{
		using var origin = CellOrigin.Enter(0);
		if (settled) {
			var (fx, fy) = BodyCellRule.Drag(1f, linearUnits, vx, vy);
			drag.AddPixel(fx, fy, (x + 0.5) / PhysicsWorld.PxPerMeter, (y + 0.5) / PhysicsWorld.PxPerMeter, centreX, centreY);
		}
		if (w.Particles is { } particles && BodyCellRule.ReplaceCopyVelocity(vx, vy, minSide, GridPushUnit) is var (cx, cy, lift) &&
			particles.AddBodyDebris(x, y - lift, cx / NoitaScale.TicksPerSecondF, cy / NoitaScale.TicksPerSecondF, hostMat, thrown: true))
			LastCopies++;
		var linear = body.GetLinearVelocityPrecise();
		if (BodyCellRule.Pushed((float)(linear.X * PhysicsWorld.PxPerMeter), (float)(linear.Y * PhysicsWorld.PxPerMeter),
			GridPushUnit) is { } flight) {
			var source = w.CreateDisplacedHostCell(x, y, hostMat);
			w.Particles.Splash(x, y, flight.vx / NoitaScale.TicksPerSecondF, flight.vy / NoitaScale.TicksPerSecondF, hostMat, source, drawLong: false);
		}
		else {
			w.DisplaceHostLiquid(x, y, hostMat);
			LastDisplaced++;
		}
	}

	/// <summary>
	/// What a replaced cell does (Noita's replace path): a liquid-class cell (liquid, powder, sand, ground) pushes on a body
	/// older than a frame, throws a copy when the body is faster than 2 units/s there, and goes as a grid particle under a
	/// body falling faster than 25 px/s or else back into the grid above where it was. A gas cell uses the body's
	/// linear velocity and attempts to enter the local particle pool with its state intact. A fire cell is gone.
	/// </summary>
	private static void Replace(CellWorld w, CellChunk c, int lx, int ly, int i, int x, int y, ushort m, BodyCellOccupant occupant, Body body, float vx, float vy,
		int minSide, float linearUnits, bool settled, ref BodyDragAccumulator drag, double centreX, double centreY)
	{
		using var origin = CellOrigin.Enter(c.Flags[i]);
		if (occupant == BodyCellOccupant.Fire || m == 0) {
			w.Set(x, y, 0);
			return;
		}
		if (occupant == BodyCellOccupant.Gas) {
			if (w.LiftForDisplacement(c, lx, ly, i, x, y, out var gas)) {
				var velocity = body.GetLinearVelocityPrecise();
				var (gx, gy) = BodyCellRule.PushedGas((float)(velocity.X * PhysicsWorld.PxPerMeter),
					(float)(velocity.Y * PhysicsWorld.PxPerMeter), GridPushUnit);
				w.Particles.Splash(x, y, gx / NoitaScale.TicksPerSecondF, gy / NoitaScale.TicksPerSecondF, m, gas, drawLong: false,
					gravity: NoitaScale.NoitaGravityToTick(BodyCellRule.PushedGasGravity), drag: BodyCellRule.PushedGasFriction / NoitaScale.TicksPerSecondF, settlesWhenSlow: true);
			}
			return;
		}
		if (settled) {
			// Noita's force on the body from the cell it pushes into, as an acceleration in its units
			var (fx, fy) = BodyCellRule.Drag(1f, linearUnits, vx, vy);
			drag.AddPixel(fx, fy, (x + 0.5) / PhysicsWorld.PxPerMeter, (y + 0.5) / PhysicsWorld.PxPerMeter, centreX, centreY);
		}
		if (w.Particles is { } particles && BodyCellRule.ReplaceCopyVelocity(vx, vy, minSide, GridPushUnit) is var (cx, cy, lift) &&
			particles.AddBodyDebris(x, y - lift, cx / NoitaScale.TicksPerSecondF, cy / NoitaScale.TicksPerSecondF, m, thrown: true))
			LastCopies++;
		// The native pass reads the body's linear velocity. The point velocity above applies to drag and debris.
		var linear = body.GetLinearVelocityPrecise();
		if (BodyCellRule.Pushed((float)(linear.X * PhysicsWorld.PxPerMeter), (float)(linear.Y * PhysicsWorld.PxPerMeter),
			GridPushUnit) is { } flight) {
			if (w.LiftForDisplacement(c, lx, ly, i, x, y, out var source))
				w.Particles.Splash(x, y, flight.vx / NoitaScale.TicksPerSecondF, flight.vy / NoitaScale.TicksPerSecondF, m, source, drawLong: false);
		}
		else if (w.Displace(c, lx, ly, i, x, y))
			LastDisplaced++;
	}

	/// <summary>Noita's view of the cell (cell view layout): see <see cref="BodyCellOccupant"/>.</summary>
	private static BodyCellOccupant Occupant(NoitaMaterials rules, CellChunk c, int i, long coordinate, ushort m, bool solid, out Body owner)
	{
		if (solid)
			return Taken.TryGet(coordinate, out owner, out _) ? BodyCellOccupant.Body : BodyCellOccupant.Ground;
		owner = null;
		if (m == 0)
			return BodyCellOccupant.Empty;
		switch (rules.Table.Kind[m]) {
			case CellKind.Gas:
				return BodyCellOccupant.Gas;
			case CellKind.Fire:
				return BodyCellOccupant.Fire;
			case CellKind.Solid:
				return BodyCellOccupant.Ground;
		}
		if ((c.Flags[i] & CellChunk.Stuck) != 0)
			return BodyCellOccupant.Ground;
		bool resting = rules.Sand[m] && !rules.SandNeverBox2D[m] && CellChunk.FallStopped(c.Fall[i], c.Flags[i]) && c.Rest[i] > 0;
		if (!resting)
			return BodyCellOccupant.Soft;
		return c.Rest[i] > 19 && rules.Table.Sticks[m] == 0 ? BodyCellOccupant.LongRestingSand : BodyCellOccupant.Ground;
	}

	/// <summary>Makes cell (x, y) a wall for the step when nothing is in it.</summary>
	private static bool TryWall(CellWorld w, int x, int y, Body body)
	{
		if (!w.InBounds(x, y) || w.GetOrCreateWallChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } c)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
		if (c.IsSolidAt(lx, ly) || c.ReadMaterial(ly << CellChunk.Bits | lx) != 0)
			return false;
		WriteWall(c, lx, ly, Key(x, y), body);
		return true;
	}

	private static ulong[] GetWallBits(CellChunk c)
	{
		if (_lastWallChunk != c) {
			if (!Walls.TryGetValue(c, out _lastWallRows)) {
				_lastWallRows = new(c.SolidRebuildVersion);
				Array.Clear(_lastWallRows.Bits, 0, CellChunk.Size);
				Walls.Add(c, _lastWallRows);
			}
			_lastWallChunk = c;
		}
		if (_lastWallRows.Version != c.SolidRebuildVersion) {
			// A full host refresh replaced the old walls. Only remember the new temporary bits.
			_lastWallRows.Version = c.SolidRebuildVersion;
			Array.Clear(_lastWallRows.Bits, 0, CellChunk.Size);
		}
		return _lastWallRows.Bits;
	}

	private static void WriteWall(CellChunk c, int lx, int ly, long key, Body body)
	{
		ulong[] wallBits = GetWallBits(c);
		ulong bit = 1UL << lx;
		c.StampTempSolid(lx, ly);
		wallBits[ly] |= bit;
		Taken.Set(key, body, 0);
		LastPixels++;
	}

	private static void ResetWalls()
	{
		foreach (WallRows rows in Walls.Values) ArrayPool<ulong>.Shared.Return(rows.Bits);
		Walls.Clear();
		_lastWallChunk = null;
		_lastWallRows = null;
	}

	/// <summary>The matter round where a body was is updated next step (what rested on it falls).</summary>
	private static void WakeOld(CellWorld w, Placed placed)
	{
		int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
		foreach (long k in placed.Pixels.Keys) {
			int x = (int)(k >> 32), y = (int)k;
			x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
			y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
		}
		w.WakeAround((x0 + x1) / 2, (y0 + y1) / 2, Math.Max(x1 - x0, y1 - y0) / 2 + 2);
	}
}
