using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>Activates and validates natural propane tanks on snow/ice shelves in ordinary worlds.</summary>
public sealed class NaturalSnowTanks : ModSystem
{
	private static TankLayout _layout;

	public override void ClearWorld() => _layout = null;

	public override void OnWorldUnload() => ClearWorld();

	internal readonly record struct Placement(Vector2 EntityPosition, Rectangle Upright, int BlastRadius);

	internal static Placement? DescribeSupport(int x, int y)
	{
		int width = WorldScale.NoitaPixelsPerTile;
		if (x < 0 || y < 0 || x % width != width / 2 || y % width != 0 ||
			!WorldGen.InWorld(x / width, y / width, MapMargin))
			return null;
		return TankLayoutForWorld()?.Describe(new Point(x / width, y / width));
	}

	internal static Placement? DescribeTile(Point support) => TankLayoutForWorld()?.Describe(support);

	internal static bool FitsAt(Point support, out Placement placement)
	{
		placement = default;
		if (TankLayoutForWorld() is not { } layout)
			return false;
		placement = layout.Describe(support);
		return SupportedBy(placement.Upright, support.Y, IsSnowSupport) &&
			FitsShelf(support, placement.Upright) && DryNearby(support, 2);
	}

	internal static bool RegisterAt(Guid worldId, Point support, bool checkStructures = true)
	{
		if (worldId == Guid.Empty || !FitsAt(support, out var placement))
			return false;
		if (checkStructures && !ClearOfStructures(placement.Upright, placement.BlastRadius))
			return false;
		int x = support.X * WorldScale.NoitaPixelsPerTile + WorldScale.NoitaPixelsPerTile / 2;
		int y = support.Y * WorldScale.NoitaPixelsPerTile;
		NoitaSpawns.AddSnowTank(NaturalPropState.TankPath, x, y, SpawnIdentity.Derive(worldId, NaturalPropState.TankPath, x, y));
		return true;
	}

	internal static bool SnowSupport(Tile tile) => IsSnowSupport(tile);

	private static TankLayout TankLayoutForWorld() => _layout ??= TankLayout.Load();

	internal static void TryActivate(TWorld world, int index, NoitaSpawns.Stored call)
	{
		var support = new Point(call.TileX, call.TileY);
		if (!WorldGen.InWorld(support.X, support.Y, MapMargin) ||
			NoitaSpawns.Name(call.Function) != NaturalPropState.TankPath) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}

		if (CheckExisting(world, index, call, NaturalPropState.TankPath))
			return;

		if (DescribeSupport(call.X, call.Y) is not { } placement)
			return;
		Rectangle body = placement.Upright;
		if (!SupportedBy(body, support.Y, IsSnowSupport) || !FitsShelf(support, body) ||
			!ClearOfStructures(body, placement.BlastRadius)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (!WithinReplayRange(support) || !DryNearby(support, 2) || Occupied(world, call.Identity, body))
			return;

		Birth(world, index, call, NaturalPropState.TankPath, placement.EntityPosition);
	}

	private sealed record TankLayout(NaturalFloorBody Body, int BlastRadius)
	{
		internal static TankLayout Load()
		{
			var definition = NoitaRuntime.Factory.Xml.Load(NaturalPropState.TankPath);
			return NaturalFloorBody.LoadWithBlast(definition) is { } layout ? new(layout.Body, layout.BlastRadius) : null;
		}

		internal Placement Describe(Point support)
		{
			var (position, bounds) = Body.Describe(support);
			return new Placement(position, bounds, BlastRadius);
		}
	}
}
