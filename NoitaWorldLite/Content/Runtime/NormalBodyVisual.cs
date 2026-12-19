using Box2D.NetStandard.Dynamics.Bodies;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using System.Runtime.CompilerServices;

namespace NoitaWorld.Content.Runtime;

/// <summary>Native body display metadata, independent of source normal pixels and of material staining.</summary>
internal static class NormalBodyVisual
{
	private sealed record Flags(byte Value);
	private static readonly ConditionalWeakTable<Body, Flags> BodyFlags = new();
	internal static void Register(Body body, NoitaEntity entity)
	{
		if (body != null && !BodyFlags.TryGetValue(body, out _))
			BodyFlags.Add(body, new(entity?.First("ItemComponent", includeDisabled: true) != null ? NormalBodyStyle.Specular : (byte)0));
	}
	internal static bool IsMapped(string material)
	{
		ushort id = Matter.Id(material);
		return MatterSystem.Rules is { } rules && id > 0 && id < rules.NormalMapped.Length && rules.NormalMapped[id] && rules.Table.Kind[id] == CellKind.Solid;
	}

	internal static uint Albedo(NoitaEntity entity, string material)
	{
		if (entity?.First("PotionComponent") is { } potion && !potion.B("never_color"))
			return Core.Lua.NoitaApi.PotionMaterialColor(entity.World, entity);
		ushort id = Matter.Id(material);
		return MatterSystem.Rules is { } rules && id > 0 && id < rules.Table.Color.Length ? rules.Table.Color[id] : 0xFFFFFFFF;
	}

	internal static NormalBodyStyle Style(NoitaEntity entity, Body body)
	{
		Register(body, entity);
		byte flags = body != null && BodyFlags.TryGetValue(body, out var known) ? known.Value : (byte)0;
		if (entity?.First<LifetimeBehaviour>() is { } lifetime && LifetimeClock.BodyWhite(lifetime, entity.World.Frame)) flags |= NormalBodyStyle.White;
		return new((flags & NormalBodyStyle.Specular) != 0 ? body?.GetAngularVelocity() ?? 0 : 0, flags);
	}

	internal static NormalBodyStyle At(NormalBodyStyle style, Body body, Microsoft.Xna.Framework.Vector2 world, float angle, bool[,] image = null)
	{
		var shown = world / NoitaScale.Px;
		var actual = body != null ? PhysicsWorld.ToPixelsPrecise(body.GetPositionPrecise()) :
			new Box2D.NetStandard.Numerics.Vector2d(shown.X, shown.Y);
		double gridAngle = body?.GetAnglePrecise() ?? angle;
		if (BodyCells.PrecisePlacement(body, out var placed, out double placedAngle)) {
			actual = PhysicsWorld.ToPixelsPrecise(placed); gridAngle = placedAngle;
		}
		return style with { Pose = new(actual.X - shown.X, actual.Y - shown.Y, gridAngle), Visibility = BodyCells.VisibilityOf(body, image),
			ColorMap = BodyCells.ColorMapOf(body, image), Fire = BodyCells.FireMapOf(body, image) };
	}
}
