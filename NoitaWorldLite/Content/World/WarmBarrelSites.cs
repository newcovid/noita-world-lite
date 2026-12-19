using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.WorldGen;
using Terraria;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

internal static class WarmBarrelSites
{
	internal const string Kind = "@warm_water_barrel";
	internal const string File = NaturalPropCatalog.WaterBarrelFile;
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Cell = WorldScale.NoitaPixelsPerTile;
	private const int ProtectionReach = 3 * Tile;
	private static NaturalFloorBody _layout;

	internal static void Clear() => _layout = null;

	internal static NaturalFloorBody Layout() =>
		_layout ??= NoitaRuntime.Factory?.Xml.Load(File) is { } def ? NaturalFloorBody.Load(def) : null;

	internal static bool FitsAt(Point support, out Rectangle body)
	{
		body = default;
		if (Layout() is not { } layout)
			return false;
		body = layout.Describe(support).Upright;
		return FitsShelf(support, body) && SupportedBy(body, support.Y, IsDesertSupport) && DryRectangle(body);
	}

	internal static bool RegisterAt(Guid world, Point support, bool checkStructures = true)
	{
		if (world == Guid.Empty || !NoitaRuntime.Available || !FitsAt(support, out var body))
			return false;
		if (checkStructures && !ClearOfStructures(body, ProtectionReach))
			return false;
		int x = support.X * Cell + Cell / 2, y = support.Y * Cell;
		NoitaSpawns.AddWarmBarrel(x, y, SpawnIdentity.Derive(world, File, x, y));
		return true;
	}

	internal static bool FitsCurrentShelf(Point support, Rectangle box) =>
		FitsShelf(support, box) && SupportedBy(box, support.Y, IsDesertSupport) &&
		DryRectangle(box) && ClearOfStructures(box, ProtectionReach);

	private static bool DryRectangle(Rectangle box)
	{
		int top = box.Top / Tile, bottom = (box.Bottom - 1) / Tile;
		int left = box.Left / Tile, right = (box.Right - 1) / Tile;
		if (left < 1 || top < 1 || right >= Main.maxTilesX - 1 || bottom >= Main.maxTilesY - 1)
			return false;
		for (int y = top; y <= bottom; y++)
			for (int x = left; x <= right; x++)
				if (Main.tile[x, y].HasTile || Main.tile[x, y].LiquidAmount != 0) return false;
		return true;
	}
}
