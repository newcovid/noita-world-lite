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
	internal static bool TryResolvePlacement(LiteSpawnEntry entry, EntityDef def, int tileX, int tileY, bool wet,
		out Vector2 originWorld, bool allowWaterless = false, bool allowPlatformSupport = true)
	{
		originWorld = default;
		if (def == null) return false;
		var kind = Placement(entry, def);
		var box = Envelope(def);
		int facing = def.ScaleX < 0 ? -1 : 1;
		if (!SummonPlacementRules.TryResolvePlacement(kind, box, facing, tileX, tileY, wet,
			WorldGen.InWorld, Solid, SupportsStanding, HasLiquid, out var resolved,
			allowWaterless, allowPlatformSupport))
			return false;
		originWorld = new Vector2(resolved.X, resolved.Y);
		return true;
	}

	internal static bool TryResolveBossGroupPlacements(LiteSpawnEntry[] members, EntityDef[] defs, int tileX, int tileY,
		out Vector2[] origins, bool allowPlatformSupport = false)
	{
		origins = Array.Empty<Vector2>();
		if (members.Length != 4 || defs.Length != 4 || defs.Any(def => def == null)) return false;
		var kinds = new LiteSpawnPlacementKind[4];
		var boxes = new SummonPlacementRules.EnvelopeBounds[4];
		for (int i = 0; i < 4; i++) {
			kinds[i] = Placement(members[i], defs[i]);
			boxes[i] = Envelope(defs[i]);
		}
		if (!SummonPlacementRules.TryResolveBossGroupPlacements(kinds, boxes, tileX, tileY,
			WorldGen.InWorld, Solid, SupportsStanding, HasLiquid, out var resolved, allowPlatformSupport))
			return false;
		origins = resolved.Select(v => new Vector2(v.X, v.Y)).ToArray();
		return true;
	}

	internal static bool TryResolveSummonPlacements(LiteSpawnEntry[] members, EntityDef[] defs,
		Vector2 playerCenter, Rectangle playerHitbox, int playerDirection, out Vector2[] origins)
	{
		origins = Array.Empty<Vector2>();
		if (members == null || defs == null || members.Length == 0 || defs.Length != members.Length ||
			defs.Any(def => def == null))
			return false;
		var kinds = new LiteSpawnPlacementKind[members.Length];
		var boxes = new SummonPlacementRules.EnvelopeBounds[members.Length];
		var facings = new int[members.Length];
		for (int i = 0; i < members.Length; i++) {
			kinds[i] = Placement(members[i], defs[i]);
			boxes[i] = Envelope(defs[i]);
			facings[i] = defs[i].ScaleX < 0 ? -1 : 1;
		}
		var hitboxRect = new SummonPlacementRules.WorldRect(
			playerHitbox.Left, playerHitbox.Top, playerHitbox.Right, playerHitbox.Bottom);
		if (!SummonPlacementRules.TryResolveSummonPlacements(
			kinds, boxes, facings,
			new System.Numerics.Vector2(playerCenter.X, playerCenter.Y),
			hitboxRect, playerDirection, Main.maxTilesX, Main.maxTilesY,
			WorldGen.InWorld, Solid, SupportsStanding, HasLiquid, out var resolved))
			return false;
		origins = resolved.Select(v => new Vector2(v.X, v.Y)).ToArray();
		return true;
	}

	private static LiteSpawnPlacementKind Placement(LiteSpawnEntry entry, EntityDef def)
	{
		if (entry.Placement != LiteSpawnPlacementKind.Auto) return entry.Placement;
		if (def.Components.Any(c => c.Type is "FishAIComponent" or "AdvancedFishAIComponent")) return LiteSpawnPlacementKind.Water;
		if (def.Components.Any(c => c.Type is "WormComponent" or "WormAIComponent" or "BossDragonComponent")) return LiteSpawnPlacementKind.Burrow;
		return def.Components.Any(c => c.Type == "GhostComponent" || c.Type == "AnimalAIComponent" && NoitaComponent.ToBool(c.Attr("can_fly")))
			? LiteSpawnPlacementKind.Air : LiteSpawnPlacementKind.Ground;
	}

	private static SummonPlacementRules.EnvelopeBounds Envelope(EntityDef def)
	{
		if (!PhysicsCreature.Accepts(def)) {
			var (left, top, right, bottom) = NoitaCreature.FileHitbox(def, collision: true);
			var (hitLeft, hitTop, hitRight, hitBottom) = NoitaCreature.FileHitbox(def);
			return new SummonPlacementRules.EnvelopeBounds(left, top, right, bottom)
				.Union(new SummonPlacementRules.EnvelopeBounds(hitLeft, hitTop, hitRight, hitBottom));
		}

		SummonPlacementRules.EnvelopeBounds? result = null;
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
		return result ?? new SummonPlacementRules.EnvelopeBounds(-8, -8, 8, 8);

		void Include(SummonPlacementRules.EnvelopeBounds bounds)
		{
			if (bounds.Left < bounds.Right && bounds.Top < bounds.Bottom)
				result = result?.Union(bounds) ?? bounds;
		}
	}

	private static bool Solid(int x, int y)
	{
		Tile tile = Main.tile[x, y];
		return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
	}

	private static bool SupportsStanding(int x, int y)
	{
		Tile tile = Main.tile[x, y];
		return tile.HasUnactuatedTile && (Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]);
	}

	private static bool HasLiquid(int x, int y) => Main.tile[x, y].LiquidAmount >= 128;
}
