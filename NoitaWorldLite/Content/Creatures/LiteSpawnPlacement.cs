using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using Terraria;

namespace NoitaWorld.Content.Creatures;

internal static class LiteSpawnPlacement
{
	private const int TileSize = 16;
	private static readonly int[] GroundOffsets = [0, -1, -2];
	private static readonly int[] AirOffsets = [-1, -2, -3];
	private static readonly int[] GroupOffsets = [0, -1, 1, -2, 2, -3, 3, -4, 4];
	private static readonly int[] SummonColumns = [-18, 18, -24, 24, -30, 30];
	private static readonly int[] SummonRows = [0, -6, -12, 6];

	private readonly record struct Bounds(float Left, float Top, float Right, float Bottom)
	{
		internal Bounds Union(Bounds other) => new(Math.Min(Left, other.Left), Math.Min(Top, other.Top),
			Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
	}

	internal static bool TryResolvePlacement(LiteSpawnEntry entry, EntityDef def, int tileX, int tileY, bool wet, out Vector2 originWorld)
	{
		originWorld = default;
		if (def == null) return false;
		var kind = Placement(entry, def);
		var box = Envelope(def);
		if (kind is LiteSpawnPlacementKind.WallLeft or LiteSpawnPlacementKind.WallRight)
			return TryWall(box, tileX, tileY, def.ScaleX < 0 ? -1 : 1, out originWorld);
		if (kind == LiteSpawnPlacementKind.Water && !wet) return false;
		if (kind == LiteSpawnPlacementKind.Ground || kind == LiteSpawnPlacementKind.Air) {
			foreach (int dy in kind == LiteSpawnPlacementKind.Ground ? GroundOffsets : AirOffsets)
				if (TryAt(kind, box, tileX, tileY + dy, out originWorld)) return true;
			return false;
		}
		return TryAt(kind, box, tileX, tileY, out originWorld);
	}

	internal static bool TryResolveBossGroupPlacements(LiteSpawnEntry[] members, EntityDef[] defs, int tileX, int tileY, out Vector2[] origins)
	{
		origins = Array.Empty<Vector2>();
		if (members.Length != 4 || defs.Length != 4 || defs.Any(def => def == null)) return false;
		var boxes = defs.Select(Envelope).ToArray();
		var locations = new Vector2[members.Length];
		int[] columns = [
			tileX,
			tileX + Gap(boxes[0], boxes[1]),
			tileX - Gap(boxes[2], boxes[0]),
			tileX + Gap(boxes[0], boxes[1]) + Gap(boxes[1], boxes[3]),
		];
		for (int i = 0; i < members.Length; i++) {
			var kind = Placement(members[i], defs[i]);
			if (kind is not (LiteSpawnPlacementKind.Ground or LiteSpawnPlacementKind.Air) ||
				!GroupOffsets.Any(dy => TryAt(kind, boxes[i], columns[i], tileY + dy, out locations[i]))) return false;
		}
		origins = locations;
		return true;

		static int Gap(Bounds left, Bounds right) => 2 + (int)MathF.Ceiling(Math.Max(
			(left.Right - left.Left + right.Right - right.Left) / 2, left.Right - right.Left) / TileSize);
	}

	internal static bool TryResolveSummonPlacements(LiteSpawnEntry[] members, EntityDef[] defs, Vector2 playerCenter, out Vector2[] origins)
	{
		int centerX = (int)(playerCenter.X / TileSize), centerY = (int)(playerCenter.Y / TileSize);
		foreach (int dx in SummonColumns) {
			foreach (int dy in SummonRows) {
				int x = centerX + dx, y = centerY + dy;
				if (!WorldGen.InWorld(x, y)) continue;
				if (members.Length == 4 && TryResolveBossGroupPlacements(members, defs, x, y, out origins)) return true;
				if (members.Length == 1 && TryResolvePlacement(members[0], defs[0], x, y,
					IsWaterTile(x, y), out var origin)) {
					origins = [origin];
					return true;
				}
			}
		}
		origins = [];
		return false;
	}

	internal static bool HasNearbyWater(Vector2 playerCenter)
	{
		int centerX = (int)(playerCenter.X / TileSize), centerY = (int)(playerCenter.Y / TileSize);
		for (int x = centerX - 30; x <= centerX + 30; x++)
			for (int y = centerY - 12; y <= centerY + 6; y++)
				if (WorldGen.InWorld(x, y) && IsWaterTile(x, y)) return true;
		return false;
	}

	private static bool IsWaterTile(int x, int y) =>
		Main.tile[x, y].LiquidAmount >= 128 && Main.tile[x, y].LiquidType == Terraria.ID.LiquidID.Water;

	private static LiteSpawnPlacementKind Placement(LiteSpawnEntry entry, EntityDef def)
	{
		if (entry.Placement != LiteSpawnPlacementKind.Auto) return entry.Placement;
		if (def.Components.Any(c => c.Type is "FishAIComponent" or "AdvancedFishAIComponent")) return LiteSpawnPlacementKind.Water;
		if (def.Components.Any(c => c.Type is "WormComponent" or "WormAIComponent" or "BossDragonComponent")) return LiteSpawnPlacementKind.Burrow;
		return def.Components.Any(c => c.Type == "GhostComponent" || c.Type == "AnimalAIComponent" && NoitaComponent.ToBool(c.Attr("can_fly")))
			? LiteSpawnPlacementKind.Air : LiteSpawnPlacementKind.Ground;
	}

	private static Bounds Envelope(EntityDef def)
	{
		if (!PhysicsCreature.Accepts(def)) {
			var (left, top, right, bottom) = NoitaCreature.FileHitbox(def, collision: true);
			var (hitLeft, hitTop, hitRight, hitBottom) = NoitaCreature.FileHitbox(def);
			return new Bounds(left, top, right, bottom).Union(new(hitLeft, hitTop, hitRight, hitBottom));
		}

		Bounds? result = null;
		var body2 = def.Components.FirstOrDefault(c => c.Type == "PhysicsBody2Component");
		foreach (var shape in def.Components.Where(c => c.Type == "PhysicsImageShapeComponent" && NoitaComponent.ToBool(c.Attr("_enabled"), true))) {
			if (string.IsNullOrEmpty(shape.Attr("image_file")) || NoitaRuntime.Image(shape.Attr("image_file")) is not { } image) continue;
			bool centered = NoitaComponent.ToBool(shape.Attr("centered"));
			float offsetX = NoitaComponent.ToFloat(shape.Attr("offset_x")), offsetY = NoitaComponent.ToFloat(shape.Attr("offset_y"));
			float x = centered ? -image.Width / 2f : -offsetX;
			float y = centered ? -image.Height / 2f : -offsetY;
			if (body2 != null) {
				x = (centered ? -((image.Width + 1) / 2) : offsetX) - NoitaComponent.ToFloat(body2.Attr("init_offset_x"));
				y = (centered ? -((image.Height + 1) / 2) : offsetY) - NoitaComponent.ToFloat(body2.Attr("init_offset_y"));
			}
			Include(new(x, y, x + image.Width, y + image.Height));
		}
		foreach (var component in def.Components.Where(c => NoitaComponent.ToBool(c.Attr("_enabled"), true))) {
			switch (component.Type) {
				case "HitboxComponent":
					Include(new(Field("aabb_min_x"), Field("aabb_min_y"), Field("aabb_max_x"), Field("aabb_max_y")));
					break;
				case "PhysicsShapeComponent":
					float radiusX = Math.Max(Field("radius_x"), Field("box_w") / 2f);
					float radiusY = Math.Max(Field("radius_y"), Field("box_h") / 2f);
					Include(new(-radiusX, -radiusY, radiusX, radiusY));
					break;
				case "PhysicsBodyComponent":
					float radius = Field("bounding_box_radius");
					Include(new(-radius, -radius, radius, radius));
					break;
			}
			float Field(string name) => NoitaComponent.ToFloat(component.Attr(name));
		}
		return result ?? new Bounds(-8, -8, 8, 8);

		void Include(Bounds bounds)
		{
			if (bounds.Left < bounds.Right && bounds.Top < bounds.Bottom)
				result = result?.Union(bounds) ?? bounds;
		}
	}

	private static bool TryAt(LiteSpawnPlacementKind kind, Bounds box, int x, int y, out Vector2 origin)
	{
		float rowTop = y * TileSize;
		origin = new(x * TileSize + TileSize / 2f,
			kind == LiteSpawnPlacementKind.Ground ? rowTop - box.Bottom * NoitaScale.Px - 1f : rowTop);
		if (!Free(origin, box, kind == LiteSpawnPlacementKind.Water, kind == LiteSpawnPlacementKind.Burrow)) return false;
		if (kind != LiteSpawnPlacementKind.Ground) return true;
		for (int column = TileAt(origin.X, box.Left); column <= LastTileAt(origin.X, box.Right); column++)
			if (Solid(column, y)) return true;
		return false;
	}

	private static bool TryWall(Bounds box, int x, int y, int facing, out Vector2 origin)
	{
		float center = x * TileSize + TileSize / 2f;
		int wall = facing < 0 ? LastTileAt(center, box.Right) + 1 : TileAt(center, box.Left) - 1;
		float backEdge = facing < 0 ? wall * TileSize : (wall + 1) * TileSize;
		origin = new(backEdge - (facing < 0 ? box.Right : box.Left) * NoitaScale.Px + facing, y * TileSize);
		if (!Free(origin, box, water: false, burrow: false)) return false;
		int front = facing < 0 ? TileAt(origin.X, box.Left) - 1 : LastTileAt(origin.X, box.Right) + 1;
		bool supported = false;
		for (int row = TileAt(origin.Y, box.Top); row <= LastTileAt(origin.Y, box.Bottom); row++) {
			supported |= Solid(wall, row);
			if (!WorldGen.InWorld(front, row) || !WorldGen.InWorld(front + facing, row)
				|| Solid(front, row) || Solid(front + facing, row)) return false;
		}
		return supported;
	}

	private static bool Free(Vector2 origin, Bounds box, bool water, bool burrow)
	{
		int left = TileAt(origin.X, box.Left), right = LastTileAt(origin.X, box.Right);
		int top = TileAt(origin.Y, box.Top), bottom = LastTileAt(origin.Y, box.Bottom);
		int margin = burrow ? 10 : 1;
		if (!WorldGen.InWorld(left, top, margin) || !WorldGen.InWorld(right, bottom, margin)) return false;
		if (burrow) return true;
		int submerged = 0;
		for (int x = left; x <= right; x++)
			for (int y = top; y <= bottom; y++) {
				if (Solid(x, y)) return false;
				if (water && Main.tile[x, y].LiquidAmount >= 128) submerged++;
			}
		return !water || submerged * 2 >= (right - left + 1) * (bottom - top + 1);
	}

	private static int TileAt(float origin, float offset) => (int)MathF.Floor((origin + offset * NoitaScale.Px) / TileSize);
	private static int LastTileAt(float origin, float offset) => (int)MathF.Ceiling((origin + offset * NoitaScale.Px) / TileSize) - 1;

	private static bool Solid(int x, int y)
	{
		Tile tile = Main.tile[x, y];
		return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
	}
}
