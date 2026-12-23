using System;
using System.Collections.Generic;
using System.IO;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>
/// Authoritative host-to-CellWorld coupling for actuators, one-way wiring electricity,
/// falling sand wake, Terraria explosive terrain/rigid-body destruction, and throttled dynamic
/// fire/water projectile cell interactions.
/// </summary>
public sealed class TerrariaMatterCouplingSystem : ModSystem
{
	internal static readonly MatterCouplingBudget Budget = new();
	private static readonly TerrariaExplosionSyncTracker ExplosionSync = new();
	private static ulong _clientReportTick;
	private static readonly HashSet<(int WhoAmI, int Identity, int Type)> ClientReportedThisTick = new();

	internal static void ClearNetworkState()
	{
		ExplosionSync.Clear();
		_clientReportTick = 0;
		ClientReportedThisTick.Clear();
	}

	public override void Load()
	{
		On_Wiring.DeActive += OnWiringDeActive;
		On_Wiring.ReActive += OnWiringReActive;
		On_Wiring.HitWireSingle += OnWiringHitWireSingle;
		On_Projectile.ExplodeTiles += OnProjectileExplodeTiles;
	}

	public override void Unload()
	{
		On_Wiring.DeActive -= OnWiringDeActive;
		On_Wiring.ReActive -= OnWiringReActive;
		On_Wiring.HitWireSingle -= OnWiringHitWireSingle;
		On_Projectile.ExplodeTiles -= OnProjectileExplodeTiles;
		Budget.Reset();
		ClearNetworkState();
	}

	public override void OnWorldLoad()
	{
		Budget.Reset();
		ClearNetworkState();
	}

	public override void OnWorldUnload()
	{
		Budget.Reset();
		ClearNetworkState();
	}

	private static void OnWiringDeActive(On_Wiring.orig_DeActive orig, int i, int j)
	{
		orig(i, j);
		NotifyActuatorTileChanged(i, j);
	}

	private static void OnWiringReActive(On_Wiring.orig_ReActive orig, int i, int j)
	{
		orig(i, j);
		NotifyActuatorTileChanged(i, j);
	}

	private static void NotifyActuatorTileChanged(int i, int j)
	{
		if (!Authority.Write() || MatterSystem.World == null || !WorldGen.InWorld(i, j))
			return;
		MatterSystem.TileChanged(i, j, wake: true);
		if (Main.netMode == NetmodeID.Server)
			WorldReplication.TileChanged(i, j);
	}

	// Strictly one-way: Wiring -> CellWorld Electricity. Ordinary CellWorld Electricity never calls Wiring.TripWire.
	private static void OnWiringHitWireSingle(On_Wiring.orig_HitWireSingle orig, int i, int j)
	{
		bool inWorld = WorldGen.InWorld(i, j);
		bool beforeSolid = inWorld && IsSolidNonPlatform(Main.tile[i, j]);
		ushort beforeType = inWorld ? Main.tile[i, j].TileType : (ushort)0;
		orig(i, j);
		if (inWorld) {
			Tile after = Main.tile[i, j];
			if (IsSolidNonPlatform(after) != beforeSolid ||
				(beforeType != after.TileType && (beforeType is TileID.Grate or TileID.GrateClosed || after.TileType is TileID.Grate or TileID.GrateClosed)))
				NotifyActuatorTileChanged(i, j);
		}

		if (!Authority.Write() || TWorld.Instance == null || MatterSystem.World is not { } cells ||
			cells.Rules is not { } rules || NoitaWorldConfig.MatterOnTiles == MatterTileMode.Off ||
			!WorldGen.InWorld(i, j, 1))
			return;

		ulong tick = Main.GameUpdateCount;
		if (!Budget.CanTriggerWirePulse(i, j, tick) || !MatterSystem.ChemistryAllowed(i, j))
			return;

		if (!HasConductiveCouplingJunction(cells, rules, i, j))
			return;

		if (!Budget.TryConsumeWirePulse(i, j, tick))
			return;

		var (cx, cy) = MatterCouplingBudget.TileCenterNoitaCell(i, j);
		NoitaEntity walker = Electric.SpawnWalker(TWorld.Instance, cx, cy, dpsOwnerSlot: -1);
		if (walker?.First<ElectricityBehaviour>()?.Spark is { } spark)
			spark.AllowHeat = static (x, y) => MatterSystem.ChemistryAllowed(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
	}

	private static bool HasConductiveCouplingJunction(CellWorld cells, NoitaMaterials rules, int tx, int ty)
	{
		Tile tile = Main.tile[tx, ty];
		if (!tile.RedWire && !tile.BlueWire && !tile.GreenWire && !tile.YellowWire && !tile.HasActuator)
			return false;

		if (tile.LiquidAmount > 0) {
			int liquidKind = tile.LiquidType + 1;
			ushort liquidMaterial = (uint)liquidKind < (uint)rules.LiquidMaterial.Length ? rules.LiquidMaterial[liquidKind] : (ushort)0;
			if (liquidMaterial != 0 && rules.ConductiveLiquid[liquidMaterial])
				return true;
		}

		int x0 = tx << WorldScale.TileBits;
		int y0 = ty << WorldScale.TileBits;
		for (int ly = 0; ly < WorldScale.NoitaPixelsPerTile; ly++) {
			int y = y0 + ly;
			for (int lx = 0; lx < WorldScale.NoitaPixelsPerTile; lx++) {
				int x = x0 + lx;
				ushort cellMat = cells.Get(x, y);
				if (cellMat != 0 && rules.Conductive[cellMat])
					return true;
				if (ElectricBodies.At(x, y) != 0)
					return true;
				ushort looked = cells.Electricity.Look(x, y, out bool occupied);
				if (occupied && looked != 0 && rules.ConductiveLiquid[looked])
					return true;
			}
		}

		if (tile.HasUnactuatedTile && IsMetalHazardTile(tile.TileType)) {
			int minX = x0 - 1;
			int maxX = x0 + WorldScale.NoitaPixelsPerTile;
			int minY = y0 - 1;
			int maxY = y0 + WorldScale.NoitaPixelsPerTile;
			for (int y = minY; y <= maxY; y++) {
				for (int x = minX; x <= maxX; x++) {
					if ((uint)x >= (uint)cells.Width || (uint)y >= (uint)cells.Height)
						continue;
					ushort looked = cells.Electricity.Look(x, y, out bool occupied);
					if (occupied && looked != 0 && (rules.Conductive[looked] || rules.ConductiveLiquid[looked]))
						return true;
				}
			}
		}

		return false;
	}

	private static bool IsSolidNonPlatform(Tile tile) =>
		tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];

	private static bool IsMetalHazardTile(ushort tileType) => tileType is
		TileID.Traps or
		TileID.GeyserTrap or
		TileID.Spikes or
		TileID.InletPump or
		TileID.OutletPump or
		TileID.LandMine;

	internal static bool TryGetVanillaExplosion(Projectile projectile, out TerrariaBlastSpec spec)
	{
		if (projectile == null) {
			spec = default;
			return false;
		}
		return TerrariaExplosionRules.TryGetVanillaBlastSpec(projectile.type, Main.getGoodWorld, Main.remixWorld, out spec);
	}

	// Multiplayer client reports exact owner-side ExplodeTiles coordinates/directions (and modded explosives)
	// to the authoritative server; singleplayer and server-owned modded explosives run directly here while
	// vanilla explosives run once in TerrariaMatterCouplingProjectile.OnKill (deduped via ExplosionSync on server).
	private static void OnProjectileExplodeTiles(
		On_Projectile.orig_ExplodeTiles orig,
		Projectile self,
		Vector2 compareSpot,
		int radius,
		int minI,
		int maxI,
		int minJ,
		int maxJ,
		bool wallSplode)
	{
		orig(self, compareSpot, radius, minI, maxI, minJ, maxJ, wallSplode);

		if (self == null || Main.gameMenu || WorldGen.gen || radius <= 0)
			return;

		if (Main.netMode == NetmodeID.MultiplayerClient) {
			if (self.owner == Main.myPlayer && NetworkSession.Ready && NetworkSession.Client != null)
				SendClientExplosionReport(self, compareSpot, radius, minI, maxI, minJ, maxJ);
			return;
		}

		if (!Authority.Write() || MatterSystem.World is not { } cells || cells.Rules is null)
			return;
		if (TryGetVanillaExplosion(self, out _))
			return;

		int clampedMinI = Math.Max(0, minI);
		int clampedMaxI = Math.Min(Main.maxTilesX - 1, maxI);
		int clampedMinJ = Math.Max(0, minJ);
		int clampedMaxJ = Math.Min(Main.maxTilesY - 1, maxJ);
		if (clampedMinI > clampedMaxI || clampedMinJ > clampedMaxJ)
			return;

		ApplyClampedCircleBlast(cells, compareSpot, radius, clampedMinI, clampedMaxI, clampedMinJ, clampedMaxJ);
	}

	private static void SendClientExplosionReport(
		Projectile self,
		Vector2 compareSpot,
		int radius,
		int minI,
		int maxI,
		int minJ,
		int maxJ)
	{
		if (self.identity is < 0 or > TerrariaExplosionRules.MaxExplosionIdentity || self.type <= ProjectileID.None ||
			!float.IsFinite(compareSpot.X) || !float.IsFinite(compareSpot.Y))
			return;

		bool isVanilla = TryGetVanillaExplosion(self, out TerrariaBlastSpec vanillaSpec);
		if (!isVanilla && self.type < ProjectileID.Count)
			return;

		bool isScarab = isVanilla && vanillaSpec.Shape == TerrariaBlastShape.ScarabTunnel;
		int clampedMinI = 0, clampedMaxI = 0, clampedMinJ = 0, clampedMaxJ = 0;
		if (!isScarab) {
			clampedMinI = Math.Max(0, minI);
			clampedMaxI = Math.Min(Main.maxTilesX - 1, maxI);
			clampedMinJ = Math.Max(0, minJ);
			clampedMaxJ = Math.Min(Main.maxTilesY - 1, maxJ);
			if (clampedMinI > clampedMaxI || clampedMinJ > clampedMaxJ)
				return;
		}

		// Deduplicate per projectile per tick (e.g., Scarab Bomb loops ExplodeTiles 15..21 times inside Kill).
		ulong tick = Main.GameUpdateCount;
		if (tick != _clientReportTick) {
			ClientReportedThisTick.Clear();
			_clientReportTick = tick;
		}
		if (!ClientReportedThisTick.Add((self.whoAmI, self.identity, self.type)))
			return;

		if (isScarab) {
			float toOwnerX = 0f, toOwnerY = 0f;
			if ((uint)self.owner < (uint)Main.maxPlayers && Main.player[self.owner] is { active: true } ownerPlayer) {
				toOwnerX = ownerPlayer.Center.X - self.Center.X;
				toOwnerY = ownerPlayer.Center.Y - self.Center.Y;
			}
			var (dirX, dirY, _) = TerrariaExplosionRules.ScarabTunnelDirection(toOwnerX, toOwnerY);
			var scarabReport = new TerrariaExplosionReport(
				self.identity, self.type, TerrariaBlastShape.ScarabTunnel,
				compareSpot.X, compareSpot.Y, 0, 0, 0, 0, 0, (sbyte)dirX, (sbyte)dirY);
			NetworkSession.Send(NetworkSession.Client, PacketKind.TerrariaExplosion, scarabReport.Write);
			return;
		}

		var circleReport = new TerrariaExplosionReport(
			self.identity, self.type, TerrariaBlastShape.Circle,
			compareSpot.X, compareSpot.Y, Math.Clamp(radius, 1, short.MaxValue),
			clampedMinI, clampedMaxI, clampedMinJ, clampedMaxJ, 0, 0);
		NetworkSession.Send(NetworkSession.Client, PacketKind.TerrariaExplosion, circleReport.Write);
	}

	internal static void ReceiveExplosion(NetworkPeer peer, BinaryReader reader)
	{
		TerrariaExplosionReport report = TerrariaExplosionReport.Read(reader);
		Protocol.End(reader);

		if (Main.netMode != NetmodeID.Server || Main.gameMenu || WorldGen.gen ||
			!Authority.Write() || MatterSystem.World is not { Rules: not null } cells)
			return;

		int sender = peer.Guard.Sender;
		if ((uint)sender >= (uint)Main.maxPlayers || !Main.player[sender].active || !WorldReplication.InteractionReady(peer))
			return;

		ulong tick = Main.GameUpdateCount;
		Projectile active = FindActiveOwnedProjectile(sender, report.Identity);
		var decision = ExplosionSync.EvaluatePacket(sender, report.Identity, tick, active != null, out var recentDeath);
		if (decision is TerrariaExplosionSyncTracker.PacketDecision.DuplicateSkip or TerrariaExplosionSyncTracker.PacketDecision.RejectNoProjectile)
			return;

		if (decision == TerrariaExplosionSyncTracker.PacketDecision.AcceptRecentDeath) {
			if (report.ProjectileType < ProjectileID.Count || report.ProjectileType >= ProjectileLoader.ProjectileCount ||
				recentDeath.ProjectileType != report.ProjectileType || report.Shape != TerrariaBlastShape.Circle)
				return;
			if (!TerrariaExplosionRules.IsReportedCenterWithinLimit(report.CenterX, report.CenterY, recentDeath.CenterX, recentDeath.CenterY))
				return;
			if (!TerrariaExplosionRules.TryClampModdedBlastArea(
					report.CenterX, report.CenterY, report.RadiusTiles,
					report.MinI, report.MaxI, report.MinJ, report.MaxJ,
					Main.maxTilesX, Main.maxTilesY,
					out int effRadius, out int cMinI, out int cMaxI, out int cMinJ, out int cMaxJ))
				return;

			ExplosionSync.ConsumeRecentDeath(sender, report.Identity);
			ApplyClampedCircleBlast(cells, new Vector2(report.CenterX, report.CenterY), effRadius, cMinI, cMaxI, cMinJ, cMaxJ);
			return;
		}

		// Active owned projectile path: verify exact type and anti-cheat distance before marking handled.
		if (active == null || active.type != report.ProjectileType)
			return;
		if (!TerrariaExplosionRules.IsReportedCenterWithinLimit(report.CenterX, report.CenterY, active.Center.X, active.Center.Y))
			return;

		Vector2 reportedCenter = new(report.CenterX, report.CenterY);
		if (TryGetVanillaExplosion(active, out TerrariaBlastSpec vanillaSpec)) {
			if (vanillaSpec.Shape == TerrariaBlastShape.ScarabTunnel) {
				if (report.Shape != TerrariaBlastShape.ScarabTunnel ||
					!TerrariaExplosionRules.TryValidateScarabDirection(report.DirX, report.DirY, out int steps))
					return;
				ExplosionSync.MarkPacketHandled(sender, report.Identity, tick);
				Point originTile = reportedCenter.ToTileCoordinates();
				ApplyTunnelBlast(cells, originTile.X, originTile.Y, report.DirX, report.DirY, steps, vanillaSpec.RadiusTiles, reportedCenter);
				return;
			}

			if (vanillaSpec.Shape == TerrariaBlastShape.Circle && vanillaSpec.RadiusTiles > 0 &&
				report.Shape == TerrariaBlastShape.Circle) {
				ExplosionSync.MarkPacketHandled(sender, report.Identity, tick);
				var (cx, cy) = Matter.Cell(reportedCenter);
				ApplyCircleBlast(cells, cx, cy, vanillaSpec.RadiusTiles * WorldScale.NoitaPixelsPerTile,
					reportedCenter, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
			}
			return;
		}

		// Non-vanilla (modded) explosive projectile: block spoofed vanilla non-explosive IDs and clamp radius/bounds.
		if (active.type < ProjectileID.Count || active.type >= ProjectileLoader.ProjectileCount ||
			report.Shape != TerrariaBlastShape.Circle)
			return;
		if (!TerrariaExplosionRules.TryClampModdedBlastArea(
				report.CenterX, report.CenterY, report.RadiusTiles,
				report.MinI, report.MaxI, report.MinJ, report.MaxJ,
				Main.maxTilesX, Main.maxTilesY,
				out int moddedRadius, out int minI, out int maxI, out int minJ, out int maxJ))
			return;

		ExplosionSync.MarkPacketHandled(sender, report.Identity, tick);
		ApplyClampedCircleBlast(cells, reportedCenter, moddedRadius, minI, maxI, minJ, maxJ);
	}

	internal static bool TryBeginServerVanillaKill(Projectile projectile)
	{
		if (Main.netMode != NetmodeID.Server || projectile == null ||
			projectile.owner is < 0 or >= Main.maxPlayers ||
			projectile.identity is < 0 or > TerrariaExplosionRules.MaxExplosionIdentity)
			return true;
		return ExplosionSync.TryBeginVanillaKill(projectile.owner, projectile.identity, Main.GameUpdateCount);
	}

	internal static void RecordServerModdedKill(Projectile projectile)
	{
		if (Main.netMode != NetmodeID.Server || projectile == null ||
			projectile.type < ProjectileID.Count ||
			projectile.owner is < 0 or >= Main.maxPlayers ||
			projectile.identity is < 0 or > TerrariaExplosionRules.MaxExplosionIdentity)
			return;
		ExplosionSync.RecordModdedKill(
			projectile.owner, projectile.identity, projectile.type,
			projectile.Center.X, projectile.Center.Y, Main.GameUpdateCount);
	}

	private static Projectile FindActiveOwnedProjectile(int owner, int identity)
	{
		for (int i = 0; i < Main.maxProjectiles; i++) {
			Projectile candidate = Main.projectile[i];
			if (candidate != null && candidate.active && candidate.owner == owner && candidate.identity == identity)
				return candidate;
		}
		return null;
	}

	private static void ApplyClampedCircleBlast(
		CellWorld cells,
		Vector2 compareSpot,
		int radiusTiles,
		int clampedMinI,
		int clampedMaxI,
		int clampedMinJ,
		int clampedMaxJ)
	{
		var (cx, cy) = Matter.Cell(compareSpot);
		int radiusCells = (int)Math.Min((long)radiusTiles * WorldScale.NoitaPixelsPerTile, int.MaxValue);
		int minCellX = clampedMinI << WorldScale.TileBits;
		int maxCellX = ((clampedMaxI + 1) << WorldScale.TileBits) - 1;
		int minCellY = clampedMinJ << WorldScale.TileBits;
		int maxCellY = ((clampedMaxJ + 1) << WorldScale.TileBits) - 1;
		ApplyCircleBlast(cells, cx, cy, radiusCells, compareSpot, minCellX, maxCellX, minCellY, maxCellY);
	}

	internal static void ApplyVanillaExplosion(CellWorld cells, Projectile projectile, TerrariaBlastSpec spec)
	{
		if (cells == null || cells.Rules == null || projectile == null)
			return;

		if (spec.Shape == TerrariaBlastShape.ScarabTunnel) {
			float toOwnerX = 0f, toOwnerY = 0f;
			if ((uint)projectile.owner < (uint)Main.maxPlayers && Main.player[projectile.owner] is { active: true } ownerPlayer) {
				toOwnerX = ownerPlayer.Center.X - projectile.Center.X;
				toOwnerY = ownerPlayer.Center.Y - projectile.Center.Y;
			}
			var (dirX, dirY, steps) = TerrariaExplosionRules.ScarabTunnelDirection(toOwnerX, toOwnerY);
			Point originTile = projectile.Center.ToTileCoordinates();
			ApplyTunnelBlast(cells, originTile.X, originTile.Y, dirX, dirY, steps, spec.RadiusTiles, projectile.Center);
			return;
		}

		if (spec.Shape == TerrariaBlastShape.Circle && spec.RadiusTiles > 0) {
			Vector2 center = projectile.Center;
			var (cx, cy) = Matter.Cell(center);
			int radiusCells = spec.RadiusTiles * WorldScale.NoitaPixelsPerTile;
			ApplyCircleBlast(cells, cx, cy, radiusCells, center, int.MinValue, int.MaxValue, int.MinValue, int.MaxValue);
		}
	}

	private static void ApplyCircleBlast(
		CellWorld cells,
		int centerX,
		int centerY,
		int radiusCells,
		Vector2 dropWorldPos,
		int minCellX,
		int maxCellX,
		int minCellY,
		int maxCellY)
	{
		var clearedByMaterial = new Dictionary<ushort, int>();
		var touchedTiles = new HashSet<(int tx, int ty)>();
		int cleared = TerrariaExplosionRules.ClearBlastCircle(
			cells, centerX, centerY, radiusCells, clearedByMaterial, touchedTiles,
			minCellX, maxCellX, minCellY, maxCellY);
		int rigidCleared = ClearRigidBodiesInCircle(
			cells, centerX, centerY, radiusCells, minCellX, maxCellX, minCellY, maxCellY, touchedTiles);
		if (cleared > 0 || rigidCleared > 0)
			FinishBlast(cells, dropWorldPos, cleared, rigidCleared, clearedByMaterial, touchedTiles);
	}

	private static void ApplyTunnelBlast(
		CellWorld cells,
		int originTileX,
		int originTileY,
		int dirX,
		int dirY,
		int steps,
		int halfWidthTiles,
		Vector2 dropWorldPos)
	{
		var clearedByMaterial = new Dictionary<ushort, int>();
		var touchedTiles = new HashSet<(int tx, int ty)>();
		int cleared = TerrariaExplosionRules.ClearBlastTunnel(
			cells, originTileX, originTileY, dirX, dirY, steps, halfWidthTiles, clearedByMaterial, touchedTiles);
		int rigidCleared = ClearRigidBodiesInTunnel(
			cells, originTileX, originTileY, dirX, dirY, steps, halfWidthTiles, touchedTiles);
		if (cleared > 0 || rigidCleared > 0)
			FinishBlast(cells, dropWorldPos, cleared, rigidCleared, clearedByMaterial, touchedTiles);
	}

	private static int ClearRigidBodiesInCircle(
		CellWorld cells,
		int centerX,
		int centerY,
		int radiusCells,
		int minCellX,
		int maxCellX,
		int minCellY,
		int maxCellY,
		HashSet<(int tx, int ty)> touchedTiles)
	{
		if (!BodyCells.HasCells || cells.Rules is not { } rules || radiusCells <= 0)
			return 0;

		long loX = Math.Max((long)centerX - radiusCells, minCellX);
		long hiX = Math.Min((long)centerX + radiusCells, maxCellX);
		long loY = Math.Max((long)centerY - radiusCells, minCellY);
		long hiY = Math.Min((long)centerY + radiusCells, maxCellY);
		if (cells.Width > 0) {
			loX = Math.Max(0, loX);
			hiX = Math.Min(cells.Width - 1, hiX);
		}
		if (cells.Height > 0) {
			loY = Math.Max(0, loY);
			hiY = Math.Min(cells.Height - 1, hiY);
		}
		if (loX > hiX || loY > hiY)
			return 0;

		int x0 = (int)loX, x1 = (int)hiX;
		int y0 = (int)loY, y1 = (int)hiY;
		if (!BodyCells.AnyInBoxFast(x0, y0, x1, y1))
			return 0;

		long r2 = (long)radiusCells * radiusCells;
		int tx0 = x0 >> WorldScale.TileBits, tx1 = x1 >> WorldScale.TileBits;
		int ty0 = y0 >> WorldScale.TileBits, ty1 = y1 >> WorldScale.TileBits;
		Dictionary<Body, bool> eligibleBodies = null;
		int cleared = 0;

		for (int ty = ty0; ty <= ty1; ty++) {
			int tileY0 = Math.Max(y0, ty << WorldScale.TileBits);
			int tileY1 = Math.Min(y1, ((ty + 1) << WorldScale.TileBits) - 1);
			for (int tx = tx0; tx <= tx1; tx++) {
				if (BodyCells.TileCoverage(tx, ty).Mask == 0)
					continue;
				int tileX0 = Math.Max(x0, tx << WorldScale.TileBits);
				int tileX1 = Math.Min(x1, ((tx + 1) << WorldScale.TileBits) - 1);
				bool tileTouched = false;
				for (int py = tileY0; py <= tileY1; py++) {
					long dy = (long)py - centerY;
					long dy2 = dy * dy;
					for (int px = tileX0; px <= tileX1; px++) {
						long dx = (long)px - centerX;
						if (dx * dx + dy2 > r2)
							continue;
						if (TryBlastRigidPixel(rules, px, py, ref eligibleBodies)) {
							cleared++;
							tileTouched = true;
						}
					}
				}
				if (tileTouched)
					touchedTiles.Add((tx, ty));
			}
		}

		if (cleared > 0) {
			int wakeCenterX = x0 + (x1 - x0) / 2;
			int wakeCenterY = y0 + (y1 - y0) / 2;
			int clampedHalfExtent = Math.Max(x1 - x0, y1 - y0) / 2 + 1;
			int wakeRadius = Math.Min(radiusCells, clampedHalfExtent) + WorldScale.NoitaPixelsPerTile;
			cells.WakeAround(wakeCenterX, wakeCenterY, wakeRadius);
		}

		return cleared;
	}

	private static int ClearRigidBodiesInTunnel(
		CellWorld cells,
		int originTileX,
		int originTileY,
		int dirX,
		int dirY,
		int steps,
		int halfWidthTiles,
		HashSet<(int tx, int ty)> touchedTiles)
	{
		if (!BodyCells.HasCells || cells.Rules is not { } rules || steps <= 0 || halfWidthTiles < 0 || (dirX == 0 && dirY == 0))
			return 0;

		var visitedTiles = new HashSet<(int tx, int ty)>();
		Dictionary<Body, bool> eligibleBodies = null;
		List<(int tx, int ty)> wakeTiles = null;
		int cleared = 0;

		for (int step = 0; step < steps; step++) {
			int centerTx = originTileX + dirX * step;
			int centerTy = originTileY + dirY * step;
			for (int ty = centerTy - halfWidthTiles; ty <= centerTy + halfWidthTiles; ty++) {
				for (int tx = centerTx - halfWidthTiles; tx <= centerTx + halfWidthTiles; tx++) {
					if (!visitedTiles.Add((tx, ty)) || BodyCells.TileCoverage(tx, ty).Mask == 0)
						continue;
					int x0 = tx << WorldScale.TileBits;
					int y0 = ty << WorldScale.TileBits;
					bool tileTouched = false;
					for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++) {
						for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
							if (TryBlastRigidPixel(rules, x0 + dx, y0 + dy, ref eligibleBodies)) {
								cleared++;
								tileTouched = true;
							}
						}
					}
					if (tileTouched) {
						touchedTiles.Add((tx, ty));
						(wakeTiles ??= new()).Add((tx, ty));
					}
				}
			}
		}

		if (wakeTiles != null) {
			const int halfTile = WorldScale.NoitaPixelsPerTile / 2;
			foreach (var (tx, ty) in wakeTiles)
				cells.WakeAround((tx << WorldScale.TileBits) + halfTile, (ty << WorldScale.TileBits) + halfTile, WorldScale.NoitaPixelsPerTile);
		}

		return cleared;
	}

	private static bool TryBlastRigidPixel(NoitaMaterials rules, int px, int py, ref Dictionary<Body, bool> eligibleBodies)
	{
		if (!BodyCells.TryImagePixel(px, py, out Body body, out NoitaComponent source, out var local, out ushort material) || material == 0)
			return false;

		eligibleBodies ??= new Dictionary<Body, bool>();
		if (!eligibleBodies.TryGetValue(body, out bool allowed)) {
			RigidBodyDescriptor desc = BodyDamage.Describe(body);
			allowed = RigidBodyInteractionRules.CanPickaxeBody(desc);
			eligibleBodies[body] = allowed;
		}
		if (!allowed)
			return false;

		int explicitDurability = -1;
		if (source is FallingGround { Mask: not null } loose) {
			int width = loose.Mask.GetLength(0);
			int index = local.Y * width + local.X;
			explicitDurability = loose.PixelHardness != null && (uint)index < (uint)loose.PixelHardness.Length
				? loose.PixelHardness[index]
				: loose.Hardness;
		}
		if (!TerrariaExplosionRules.CanBlastRigidPixel(rules, material, explicitDurability))
			return false;

		return BodyDamage.ConsumeGridCell(px, py, out _);
	}

	private static void FinishBlast(
		CellWorld cells,
		Vector2 dropWorldPos,
		int cellCleared,
		int rigidCleared,
		Dictionary<ushort, int> clearedByMaterial,
		HashSet<(int tx, int ty)> touchedTiles)
	{
		Matter.CellsTouched += cellCleared + rigidCleared;

		if (clearedByMaterial.Count > 0) {
			Dictionary<ushort, int> clearedByTile = null;
			foreach (var (material, pixelCount) in clearedByMaterial) {
				if (pixelCount <= 0 || !MatterSystem.TryCrystalTile(material, out ushort tileType) ||
					FusionMap.ItemOfCrystal(tileType) <= 0)
					continue;
				clearedByTile ??= new Dictionary<ushort, int>();
				clearedByTile[tileType] = clearedByTile.GetValueOrDefault(tileType) + pixelCount;
			}
			if (clearedByTile != null) {
				int centerTx = Math.Clamp((int)MathF.Floor(dropWorldPos.X / WorldScale.TileWorldPixels), 0, Main.maxTilesX - 1);
				int centerTy = Math.Clamp((int)MathF.Floor(dropWorldPos.Y / WorldScale.TileWorldPixels), 0, Main.maxTilesY - 1);
				int remainingDropBudget = TerrariaExplosionRules.MaxDropsPerExplosion;
				foreach (var (tileType, pixelCount) in clearedByTile) {
					if (remainingDropBudget <= 0)
						break;
					int itemType = FusionMap.ItemOfCrystal(tileType);
					if (itemType <= 0)
						continue;
					int items = GroundBites.CreditLoose(tileType, pixelCount);
					if (items <= 0)
						continue;
					int toDrop = Math.Min(items, remainingDropBudget);
					remainingDropBudget -= toDrop;
					Ledger.Spawn(
						"terraria explosion",
						new EntitySource_TileBreak(centerTx, centerTy),
						dropWorldPos,
						new Item(itemType, toDrop));
				}
			}
		}

		HashSet<(int tx, int ty)> reframedAbove = null;
		foreach (var (tx, ty) in touchedTiles) {
			DisturbLiquidAt(cells, tx, ty);
			DisturbLiquidAt(cells, tx - 1, ty);
			DisturbLiquidAt(cells, tx + 1, ty);
			DisturbLiquidAt(cells, tx, ty - 1);
			DisturbLiquidAt(cells, tx, ty + 1);

			int aboveY = ty - 1;
			if (WorldGen.InWorld(tx, aboveY, 1) && Main.tile[tx, aboveY].HasTile &&
				Main.tileSolid[Main.tile[tx, aboveY].TileType]) {
				reframedAbove ??= new HashSet<(int tx, int ty)>();
				if (reframedAbove.Add((tx, aboveY)))
					WorldGen.SquareTileFrame(tx, aboveY, resetFrame: false);
			}
		}
	}

	private static void DisturbLiquidAt(CellWorld cells, int tx, int ty)
	{
		if (WorldGen.InWorld(tx, ty) && Main.tile[tx, ty].LiquidAmount > 0)
			cells.Disturb(tx, ty);
	}
}

/// <summary>
/// Per-projectile coupling for falling sand/block wake, vanilla tile-destroying explosives,
/// and dynamic fire/water CellWorld interactions.
/// Static placed Torches, Campfires, and Furnaces are excluded and never auto-ignite CellWorld.
/// </summary>
public sealed class TerrariaMatterCouplingProjectile : GlobalProjectile
{
	private bool _hasTouchedCell;
	private ulong _lastCellTouchTick;
	private bool _hasScannedEmpty;
	private ulong _lastEmptyScanTick;

	public override bool InstancePerEntity => true;

	public override bool AppliesToEntity(Projectile projectile, bool lateInstantiation) =>
		lateInstantiation && (IsFallingBlockProjectile(projectile) ||
			IsVanillaTileExplosiveCandidate(projectile.type) ||
			IsIncendiaryProjectile(projectile.type) ||
			IsWaterExtinguishProjectile(projectile.type));

	public override void OnSpawn(Projectile projectile, IEntitySource source)
	{
		_hasTouchedCell = false;
		_lastCellTouchTick = 0;
		_hasScannedEmpty = false;
		_lastEmptyScanTick = 0;
	}

	public override void OnKill(Projectile projectile, int timeLeft)
	{
		if (Main.gameMenu || WorldGen.gen || !Authority.Write() || MatterSystem.World is not { } cells)
			return;

		if (IsFallingBlockProjectile(projectile)) {
			int tx = (int)MathF.Floor(projectile.Center.X / WorldScale.TileWorldPixels);
			int ty = (int)MathF.Floor(projectile.Center.Y / WorldScale.TileWorldPixels);
			if (!WorldGen.InWorld(tx, ty))
				return;

			// Only refresh tile solids and wake neighbors; never generate free CellWorld sand pixels.
			MatterSystem.TileChanged(tx, ty, wake: true);
			if (Main.netMode == NetmodeID.Server)
				WorldReplication.TileChanged(tx, ty);
			return;
		}

		if (TerrariaMatterCouplingSystem.TryGetVanillaExplosion(projectile, out TerrariaBlastSpec spec) &&
			TerrariaMatterCouplingSystem.TryBeginServerVanillaKill(projectile))
			TerrariaMatterCouplingSystem.ApplyVanillaExplosion(cells, projectile, spec);
	}

	public override void PostAI(Projectile projectile)
	{
		if (!projectile.active || !Authority.Write() || MatterSystem.World is not { } cells ||
			cells.Rules is not { } rules || NoitaWorldConfig.MatterOnTiles == MatterTileMode.Off)
			return;

		bool incendiary = IsIncendiaryProjectile(projectile.type);
		bool waterSpray = !incendiary && IsWaterExtinguishProjectile(projectile.type);
		if (!incendiary && !waterSpray)
			return;

		ulong tick = Main.GameUpdateCount;
		if (incendiary) {
			if (!MatterCouplingBudget.CanProjectileTouchCells(_hasTouchedCell, _lastCellTouchTick, tick) ||
				!MatterCouplingBudget.CanProjectileScanEmptyCells(_hasScannedEmpty, _lastEmptyScanTick, tick) ||
				!TerrariaMatterCouplingSystem.Budget.HasProjectileIgnitionBudget(tick))
				return;
			if (TryIgniteCellsNear(cells, rules, projectile.Center, tick)) {
				_hasTouchedCell = true;
				_lastCellTouchTick = tick;
				_hasScannedEmpty = false;
			}
			else {
				_hasScannedEmpty = true;
				_lastEmptyScanTick = tick;
			}
			return;
		}

		if (!MatterCouplingBudget.CanProjectileExtinguishCells(_hasTouchedCell, _lastCellTouchTick, tick) ||
			!TerrariaMatterCouplingSystem.Budget.HasProjectileExtinguishBudget(tick))
			return;
		TryExtinguishCellsNear(cells, projectile.Center, tick);
		_hasTouchedCell = true;
		_lastCellTouchTick = tick;
	}

	private static bool HasPopulatedChunkInBox(CellWorld cells, int minX, int minY, int maxX, int maxY)
	{
		int minChX = minX >> CellChunk.Bits;
		int maxChX = maxX >> CellChunk.Bits;
		int minChY = minY >> CellChunk.Bits;
		int maxChY = maxY >> CellChunk.Bits;
		for (int chy = minChY; chy <= maxChY; chy++) {
			for (int chx = minChX; chx <= maxChX; chx++) {
				CellChunk c = cells.ResidentChunk(chx, chy);
				if (c != null && c.Population > 0)
					return true;
			}
		}
		return false;
	}

	private static bool TryIgniteCellsNear(CellWorld cells, NoitaMaterials rules, Vector2 worldCenter, ulong tick)
	{
		var (cx, cy) = Matter.Cell(worldCenter);
		const int radius = MatterCouplingBudget.FireIgnitionRadiusNoitaPx;
		const int radiusSq = radius * radius;
		int minX = Math.Max(0, cx - radius);
		int maxX = Math.Min(cells.Width - 1, cx + radius);
		int minY = Math.Max(0, cy - radius);
		int maxY = Math.Min(cells.Height - 1, cy + radius);
		if (minX > maxX || minY > maxY)
			return false;

		bool hasLocalRigid = cells.RigidCells is { Count: > 0 } &&
			BodyCells.AnyInBoxFast(minX, minY, maxX, maxY);
		if (!hasLocalRigid && !HasPopulatedChunkInBox(cells, minX, minY, maxX, maxY))
			return false;

		int minTx = minX >> WorldScale.TileBits;
		int minTy = minY >> WorldScale.TileBits;
		int tileSpanX = (maxX >> WorldScale.TileBits) - minTx + 1;
		ulong tileCheckedMask = 0;
		ulong tileAllowedMask = 0;
		int cachedChX = int.MinValue;
		int cachedChY = int.MinValue;
		CellChunk chunk = null;
		bool any = false;

		for (int y = minY; y <= maxY; y++) {
			int dy = y - cy;
			int dySq = dy * dy;
			int ty = y >> WorldScale.TileBits;
			int chy = y >> CellChunk.Bits;
			int tileRowOffset = (ty - minTy) * tileSpanX;
			for (int x = minX; x <= maxX; x++) {
				int dx = x - cx;
				if (dx * dx + dySq > radiusSq)
					continue;

				int chx = x >> CellChunk.Bits;
				if (chx != cachedChX || chy != cachedChY) {
					cachedChX = chx;
					cachedChY = chy;
					chunk = cells.ResidentChunk(chx, chy);
				}
				if ((chunk == null || chunk.Population == 0) && !hasLocalRigid)
					continue;

				int tx = x >> WorldScale.TileBits;
				ulong tileBit = 1UL << (tileRowOffset + (tx - minTx));
				bool tileAllowed;
				if ((tileCheckedMask & tileBit) != 0) {
					tileAllowed = (tileAllowedMask & tileBit) != 0;
				}
				else {
					tileCheckedMask |= tileBit;
					tileAllowed = MatterSystem.ChemistryAllowed(tx, ty) && !TerrainProtection.IsBuilding(tx, ty);
					if (tileAllowed)
						tileAllowedMask |= tileBit;
				}
				if (!tileAllowed)
					continue;

				ushort mat = chunk != null && chunk.Population > 0
					? chunk.Mat[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)]
					: (ushort)0;
				if (mat == 0) {
					if (!hasLocalRigid || cells.RigidAt(x, y) is not { } rigid ||
						!rules.Burnable[rigid.Material] || rigid.Fire.Burning)
						continue;
				}
				else if (!rules.Burnable[mat] || cells.IsBurning(x, y)) {
					continue;
				}

				if (!TerrariaMatterCouplingSystem.Budget.HasProjectileIgnitionBudget(tick))
					return any;
				if (cells.Ignite(x, y)) {
					TerrariaMatterCouplingSystem.Budget.TryConsumeProjectileIgnition(tick);
					Matter.CellsTouched++;
					any = true;
				}
			}
		}

		return any;
	}

	private static void TryExtinguishCellsNear(CellWorld cells, Vector2 worldCenter, ulong tick)
	{
		var (cx, cy) = Matter.Cell(worldCenter);
		const int radius = MatterCouplingBudget.WaterExtinguishRadiusNoitaPx;
		const int radiusSq = radius * radius;
		int minX = Math.Max(0, cx - radius);
		int maxX = Math.Min(cells.Width - 1, cx + radius);
		int minY = Math.Max(0, cy - radius);
		int maxY = Math.Min(cells.Height - 1, cy + radius);
		if (minX > maxX || minY > maxY)
			return;

		bool hasLocalRigid = cells.RigidCells is { Count: > 0 } &&
			BodyCells.AnyInBoxFast(minX, minY, maxX, maxY);
		if (!hasLocalRigid && !HasPopulatedChunkInBox(cells, minX, minY, maxX, maxY))
			return;

		int minTx = minX >> WorldScale.TileBits;
		int minTy = minY >> WorldScale.TileBits;
		int tileSpanX = (maxX >> WorldScale.TileBits) - minTx + 1;
		ulong tileCheckedMask = 0;
		ulong tileAllowedMask = 0;
		int cachedChX = int.MinValue;
		int cachedChY = int.MinValue;
		CellChunk chunk = null;

		for (int y = minY; y <= maxY; y++) {
			int dy = y - cy;
			int dySq = dy * dy;
			int ty = y >> WorldScale.TileBits;
			int chy = y >> CellChunk.Bits;
			int tileRowOffset = (ty - minTy) * tileSpanX;
			for (int x = minX; x <= maxX; x++) {
				int dx = x - cx;
				if (dx * dx + dySq > radiusSq)
					continue;

				int chx = x >> CellChunk.Bits;
				if (chx != cachedChX || chy != cachedChY) {
					cachedChX = chx;
					cachedChY = chy;
					chunk = cells.ResidentChunk(chx, chy);
				}
				if ((chunk == null || chunk.Population == 0) && !hasLocalRigid)
					continue;

				int tx = x >> WorldScale.TileBits;
				ulong tileBit = 1UL << (tileRowOffset + (tx - minTx));
				bool tileAllowed;
				if ((tileCheckedMask & tileBit) != 0) {
					tileAllowed = (tileAllowedMask & tileBit) != 0;
				}
				else {
					tileCheckedMask |= tileBit;
					tileAllowed = MatterSystem.ChemistryAllowed(tx, ty) && !TerrainProtection.IsBuilding(tx, ty);
					if (tileAllowed)
						tileAllowedMask |= tileBit;
				}
				if (!tileAllowed)
					continue;

				if (!TerrariaMatterCouplingSystem.Budget.HasProjectileExtinguishBudget(tick))
					return;
				if (cells.Extinguish(x, y)) {
					TerrariaMatterCouplingSystem.Budget.TryConsumeProjectileExtinguish(tick);
					Matter.CellsTouched++;
				}
			}
		}
	}

	internal static bool IsFallingBlockProjectile(Projectile projectile)
	{
		int type = projectile.type;
		if ((uint)type < (uint)ProjectileID.Sets.FallingBlockTileItem.Length &&
			ProjectileID.Sets.FallingBlockTileItem[type] != null)
			return true;
		return projectile.aiStyle == ProjAIStyleID.FallingTile;
	}

	internal static bool IsVanillaTileExplosiveCandidate(int type) =>
		TerrariaExplosionRules.IsVanillaTileExplosiveCandidate(type);

	internal static bool IsIncendiaryProjectile(int type) => type is
		ProjectileID.WandOfSparkingSpark or
		ProjectileID.Spark or
		ProjectileID.Flames or
		ProjectileID.FlamesTrap or
		ProjectileID.FireArrow or
		ProjectileID.HellfireArrow or
		ProjectileID.BallofFire or
		ProjectileID.Flamelash or
		ProjectileID.ImpFireball or
		ProjectileID.Fireball or
		ProjectileID.CultistBossFireBall or
		ProjectileID.MolotovCocktail or
		ProjectileID.MolotovFire or
		ProjectileID.MolotovFire2 or
		ProjectileID.MolotovFire3 or
		ProjectileID.GreekFire1 or
		ProjectileID.GreekFire2 or
		ProjectileID.GreekFire3 or
		ProjectileID.CursedFlameFriendly or
		ProjectileID.CursedFlameHostile or
		ProjectileID.CursedDartFlame or
		ProjectileID.EyeFire or
		ProjectileID.InfernoFriendlyBolt or
		ProjectileID.InfernoFriendlyBlast or
		ProjectileID.InfernoHostileBolt or
		ProjectileID.InfernoHostileBlast or
		ProjectileID.Flare or
		ProjectileID.BlueFlare or
		ProjectileID.SpelunkerFlare or
		ProjectileID.CursedFlare or
		ProjectileID.RainbowFlare or
		ProjectileID.ShimmerFlare or
		ProjectileID.DD2BetsyFireball or
		ProjectileID.DD2BetsyFlameBreath or
		ProjectileID.DD2PhoenixBowShot or
		ProjectileID.DD2FlameBurstTowerT1Shot or
		ProjectileID.DD2FlameBurstTowerT2Shot or
		ProjectileID.DD2FlameBurstTowerT3Shot or
		ProjectileID.Daybreak or
		ProjectileID.SolarWhipSwordExplosion or
		ProjectileID.SpiritFlame;

	internal static bool IsWaterExtinguishProjectile(int type) => type is
		ProjectileID.WaterGun or
		ProjectileID.WaterStream or
		ProjectileID.WaterBolt or
		ProjectileID.RainFriendly or
		ProjectileID.RainNimbus or
		ProjectileID.HolyWater or
		ProjectileID.UnholyWater or
		ProjectileID.BloodWater or
		ProjectileID.PureSpray or
		ProjectileID.Bubble or
		ProjectileID.FlaironBubble;
}

/// <summary>
/// Allocation-free server hook that records short-window snapshots of dying client-owned modded
/// projectiles so a reordered <see cref="PacketKind.TerrariaExplosion"/> packet can still validate
/// after vanilla packet 29 (<c>KillProjectile</c>).
/// </summary>
public sealed class TerrariaExplosionModdedDeathTracker : GlobalProjectile
{
	public override void OnKill(Projectile projectile, int timeLeft)
	{
		if (Main.netMode == NetmodeID.Server && !Main.gameMenu && !WorldGen.gen &&
			projectile.type >= ProjectileID.Count)
			TerrariaMatterCouplingSystem.RecordServerModdedKill(projectile);
	}
}
