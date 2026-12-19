using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

internal static class NaturalCavePotionReplay
{
	internal const string Script = "data/scripts/items/potion.lua";
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;
	private const int Pixels = WorldScale.NoitaPixelsPerTile;
	private static NaturalCavePotions.Body1Layout _layout;

	internal static NaturalCavePotions.Body1Layout Layout() => _layout ??= NaturalCavePotions.LoadLayout();

	internal static void TryActivate(TWorld world, int index, NoitaSpawns.Stored call)
	{
		string material = NaturalCavePotions.Material(call.Size);
		var support = new Point(call.TileX, call.TileY);
		var layout = Layout();
		if (call.Identity == Guid.Empty || material == null || Matter.Id(material) == 0 || layout == null ||
			NoitaSpawns.Name(call.Function) != NaturalCavePotions.Bottle || !WorldGen.InWorld(support.X, support.Y, ActivationMargin) ||
			!WithinReplayRange(support) || NaturalPotionClaims.Find(call.Identity) != null)
			return;
		if (CheckExisting(world, index, call, NaturalCavePotions.Bottle)) return;
		Rectangle upright = layout.At(support);
		if (!FitsShelf(support, upright) || !NaturalCavePotions.Supported(upright, support.Y) ||
			!ClearOfStructures(upright, 3 * WorldScale.TileWorldPixels) || !DryNearby(support, 1) || Occupied(world, call.Identity, upright))
			return;

		var physics = PhysicsSystem.World;
		int floor = support.Y * Pixels;
		if (!ShelfReady(physics, upright, floor)) {
			physics.RequestNativeShelf(new(upright.Left / Scale - 1, floor - 1),
				new((upright.Right + Scale - 1) / Scale + 1, floor + 1));
			return;
		}

		Vector2 at = layout.LoadPoint(support);
		if (!NoitaSpawnReplay.CanLoadWorldThing(NaturalCavePotions.Bottle, at.X, at.Y)) return;
		var bottle = NoitaSpawnReplay.LoadWorldThing(NaturalCavePotions.Bottle, at.X, at.Y, identity: call.Identity,
			markWorldBorn: false, prepare: entity => {
				world.AddComponent(entity, world.Factory.CreateComponent("VariableStorageComponent", new Dictionary<string, string> {
					["name"] = "potion_material", ["value_string"] = material,
				}));
			});
		if (bottle == null) return;
		PhysicsBodyBehaviour body = bottle.First<PhysicsBodyBehaviour>();
		if (body != null) TWorld.SafeCall(body, body.EnsureBody1Built);
		if (!bottle.Alive || body?.OwnedBody?.GetFixtureList() == null || !Filled(bottle, material)) {
			world.Unload(bottle);
			return;
		}
		NoitaPersistence.MarkWorldBorn(bottle);
		TerrainProtection.MarkEnvironment(bottle);
		NoitaSpawns.Calls[index] = call with { Done = true };
		NoitaSpawnReplay.Replayed++;
	}

	internal static bool Filled(NoitaEntity bottle, string material) =>
		bottle.First("MaterialSuckerComponent", includeDisabled: true)?.I("barrel_size") == 1000 &&
		bottle.First<MaterialInventoryBehaviour>() is { } inv && inv.Total() == 1000 &&
		inv.Objects.TryGetValue("count_per_material_type", out var bag) &&
		bag.Count(pair => NoitaComponent.ToFloat(pair.Value, 0) > 0) == 1 &&
		NoitaComponent.ToFloat(bag.GetValueOrDefault(material), 0) == 1000;

	internal static bool ShelfReady(PhysicsWorld physics, Rectangle box, int floor)
	{
		if (physics == null) return false;
		int start = box.Left / Scale, end = (box.Right + Scale - 1) / Scale;
		int cy = floor >> CellChunk.Bits;
		for (int cx = start >> CellChunk.Bits; cx <= (end - 1) >> CellChunk.Bits; cx++) {
			var terrain = physics.ReadTerrain(cx, cy);
			if (terrain.BuiltAt == null || terrain.SolidVersion == null) return false;
			int offset = cx << CellChunk.Bits;
			int y = floor & CellChunk.Mask;
			var above = physics.ReadSegments(cx, cy).Where(edge => edge.y0 == y && edge.y1 == y && edge.x0 < edge.x1).ToArray();
			for (int x = Math.Max(start, offset); x < Math.Min(end, offset + CellChunk.Size); x++)
				if (!above.Any(edge => edge.x0 <= x - offset && edge.x1 >= x + 1 - offset)) return false;
		}
		return true;
	}
}
