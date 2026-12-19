using System;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>Validates and registers natural Noita potion bottles across ordinary worlds.</summary>
public sealed class NaturalCavePotions : ModSystem
{
	internal const string Bottle = NaturalPropCatalog.PotionFile;
	internal const string Kind = "@cave_potion";
	private const string Init = "data/scripts/items/potion.lua";
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Pixels = WorldScale.NoitaPixelsPerTile;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;
	private static Body1Layout _layout;

	public override void ClearWorld() => _layout = null;
	public override void OnWorldUnload() => ClearWorld();

	internal static string Material(int code) => NaturalPotionCatalog.Material(code);

	internal static Body1Layout Layout() => _layout ??= LoadLayout();

	internal static bool FitsAt(Point support, out Rectangle upright)
	{
		upright = default;
		if (Layout() is not { } layout)
			return false;
		upright = layout.At(support);
		return FitsShelf(support, upright) && Supported(upright, support.Y) &&
			ClearTiles(new Rectangle(upright.X, upright.Y - Tile, upright.Width, Tile)) && DryNearby(support, 1);
	}

	internal static bool RegisterAt(WorldFileData data, Point support, NaturalBiome biome, NaturalDepthBand depth,
		bool checkStructures = true, int forcedMaterialCode = 0)
	{
		if (data == null || data.UniqueId == Guid.Empty || !FitsAt(support, out var upright))
			return false;
		if (checkStructures && !ClearOfStructures(upright, 3 * Tile))
			return false;
		bool nightmare = Difficulty.Mode == NoitaDifficultyMode.Nightmare;
		bool Allowed(string mat) => Matter.Id(mat) != 0 && DifficultyAcquisitionScripts.CanAcquireFlaskMaterial(mat, nightmare);
		int code = forcedMaterialCode > 0 && Material(forcedMaterialCode) is { } forced && Allowed(forced)
			? forcedMaterialCode
			: NaturalPotionCatalog.ChooseCode(data.Seed, support.X, support.Y, biome, depth, Allowed);
		if (code <= 0 || Material(code) is not { } matName || !Allowed(matName))
			return false;
		if (!WorldPotionCustody.Readable && !WorldPotionCustody.Initialize(data))
			return false;
		int x = support.X * Pixels + Pixels / 2;
		int y = support.Y * Pixels;
		Guid identity = SpawnIdentity.Derive(data.UniqueId, Bottle, x, y);
		NoitaSpawns.AddCavePotion(x, y, identity, code);
		return true;
	}

	internal static bool Supported(Rectangle occupied, int floor) =>
		SupportedBy(occupied, floor, IsNaturalFloorSupport);

	internal static Body1Layout LoadLayout()
	{
		var factory = NoitaRuntime.Factory;
		if (factory?.Xml.Load(Bottle) is not { } definition || NoitaRuntime.Vfs?.Exists(Init) != true)
			return null;
		var bodies = definition.Components.Where(c => c.Type == "PhysicsBodyComponent").ToArray();
		var shapes = definition.Components.Where(c => c.Type == "PhysicsImageShapeComponent").ToArray();
		var init = definition.Components.FirstOrDefault(c => c.Type == "LuaComponent" && c.Attr("script_source_file") == Init);
		var sucker = definition.Components.FirstOrDefault(c => c.Type == "MaterialSuckerComponent");
		if (bodies.Length != 1 || shapes.Length != 1 || init == null ||
			!NoitaComponent.ToBool(init.Attr("call_init_function")) || !NoitaComponent.ToBool(init.Attr("execute_on_added")) ||
			!NoitaComponent.ToBool(init.Attr("remove_after_executed")) || sucker?.Attr("barrel_size") != "1000" ||
			!definition.Components.Any(c => c.Type == "MaterialInventoryComponent") ||
			!definition.Components.Any(c => c.Type == "ItemComponent"))
			return null;

		var body = factory.CreateComponent(bodies[0], dataOnly: true);
		var shape = factory.CreateComponent(shapes[0], dataOnly: true);
		bool[,] mask = PhysicsBodyBehaviour.MaskOf(shape.S("image_file"));
		if (mask == null || body.I("uid") != shape.I("body_id") || shape.B("is_circle"))
			return null;

		// The native Body1 initializer applies this image-origin quantization before building its fixture.
		var reference = new Vector2(256);
		Vector2 pivot = PhysicsBodyBehaviour.Pivot(shape, mask.GetLength(0), mask.GetLength(1), false);
		Vector2 at = PhysicsBodyBehaviour.Body1Position(reference, pivot, false);
		var scene = new PhysicsWorld(null);
		Body fixtureBody = scene.CreateBody(mask, pivot.X, pivot.Y, at.X, at.Y, 0, BodyType.Dynamic);
		Vector2 minimum = new(float.PositiveInfinity), maximum = new(float.NegativeInfinity);
		int count = 0;
		for (var fixture = fixtureBody.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
			if (fixture.Shape is not PolygonShape polygon)
				return null;
			count++;
			foreach (var vertex in polygon.GetVerticesPrecise()) {
				var world = PhysicsWorld.ToPixelsPrecise(fixtureBody.GetWorldPointPrecise(vertex));
				var local = new Vector2((float)(world.X - reference.X), (float)(world.Y - reference.Y)) * Scale;
				minimum = Vector2.Min(minimum, local);
				maximum = Vector2.Max(maximum, local);
			}
		}
		if (!(minimum.X < maximum.X && minimum.Y < maximum.Y))
			return null;
		return new Body1Layout(minimum, maximum, count, shape.S("image_file"), body.I("uid"));
	}

	internal sealed record Body1Layout(Vector2 Minimum, Vector2 Maximum, int Fixtures, string Image, int Uid)
	{
		internal Vector2 LoadPoint(Point support)
		{
			float bottom = (float)Math.Round(Maximum.Y / Scale, 5);
			return new(support.X * Pixels + Pixels / 2, support.Y * Pixels - MathF.Ceiling(bottom) - 1);
		}

		internal Rectangle At(Point support)
		{
			Vector2 at = LoadPoint(support) * Scale;
			int left = (int)Math.Floor(at.X + Minimum.X), top = (int)Math.Floor(at.Y + Minimum.Y);
			int right = (int)Math.Ceiling(at.X + Maximum.X), bottom = (int)Math.Ceiling(at.Y + Maximum.Y);
			return new Rectangle(left, top, right - left, bottom - top);
		}
	}
}
