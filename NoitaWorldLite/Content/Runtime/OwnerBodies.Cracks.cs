using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using NVec = System.Numerics.Vector2;

namespace NoitaWorld.Content.Runtime;

internal sealed partial class OwnerBodies
{
	internal bool HasCrackMaterial(Body body) => TryBody(body, out var owner) && !owner.Hosted &&
		owner.Images.Any(image => image.ImpactMaterial > 0 && _cells.Rules.Crackable[image.ImpactMaterial]);

	private bool FindCrack(int x, int y, out Placed found)
	{
		Require(new Vector2(x + .5f, y + .5f) * NoitaScale.Px, new Vector2(x + .5f, y + .5f) * NoitaScale.Px);
		EnsurePlacement();
		var centre = new NVec(x + .5f, y + .5f) / PhysicsWorld.PxPerMeter;
		foreach (var body in Physics.OwnedBodies) {
			if (!_byBody.TryGetValue(body, out var owner) || owner.Hosted) continue;
			var local = body.GetLocalPoint(centre) * PhysicsWorld.PxPerMeter;
			for (int layer = 0; layer < owner.Images.Count; layer++) {
				var image = owner.Images[layer];
				int ix = (int)MathF.Floor(local.X + image.Pivot.X), iy = (int)MathF.Floor(local.Y + image.Pivot.Y);
				int width = image.Mask.GetLength(0);
				if ((uint)ix >= width || (uint)iy >= image.Mask.GetLength(1) || !image.Mask[ix, iy]) continue;
				int index = iy * width + ix;
				if (image.Pixels[index] is not { Removed: false, Material: > 0 } cell || !_cells.Rules.Crackable[cell.Material]) continue;
				found = new(owner, image, layer, index);
				return true;
			}
		}
		found = default; return false;
	}

	internal bool CrackAt(int x, int y)
	{
		if (!FindCrack(x, y, out var p)) return false;
		if (CastIslandReplica.Mutation(Physics, p.Owner.Body, 7u) is not { } key) return true;
		p.Image.Crack(p.Index, key);
		Note(p.Owner, new(key, _world.Frame, p.Owner.BodyId, default, null, false, p.Layer, p.Index, Crack: true));
		return true;
	}

	internal bool BreakCrackedAt(int x, int y)
	{
		if (!FindCrack(x, y, out var p)) return false;
		var m = p.Owner;
		CastEventKey? source = null;
		for (int layer = 0; layer < m.Images.Count; layer++) {
			var image = m.Images[layer]; bool lost = false;
			for (int i = 0; i < image.Pixels.Length; i++) {
				if (!image.Cracked(i)) continue;
				source ??= CastIslandReplica.Mutation(Physics, m.Body, 8u);
				if (source is not { } key) return true;
				image.ReadCrack(i, key);
				int width = image.Mask.GetLength(0);
				var cell = image.Pixels[i];
				BodyDamage.EmitCrackPixel(m.Body, image.Pivot, i % width, i / width, cell.Colour, cell.Material,
					Particles.GridMaterialLook(_cells.Rules.Table.Name(cell.Material)).authoredGlow, _world);
				Remove(layer, i, key); lost = true;
			}
			if (!lost || image.StainMaterial == 0 || !_cells.Rules.Defs[image.StainMaterial].B("solid_on_break_explode")) continue;
			using var shatter = new CastEvents.Scope(source);
			for (int mLayer = 0; mLayer < m.Images.Count; mLayer++) {
				var part = m.Images[mLayer];
				var cells = new List<(int, int)>();
				for (int i = 0; i < part.Pixels.Length; i++)
					if (part.Pixels[i] is { Removed: false }) cells.Add(Remove(mLayer, i, source.Value));
				Matter.Place(cells, _cells.Rules.SolidBreakTo[part.StainMaterial]);
			}
			break;
		}
		if (source != null) CommitCuts();
		return true;

		(int, int) Remove(int layer, int i, CastEventKey key)
		{
			var image = m.Images[layer]; int width = image.Mask.GetLength(0);
			var at = BodyDamage.WorldPixel(m.Body, i % width, i / width, image.Pivot);
			int gx = (int)MathF.Floor(at.X), gy = (int)MathF.Floor(at.Y);
			var cell = image.Pixels[i]; cell.Removed = true;
			m.CutSource ??= key; m.CutImages.Add(image); _reshape.Add(m); _layoutDirty = true;
			image.Refresh(i);
			Note(m, new(key, _world.Frame, m.BodyId, default, null, false, layer, i, cell.PixelHp, cell.Colour,
				cell.Material, cell.ConvertTo, true, gx, gy));
			return (gx, gy);
		}
	}
}
