using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.World;

internal static class ElectricBoxSites
{
	internal const string File = "data/entities/props/physics_trap_electricity_enabled.xml";
	internal const string Kind = "@electric_box_g1";
	private const int Limit = 128;
	private const int Spacing = 60;
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;
	private const int EffectClearance = 16 * Scale;
	private const int RankingDomain = 0x452D4731;
	private static Guid _world;
	private static int _seed;
	private static Layout _layout;
	private static PriorityQueue<Candidate, (uint Rank, int Y, int X)> _candidates;

	internal readonly record struct Candidate(Point Support, Rectangle Upright, Vector2 EntityPosition);
	internal static Candidate? DescribeLive(Point support) => (_layout ??= Layout.Load())?.Describe(support);

	internal static void Clear()
	{
		_world = Guid.Empty;
		_candidates = null;
		_layout = null;
		_seed = 0;
	}

	internal static void Begin(Guid world, int seed)
	{
		if (!ElectricBoxLive.Enabled || world == Guid.Empty) return;
		Clear();
		_layout = Layout.Load();
		if (_layout == null)
			return;
		_world = world;
		_seed = seed;
		_candidates = new();
	}

	internal static void Consider(Point point)
	{
		if (_candidates == null) return;
		Candidate candidate = _layout.Describe(point);
		if (!FitsLive(candidate)) return;
		uint rank = NaturalFloorProps.Rank(_seed ^ RankingDomain, point.X, point.Y);
		_candidates.Enqueue(candidate, (uint.MaxValue - rank, -point.Y, -point.X));
		if (_candidates.Count > Limit) _candidates.Dequeue();
	}

	internal static void CommitFirstCapture(Guid world)
	{
		if (_world == Guid.Empty || _world != world || _candidates == null) return;
		var candidates = _candidates;
		_candidates = null;
		_world = Guid.Empty;
		foreach (var entry in candidates.UnorderedItems.OrderByDescending(item => item.Priority)) {
			Candidate candidate = entry.Element;
			Point at = candidate.Support;
			if (NoitaSpawns.Calls.Any(call => (NoitaSpawns.IsSnowTank(call) || NoitaSpawns.IsCaveLamp(call) ||
					NoitaSpawns.IsCaveCrate(call) || NoitaSpawns.IsNaturalExplosiveCrate(call)) && NaturalFloorProps.Near(at.X, at.Y, call.TileX, call.TileY, Spacing))) {
				continue;
			}
			if (!FitsLive(candidate) || !NaturalFloorProps.ClearOfStructures(candidate.Upright, EffectClearance)) {
				continue;
			}
			int x = at.X * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile / 2;
			int y = at.Y * WorldScale.NoitaPixelsPerTile;
			NoitaSpawns.AddElectricBox(x, y, SpawnIdentity.Derive(world, File, x, y));
			return;
		}
	}

	internal static bool FitsLive(Candidate candidate)
	{
		Rectangle body = candidate.Upright;
		Point support = candidate.Support;
		if (!NaturalFloorProps.FitsShelf(support, body) || !NaturalFloorProps.DryNearby(support, 2)) return false;
		int first = body.Left / Tile, last = (body.Right - 1) / Tile;
		for (int x = first; x <= last; x++) {
			Tile tile = Main.tile[x, support.Y];
			if (!NaturalFloorProps.IsNaturalFloorSupport(tile) || tile.LiquidAmount != 0) return false;
		}
		return true;
	}

	internal static bool RegisterAt(Guid world, Point support)
	{
		if (!ElectricBoxLive.Enabled || world == Guid.Empty) return false;
		if (DescribeLive(support) is not { } candidate || !FitsLive(candidate) ||
			!NaturalFloorProps.ClearOfStructures(candidate.Upright, EffectClearance))
			return false;
		int x = support.X * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile / 2;
		int y = support.Y * WorldScale.NoitaPixelsPerTile;
		NoitaSpawns.AddElectricBox(x, y, SpawnIdentity.Derive(world, File, x, y));
		return true;
	}

	private sealed record Layout(Vector2 Pivot, Vector2 Min, Vector2 Max, int Width, int Height, int Fixtures)
	{
		internal static Layout Load()
		{
			var factory = NoitaRuntime.Factory;
			var definition = factory.Xml.Load(File);
			var body = definition?.Components.FirstOrDefault(c => c.Type == "PhysicsBodyComponent");
			var image = definition?.Components.FirstOrDefault(c => c.Type == "PhysicsImageShapeComponent");
			if (body == null || image == null || definition.Components.Count(c => c.Type == "PhysicsBodyComponent") != 1 ||
				definition.Components.Any(c => c.Type is "PhysicsBody2Component" or "PhysicsJointComponent" or "PhysicsJoint2Component")) return null;
			var actualBody = factory.CreateComponent(body, dataOnly: true);
			var shape = factory.CreateComponent(image, dataOnly: true);
			if (actualBody.I("uid") != shape.I("body_id") || !actualBody.B("update_entity_transform", true) || !shape.B("centered") ||
				shape.S("material") != "steel" || BodyRig.IsCircle(shape) || PhysicsBodyBehaviour.MaskOf(shape.S("image_file")) is not { } mask ||
				mask.GetLength(0) != 15 || mask.GetLength(1) != 15) return null;
			Vector2 pivot = PhysicsBodyBehaviour.Pivot(shape, mask.GetLength(0), mask.GetLength(1), placed: false);
			var sample = new PhysicsWorld(null);
			var box = sample.CreateEmpty(0, 0, 0, BodyType.Dynamic);
			sample.AddImage(box, mask, pivot.X, pivot.Y);
			Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
			int count = 0;
			for (var fixture = box.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
				if (fixture.Shape is not PolygonShape polygon) return null;
				count++;
			foreach (var vertex in polygon.GetVerticesPrecise()) {
				Vector2 px = new((float)(vertex.X * NormalImageProjection.RateX * Scale),
					(float)(vertex.Y * NormalImageProjection.RateY * Scale));
					min = Vector2.Min(px, min);
					max = Vector2.Max(px, max);
				}
			}
			return count > 0 && min.X < max.X && min.Y < max.Y ? new(pivot, min, max, 15, 15, count) : null;
		}

		internal Candidate Describe(Point support)
		{
			Vector2 requested = new((support.X * Tile + Tile / 2f - (Min.X + Max.X) / 2) / Scale,
				(support.Y * Tile - Max.Y) / Scale);
			Vector2 position = PhysicsBodyBehaviour.Body1Position(requested, Pivot, circle: false);
			Vector2 min = position * Scale + Min, max = position * Scale + Max;
			int left = (int)MathF.Floor(min.X), top = (int)MathF.Floor(min.Y);
			int right = (int)MathF.Ceiling(max.X), bottom = (int)MathF.Ceiling(max.Y);
			return new(support, new Rectangle(left, top, right - left, bottom - top), position);
		}
	}
}
