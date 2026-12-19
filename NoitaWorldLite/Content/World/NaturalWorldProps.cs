using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Physics;
using NoitaWorld.Core.WorldGen;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using static NoitaWorld.Content.World.NaturalFloorProps;

namespace NoitaWorld.Content.World;

/// <summary>Validates, registers, and authoritatively activates generalized natural Noita world props.</summary>
public sealed class NaturalWorldProps : ModSystem
{
	private const int Tile = WorldScale.TileWorldPixels;
	private const int Pixels = WorldScale.NoitaPixelsPerTile;
	private const int Scale = WorldScale.WorldPixelsPerNoitaPixel;

	private static readonly Dictionary<string, (NaturalFloorBody Body, int BlastRadius)> Body2Layouts = new(StringComparer.Ordinal);
	private static readonly Dictionary<string, NaturalBody1Layout> Body1Layouts = new(StringComparer.Ordinal);

	public override void ClearWorld()
	{
		Body2Layouts.Clear();
		Body1Layouts.Clear();
	}

	public override void OnWorldUnload() => ClearWorld();

	internal static (NaturalFloorBody Body, int BlastRadius)? GetBody2Layout(string file)
	{
		if (Body2Layouts.TryGetValue(file, out var cached))
			return cached.Body == null ? null : cached;
		var def = NoitaRuntime.Factory?.Xml.Load(file);
		if (def == null) {
			Body2Layouts[file] = default;
			return null;
		}
		if (NaturalFloorBody.LoadWithBlast(def) is { } withBlast) {
			Body2Layouts[file] = withBlast;
			return withBlast;
		}
		if (NaturalFloorBody.Load(def) is { } plain) {
			var pair = (plain, 0);
			Body2Layouts[file] = pair;
			return pair;
		}
		Body2Layouts[file] = default;
		return null;
	}

	internal static NaturalBody1Layout GetBody1Layout(string file)
	{
		if (Body1Layouts.TryGetValue(file, out var cached))
			return cached;
		var def = NoitaRuntime.Factory?.Xml.Load(file);
		var loaded = NaturalBody1Layout.Load(def);
		Body1Layouts[file] = loaded;
		return loaded;
	}

	internal static bool FitsAt(NaturalPropSpec spec, Point anchor, out Rectangle bounds, out int clearancePx)
	{
		bounds = default;
		clearancePx = spec.StructureClearanceTiles * Tile;
		if (!WorldGen.InWorld(anchor.X, anchor.Y, 16))
			return false;

		switch (spec.Anchor) {
			case NaturalAnchorMode.FloorBody2: {
				if (GetBody2Layout(spec.File) is not { } layout)
					return false;
				bounds = layout.Body.Describe(anchor).Upright;
				clearancePx = Math.Max(clearancePx, layout.BlastRadius);
				return SupportedBy(bounds, anchor.Y, IsNaturalFloorSupport) &&
					FitsShelf(anchor, bounds) && DryNearby(anchor, spec.DryMarginTiles);
			}
			case NaturalAnchorMode.FloorBody1: {
				if (GetBody1Layout(spec.File) is not { } layout)
					return false;
				bounds = layout.Describe(anchor).Upright;
				clearancePx = Math.Max(clearancePx, layout.BlastRadius);
				Rectangle supportSpan = SupportSpanForBody1(anchor, bounds);
				return SupportedBy(supportSpan, anchor.Y, IsNaturalFloorSupport) &&
					FitsShelf(anchor, bounds) &&
					ClearTiles(new Rectangle(bounds.X, bounds.Y - Tile, bounds.Width, Tile)) &&
					DryNearby(anchor, spec.DryMarginTiles);
			}
			case NaturalAnchorMode.CeilingJoint1: {
				// physics_lantern.xml: 9x13 glass lantern nailed directly below solid ceiling tile.
				if (!IsNaturalCeilingSupport(Main.tile[anchor.X, anchor.Y]))
					return false;
				if (!DryClearTiles(anchor.X - 1, anchor.Y + 1, 3, 4))
					return false;
				bounds = new Rectangle((anchor.X - 1) * Tile, (anchor.Y + 1) * Tile, 3 * Tile, 4 * Tile);
				return true;
			}
			case NaturalAnchorMode.CeilingChainTorch: {
				// props/physics/chain_torch.xml: 4-link hanging chain (~37 Noita px = ~9.25 tiles) below ceiling tile.
				if (!IsNaturalCeilingSupport(Main.tile[anchor.X, anchor.Y]))
					return false;
				if (!DryClearTiles(anchor.X - 1, anchor.Y + 1, 3, 11))
					return false;
				bounds = new Rectangle((anchor.X - 1) * Tile, (anchor.Y + 1) * Tile, 3 * Tile, 11 * Tile);
				return true;
			}
			case NaturalAnchorMode.FloorFungusRig: {
				// physics_fungus*.xml: 1.5-tile foot/stalk rising to a 4-tile cap (~11-12 tiles above floor).
				if (!IsNaturalFloorSupport(Main.tile[anchor.X, anchor.Y]) ||
					(!IsNaturalFloorSupport(Main.tile[anchor.X - 1, anchor.Y]) &&
					!IsNaturalFloorSupport(Main.tile[anchor.X + 1, anchor.Y])))
					return false;
				if (!FungusCanopyClear(anchor))
					return false;
				bounds = new Rectangle((anchor.X - 2) * Tile, (anchor.Y - 12) * Tile, 5 * Tile, 12 * Tile);
				return true;
			}
			case NaturalAnchorMode.SuspendedChainTank: {
				// anchor is the tank center tile; verify solid ceiling 6..12 tiles above and clear air around tank & chain.
				int roofY = FindCeilingAbove(anchor.X, anchor.Y, minDist: 6, maxDist: 12);
				if (roofY < 0 || !IsNaturalCeilingSupport(Main.tile[anchor.X, roofY]))
					return false;
				// Clear vertical corridor for the chain from roof+1 down to tank bottom+2.
				if (!DryClearTiles(anchor.X - 1, roofY + 1, 3, anchor.Y - roofY - 1))
					return false;
				if (!DryClearTiles(anchor.X - 3, anchor.Y - 2, 7, 5))
					return false;
				bounds = new Rectangle((anchor.X - 3) * Tile, (anchor.Y - 2) * Tile, 7 * Tile, 5 * Tile);
				return true;
			}
			case NaturalAnchorMode.SubmergedWater: {
				// physics_seamine.xml: 20x20 Noita px = 5x5 tiles submerged in water.
				if (!SubmergedWaterClear(anchor.X - 2, anchor.Y - 2, 5, 5, requireWater: true))
					return false;
				bounds = new Rectangle((anchor.X - 2) * Tile, (anchor.Y - 2) * Tile, 5 * Tile, 5 * Tile);
				return true;
			}
			case NaturalAnchorMode.HoveringCrystal: {
				// crystal_*.xml: 16x23 Noita px (~4x6 tiles), gently floats upward under a cavern roof.
				int roofY = FindCeilingAbove(anchor.X, anchor.Y, minDist: 4, maxDist: 12);
				if (roofY < 0)
					return false;
				if (!DryClearTiles(anchor.X - 2, anchor.Y - 3, 5, 6))
					return false;
				bounds = new Rectangle((anchor.X - 2) * Tile, (anchor.Y - 3) * Tile, 5 * Tile, 6 * Tile);
				return true;
			}
			default:
				return false;
		}
	}

	internal static bool RegisterAt(Guid worldId, NaturalPropSpec spec, Point anchor, bool checkStructures = true)
	{
		if (worldId == Guid.Empty || spec == null || !FitsAt(spec, anchor, out var bounds, out int clearance))
			return false;
		if (checkStructures && !ClearOfStructures(bounds, clearance))
			return false;

		int x = anchor.X * Pixels + Pixels / 2;
		int y = spec.Anchor is NaturalAnchorMode.CeilingJoint1 or NaturalAnchorMode.CeilingChainTorch
			? (anchor.Y + 1) * Pixels
			: anchor.Y * Pixels;
		Guid id = SpawnIdentity.Derive(worldId, spec.File, x, y);
		NoitaSpawns.AddNaturalProp(spec.File, x, y, id, (int)spec.Anchor);
		return true;
	}

	internal static void TryActivate(TWorld world, int index, NoitaSpawns.Stored call)
	{
		string file = NoitaSpawns.Name(call.Function);
		var spec = NaturalPropCatalog.FindByFile(file);
		var mode = (NaturalAnchorMode)call.Size;
		if (spec == null || mode == NaturalAnchorMode.None) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		Point anchor = mode is NaturalAnchorMode.CeilingJoint1 or NaturalAnchorMode.CeilingChainTorch
			? new Point(call.X >> WorldScale.TileBits, (call.Y >> WorldScale.TileBits) - 1)
			: new Point(call.TileX, call.TileY);
		if (!WorldGen.InWorld(anchor.X, anchor.Y, 16)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (CheckExisting(world, index, call, file))
			return;
		if (!WithinReplayRange(anchor))
			return;

		switch (mode) {
			case NaturalAnchorMode.FloorBody2:
				ActivateFloorBody2(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.FloorBody1:
				ActivateFloorBody1(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.CeilingJoint1:
				ActivateCeilingJoint1(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.CeilingChainTorch:
				ActivateCeilingChainTorch(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.FloorFungusRig:
				ActivateFloorFungus(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.SuspendedChainTank:
				ActivateSuspendedTank(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.SubmergedWater:
				ActivateSubmergedWater(world, index, call, spec, anchor);
				break;
			case NaturalAnchorMode.HoveringCrystal:
				ActivateHoveringCrystal(world, index, call, spec, anchor);
				break;
			default:
				NoitaSpawns.Calls[index] = call with { Done = true };
				break;
		}
	}

	private static void ActivateFloorBody2(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point support)
	{
		if (GetBody2Layout(spec.File) is not { } layout)
			return;
		var (at, body) = layout.Body.Describe(support);
		int clearance = Math.Max(spec.StructureClearanceTiles * Tile, layout.BlastRadius);
		if (!SupportedBy(body, support.Y, IsNaturalFloorSupport) || !FitsShelf(support, body) ||
			!ClearOfStructures(body, clearance)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (!DryNearby(support, spec.DryMarginTiles) || Occupied(world, call.Identity, body))
			return;
		Birth(world, index, call, spec.File, at);
	}

	private static void ActivateFloorBody1(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point support)
	{
		if (GetBody1Layout(spec.File) is not { } layout)
			return;
		var (at, body) = layout.Describe(support);
		Rectangle supportSpan = SupportSpanForBody1(support, body);
		int clearance = Math.Max(spec.StructureClearanceTiles * Tile, layout.BlastRadius);
		if (!SupportedBy(supportSpan, support.Y, IsNaturalFloorSupport) || !FitsShelf(support, body) ||
			!ClearOfStructures(body, clearance)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (!DryNearby(support, spec.DryMarginTiles) || Occupied(world, call.Identity, body))
			return;
		if (!EnsureFloorShelfReady(supportSpan, support.Y * Pixels))
			return;
		Birth(world, index, call, spec.File, at, body1: true);
	}

	private static void ActivateCeilingJoint1(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point roof)
	{
		Rectangle box = new((roof.X - 1) * Tile, (roof.Y + 1) * Tile, 3 * Tile, 4 * Tile);
		if (!IsNaturalCeilingSupport(Main.tile[roof.X, roof.Y]) || !DryClearTiles(roof.X - 1, roof.Y + 1, 3, 4) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile) ||
			TileSolids.SolidMask(roof.X, roof.Y, out _) != WorldScale.FullTileMask) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		// physics_lantern.xml: 9x13 Body1 with nail_to_wall at (pos_x=4.5, pos_y=-2) from image top-left.
		Vector2 at = new(call.X - 4.5f, call.Y + 2.5f);
		Birth(world, index, call, spec.File, at, body1: true);
	}

	private static void ActivateCeilingChainTorch(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point roof)
	{
		Rectangle box = new((roof.X - 1) * Tile, (roof.Y + 1) * Tile, 3 * Tile, 11 * Tile);
		if (!IsNaturalCeilingSupport(Main.tile[roof.X, roof.Y]) || !DryClearTiles(roof.X - 1, roof.Y + 1, 3, 11) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile) ||
			TileSolids.SolidMask(roof.X, roof.Y, out _) != WorldScale.FullTileMask) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		if (!BodyRig.GroundAlong(new Vector2(call.X + 0.5f, call.Y + 1f), new Vector2(0f, -10f)))
			return;
		Vector2 at = new(call.X, call.Y + 1f);
		Birth(world, index, call, spec.File, at);
	}

	private static void ActivateFloorFungus(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point support)
	{
		Rectangle box = new((support.X - 2) * Tile, (support.Y - 12) * Tile, 5 * Tile, 12 * Tile);
		if (!IsNaturalFloorSupport(Main.tile[support.X, support.Y]) ||
			!FungusCanopyClear(support) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile) ||
			TileSolids.SolidMask(support.X, support.Y, out _) != WorldScale.FullTileMask) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		if (!BodyRig.GroundAlong(new Vector2(call.X, call.Y), new Vector2(0f, 30f)))
			return;
		// init_offset_y="40", foot ground joint at offset_y="41" -> placing entity at call.Y - 1 seats the joint at the floor.
		Vector2 at = new(call.X, call.Y - 1f);
		Birth(world, index, call, spec.File, at);
	}

	private static void ActivateSuspendedTank(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point center)
	{
		int roofY = FindCeilingAbove(center.X, center.Y, minDist: 5, maxDist: 14);
		Rectangle box = new((center.X - 3) * Tile, (center.Y - 2) * Tile, 7 * Tile, 5 * Tile);
		if (roofY < 0 || !IsNaturalCeilingSupport(Main.tile[center.X, roofY]) ||
			!DryClearTiles(center.X - 3, center.Y - 2, 7, 5) ||
			!DryClearTiles(center.X - 1, roofY + 1, 3, center.Y - roofY - 1) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		Vector2 at = new(call.X, call.Y + Pixels / 2f);
		Birth(world, index, call, spec.File, at);
	}

	private static void ActivateSubmergedWater(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point center)
	{
		Rectangle box = new((center.X - 2) * Tile, (center.Y - 2) * Tile, 5 * Tile, 5 * Tile);
		if (!SubmergedWaterClear(center.X - 2, center.Y - 2, 5, 5, requireWater: false) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		Vector2 at = new(call.X, call.Y + Pixels / 2f);
		Birth(world, index, call, spec.File, at);
	}

	private static void ActivateHoveringCrystal(TWorld world, int index, NoitaSpawns.Stored call, NaturalPropSpec spec, Point center)
	{
		Rectangle box = new((center.X - 2) * Tile, (center.Y - 3) * Tile, 5 * Tile, 6 * Tile);
		if (!DryClearTiles(center.X - 2, center.Y - 3, 5, 6) ||
			!ClearOfStructures(box, spec.StructureClearanceTiles * Tile)) {
			NoitaSpawns.Calls[index] = call with { Done = true };
			return;
		}
		if (Occupied(world, call.Identity, box))
			return;
		Vector2 at = new(call.X, call.Y + Pixels / 2f);
		Birth(world, index, call, spec.File, at);
	}

	private static Rectangle SupportSpanForBody1(Point anchor, Rectangle bounds)
	{
		// Wide crates (e.g. 6x6 physics_crate) sit stably on a centered 3-tile natural ledge without overhanging walls.
		if (bounds.Width > 4 * Tile)
			return new Rectangle((anchor.X - 1) * Tile, bounds.Y, 3 * Tile, bounds.Height);
		return bounds;
	}

	private static bool FungusCanopyClear(Point anchor)
	{
		// 3-tile wide stem corridor (1.5-tile stalk) + 5-tile wide cap zone only near the top (4-tile cap).
		// Non-solid cuttable ambient plants/vines (common in Jungle & Mushroom caves) do not obstruct fungus rigs.
		return ClearOfSolidsAndLiquids(anchor.X - 1, anchor.Y - 11, 3, 11) &&
			ClearOfSolidsAndLiquids(anchor.X - 2, anchor.Y - 12, 5, 6);
	}

	private static bool ClearOfSolidsAndLiquids(int left, int top, int width, int height)
	{
		if (left < 1 || top < 1 || left + width >= Main.maxTilesX - 1 || top + height >= Main.maxTilesY - 1)
			return false;
		for (int y = top; y < top + height; y++)
			for (int x = left; x < left + width; x++) {
				Tile t = Main.tile[x, y];
				if (t.LiquidAmount != 0 || IsProtectedTileOrWall(t))
					return false;
				if (t.HasTile && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType] || !Main.tileCut[t.TileType]))
					return false;
			}
		return true;
	}

	private static bool EnsureFloorShelfReady(Rectangle box, int floorNoitaY)
	{
		var physics = PhysicsSystem.World;
		if (physics == null) return false;
		if (NaturalCavePotionReplay.ShelfReady(physics, box, floorNoitaY))
			return true;
		physics.RequestNativeShelf(
			new(box.Left / Scale - 1, floorNoitaY - 1),
			new((box.Right + Scale - 1) / Scale + 1, floorNoitaY + 1));
		return false;
	}

	internal static int FindCeilingAbove(int x, int y, int minDist, int maxDist)
	{
		for (int dy = 1; dy <= maxDist; dy++) {
			int ty = y - dy;
			if (ty < 8) return -1;
			Tile t = Main.tile[x, ty];
			if (t.HasTile)
				return dy >= minDist && IsNaturalCeilingSupport(t) ? ty : -1;
			if (t.LiquidAmount != 0 || IsProtectedTileOrWall(t))
				return -1;
		}
		return -1;
	}

	internal static bool SubmergedWaterClear(int left, int top, int width, int height, bool requireWater)
	{
		if (left < 1 || top < 1 || left + width >= Main.maxTilesX - 1 || top + height >= Main.maxTilesY - 1)
			return false;
		int waterTiles = 0;
		for (int y = top; y < top + height; y++)
			for (int x = left; x < left + width; x++) {
				Tile t = Main.tile[x, y];
				if (t.HasTile || IsProtectedTileOrWall(t))
					return false;
				if (t.LiquidAmount > 0 && t.LiquidType != LiquidID.Water)
					return false;
				if (t.LiquidAmount >= 160 && t.LiquidType == LiquidID.Water)
					waterTiles++;
			}
		return !requireWater || waterTiles >= width * height - 2;
	}
}
