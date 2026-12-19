using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>The live sprite silhouette committed by native corpse effect 5.</summary>
internal sealed class DeathMaterialStencil
{
	private readonly Dictionary<Point, uint> _cells = new();
	internal bool Empty => _cells.Count == 0;

	internal void Add(SpriteDef sprite, RectAnimation animation, int frame, Vector2 at, Vector2 pivot, Vector2 scale, float angle)
		=> Add(NoitaRuntime.Image(sprite.ImageFile), animation, frame, at, pivot, scale, angle);

	internal void Add(PngImage image, RectAnimation animation, int frame, Vector2 at, Vector2 pivot, Vector2 scale, float angle)
	{
		if (SpriteRagdoll.TryMake(image, animation, frame,
			new(pivot.X, pivot.Y), new(scale.X, scale.Y), out var pixels))
			Add(pixels, at, angle);
	}

	internal void Add(SpriteRagdoll.Pixels pixels, Vector2 at, float angle)
	{
		if (!float.IsFinite(at.X) || !float.IsFinite(at.Y) || !float.IsFinite(angle)) return;
		int width = pixels.Mask.GetLength(0), height = pixels.Mask.GetLength(1);
		float cos = MathF.Cos(angle), sin = MathF.Sin(angle);
		Vector2 across = new(width * cos, width * sin), down = new(-height * sin, height * cos);
		Vector2 first = at - new Vector2(pixels.Pivot.X * cos - pixels.Pivot.Y * sin, pixels.Pivot.X * sin + pixels.Pivot.Y * cos);
		Vector2 min = first + Vector2.Min(Vector2.Zero, across) + Vector2.Min(Vector2.Zero, down);
		Vector2 max = first + Vector2.Max(Vector2.Zero, across) + Vector2.Max(Vector2.Zero, down);
		// The native pass begins the converted raster at the integer destination of the drawable's bounds.
		for (int y = (int)min.Y; y < (int)MathF.Ceiling(max.Y); y++) {
			for (int x = (int)min.X; x < (int)MathF.Ceiling(max.X); x++) {
				float dx = x + .5f - first.X, dy = y + .5f - first.Y;
				int sx = (int)MathF.Floor(dx * cos + dy * sin), sy = (int)MathF.Floor(-dx * sin + dy * cos);
				if ((uint)sx < width && (uint)sy < height && pixels.Mask[sx, sy])
					_cells[new(x, y)] = pixels.Rgba[sy * width + sx];
			}
		}
	}

	internal List<NoitaEntity> Publish(TWorld world, string name, Vector2 velocity, bool preserveArtwork = false)
	{
		var result = new List<NoitaEntity>();
		if (_cells.Count == 0 || MatterSystem.World is not { } cells || Matter.Id(name) is not (> 0 and var material))
			return result;

		Point[] order = _cells.Keys.OrderBy(p => p.Y).ThenBy(p => p.X).ToArray();
		if (!cells.Rules.IsBox2D[material]) {
			// The native pass supplies material IDs, not sprite colours, to Noita's unforced setter.
			foreach (Point p in order)
				if (!BodyCells.TryCell(p.X, p.Y, out _, out _))
					Matter.CreateAt(NoitaScale.ToWorld(p.X, p.Y), material, overGasAndFire: false);
			return result;
		}

		if (PhysicsSystem.World == null) return result;
		var available = order.Where(p => CanPlaceRigidPixel(cells, p)).ToArray();
		if (available.Length == 0) return result;
		int left = available.Min(p => p.X), top = available[0].Y;
		int width = available.Max(p => p.X) - left + 1, height = available[^1].Y - top + 1;
		if ((long)width * height > 4_194_304) return result;
		var mask = new bool[width, height];
		var colours = new uint[mask.Length];
		foreach (Point p in available) {
			int x = p.X - left, y = p.Y - top;
			mask[x, y] = true;
			colours[y * width + x] = preserveArtwork ? _cells[p] : MatterRenderer.CellColor(material, p.X, p.Y);
			if (cells.Get(p.X, p.Y) != 0 && cells.Set(p.X, p.Y, 0))
				Matter.CellsTouched++;
		}
		var entity = world.Register(new NoitaEntity { X = left, Y = top });
		TerrainProtection.Inherit(entity, TerrainProtection.Source);
		var body = new FallingGround(mask, colours, NormalImageSurface.Plain(colours.Length)) {
			Material = name, Velocity = velocity, Origin = CellOrigin.Flags, IsCorpse = preserveArtwork,
			InitialType = cells.Rules.Defs[material].F("solid_static_type") > 0 ? BodyType.Static : BodyType.Dynamic,
		};
		world.AddComponent(entity, body);
		world.Activate(entity);
		if (body.Body is { } rigid) {
			float spin = world.RollEngineUnit() * 8f - 4f;
			if (rigid.Type() == BodyType.Dynamic) rigid.SetAngularVelocity(spin);
			result.Add(entity);
		}
		return result;
	}

	private static bool CanPlaceRigidPixel(CellWorld cells, Point position)
	{
		int x = position.X, y = position.Y;
		if (!cells.InBounds(x, y) || cells.IsExternalSolid(x, y) || BodyCells.TryCell(x, y, out _, out _))
			return false;
		int tileX = x / WorldScale.NoitaPixelsPerTile, tileY = y / WorldScale.NoitaPixelsPerTile;
		bool coversTerrain = Main.tile[tileX, tileY].HasTile || cells.Get(x, y) != 0;
		return !coversTerrain || TerrainProtection.CanDamageTile(tileX, tileY);
	}
}
