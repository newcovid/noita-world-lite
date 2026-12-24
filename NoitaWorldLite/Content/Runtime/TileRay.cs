using System;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Entities;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>Grid raycasts against solid Terraria tiles (Amanatides–Woo DDA), in Terraria world pixels.</summary>
public static class TileRay
{
	internal const int MaximumTileSteps = 4096;

	/// <summary>Visits each Terraria coordinate along the segment, in the same order as the collision ray.</summary>
	internal struct GridWalk
	{
		private readonly Point _end;
		private readonly int _stepX, _stepY;
		private readonly float _deltaX, _deltaY;
		private float _nextX, _nextY;
		public Point At { get; private set; }
		public float Exit => Math.Min(1f, Math.Min(_nextX, _nextY));

		public GridWalk(Vector2 from, Vector2 to)
		{
			At = TileAt(from);
			_end = TileAt(to);
			Vector2 d = to - from;
			_stepX = Math.Sign(d.X);
			_stepY = Math.Sign(d.Y);
			_deltaX = _stepX != 0 ? Math.Abs((float)WorldScale.TileWorldPixels / d.X) : float.MaxValue;
			_deltaY = _stepY != 0 ? Math.Abs((float)WorldScale.TileWorldPixels / d.Y) : float.MaxValue;
			_nextX = _stepX != 0 ? ((At.X + (_stepX > 0 ? 1 : 0)) * WorldScale.TileWorldPixels - from.X) / d.X : float.MaxValue;
			_nextY = _stepY != 0 ? ((At.Y + (_stepY > 0 ? 1 : 0)) * WorldScale.TileWorldPixels - from.Y) / d.Y : float.MaxValue;
		}

		private static Point TileAt(Vector2 point) => new((int)Math.Floor(point.X / WorldScale.TileWorldPixels), (int)Math.Floor(point.Y / WorldScale.TileWorldPixels));

		public bool Next(out float t, out Vector2 normal)
		{
			t = Math.Min(_nextX, _nextY);
			normal = Vector2.Zero;
			if (At == _end || t > 1f)
				return false;
			if (_nextX < _nextY) {
				At = new Point(At.X + _stepX, At.Y);
				_nextX += _deltaX;
				normal = new Vector2(-_stepX, 0);
			}
			else {
				At = new Point(At.X, At.Y + _stepY);
				_nextY += _deltaY;
				normal = new Vector2(0, -_stepY);
			}
			return true;
		}
	}

	public static bool SolidTile(int i, int j) => SolidTile(i, j, TerrainPrediction.Simulating);

	private static bool SolidTile(int i, int j, bool local, bool observe = true, bool outsideIsSolid = true)
	{
		if (!WorldGen.InWorld(i, j, outsideIsSolid ? 2 : 0))
			return outsideIsSolid;
		if (local) {
			bool changed = TerrainPrediction.ReadCollision(i, j, out var predicted, observe: false);
			if (observe && OwnerCastReconciliation.ReadingTerrain) OwnerCastReconciliation.ObserveRead(i, j, presence: true);
			if (changed) return predicted.BlocksRay;
		}
		Tile t = Main.tile[i, j];
		return t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType];
	}

	public static bool SolidAt(Vector2 world) => SolidTile((int)Math.Floor(world.X / WorldScale.TileWorldPixels), (int)Math.Floor(world.Y / WorldScale.TileWorldPixels));

	/// <summary>
	/// Is the world point in a solid tile's pixel: a solid tile, and for a bitten one (<see cref="Cells.GroundBites"/>)
	/// the Noita pixel there is left? A wand's tip and a projectile see the ground so, as Noita's do.
	/// </summary>
	public static bool SolidPixelAt(Vector2 world) => SolidPixelAt(world, TerrainPrediction.Simulating);

	internal static bool SolidPixelAt(Vector2 world, bool local, bool outsideIsSolid = true)
	{
		int i = (int)Math.Floor(world.X / WorldScale.TileWorldPixels), j = (int)Math.Floor(world.Y / WorldScale.TileWorldPixels);
		int bit = PixelBit(world);
		ulong occupied = SolidPixels(i, j, local, outsideIsSolid);
		if (local && OwnerCastReconciliation.ReadingTerrain) OwnerCastReconciliation.ObserveRead(i, j, (ushort)(1 << bit));
		return (occupied >> bit & 1) != 0;
	}

	internal static ulong SolidPixels(int i, int j, bool local, bool outsideIsSolid = true)
	{
		if (!WorldGen.InWorld(i, j, outsideIsSolid ? 2 : 0)) return outsideIsSolid ? Core.Cells.PixelMasks.Full : 0;
		if (local && TerrainPrediction.ReadCollision(i, j, out var predicted, observe: false))
			return predicted.BlocksRay ? predicted.Pixels : 0;
		var tile = Main.tile[i, j];
		return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]
			? Cells.GroundBites.MaskOf(i, j, tile) : 0;
	}

	internal static bool IsBoxEmptySolidAir(int minTx, int minTy, int maxTx, int maxTy, bool includeAxe = false)
	{
		if (TerrainPrediction.Simulating || Main.tile.Width == 0 || Main.tile.Height == 0 ||
			!WorldGen.InWorld(minTx, minTy, 2) || !WorldGen.InWorld(maxTx, maxTy, 2))
			return false;
		for (int ty = minTy; ty <= maxTy; ty++)
			for (int tx = minTx; tx <= maxTx; tx++) {
				Tile t = Main.tile[tx, ty];
				if (t.HasUnactuatedTile && (Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] ||
					includeAxe && TerrainCut.IsCuttableTreeOrStalk(t.TileType)))
					return false;
			}
		return true;
	}

	private static int PixelBit(Vector2 world)
	{
		int px = (int)Math.Floor(world.X / WorldScale.WorldPixelsPerNoitaPixel), py = (int)Math.Floor(world.Y / WorldScale.WorldPixelsPerNoitaPixel);
		return (py & WorldScale.TileMask) << WorldScale.TileBits | px & WorldScale.TileMask;
	}

	public static bool LiquidAt(Vector2 world)
	{
		int i = (int)MathF.Floor(world.X / WorldScale.TileWorldPixels), j = (int)MathF.Floor(world.Y / WorldScale.TileWorldPixels);
		if (!WorldGen.InWorld(i, j, 2)) return false;
		Core.Cells.CellWorld cells = TerrainPrediction.Simulating ? TerrainPrediction.SimulationMatter : Cells.MatterSystem.World;
		if (cells != null) {
			int px = (int)MathF.Floor(world.X / NoitaScale.Px), py = (int)MathF.Floor(world.Y / NoitaScale.Px);
			if (Core.Cells.LiquidContact.IsLiquid(cells, cells.MaterialAtWithLiveHost(px, py)))
				return true;
			if (cells.Liquids != null && cells.Rules != null)
				return false;
		}
		byte amount = TerrainPrediction.Simulating && TerrainPrediction.SimulationMatter?.Liquids is { } water
			? (water.LiquidAt(i, j, out byte a) != 0 ? a : (byte)0)
			: Main.tile[i, j].LiquidAmount;
		if (amount == 0)
			return false;
		return (Core.Cells.HostLiquid.Occupied(Cells.TileSolids.SolidMask(i, j, out _), amount) >> PixelBit(world) & 1UL) != 0;
	}

	/// <summary>Read the whole Noita pixel for the two step-up checks.</summary>
	internal static bool OccupiedPixel(int x, int y)
	{
		if (Cells.MatterSystem.World is { } cells) {
			ushort material = cells.MaterialAt(x, y, out bool occupied);
			if (OwnerCastReconciliation.ReadingTerrain) OwnerCastReconciliation.MatterRead(cells.SourcesAt(x, y));
			if (material != 0 || occupied) return true;
		}
		return SpellTerrain.TryBodyPixel(x, y, out _) || SolidPixelAt(NoitaScale.ToWorld(x, y));
	}

	/// <summary>The native pass returns the last open point and the first blocked cell for SimplePhysics.</summary>
	internal static bool SimplePhysicsContact(Vector2 from, Vector2 to, out Vector2 open, out Point blocked)
	{
		if (!float.IsFinite(Vector2.DistanceSquared(from, to))) {
			open = from;
			blocked = default;
			return false;
		}
		Action<Core.Cells.CellWorld.MatterRayRead> read = OwnerCastReconciliation.ReadingTerrain ? OwnerCastReconciliation.MatterRayRead : null;
		bool hit = Core.Cells.CellRay.Walk(from.X, from.Y, to.X, to.Y, (grid: Cells.MatterSystem.World, read), static (query, x, y, shortStep) => {
			var grid = query.grid;
			if (grid?.BlocksProjectile(x, y, shortStep, query.read) == true || SolidPixelAt(NoitaScale.ToWorld(x, y)))
				return false;
			if (!SpellTerrain.TryBodyPixel(x, y, out ushort material))
				return true;
			return shortStep && Core.Physics.BodyPlatform.Type(grid?.Rules?.Defs[material]) != 1;
		}, out float openX, out float openY, out int blockedX, out int blockedY);
		open = new Vector2(openX, openY);
		blocked = new Point(blockedX, blockedY);
		return hit;
	}

	/// <summary>
	/// Casts from <paramref name="from"/> to <paramref name="to"/>. On a hit returns true with the entry point, the
	/// face normal and the tile coordinates. General tile queries allow escape from connected solids. Native projectile
	/// steps skip only the starting pixel before testing the remaining segment. With
	/// <paramref name="pixels"/> a bitten tile stops the cast only at a pixel it has left (<see cref="SolidPixelAt"/>).
	/// </summary>
	public static bool Cast(Vector2 from, Vector2 to, out Vector2 hit, out Vector2 normal, out Point tile, bool pixels = false,
		NoitaWorld.Core.Cells.CellWorld displayMatter = null, bool nativeProjectileSteps = false) =>
		CastCollision(from, to, out hit, out normal, out tile, pixels, displayMatter, nativeProjectileSteps, includeCorpses: false, out _, out _);

	internal static bool ProjectileContact(Vector2 from, Vector2 to, out Vector2 hit, out Vector2 normal, out Point tile, out Body body) =>
		ProjectileContactWithBodyCell(from, to, out hit, out normal, out tile, out body, out _);

	internal static bool ProjectileContactWithBodyCell(Vector2 from, Vector2 to, out Vector2 hit, out Vector2 normal, out Point tile,
		out Body body, out Point? bodyCell) =>
		CastCollision(from, to, out hit, out normal, out tile, true, null, true, includeCorpses: true, out body, out bodyCell);

	private static bool CastCollision(Vector2 from, Vector2 to, out Vector2 hit, out Vector2 normal, out Point tile, bool pixels,
		Core.Cells.CellWorld displayMatter, bool nativeProjectileSteps, bool includeCorpses, out Body body, out Point? bodyCell)
	{
		body = null;
		bodyCell = null;
		bool local = TerrainPrediction.Simulating || displayMatter != null && Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
		bool tileHit = CastTiles(from, to, out hit, out normal, out tile, pixels, local, nativeProjectileSteps);
		if ((displayMatter ?? TerrainPrediction.SimulationMatter ?? Cells.MatterSystem.World) is not { } world)
			return tileHit;
		Action<Core.Cells.CellWorld.MatterRayRead> read = OwnerCastReconciliation.ReadingTerrain ? MatterRayReadDelegate : null;
		const float scale = WorldScale.WorldPixelsPerNoitaPixel;
		Vector2 point;
		Point cellTile;
		Body corpse = null;
		Point? corpseCell = null;
		Vector2 d = to - from;
		if (nativeProjectileSteps) {
			float openLimitSquared = tileHit ? Vector2.DistanceSquared(from, hit) / (scale * scale) : float.PositiveInfinity;
			bool corpses = includeCorpses && SpellTerrain.HasProjectileCorpses;
			bool cellHit = corpses
				? Core.Cells.CellRay.Walk(from.X / scale, from.Y / scale, to.X / scale, to.Y / scale,
					(world, read), ProjectileCellOpenDelegate, out float x, out float y, out int cellX, out int cellY, openLimitSquared)
				: world.ProjectileRayCells(from.X / scale, from.Y / scale, to.X / scale, to.Y / scale, out x, out y, out cellX, out cellY,
					read, openLimitSquared);
			if (!cellHit) return tileHit;
			if (corpses && SpellTerrain.TryProjectileCorpse(cellX, cellY, out var struck, out _)) {
				corpse = struck;
				corpseCell = new Point(cellX, cellY);
			}
			point = new Vector2(x * scale, y * scale);
			cellTile = new Point(cellX >> WorldScale.TileBits, cellY >> WorldScale.TileBits);
		}
		else {
			float t = world.RayCellsObserved(from.X / scale, from.Y / scale, to.X / scale, to.Y / scale, false, read);
			if (t < 0)
				return tileHit;
			point = Vector2.Lerp(from, to, t);
			cellTile = new Point((int)((point.X + d.X * 0.01f) / WorldScale.TileWorldPixels), (int)((point.Y + d.Y * 0.01f) / WorldScale.TileWorldPixels));
		}
		if (tileHit && Vector2.DistanceSquared(from, point) >= Vector2.DistanceSquared(from, hit))
			return true;
		hit = point;
		normal = Math.Abs(d.X) > Math.Abs(d.Y) ? new Vector2(-Math.Sign(d.X), 0) : new Vector2(0, -Math.Sign(d.Y));
		tile = cellTile;
		body = corpse;
		bodyCell = corpseCell;
		if (body != null) OwnerBodies.Current?.ReadBody(body);
		return true;
	}

	private static readonly Action<Core.Cells.CellWorld.MatterRayRead> MatterRayReadDelegate = OwnerCastReconciliation.MatterRayRead;
	private static readonly Func<(Core.Cells.CellWorld World, Action<Core.Cells.CellWorld.MatterRayRead> Read), int, int, bool, bool> ProjectileCellOpenDelegate = ProjectileCellOpen;

	// The native pass with rigid cells enabled: the rounded-zero-length case still asks for a platform.
	private static bool ProjectileCellOpen((Core.Cells.CellWorld World, Action<Core.Cells.CellWorld.MatterRayRead> Read) query,
		int x, int y, bool endpointOnly)
	{
		if (query.World.BlocksProjectile(x, y, endpointOnly, query.Read)) return false;
		return !SpellTerrain.TryProjectileCorpse(x, y, out _, out ushort material) ||
			endpointOnly && Core.Physics.BodyPlatform.Type(query.World.Rules?.Defs[material]) != 1;
	}

	private static bool CastTiles(Vector2 from, Vector2 to, out Vector2 hit, out Vector2 normal, out Point tile, bool pixels, bool local,
		bool nativeProjectileSteps)
	{
		hit = to;
		normal = Vector2.Zero;
		tile = default;
		Vector2 d = to - from;
		float len = d.Length();
		if (len < 1e-4f)
			return false;
		if (pixels && nativeProjectileSteps) {
			if (!OwnerCastReconciliation.ReadingTerrain &&
				float.IsFinite(from.X) && float.IsFinite(from.Y) && float.IsFinite(to.X) && float.IsFinite(to.Y)) {
				const float pad = WorldScale.WorldPixelsPerNoitaPixel;
				int tx0 = (int)Math.Floor((MathF.Min(from.X, to.X) - pad) / WorldScale.TileWorldPixels);
				int tx1 = (int)Math.Floor((MathF.Max(from.X, to.X) + pad) / WorldScale.TileWorldPixels);
				int ty0 = (int)Math.Floor((MathF.Min(from.Y, to.Y) - pad) / WorldScale.TileWorldPixels);
				int ty1 = (int)Math.Floor((MathF.Max(from.Y, to.Y) + pad) / WorldScale.TileWorldPixels);
				if (tx1 - tx0 <= 3 && ty1 - ty0 <= 3 &&
					WorldGen.InWorld(tx0, ty0, 0) && WorldGen.InWorld(tx1, ty1, 0)) {
					bool anySolid = false;
					for (int tx = tx0; tx <= tx1 && !anySolid; tx++) {
						for (int ty = ty0; ty <= ty1; ty++) {
							if (SolidTile(tx, ty, local, observe: false, outsideIsSolid: false)) {
								anySolid = true;
								break;
							}
						}
					}
					if (!anySolid)
						return false;
				}
			}
			// The native pass returns the last open sample, including when Noita matter consolidates into host tiles.
			const float scale = WorldScale.WorldPixelsPerNoitaPixel;
			if (!ProjectileRules.WalkWallRay(from.X / scale, from.Y / scale, to.X / scale, to.Y / scale, local,
				static (view, px, py, _) => !SolidPixelAt(NoitaScale.ToWorld(px, py), view, outsideIsSolid: false),
				out var open, out var faceNormal, out int cellX, out int cellY)) return false;
			hit = new Vector2(open.X * scale, open.Y * scale);
			normal = new Vector2(faceNormal.X, faceNormal.Y);
			tile = new Point(cellX >> WorldScale.TileBits, cellY >> WorldScale.TileBits);
			return true;
		}
		var walk = new GridWalk(from, to);
		int x = walk.At.X, y = walk.At.Y;
		bool trackPixels = pixels && local && OwnerCastReconciliation.ReadingTerrain;
		// Native projectile steps can leave the finite host tile array. General host
		// queries retain Terraria's solid safety margin.
		bool outsideIsSolid = !nativeProjectileSteps;
		bool startedSolid = pixels ? SolidPixelAt(from, local, outsideIsSolid) : SolidTile(x, y, local, outsideIsSolid: outsideIsSolid);
		// a bitten tile the cast starts in, in a pixel it lost: its pixels ahead in the tile
		if (pixels && !startedSolid) {
			if (SolidTile(x, y, local, observe: false, outsideIsSolid: outsideIsSolid)) {
				if (PixelHit(from, d, 0, walk.Exit, out float t0, ref normal, local, outsideIsSolid)) {
					hit = from + d * t0;
					tile = new Point(x, y);
					return true;
				}
			}
			else if (trackPixels) ObservePass(x, y, from, d, len, 0, walk.Exit);
		}
		for (int guard = 0; guard < MaximumTileSteps && walk.Next(out float t, out Vector2 face); guard++) {
			normal = face;
			(x, y) = (walk.At.X, walk.At.Y);
			ulong occupied = pixels ? SolidPixels(x, y, local, outsideIsSolid) : 0;
			bool solid = pixels ? occupied != 0 : SolidTile(x, y, local, outsideIsSolid: outsideIsSolid);
			if (startedSolid) {
				if (trackPixels) OwnerCastReconciliation.ObserveRead(x, y, presence: true);
				if (!solid)
					startedSolid = false;
				continue;
			}
			if (solid && pixels && occupied != Core.Cells.PixelMasks.Full) {
				// a bitten tile: the first pixel it has left along the cast, from where the cast enters to where it leaves
				Vector2 entryNormal = normal;
				if (PixelHit(from, d, t, walk.Exit, out float tp, ref normal, local, outsideIsSolid)) {
					if (tp <= t + 1e-4f)
						normal = entryNormal;
					hit = from + d * Math.Max(0, tp - 0.001f);
					tile = new Point(x, y);
					return true;
				}
				continue;
			}
			if (solid) {
				if (trackPixels) ObservePass(x, y, from, d, len, t, t);
				hit = from + d * Math.Max(0, t - 0.001f);
				tile = new Point(x, y);
				return true;
			}
			if (trackPixels) ObservePass(x, y, from, d, len, t, walk.Exit);
		}
		return false;
	}

	// A uniformly open tile bypasses PixelHit. Record the same sampled pixels an intervening
	// partial wall would have tested, so a change in a different row does not retire this shot.
	private static void ObservePass(int x, int y, Vector2 from, Vector2 d, float len, float t0, float t1)
	{
		int steps = Math.Max(1, (int)Math.Ceiling((t1 - t0) * len));
		float inset = .01f / Math.Max(1f, len);
		if (t0 == t1) {
			var entry = Pixel(Math.Min(1f, t0 + inset));
			OwnerCastReconciliation.ObserveRead(x, y, (ushort)(1 << (entry.Y << WorldScale.TileBits | entry.X)));
			return;
		}
		var first = Pixel(Math.Min(t1, t0 + inset));
		var last = Pixel(t1);
		if (first.Y == last.Y || first.X == last.X) {
			int stride = first.Y == last.Y ? 1 : WorldScale.NoitaPixelsPerTile;
			int a = first.Y << WorldScale.TileBits | first.X, b = last.Y << WorldScale.TileBits | last.X;
			ushort line = 0;
			for (int bit = Math.Min(a, b); bit <= Math.Max(a, b); bit += stride) line |= (ushort)(1 << bit);
			OwnerCastReconciliation.ObserveRead(x, y, line);
			return;
		}
		ushort mask = 0;
		for (int k = 0; k <= steps; k++) {
			float tk = t0 + (t1 - t0) * k / steps;
			var p = Pixel(Math.Min(t1, tk + inset));
			mask |= (ushort)(1 << (p.Y << WorldScale.TileBits | p.X));
		}
		OwnerCastReconciliation.ObserveRead(x, y, mask);
		Point Pixel(float t)
		{
			var p = from + d * t;
			return new(Math.Clamp((int)Math.Floor(p.X / WorldScale.WorldPixelsPerNoitaPixel) - x * WorldScale.NoitaPixelsPerTile, 0, WorldScale.TileMask),
				Math.Clamp((int)Math.Floor(p.Y / WorldScale.WorldPixelsPerNoitaPixel) - y * WorldScale.NoitaPixelsPerTile, 0, WorldScale.TileMask));
		}
	}

	/// <summary>
	/// The first point of the cast between <paramref name="t0"/> and <paramref name="t1"/> (fractions of <paramref name="d"/>)
	/// in a solid pixel, walked a world pixel at a time; the normal faces back along the cast's larger axis.
	/// </summary>
	private static bool PixelHit(Vector2 from, Vector2 d, float t0, float t1, out float t, ref Vector2 normal, bool local, bool outsideIsSolid)
	{
		t = t1;
		float len = d.Length();
		int steps = Math.Max(1, (int)Math.Ceiling((t1 - t0) * len));
		for (int k = 0; k <= steps; k++) {
			float tk = t0 + (t1 - t0) * k / steps;
			// a hair inside, so a point on the tile's edge counts for the tile being walked
			Vector2 p = from + d * Math.Min(t1, tk + 0.01f / Math.Max(1f, len));
			if (SolidPixelAt(p, local, outsideIsSolid)) {
				t = tk;
				normal = Math.Abs(d.X) > Math.Abs(d.Y) ? new Vector2(-Math.Sign(d.X), 0) : new Vector2(0, -Math.Sign(d.Y));
				return true;
			}
		}
		return false;
	}

	/// <summary>Segment vs axis-aligned box: entry fraction in [0,1] or -1.</summary>
	public static float SegmentBox(Vector2 a, Vector2 b, Rectangle box) =>
		SegmentBox(a, b, new Vector2(box.Left, box.Top), new Vector2(box.Right, box.Bottom));

	private static float SegmentBox(Vector2 a, Vector2 b, Vector2 min, Vector2 max)
	{
		float tmin = 0f, tmax = 1f;
		Vector2 d = b - a;
		for (int axis = 0; axis < 2; axis++) {
			float o = axis == 0 ? a.X : a.Y, dd = axis == 0 ? d.X : d.Y;
			float lo = axis == 0 ? min.X : min.Y, hi = axis == 0 ? max.X : max.Y;
			if (Math.Abs(dd) < 1e-6f) {
				if (o < lo || o > hi)
					return -1;
				continue;
			}
			float t1 = (lo - o) / dd, t2 = (hi - o) / dd;
			if (t1 > t2)
				(t1, t2) = (t2, t1);
			tmin = Math.Max(tmin, t1);
			tmax = Math.Min(tmax, t2);
			if (tmin > tmax)
				return -1;
		}
		return tmin;
	}

	internal static void HitboxBounds(NoitaEntity entity, NoitaComponent box, out Vector2 min, out Vector2 max)
	{
		box.GetLocalHitboxBounds(out Vec2 offset, out float minX, out float minY, out float maxX, out float maxY);
		Vector2 origin = new(entity.X + offset.X * entity.ScaleX, entity.Y + offset.Y * entity.ScaleY);
		min = origin + new Vector2(minX, minY);
		max = origin + new Vector2(maxX, maxY);
	}

	/// <summary>The native passes publish the entry point on the infinite line, even for a shot born inside the box.
	/// The strict segment bounds are tested first; terrain ordering uses the entry fraction clamped to the
	/// step.</summary>
	internal readonly struct HitboxRay
	{
		private readonly Vector2 _from, _low, _high, _direction, _inverse;
		private readonly float _length;

		internal Vector2 Low => _low;
		internal Vector2 High => _high;

		internal HitboxRay(Vector2 from, Vector2 to)
		{
			_from = from;
			_low = Vector2.Min(from, to);
			_high = Vector2.Max(from, to);
			Vector2 delta = to - from;
			_length = delta.Length();
			Vector2 dir = _length > 0 ? delta / _length : Vector2.Zero;
			const float epsilon = 1.1920929e-7f;
			if (dir.X == 0) dir.X = epsilon;
			if (dir.Y == 0) dir.Y = epsilon;
			_direction = dir;
			_inverse = Vector2.One / dir;
		}

		internal float Clip(NoitaComponent box, out Vector2 point)
		{
			HitboxBounds(box.Entity, box, out Vector2 min, out Vector2 max);
			return ClipBounds(min, max, out point);
		}

		internal float ClipBounds(Vector2 min, Vector2 max, out Vector2 point)
		{
			point = _from;
			if (_high.X <= min.X || _high.Y <= min.Y || _low.X >= max.X || _low.Y >= max.Y) return -1;
			Vector2 a = (min - _from) * _inverse, b = (max - _from) * _inverse;
			Vector2 entries = Vector2.Min(a, b), exits = Vector2.Max(a, b);
			float entry = Math.Max(entries.X, entries.Y), exit = Math.Min(exits.X, exits.Y);
			if (exit <= 0 || exit <= entry) return -1;
			point = _from + _direction * entry;
			return _length > 0 ? Math.Clamp(entry / _length, 0, 1) : 0;
		}
	}
}
