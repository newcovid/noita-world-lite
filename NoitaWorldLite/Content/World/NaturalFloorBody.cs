using System;
using System.Linq;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;

namespace NoitaWorld.Content.World;

/// <summary>Upright placement for a native image body on a Terraria tile surface.</summary>
internal sealed record NaturalFloorBody(NoitaComponent Body, NoitaComponent Shape, int Width, int Height,
	Vector2 ImageOffset, Vector2 UpperLeft, Vector2 LowerRight)
{
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;

	internal static (NaturalFloorBody Body, int BlastRadius)? LoadWithBlast(EntityDef definition)
	{
		var blast = definition?.Components.FirstOrDefault(c => c.Type == "ExplodeOnDamageComponent");
		if (blast == null)
			return null;
		var data = NoitaRuntime.Factory.CreateComponent(blast, dataOnly: true);
		float radius = data.OF("config_explosion", "explosion_radius", 0) * Scale;
		if (!(radius > 0 && radius < (NaturalFloorProps.MapMargin - 4) * Tile) || Load(definition) is not { } body)
			return null;
		return (body, (int)Math.Ceiling(radius));
	}

	internal static NaturalFloorBody Load(EntityDef definition)
	{
		var factory = NoitaRuntime.Factory;
		var body = definition?.Components.FirstOrDefault(c => c.Type == "PhysicsBody2Component");
		var shape = definition?.Components.FirstOrDefault(c => c.Type == "PhysicsImageShapeComponent");
		if (body == null || shape == null)
			return null;
		NoitaComponent bodyData = factory.CreateComponent(body, dataOnly: true);
		NoitaComponent shapeData = factory.CreateComponent(shape, dataOnly: true);
		bool[,] mask = PhysicsBodyBehaviour.MaskOf(shapeData.S("image_file"));
		if (mask == null || shapeData.B("is_circle"))
			return null;

		var fixtureWorld = new PhysicsWorld(null);
		var fixtureBody = fixtureWorld.CreateEmpty(0, 0, 0, Box2D.NetStandard.Dynamics.Bodies.BodyType.Dynamic);
		fixtureWorld.AddImage(fixtureBody, mask, 0, 0);
		Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
		for (var fixture = fixtureBody.GetFixtureList(); fixture != null; fixture = fixture.GetNext()) {
			if (fixture.Shape is not Box2D.NetStandard.Collision.Shapes.PolygonShape polygon)
				return null;
			foreach (var vertex in polygon.GetVerticesPrecise()) {
				Vector2 pixel = new((float)(vertex.X * NormalImageProjection.RateX * Scale),
					(float)(vertex.Y * NormalImageProjection.RateY * Scale));
				min = Vector2.Min(min, pixel);
				max = Vector2.Max(max, pixel);
			}
		}
		if (!(min.X < max.X && min.Y < max.Y))
			return null;
		int width = mask.GetLength(0), height = mask.GetLength(1);
		Vector2 origin = PhysicsBodyBehaviour.Body2TopLeft(bodyData, shapeData, width, height, 1000, 1000) - new Vector2(1000);
		return new(bodyData, shapeData, width, height, origin, min, max);
	}

	internal (Vector2 EntityPosition, Rectangle Upright) Describe(Point support)
	{
		float x = (support.X * Tile + Tile / 2f - (UpperLeft.X + LowerRight.X) / 2) / Scale - ImageOffset.X;
		float y = (support.Y * Tile - LowerRight.Y) / Scale - ImageOffset.Y;
		Vector2 image = PhysicsBodyBehaviour.Body2TopLeft(Body, Shape, Width, Height, x, y) * Scale;
		Point start = new((int)MathF.Floor(image.X + UpperLeft.X), (int)MathF.Floor(image.Y + UpperLeft.Y));
		Point end = new((int)MathF.Ceiling(image.X + LowerRight.X), (int)MathF.Ceiling(image.Y + LowerRight.Y));
		return (new Vector2(x, y), new Rectangle(start.X, start.Y, end.X - start.X, end.Y - start.Y));
	}
}
