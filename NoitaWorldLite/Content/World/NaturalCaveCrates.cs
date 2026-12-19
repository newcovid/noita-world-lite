using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using Terraria;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>Activates and validates natural wooden and explosive crates on cave floors.</summary>
public sealed class NaturalCaveCrates : ModSystem
{
	private const int Tile = WorldScale.TileWorldPixels;
	private const int ProtectionReach = 3 * Tile;
	private static NaturalFloorBody _layout;
	private static (NaturalFloorBody Body, int BlastRadius)? _explosiveLayout;

	public override void ClearWorld()
	{
		_layout = null;
		_explosiveLayout = null;
	}
	public override void OnWorldUnload() => ClearWorld();

	internal static NaturalFloorBody Layout() =>
		_layout ??= NaturalFloorBody.Load(NoitaRuntime.Factory.Xml.Load(NaturalPropState.CratePath));

	internal static (NaturalFloorBody Body, int BlastRadius)? ExplosiveLayout() =>
		_explosiveLayout ??= NaturalFloorBody.LoadWithBlast(NoitaRuntime.Factory.Xml.Load(BodyDamage.ExplosiveCrateFile));

	internal static bool FitsAt(Point support, bool explosive, out Rectangle body, out int reach)
	{
		body = default;
		reach = ProtectionReach;
		var blast = explosive ? ExplosiveLayout() : null;
		var layout = explosive ? blast?.Body : Layout();
		if (layout == null)
			return false;
		reach = blast?.BlastRadius ?? ProtectionReach;
		body = layout.Describe(support).Upright;
		return SupportedBy(body, support.Y, IsNaturalFloorSupport) &&
			FitsCave(support, body) && DryNearby(support, explosive ? 2 : 1);
	}

	internal static bool RegisterAt(Guid worldId, Point support, bool explosive, bool checkStructures = true)
	{
		if (worldId == Guid.Empty || !FitsAt(support, explosive, out var body, out int reach))
			return false;
		if (checkStructures && !ClearOfStructures(body, reach))
			return false;
		const int width = WorldScale.NoitaPixelsPerTile;
		int x = support.X * width + width / 2;
		int y = support.Y * width;
		if (explosive)
			NoitaSpawns.AddNaturalExplosiveCrate(x, y, SpawnIdentity.Derive(worldId, BodyDamage.ExplosiveCrateFile, x, y));
		else
			NoitaSpawns.AddCaveCrate(x, y, SpawnIdentity.Derive(worldId, NaturalPropState.CratePath, x, y));
		return true;
	}

	private static bool FitsCave(Point support, Rectangle body) => FitsShelf(support, body) &&
		ClearTiles(new Rectangle(body.Left, body.Top - Tile, body.Width, Tile));

	internal static void TryActivate(TWorld world, int index, NoitaSpawns.Stored call)
	{
		var support = new Point(call.TileX, call.TileY);
		bool explosive = NoitaSpawns.IsExplosiveCrateRegistration(call);
		string file = explosive ? BodyDamage.ExplosiveCrateFile : NaturalPropState.CratePath;
		if (!WorldGen.InWorld(support.X, support.Y, ActivationMargin) || NoitaSpawns.Name(call.Function) != file) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (CheckExisting(world, index, call, file))
			return;
		var blast = explosive ? ExplosiveLayout() : null;
		var layout = explosive ? blast?.Body : Layout();
		if (layout == null)
			return;
		int reach = blast?.BlastRadius ?? ProtectionReach;
		var (at, body) = layout.Describe(support);
		if (!SupportedBy(body, support.Y, IsNaturalFloorSupport) || !FitsCave(support, body) ||
			!ClearOfStructures(body, reach)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (WithinReplayRange(support) && DryNearby(support, explosive ? 2 : 1) && !Occupied(world, call.Identity, body))
			Birth(world, index, call, file, at);
	}
}
