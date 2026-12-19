using System;
using System.Linq;
using Box2D.NetStandard.Collision.Shapes;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.World;

/// <summary>Upright floor placement for a native Body1 (PhysicsBodyComponent) image prop.</summary>
internal sealed record NaturalBody1Layout(Vector2 Minimum, Vector2 Maximum, int BlastRadius)
{
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Pixels = WorldScale.NoitaPixelsPerTile;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;

	internal static NaturalBody1Layout Load(EntityDef definition)
	{
		var factory = NoitaRuntime.Factory;
		if (factory == null || definition == null)
			return null;
		var bodyDef = definition.Components.FirstOrDefault(c => c.Type == "PhysicsBodyComponent");
		var shapeDef = definition.Components.FirstOrDefault(c => c.Type == "PhysicsImageShapeComponent");
		if (bodyDef == null || shapeDef == null)
			return null;

		var body = factory.CreateComponent(bodyDef, dataOnly: true);
		var shape = factory.CreateComponent(shapeDef, dataOnly: true);
		bool[,] mask = PhysicsBodyBehaviour.MaskOf(shape.S("image_file"));
		if (mask == null || shape.B("is_circle"))
			return null;

		var reference = new Vector2(256f);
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
		if (count == 0 || !(minimum.X < maximum.X && minimum.Y < maximum.Y))
			return null;

		int blastRadius = 0;
		if (definition.Components.FirstOrDefault(c => c.Type == "ExplodeOnDamageComponent") is { } blast) {
			var blastData = factory.CreateComponent(blast, dataOnly: true);
			float r = blastData.OF("config_explosion", "explosion_radius", 0) * Scale;
			if (r > 0 && r < (NaturalFloorProps.MapMargin - 4) * Tile)
				blastRadius = (int)Math.Ceiling(r);
		}
		return new NaturalBody1Layout(minimum, maximum, blastRadius);
	}

	internal (Vector2 EntityPosition, Rectangle Upright) Describe(Point support)
	{
		float centerOffsetX = (Minimum.X + Maximum.X) / (2f * Scale);
		float bottom = (float)Math.Round(Maximum.Y / Scale, 5);
		Vector2 load = new(support.X * Pixels + Pixels / 2f - centerOffsetX,
			support.Y * Pixels - MathF.Ceiling(bottom) - 1f);
		Vector2 at = load * Scale;
		int left = (int)MathF.Floor(at.X + Minimum.X);
		int top = (int)MathF.Floor(at.Y + Minimum.Y);
		int right = (int)MathF.Ceiling(at.X + Maximum.X);
		int bottomPx = (int)MathF.Ceiling(at.Y + Maximum.Y);
		return (load, new Rectangle(left, top, right - left, bottomPx - top));
	}
}
