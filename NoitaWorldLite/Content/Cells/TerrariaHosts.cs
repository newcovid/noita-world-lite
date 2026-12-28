using System;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ObjectData;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Terraria tiles as the matter layer's walls: each solid tile fills its native cells (half bricks the bottom half,
/// slopes a triangle) and says which Noita material it stands for, or 0 when chemistry must leave it alone.
/// Platforms and actuated tiles are not walls.
/// </summary>
public sealed class TileSolids : ISolidProvider, ISolidDurabilityProvider
{
	internal static ushort BarrierType => (ushort)Terraria.ModLoader.ModContent.TileType<BarrierTile>();

	public ulong? SolidCells(int tx, int ty) => SolidMask(tx, ty, out _);

	public ushort SolidMaterial(int tx, int ty)
	{
		SolidMask(tx, ty, out ushort material);
		return material;
	}

	public int? SolidDurability(int tx, int ty)
	{
		if (!WorldGen.InWorld(tx, ty))
			return null;
		ushort barrier = BarrierType;
		if (Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.ReadCollision(tx, ty, out var local)) {
			if (!local.BlocksRay || (barrier != 0 && local.Type == barrier) || World.NoitaTileKinds.IsNoitaTile(local.Type))
				return null;
			return Balance.TileDurability(tx, ty, local.Type);
		}
		Tile t = Main.tile[tx, ty];
		if (!t.HasTile || t.IsActuated)
			return null;
		ushort type = t.TileType;
		if (World.NoitaTileKinds.IsNoitaTile(type) || !Main.tileSolid[type] || Main.tileSolidTop[type] || (barrier != 0 && type == barrier))
			return null;
		return Balance.TileDurability(tx, ty, type);
	}

	public void FillSolids(CellChunk c)
	{
		int tx0 = c.CX * CellChunk.TilesPerSide, ty0 = c.CY * CellChunk.TilesPerSide;
		for (int ty = ty0; ty < ty0 + CellChunk.TilesPerSide; ty++) {
			for (int tx = tx0; tx < tx0 + CellChunk.TilesPerSide; tx++) {
				int lx0 = (tx - tx0) * WorldScale.NoitaPixelsPerTile, ly0 = (ty - ty0) * WorldScale.NoitaPixelsPerTile;
				ulong px = SolidMask(tx, ty, out ushort chem);
				c.SetThawableCarrier(lx0, ly0, px != 0 && chem != 0 && MatterSystem.Rules.WarmthMeltsTo[chem] != 0 &&
					(Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.TryLocalChange(tx, ty, out var changed)
						? changed.Look != null && changed.Material == chem : CrystallizedAppearance.MaterialOf(tx, ty, Main.tile[tx, ty].TileType) == chem));
				for (int b = 0; b < WorldScale.TileArea; b++)
					if ((px >> b & 1) != 0)
						c.SetSolid(lx0 + (b & WorldScale.TileMask), ly0 + (b >> WorldScale.TileBits), true, chem);
			}
		}
	}

	public bool FillTileSolid(CellChunk c, int tx, int ty)
	{
		int lx0 = (tx - c.CX * CellChunk.TilesPerSide) * WorldScale.NoitaPixelsPerTile;
		int ly0 = (ty - c.CY * CellChunk.TilesPerSide) * WorldScale.NoitaPixelsPerTile;
		ulong px = SolidMask(tx, ty, out ushort chem);
		c.SetThawableCarrier(lx0, ly0, px != 0 && chem != 0 && MatterSystem.Rules.WarmthMeltsTo[chem] != 0 &&
			(Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.TryLocalChange(tx, ty, out var changed)
				? changed.Look != null && changed.Material == chem : CrystallizedAppearance.MaterialOf(tx, ty, Main.tile[tx, ty].TileType) == chem));
		for (int b = 0; b < WorldScale.TileArea; b++)
			c.SetHostSolid(lx0 + (b & WorldScale.TileMask), ly0 + (b >> WorldScale.TileBits), (px >> b & 1) != 0, chem);
		return true;
	}

	/// <summary>
	/// Which of a tile's native cells are solid to matter (bit ly × side + lx), and the tile's Noita material. Noita ground
	/// covers exactly its pixels (a plant tile's grass none), a bitten tile the pixels it has left, other solid tiles their
	/// Terraria shape; outside the world everything is solid.
	/// </summary>
	public static ulong SolidMask(int tx, int ty, out ushort material)
	{
		material = 0;
		if (!WorldGen.InWorld(tx, ty))
			return WorldScale.FullTileMask;
		if (Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.ReadCollision(tx, ty, out var local)) {
			if (!local.BlocksRay || local.Type == BarrierType) return 0;
			if (World.NoitaTileKinds.IsNoitaTile(local.Type) && World.NoitaTileKinds.Of(local.Material) is World.NoitaTileKind.Plant or World.NoitaTileKind.Cloud) return 0;
			material = local.Material;
			return local.Pixels & ~NativeOpen(tx, ty, local);
		}
		Tile t = Main.tile[tx, ty];
		if (!t.HasTile || t.IsActuated) return 0;
		ushort type = t.TileType;
		if (World.NoitaTileKinds.IsNoitaTile(type)) {
			ushort m = World.NoitaTileData.MaterialAt(tx, ty);
			World.NoitaTileKind kind = World.NoitaTileKinds.Of(m);
			if (kind is World.NoitaTileKind.Plant or World.NoitaTileKind.Cloud)
				return 0;
			material = kind == World.NoitaTileKind.Sacred || !MatterSystem.ChemistryAllowed(tx, ty) ? (ushort)0 : m;
			return World.NoitaTileData.PixelsAt(tx, ty);
		}
		if (!Main.tileSolid[type] || Main.tileSolidTop[type])
			return 0;
		if (type == BarrierType)
			return 0; // a static body's stand-in for Terraria: its cells are the real wall
		material = MatterSystem.MaterialOfTile(tx, ty, t);
		if (GroundBites.TryGetBite(tx, ty, out ulong bite))
			return bite;
		ulong open = NativeTerrainMasks.ForMatter(tx, ty, t);
		return GroundBites.ShapeMask(t) & ~(open != 0 && !CrystallizedAppearance.Draws(tx, ty) ? open : 0);
	}

	/// <summary>Same solid mask as <see cref="SolidMask"/> without resolving the tile's Noita material id.</summary>
	internal static ulong SolidMaskOnly(int tx, int ty)
	{
		if (!WorldGen.InWorld(tx, ty))
			return WorldScale.FullTileMask;
		ushort barrier = BarrierType;
		if (Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.ReadCollision(tx, ty, out var local)) {
			if (!local.BlocksRay || (barrier != 0 && local.Type == barrier)) return 0;
			if (World.NoitaTileKinds.IsNoitaTile(local.Type) && World.NoitaTileKinds.Of(local.Material) is World.NoitaTileKind.Plant or World.NoitaTileKind.Cloud) return 0;
			return local.Pixels & ~NativeOpen(tx, ty, local);
		}
		Tile t = Main.tile[tx, ty];
		if (!t.HasTile || t.IsActuated) return 0;
		ushort type = t.TileType;
		if (World.NoitaTileKinds.IsNoitaTile(type)) {
			ushort m = World.NoitaTileData.MaterialAt(tx, ty);
			World.NoitaTileKind kind = World.NoitaTileKinds.Of(m);
			if (kind is World.NoitaTileKind.Plant or World.NoitaTileKind.Cloud)
				return 0;
			return World.NoitaTileData.PixelsAt(tx, ty);
		}
		if (!Main.tileSolid[type] || Main.tileSolidTop[type] || (barrier != 0 && type == barrier))
			return 0;
		if (GroundBites.TryGetBite(tx, ty, out ulong bite))
			return bite;
		ulong open = NativeTerrainMasks.ForMatter(tx, ty, t);
		return GroundBites.ShapeMask(t) & ~(open != 0 && !CrystallizedAppearance.Draws(tx, ty) ? open : 0);
	}

	/// <summary>Which of a tile's native cells its shape covers.</summary>
	public static bool Covers(SlopeType slope, bool half, int lx, int ly) =>
		PixelMasks.Covers(half ? PixelMasks.Half : (int)slope, lx, ly);

	internal static ulong NativeOpen(int x, int y, in PredictedTerrainTile tile) =>
		(tile.Flags & PredictedTileFlags.Bitten) == 0 &&
		NativeTerrainMasks.Open(x, y, tile.Type, tile.FrameX, tile.FrameY, tile.Shape) is var open && open != 0 &&
		!CrystallizedAppearance.Draws(x, y) ? open : 0;
}

/// <summary>Terraria's liquids for the matter layer (1 water, 2 lava, 3 honey, 4 shimmer ↔ LiquidID + 1).</summary>
public sealed class TerrariaLiquids : ILiquidHost, IBarrelLiquidHost
{
	public byte LiquidAt(int tx, int ty, out byte amount)
	{
		amount = 0;
		if (!WorldGen.InWorld(tx, ty))
			return 0;
		Tile t = Main.tile[tx, ty];
		amount = t.LiquidAmount;
		return amount == 0 ? (byte)0 : (byte)(t.LiquidType + 1);
	}

	public void SetLiquid(int tx, int ty, byte kind, byte amount)
	{
		if (!WorldGen.InWorld(tx, ty))
			return;
		WriteLiquid(tx, ty, kind, amount);
		NotifyLiquidWritten(tx, ty);
	}

	bool IBarrelLiquidHost.TryWriteBarrelLiquid(CellWorld owner, ReadOnlySpan<BarrelLiquidChange> moves)
	{
		if (!Program.IsMainThread || !Authority.Write() || !ReferenceEquals(owner, MatterSystem.World) ||
			TWorld.Instance is not { } running)
			return false;
		foreach (var move in moves)
			if (!WorldGen.InWorld(move.X, move.Y) || LiquidAt(move.X, move.Y, out byte amount) != move.BeforeKind ||
				amount != move.Before || TileSolids.SolidMask(move.X, move.Y, out _) != move.SolidMask ||
				Sealed(move.X, move.Y) != move.Sealed)
				return false;
		if (LiteWorldState.IsSaving(running))
			return false;
		foreach (var move in moves) WriteLiquid(move.X, move.Y, move.Kind, move.After);
		return true;
	}

	void IBarrelLiquidHost.PublishBarrelLiquid(ReadOnlySpan<BarrelLiquidChange> moves)
	{
		foreach (var move in moves) NotifyLiquidWritten(move.X, move.Y);
	}

	private static void WriteLiquid(int tx, int ty, byte kind, byte amount)
	{
		Tile t = Main.tile[tx, ty];
		bool changed = t.LiquidAmount != amount || amount != 0 && t.LiquidType + 1 != kind;
		if (kind == 0 || amount == 0) {
			t.LiquidAmount = 0;
		}
		else {
			t.LiquidType = kind - 1;
			t.LiquidAmount = amount;
		}
		if (changed && Main.netMode == NetmodeID.Server)
			Multiplayer.CastMatterDelivery.Wrote(tx * WorldScale.NoitaPixelsPerTile, ty * WorldScale.NoitaPixelsPerTile);
	}

	private static void NotifyLiquidWritten(int tx, int ty)
	{
		MatterSystem.HostLiquidChanged(tx, ty);
		MatterSystem.NotifyInternalAddWater(tx, ty);
		WorldGen.SquareTileFrame(tx, ty, resetFrame: false);
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.TileChanged(tx, ty);
	}

	/// <summary>
	/// A Terraria block, full, sloped or half: Terraria's flow leaves the liquid in a solid tile alone and moves none into
	/// one (Liquid.Update), so a pool behind a slope or a half block stays a pool. Noita ground and bitten tiles have shapes
	/// of their own pixels, which liquid passes as in Noita.
	/// </summary>
	public bool Sealed(int tx, int ty)
	{
		if (!WorldGen.InWorld(tx, ty))
			return true;
		if (Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.ReadCollision(tx, ty, out var tile))
			return tile.BlocksRay && (tile.Flags & PredictedTileFlags.Bitten) == 0 && tile.Type != Terraria.ModLoader.ModContent.TileType<BarrierTile>() &&
				!World.NoitaTileKinds.IsNoitaTile(tile.Type);
		Tile t = Main.tile[tx, ty];
		return t.HasTile && !t.IsActuated && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] &&
			t.TileType != Terraria.ModLoader.ModContent.TileType<BarrierTile>() && !World.NoitaTileKinds.IsNoitaTile(t.TileType) &&
			!GroundBites.TryGetBite(tx, ty, out _);
	}

	public bool WaterPassage(int tx, int ty) => LiquidPassage(tx, ty, 1);

	public bool LiquidPassage(int tx, int ty, byte kind)
	{
		if (kind == 0 || !WorldGen.InWorld(tx, ty)) return false;
		// Full-block sprite corner apertures (NativeTerrainMasks) only exchange non-erosive water/shimmer;
		// resting lava and honey pools keep full solid banks sealed (visual seams stay rendered by WaterSeamCoverage),
		// while genuine slopes and half-blocks pass all four host liquids.
		bool allowFullBlockAperture = kind is 1 or 4;
		if (Multiplayer.TerrainPrediction.Simulating && Multiplayer.TerrainPrediction.ReadCollision(tx, ty, out var changed))
			return changed.BlocksRay && (changed.Flags & PredictedTileFlags.Bitten) == 0 && Ordinary(changed.Type) &&
				(changed.Shape != PixelMasks.Solid || allowFullBlockAperture && TileSolids.NativeOpen(tx, ty, changed) != 0);
		Tile tile = Main.tile[tx, ty];
		return tile.HasUnactuatedTile && Ordinary(tile.TileType) && !GroundBites.TryGetBite(tx, ty, out _) &&
			(tile.BlockType != BlockType.Solid || allowFullBlockAperture && NativeTerrainMasks.ForMatter(tx, ty, tile) != 0 && !CrystallizedAppearance.Draws(tx, ty));

		static bool Ordinary(ushort type) => Main.tileSolid[type] && !Main.tileSolidTop[type] && !Main.tileFrameImportant[type] &&
			type != Terraria.ModLoader.ModContent.TileType<BarrierTile>() && !NoitaTileKinds.IsNoitaTile(type);
	}
}

/// <summary>Places the Terraria tile a resting block of cheap matter crystallizes into (FusionMap.CrystalTile).</summary>
public sealed class TerrariaTiles : ITileHost
{
	public bool Crystallize(int tx, int ty, ushort material)
	{
		var sources = MatterSystem.World?.ActiveSources(CellCastOrigin.Current);
		using var operation = SpellTerrain.Settle(sources, tx, ty, SpellTerrain.SettlementKind.Crystal);
		if (!MatterSystem.TryCrystalTile(material, out ushort type) || !WorldGen.InWorld(tx, ty, 2))
			return false;
		if (!CrystallizedAppearance.TrySourceSkin(tx, ty, out uint skin))
			return false;
		if (skin != 0) type = (ushort)CellSkin.TileType(skin);
		Tile t = Main.tile[tx, ty];
		var foreground = new SpellTerrain.Foreground(tx, ty);
		bool privateCast = Multiplayer.TerrainPrediction.Simulating;
		CellWorld activeWorld = privateCast ? Multiplayer.TerrainPrediction.SimulationMatter : MatterSystem.World;
		ILiquidHost liquids = SpellTerrain.Liquids;
		liquids.LiquidAt(tx, ty, out byte amount);
		if (foreground.HasTile || amount >= WorldScale.LiquidPerPixel || !TerrainProtection.CanDamageTile(tx, ty))
			return false;
		var box = new Rectangle(tx * 16, ty * 16, 16, 16);
		foreach (Player p in Main.ActivePlayers)
			if (p.Hitbox.Intersects(box))
				return false; // never bury a player in a tile
		bool CanReceiveSubPixelLiquid(int nx, int ny, byte liquidKind)
		{
			// Match Terraria.Liquid.AddWater's [5, maxTiles - 5) border so evicted liquid is always routable.
			if (!WorldGen.InWorld(nx, ny, 5))
				return false;
			if (privateCast && !Multiplayer.TerrainPrediction.Known(nx, ny))
				return false;
			if (liquids.Sealed(nx, ny))
				return false;
			var neighbor = new SpellTerrain.Foreground(nx, ny);
			if (neighbor.Active && Main.tileSolid[neighbor.Type] && !Main.tileSolidTop[neighbor.Type])
				return false;
			// Never push liquid into protected or liquid-vulnerable foreground tiles (torches, ropes, platforms, housing furniture).
			if (neighbor.HasTile) {
				if (!TerrainProtection.CanDamageTile(nx, ny))
					return false;
				bool diesInLiquid = !neighbor.Changed
					? (liquidKind == 2 ? TileObjectData.CheckLavaDeath(neighbor.Host) : TileObjectData.CheckWaterDeath(neighbor.Host))
					: (liquidKind == 2 ? Main.tileLavaDeath[neighbor.Type] : Main.tileWaterDeath[neighbor.Type]) ||
					  (neighbor.Host.HasTile && neighbor.Host.TileType == neighbor.Type &&
					   (liquidKind == 2 ? TileObjectData.CheckLavaDeath(neighbor.Host) : TileObjectData.CheckWaterDeath(neighbor.Host)));
				if (diesInLiquid)
					return false;
			}
			return true;
		}
		var appearance = CrystallizedAppearance.Capture(tx, ty, material);
		if (privateCast) {
			if (CastEvents.Current is not { } key || !Multiplayer.TerrainPrediction.TryPlaceStyled(key,
				tx, ty, type, material, PixelMasks.Full, skin, appearance))
				return false;
			if (amount > 0)
				HostLiquidTransfer.TryEvictSubPixelRemainder(liquids, tx, ty, CanReceiveSubPixelLiquid, activeWorld);
			return true;
		}
		if (!Authority.Write() || Multiplayer.CastOwnerGround.DelegatesPlacement(tx, ty, type)) return false;
		using var nativePlacement = CrystallizedMotion.BeginPlacement(tx, ty, appearance != null ? material : (ushort)0);
		Multiplayer.TerrainPrediction.BeforeAuthoritative(tx, ty);
		ushort placedType = type == TileID.Grass ? TileID.Dirt : type;
		if (!WorldGen.PlaceTile(tx, ty, placedType, mute: true, forced: true) || !Main.tile[tx, ty].HasTile)
			return false;
		if (type == TileID.Grass) t.TileType = type;
		if (skin != 0) {
			t.TileColor = (byte)CellSkin.Paint(skin);
			t.IsTileFullbright = CellSkin.Fullbright(skin);
			t.IsTileInvisible = CellSkin.Invisible(skin);
		}
		if (amount > 0)
			HostLiquidTransfer.TryEvictSubPixelRemainder(liquids, tx, ty, CanReceiveSubPixelLiquid, activeWorld,
				beforeNeighborWrite: static (nx, ny) => Multiplayer.TerrainPrediction.BeforeAuthoritative(nx, ny),
				afterNeighborWrite: (nx, ny) => {
					Multiplayer.TerrainPrediction.NoteAuthoritative(nx, ny);
					activeWorld?.Disturb(nx, ny);
				});
		CrystallizedAppearance.Record(tx, ty, material, appearance);
		WorldGen.SquareTileFrame(tx, ty);
		Multiplayer.TerrainPrediction.NoteAuthoritative(tx, ty);
		if (Main.netMode == NetmodeID.Server)
			Multiplayer.WorldReplication.TileChanged(tx, ty);
		return true;
	}
}
