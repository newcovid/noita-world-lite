using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Dynamics.Fixtures;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.World;

internal static class ElectricBoxLive
{
	internal const string Pulse = "data/scripts/props/physics_trap_electricity_pulse.lua";
	internal const string Walker = "data/entities/misc/electricity_medium.xml";
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Block = WorldScale.NoitaPixelsPerTile;
	private const int ReplayCost = 4;

	private sealed record Request(int Index, Guid Identity, Guid World);
	private sealed record Building(Request Request, ElectricBoxSites.Candidate Site, TWorld World, PhysicsWorld Physics,
		CellWorld Cells, NoitaEntity Entity, ElectricBoxState.Saved Saved);
	internal sealed record Shape(float Left, float Top, float Right, float Bottom, int Fixtures, Vector2[][] Polygons);
	private const int MaxPendingPerFrame = 4;
	private static readonly List<Request> PendingQueue = new();
	private static readonly List<Building> BuildingQueue = new();

	internal static bool Enabled => true;
	internal static Guid WorldIdentity => Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
	internal static bool Owns(NoitaEntity entity) =>
		Enabled && Authority.IsOwner && entity is { Parent: null, Host: null, World: TWorld world } &&
		world == TWorld.Instance && WorldIdentity != Guid.Empty && entity.FilePath == ElectricBoxSites.File &&
		NoitaPersistence.IsWorldBorn(entity) && NoitaSpawns.HasCompletedElectricBox(entity.PersistentId);

	internal static void Clear()
	{
		PendingQueue.Clear();
		BuildingQueue.Clear();
	}

	internal static void Queue(int index, ref int budget)
	{
		if (!Enabled || !Authority.IsOwner || PendingQueue.Count >= MaxPendingPerFrame || budget < ReplayCost ||
			(uint)index >= (uint)NoitaSpawns.Calls.Count || WorldIdentity == Guid.Empty) return;
		var call = NoitaSpawns.Calls[index];
		if (!Known(call) && !ElectricBoxState.IsDormantBox(call) || call.Done) return;
		for (int i = 0; i < PendingQueue.Count; i++)
			if (PendingQueue[i].Index == index || PendingQueue[i].Identity == call.Identity)
				return;
		PendingQueue.Add(new(index, call.Identity, WorldIdentity));
		budget -= ReplayCost;
	}

	internal static void PrepareBeforeBuild()
	{
		if (PendingQueue.Count == 0) return;
		var batch = PendingQueue.ToArray();
		PendingQueue.Clear();
		if (!Authority.IsOwner || !Enabled || TWorld.Instance is not { } world ||
			PhysicsSystem.World is not { } physics || MatterSystem.World is not { } cells || !NoitaRuntime.Available)
			return;
		foreach (Request request in batch)
			PrepareOne(request, world, physics, cells);
	}

	private static void PrepareOne(Request request, TWorld world, PhysicsWorld physics, CellWorld cells)
	{
		if (!Pending(request, out var call)) return;
		bool returning = ElectricBoxState.IsDormantBox(call);
		ElectricBoxState.Saved saved = null;
		if (returning && !ElectricBoxState.TryRead(call, out saved)) {
			return;
		}
		Point support = new(call.TileX, call.TileY);
		int margin = returning ? NaturalFloorProps.LiveWorldMargin : NaturalFloorProps.MapMargin;
		if (!WorldGen.InWorld(support.X, support.Y, margin) || !NaturalFloorProps.WithinReplayRange(support))
			return;
		if (world.Live.Any(e => e.Alive && e.PersistentId == request.Identity)) {
			return;
		}
		ElectricBoxSites.Candidate site;
		if (returning) {
			site = new(support, saved.Bounds, new(saved.X, saved.Y));
			if (!WorldGen.InWorld(site.Upright.Left / Tile, site.Upright.Top / Tile, NaturalFloorProps.LiveWorldMargin) ||
				!WorldGen.InWorld(site.Upright.Right / Tile, site.Upright.Bottom / Tile, NaturalFloorProps.LiveWorldMargin)) return;
		}
		else if (ElectricBoxSites.DescribeLive(support) is { } native && Supports(native)) site = native;
		else {
			return;
		}
		int x0 = site.Upright.Left / Scale, x1 = (site.Upright.Right - 1) / Scale;
		int y0 = site.Upright.Top / Scale, floor = returning ? site.Upright.Bottom / Scale : support.Y * Block;
		bool ready = returning ? CollisionChunksReady(physics, x0, x1, y0, floor) : ShelfReady(physics, x0, x1, floor);
		if (!ready) {
			physics.RequestNativeShelf(new(x0 - 1, (returning ? y0 : floor) - 1), new(x1 + 1, floor + 1));
			return;
		}
		if (!returning && NaturalFloorProps.Occupied(world, request.Identity, site.Upright)) {
			return;
		}
		Vector2 at = site.EntityPosition;
		if (!NoitaSpawnReplay.CanLoadWorldThing(ElectricBoxSites.File, at.X, at.Y)) return;
		NoitaEntity before = world.UpdatedEntity;
		try {
			world.UpdatedEntity = null;
			var entity = NoitaSpawnReplay.LoadWorldThing(ElectricBoxSites.File, at.X, at.Y, body: saved != null ? call.Body : null, stains: call.Stains, identity: request.Identity, markWorldBorn: false);
			if (entity == null) return;
			if (saved != null)
				entity.First<PhysicsBodyBehaviour>()?.PrepareElectricBoxSavedPivot(new(saved.PivotX, saved.PivotY));
			BuildingQueue.Add(new(request, site, world, physics, cells, entity, saved));
		}
		finally { world.UpdatedEntity = before; }
	}

	internal static void CommitAfterBuild()
	{
		if (BuildingQueue.Count == 0) return;
		var batch = BuildingQueue.ToArray();
		BuildingQueue.Clear();
		foreach (Building pending in batch) {
			var e = pending.Entity;
			var root = e.First<PhysicsBodyBehaviour>();
			var body = root?.OwnedBody;
			if (pending.Saved is { } saved && (body == null || !ElectricBoxState.RestorePhysics(e, body, saved))) {
				Reject(pending);
				continue;
			}
			var shape = body == null ? null : FixtureShape(body);
			string first = Check(pending, root, body, shape);
			if (first != null) {
				Reject(pending);
				continue;
			}
			// An exact restore will publish its precise fixture transform before this
			// second guard. The first-live case still re-reads the final native body.
			shape = FixtureShape(body);
			string final = Check(pending, root, body, shape);
			if (final != null || !Pending(pending.Request, out var call) ||
				(pending.Saved != null && !ElectricBoxState.RestoreOwnerState(e, pending.Saved))) {
				Reject(pending);
				continue;
			}
			NoitaPersistence.MarkWorldBorn(e);
			TerrainProtection.MarkEnvironment(e);
			NoitaSpawns.Calls[pending.Request.Index] = call with { Done = true, Body = null, Stains = null, Prop = null };
			NoitaSpawnReplay.Replayed++;
			if (pending.Saved != null) NoitaPersistence.RestoredEntities++;
		}
	}

	private static string Check(Building build, PhysicsBodyBehaviour component, Body body, Shape shape)
	{
		if (!Enabled || !Authority.IsOwner || TWorld.Instance != build.World || PhysicsSystem.World != build.Physics ||
			MatterSystem.World != build.Cells || !Pending(build.Request, out _) ||
			!NaturalFloorProps.WithinReplayRange(build.Site.Support)) return "ownership";
		if (build.Saved == null && !Supports(build.Site)) return "host-support";
		NoitaEntity entity = build.Entity;
		var pulse = entity.Components.OfType<LuaScriptComponent>().Where(c => c.S("script_source_file") == Pulse).ToArray();
		if (!entity.Alive || entity.PersistentId != build.Request.Identity || entity.FilePath != ElectricBoxSites.File ||
			entity.Host != null || entity.Parent != null || build.World.Live.Count(e => e.Alive && e.PersistentId == build.Request.Identity) != 1 ||
			component?.TypeName != "PhysicsBodyComponent" || body?.UserData != entity ||
			shape is not { Fixtures: 1 } || entity.First<MortalBehaviour>() is not { Hp: 30, Dead: false } ||
			pulse is not [var script] || !script.Enabled || script.B("execute_on_added") || script.I("execute_every_n_frame") != 128)
			return "stock-shape";
		float floor = build.Site.Support.Y * Tile;
		var box = ElectricBoxState.RectangleOf(shape);
		if (build.Saved == null && Math.Abs(shape.Bottom - floor) <= .02f)
			box.Height = (int)floor - box.Top;
		if (build.Saved == null && Math.Abs(shape.Bottom - floor) > .02f || !NaturalFloorProps.ClearTiles(box))
			return "host-overlap";
		foreach (var p in Main.ActivePlayers)
			if (!p.dead && !p.ghost && p.Hitbox.Intersects(box)) return "player";
		foreach (var npc in Main.ActiveNPCs)
			if (npc.Hitbox.Intersects(box)) return "npc";

		int x0 = box.Left / Scale, x1 = (box.Right - 1) / Scale, y0 = box.Top / Scale, y1 = (box.Bottom - 1) / Scale;
		if (build.Saved == null && !ShelfReady(build.Physics, x0, x1, build.Site.Support.Y * Block) ||
			build.Saved != null && !CollisionChunksReady(build.Physics, x0, x1, y0, y1)) return "shelf-stale";
		foreach (var other in build.Physics.BoxesNear(x0, y0, x1 + 1, y1 + 1)) {
			if (other.body == body) continue;
			var peer = FixtureShape(other.body);
			if (peer == null || HasOverlap(shape, peer)) {
				return "rigid-body";
			}
		}
		for (int y = y0; y <= y1; y++)
			for (int x = x0; x <= x1; x++)
				if (build.Cells.MaterialAt(x, y, out bool occupied) != 0 || occupied)
					return "matter";
		foreach (var piece in NoitaPersistence.Pieces)
			if (BodyKeep.UnbuiltOverlaps(piece, box)) return "pending-piece";
		for (int index = 0; index < NoitaSpawns.Calls.Count; index++) {
			var call = NoitaSpawns.Calls[index];
			if (call.Done || !NoitaSpawns.IsStash(call) || index == build.Request.Index && build.Saved != null) continue;
			if (call.Identity == build.Request.Identity || BodyKeep.UnbuiltOverlaps(call.Body, call.X + call.Dx, call.Y + call.Dy, box))
				return "pending-stash";
		}
		foreach (var other in build.World.Live)
			if (other != entity && other.Alive && other.First<PhysicsBodyBehaviour>() is { OwnedBody: null } &&
				BodyKeep.UnbuiltOverlaps(other, box)) return "pending-entity";
		return null;
	}

	private static void Reject(Building b)
	{
		b.World.Unload(b.Entity);
	}

	private static bool Supports(ElectricBoxSites.Candidate site) => ElectricBoxSites.FitsLive(site) &&
		NaturalFloorProps.ClearOfStructures(site.Upright, 16 * Scale);

	private static bool Pending(Request request, out NoitaSpawns.Stored call)
	{
		if (request.World == WorldIdentity && (uint)request.Index < (uint)NoitaSpawns.Calls.Count) {
			call = NoitaSpawns.Calls[request.Index];
			return call.Identity == request.Identity && !call.Done && (Known(call) || ElectricBoxState.IsDormantBox(call));
		}
		call = default;
		return false;
	}

	private static bool Known(in NoitaSpawns.Stored call)
	{
		int block = WorldScale.NoitaPixelsPerTile;
		return !call.Done && call.Identity != Guid.Empty && NoitaSpawns.IsElectricBox(call) &&
			call.X >= 0 && call.Y >= 0 && call.X % block == block / 2 && call.Y % block == 0 &&
			call.Dx == 0 && call.Dy == 0 && call.Body == null && call.Prop == null &&
			call.Identity == SpawnIdentity.Derive(WorldIdentity, ElectricBoxSites.File, call.X, call.Y);
	}

	private static bool CollisionChunksReady(PhysicsWorld world, int x0, int x1, int y0, int y1)
	{
		for (int cy = y0 >> CellChunk.Bits; cy <= y1 >> CellChunk.Bits; cy++)
			for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits; cx++) {
				var status = world.ReadTerrain(cx, cy);
				if (status.BuiltAt == null || status.SolidVersion == null) return false;
			}
		return true;
	}

	private static bool ShelfReady(PhysicsWorld world, int x0, int x1, int floor)
	{
		int y = floor & CellChunk.Mask, cy = floor >> CellChunk.Bits;
		for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits; cx++) {
			var status = world.ReadTerrain(cx, cy);
			if (status.BuiltAt == null || status.SolidVersion == null) return false;
			var segments = world.ReadSegments(cx, cy);
			int origin = cx << CellChunk.Bits;
			for (int x = Math.Max(x0, origin); x <= Math.Min(x1, origin + CellChunk.Mask); x++)
				if (!segments.Any(e => e.y0 == y && e.y1 == y && e.x0 <= x - origin && e.x1 >= x - origin + 1))
					return false;
		}
		return true;
	}

	internal static Shape FixtureShape(Body body)
	{
		var polygons = new List<Vector2[]>();
		foreach (Fixture fixture in Fixtures(body)) {
			if (fixture.Shape is not PolygonShape poly) return null;
			var points = new List<Vector2>();
			foreach (var p in poly.GetVerticesPrecise()) {
				var at = PhysicsWorld.ToPixelsPrecise(body.GetWorldPointPrecise(p));
				points.Add(new((float)(at.X * Scale), (float)(at.Y * Scale)));
			}
			if (points.Count < 3) return null;
			polygons.Add(points.ToArray());
		}
		if (polygons.Count == 0) return null;
		var all = polygons.SelectMany(poly => poly).ToArray();
		return new(all.Min(p => p.X), all.Min(p => p.Y), all.Max(p => p.X), all.Max(p => p.Y), polygons.Count, polygons.ToArray());
	}

	private static IEnumerable<Fixture> Fixtures(Body body)
	{
		for (var f = body.GetFixtureList(); f != null; f = f.GetNext()) yield return f;
	}

	private static bool HasOverlap(Shape a, Shape b) =>
		a.Polygons.Any(p => b.Polygons.Any(q => !Separated(p, q) && !Separated(q, p)));

	private static bool Separated(Vector2[] a, Vector2[] b)
	{
		for (int i = 0; i < a.Length; i++) {
			Vector2 delta = a[(i + 1) % a.Length] - a[i];
			Vector2 axis = Vector2.Normalize(new(-delta.Y, delta.X));
			float aMin = float.PositiveInfinity, bMin = float.PositiveInfinity, aMax = float.NegativeInfinity, bMax = float.NegativeInfinity;
			foreach (var v in a) { float value = Vector2.Dot(v - a[i], axis); aMin = Math.Min(aMin, value); aMax = Math.Max(aMax, value); }
			foreach (var v in b) { float value = Vector2.Dot(v - a[i], axis); bMin = Math.Min(bMin, value); bMax = Math.Max(bMax, value); }
			if (aMax <= bMin || bMax <= aMin) return true;
		}
		return false;
	}
}
