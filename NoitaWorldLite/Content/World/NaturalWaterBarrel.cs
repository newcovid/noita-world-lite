using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Box2D.NetStandard.Numerics;
using Terraria.ModLoader.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.World;

/// <summary>The current world's published natural water barrels.</summary>
internal static class NaturalWaterBarrel
{
	private const double InitialHp = 0.3;
	private const int Capacity = 750;
	private readonly record struct Owned(NoitaEntity Entity, int Registration);
	private static readonly Dictionary<Guid, Owned> Owners = new();
	private static readonly List<Body> LiveBodies = new();
	private static Guid _worldId;
	private static readonly HashSet<Guid> ReportedStashes = new();

	internal static void Clear()
	{
		Owners.Clear();
		LiveBodies.Clear();
		_worldId = Guid.Empty;
		ReportedStashes.Clear();
		NaturalBarrelGround.Clear();
	}

	internal static bool IsOwned(NoitaEntity entity)
	{
		if (entity == null || !Authority.Write() || Main.ActiveWorldFileData?.UniqueId != _worldId ||
			!Owners.TryGetValue(entity.PersistentId, out var owned) || !ReferenceEquals(entity, owned.Entity))
			return false;
		return MatchesOwner(entity, entity.PersistentId, TWorld.Instance) &&
			NoitaPersistence.IsWorldBorn(entity) &&
			(uint)owned.Registration < (uint)NoitaSpawns.Calls.Count &&
			NoitaSpawns.Calls[owned.Registration] is { Done: true } record && record.Identity == entity.PersistentId;
	}

	internal static IReadOnlyList<Body> GroundContactBodies()
	{
		LiveBodies.Clear();
		if (Owners.Count == 0)
			return LiveBodies;
		foreach (var (id, owned) in Owners.ToArray()) {
			if (!owned.Entity.Alive || !IsOwned(owned.Entity)) {
				Owners.Remove(id);
				continue;
			}
			if (owned.Entity.First<PhysicsBodyBehaviour>() is { TypeName: "PhysicsBody2Component", OwnedBody: { } body })
				LiveBodies.Add(body);
		}
		return LiveBodies;
	}

	internal static bool HandlesStash(in NoitaSpawns.Stored call)
	{
		if (!NoitaSpawns.IsStash(call) || NoitaSpawns.Name(call.Function) != WarmBarrelSites.File)
			return false;
		if (call.Prop != null)
			return true;
		Guid identity = call.Identity;
		return NoitaSpawns.Calls.Any(row => NoitaSpawns.IsWarmBarrel(row) && row.Identity == identity);
	}

	internal static void TryActivate(TWorld world, int index, in NoitaSpawns.Stored call)
	{
		if (!IsPending(world, index, call) || !NoitaRuntime.Available || !WorldGen.InWorld(call.TileX, call.TileY, 4))
			return;
		if (HandlesStash(call)) {
			Restore(world, index, call);
			return;
		}
		if (!ValidRegistration(call) || !WorldGen.InWorld(call.TileX, call.TileY, NaturalFloorProps.MapMargin) ||
			Registration(call.Identity, done: false) != index || HasExisting(world, call.Identity) ||
			OutstandingStashes(call.Identity) != 0)
			return;
		var definition = NoitaRuntime.Factory.Xml.Load(WarmBarrelSites.File);
		if (definition == null || NaturalFloorBody.Load(definition) is not { Width: 11, Height: 12 } layout)
			return;
		Point support = new(call.TileX, call.TileY);
		var (at, bounds) = layout.Describe(support);
		if (!WarmBarrelSites.FitsCurrentShelf(support, bounds) || !FreeToPlace(world, bounds, support, null, call.Identity) ||
			!NoitaSpawnReplay.CanLoadWorldThing(WarmBarrelSites.File, at.X, at.Y))
			return;

		var candidate = NoitaSpawnReplay.LoadWorldThing(WarmBarrelSites.File, at.X, at.Y,
			identity: call.Identity, markWorldBorn: false);
		if (candidate == null)
			return;
		try {
			if (!IsPending(world, index, call) || !Prepare(world, call.Identity, candidate, InitialHp, Capacity, out var actual, out var body) ||
				!WarmBarrelSites.FitsCurrentShelf(support, actual) || !FreeToPlace(world, actual, support, body, call.Identity))
				return;
			Publish(candidate, index, index, call);
			NoitaSpawnReplay.Replayed++;
		}
		finally {
			if (!NoitaPersistence.IsWorldBorn(candidate))
				world.Unload(candidate);
		}
	}

	private static void Restore(TWorld world, int index, in NoitaSpawns.Stored call)
	{
		int record = Registration(call.Identity, done: true);
		Point savedPosition = new(call.TileX, call.TileY);
		if (record < 0 || OutstandingStashes(call.Identity) != 1 || call.Body == null || call.Inventory != null ||
			call.Prop is not { } prop || !prop.ContainsKey("amounts") || !prop.ContainsKey("hp") || !prop.ContainsKey("punctures") || !TryReadPose(prop, out var pose)) {
			ReportStash(call.Identity);
			return;
		}
		var bag = prop.GetCompound("amounts");
		double water = bag.ContainsKey("water") ? NoitaComponent.ToFloat(bag["water"], -1) : bag.Count == 0 ? 0 : -1;
		double hp = prop.GetDouble("hp");
		if (bag.Count > 1 || water is < 0 or > Capacity || !double.IsFinite(water) || Math.Truncate(water) != water ||
			hp <= 0 || hp > InitialHp + .0001 || !double.IsFinite(hp)) {
			ReportStash(call.Identity);
			return;
		}
		if (HasExisting(world, call.Identity) || !NaturalFloorProps.WithinReplayRange(savedPosition) ||
			!NoitaSpawnReplay.CanLoadWorldThing(WarmBarrelSites.File, call.X, call.Y))
			return;
		var candidate = NoitaSpawnReplay.LoadWorldThing(WarmBarrelSites.File, call.X, call.Y, call.Size,
			call.Body, call.Stains, null, call.Identity, prop, markWorldBorn: false, precisePose: pose);
		if (candidate == null)
			return;
		try {
			if (!IsPending(world, index, call) || Registration(call.Identity, done: true) != record ||
				!Prepare(world, call.Identity, candidate, hp, (int)water, out var actual, out var body) ||
				body.GetPositionPrecise() != pose.Position || body.GetAngle() != pose.Angle ||
				!FreeToPlace(world, actual, savedPosition, body, call.Identity, prop))
				return;
			Publish(candidate, index, record, call);
			NoitaPersistence.RestoredEntities++;
		}
		finally {
			if (!NoitaPersistence.IsWorldBorn(candidate))
				world.Unload(candidate);
		}
	}

	// Only a validated same-world stash asks Body2 to restore an exact world position.
	private static bool TryReadPose(TagCompound prop, out Body2StashPose pose)
	{
		pose = default;
		if (!prop.TryGet("body2Pose", out TagCompound tag) ||
			!tag.TryGet("metresX", out double x) || !tag.TryGet("metresY", out double y) ||
			!tag.TryGet("angle", out float angle) || !double.IsFinite(x) || !double.IsFinite(y) || !float.IsFinite(angle))
			return false;
		var position = new Vector2d(x, y);
		var pixel = PhysicsWorld.ToPixelsPrecise(position);
		const int scale = WorldScale.NoitaPixelsPerTile;
		if (!(pixel.X >= 0 && pixel.X < Main.maxTilesX * scale && pixel.Y >= 0 && pixel.Y < Main.maxTilesY * scale))
			return false;
		pose = new(position, angle);
		return true;
	}

	private static bool IsPending(TWorld world, int index, in NoitaSpawns.Stored call) =>
		Authority.Write() && ReferenceEquals(TWorld.Instance, world) && PhysicsSystem.World != null && MatterSystem.World != null &&
		(uint)index < (uint)NoitaSpawns.Calls.Count && NoitaSpawns.Calls[index].Equals(call) && !call.Done;

	private static bool ValidRegistration(in NoitaSpawns.Stored call)
	{
		Guid id = Main.ActiveWorldFileData?.UniqueId ?? Guid.Empty;
		return id != Guid.Empty && NoitaSpawns.IsWarmBarrel(call) && NoitaSpawns.Name(call.Function) == WarmBarrelSites.File &&
			call.Dx == 0 && call.Dy == 0 && call.Identity == NoitaWorld.Core.Entities.SpawnIdentity.Derive(id, WarmBarrelSites.File, call.X, call.Y);
	}

	private static int Registration(Guid identity, bool done)
	{
		int found = -1;
		for (int i = 0; i < NoitaSpawns.Calls.Count; i++) {
			var row = NoitaSpawns.Calls[i];
			if (!NoitaSpawns.IsWarmBarrel(row) || row.Identity != identity) continue;
			if (found >= 0 || row.Done != done || !ValidRegistration(row))
				return -1;
			found = i;
		}
		return found;
	}

	private static int OutstandingStashes(Guid identity) => NoitaSpawns.Calls.Count(row =>
		!row.Done && row.Identity == identity && NoitaSpawns.IsStash(row));

	private static bool HasExisting(TWorld world, Guid id) => world.Live.Any(e => e.Alive && e.PersistentId == id);

	private static bool MatchesOwner(NoitaEntity entity, Guid id, TWorld world) =>
		world != null && entity is { FilePath: WarmBarrelSites.File, Parent: null, Host: null } &&
		entity.World == world && entity.PersistentId == id && !world.HasBossOwner(entity);

	private static void Publish(NoitaEntity entity, int consumed, int record, in NoitaSpawns.Stored call)
	{
		NoitaPersistence.MarkWorldBorn(entity);
		TerrainProtection.MarkEnvironment(entity);
		NoitaSpawns.Calls[consumed] = call with { Done = true, Body = null, Prop = null, Inventory = null, Stains = null };
		_worldId = Main.ActiveWorldFileData.UniqueId;
		Owners[entity.PersistentId] = new(entity, record);
	}

	private static void ReportStash(Guid id)
	{
		if (!ReportedStashes.Add(id))
			return;
		NoitaWorldMod.Instance?.Logger.Warn("The saved natural water barrel has no unique, valid owner and remains pending.");
	}

	private static bool Prepare(TWorld world, Guid id, NoitaEntity candidate, double hp, int water,
		out Rectangle bounds, out Body body)
	{
		var root = candidate.First<PhysicsBodyBehaviour>();
		if (root != null)
			TWorld.SafeCall(root, root.PrepareForScripts);
		body = root?.OwnedBody;
		if (!candidate.Alive || !MatchesOwner(candidate, id, world) || root?.TypeName != "PhysicsBody2Component" ||
			!BoundsOf(body, out bounds) || candidate.First<MortalBehaviour>() is not { Dead: false } mortal ||
			Math.Abs(mortal.PreciseHp - hp) > .0001) {
			bounds = default;
			return false;
		}
		var inventories = candidate.Components.OfType<MaterialInventoryBehaviour>().Where(item => item.Enabled).ToArray();
		return inventories is [var stock] && stock.Total() == water &&
			stock.Objects.TryGetValue("count_per_material_type", out var bag) && (bag.Count == 0 && water == 0 ||
				bag.Count == 1 && bag.TryGetValue("water", out var amount) && NoitaComponent.ToFloat(amount, -1) == water);
	}

	private static bool BoundsOf(Body body, out Rectangle bounds)
	{
		bounds = default;
		if (body == null)
			return false;
		const int scale = WorldScale.WorldPixelsPerNoitaPixel;
		double left = double.PositiveInfinity, top = double.PositiveInfinity;
		double right = double.NegativeInfinity, bottom = double.NegativeInfinity;
		for (var f = body.GetFixtureList(); f != null; f = f.GetNext()) {
			if (f.Shape is not PolygonShape polygon)
				return false;
			foreach (var vertex in polygon.GetVerticesPrecise()) {
				var p = body.GetWorldPointPrecise(vertex);
				var pixel = PhysicsWorld.ToPixelsPrecise(p);
				double x = pixel.X * scale, y = pixel.Y * scale;
				left = Math.Min(left, x); top = Math.Min(top, y);
				right = Math.Max(right, x); bottom = Math.Max(bottom, y);
			}
		}
		if (!double.IsFinite(left + top + right + bottom) || right <= left || bottom <= top)
			return false;
		int x0 = (int)Math.Floor(SnapInteger(left));
		int y0 = (int)Math.Floor(SnapInteger(top));
		bounds = new(x0, y0, (int)Math.Ceiling(SnapInteger(right)) - x0, (int)Math.Ceiling(SnapInteger(bottom)) - y0);
		return bounds.Width > 0 && bounds.Height > 0;
	}

	// Ignore floating-point representation error at a pixel boundary, not overlap by the real shape.
	private static double SnapInteger(double position)
	{
		double integer = Math.Round(position);
		double ulp = Math.BitIncrement(integer) - integer;
		return Math.Abs(position - integer) <= 4 * ulp ? integer : position;
	}

	private static bool FreeToPlace(TWorld world, Rectangle box, Point from, Body self, Guid ownId, TagCompound restored = null)
	{
		const int tile = WorldScale.TileWorldPixels;
		const int cell = WorldScale.WorldPixelsPerNoitaPixel;
		if (!NaturalFloorProps.WithinReplayRange(from) || !WorldGen.InWorld(box.Left / tile, box.Top / tile, 4) ||
			!WorldGen.InWorld((box.Right - 1) / tile, (box.Bottom - 1) / tile, 4))
			return false;
		foreach (var player in Main.ActivePlayers)
			if (!player.dead && !player.ghost && player.Hitbox.Intersects(box)) return false;
		foreach (var npc in Main.ActiveNPCs)
			if (npc.Hitbox.Intersects(box)) return false;
		int x0 = box.Left / cell, y0 = box.Top / cell, x1 = (box.Right - 1) / cell, y1 = (box.Bottom - 1) / cell;
		foreach (var other in PhysicsSystem.World.BoxesNear(x0, y0, x1 + 1, y1 + 1))
			if (other.body != self) return false;
		if (restored != null) {
			if (!NaturalBarrelGround.ClearToRestore(self, box, restored))
				return false;
		}
		else {
			for (int y = y0; y <= y1; y++)
				for (int x = x0; x <= x1; x++)
					if (MatterSystem.World.Occupied(x, y)) return false;
		}
		foreach (var piece in NoitaPersistence.Pieces)
			if (BodyKeep.UnbuiltOverlaps(piece, box)) return false;
		foreach (var row in NoitaSpawns.Calls)
			if (!row.Done && row.Identity != ownId && NoitaSpawns.IsStash(row) &&
				BodyKeep.UnbuiltOverlaps(row.Body, row.X + row.Dx, row.Y + row.Dy, box))
				return false;
		foreach (var other in world.Live)
			if (other.Alive && other.PersistentId != ownId && other.First<PhysicsBodyBehaviour>() is { OwnedBody: null } &&
				BodyKeep.UnbuiltOverlaps(other, box))
				return false;
		return true;
	}
}
