using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Cells;

/// <summary>Terrain-clearing footprint of a Terraria explosive projectile on the matter grid.</summary>
public enum TerrariaBlastShape : byte
{
	None,
	Circle,
	ScarabTunnel,
}

/// <summary>Resolved vanilla Terraria tile-destroying explosion shape and tile radius.</summary>
public readonly record struct TerrariaBlastSpec(TerrariaBlastShape Shape, int RadiusTiles);

/// <summary>
/// Pure Terraria-independent rules for routing Terraria explosive projectiles (bombs, dynamite,
/// explosives, tile-destroying rockets/mini-nukes, scarab bombs, and modded <c>ExplodeTiles</c> callers)
/// onto <see cref="CellWorld"/> solids/powders and eligible rigid-body pixels.
/// </summary>
public static class TerrariaExplosionRules
{
	/// <summary>
	/// Durability threshold at which Noita matter matches <c>NoitaSacredTile</c> (<c>CanExplode == false</c>,
	/// pickaxe power 210) and stays immune to Terraria explosives.
	/// </summary>
	public const int SacredDurabilityThreshold = 14;

	/// <summary>Per-explosion cap on credited Terraria item drops from cleared crystal-bound matter.</summary>
	public const int MaxDropsPerExplosion = 40;

	/// <summary>Maximum allowed world-position delta (in tiles) between a client explosion report and the server's projectile.</summary>
	public const int MaxReportedCenterDeltaTiles = 16;

	/// <summary>Maximum allowed world-position delta (in Terraria world pixels) between client report and server projectile.</summary>
	public const float MaxReportedCenterDeltaWorldPx = MaxReportedCenterDeltaTiles * WorldScale.TileWorldPixels;

	/// <summary>Maximum tile radius accepted from a client-reported modded explosive projectile.</summary>
	public const int MaxModdedBlastRadiusTiles = 12;

	/// <summary>Upper bound on Terraria projectile identity slots accepted on the wire.</summary>
	public const int MaxExplosionIdentity = 1000;

	/// <summary>Ticks to keep packet/kill dedup entries before pruning stale state.</summary>
	public const ulong DedupWindowTicks = 60;

	/// <summary>Ticks to keep a recently killed modded projectile snapshot so a reordered explosion packet can still validate.</summary>
	public const ulong RecentDeathWindowTicks = 30;

	/// <summary>Absolute coordinate limit matching <c>Protocol.Finite</c> for explosion wire payloads.</summary>
	private const float MaxWireCoordinate = 2_000_000f;

	/// <summary>Scarab Bomb step counts matching vanilla <c>Projectile.Kill</c> (15 diagonal, floor(15*sqrt(2))=21 cardinal).</summary>
	public const int ScarabDiagonalSteps = 15;
	public const int ScarabCardinalSteps = 21;

	/// <summary>Scarab Bomb clears a 3x3 tile cross-section (<c>step +/- 1</c>) at each tunnel step.</summary>
	public const int ScarabHalfWidthTiles = 1;

	// Vanilla Terraria tile-destroying explosive projectile IDs (verified from Terraria.Projectile.Kill).
	// Excluded intentionally (matching vanilla):
	// - Grenades (30, 397, 517, 588): only break cracked dungeon bricks (ExplodeCrackedTiles).
	// - Rocket I / III, Cluster I, Mini Nuke I, Dry/Wet/Lava/Honey rockets: never call ExplodeTiles.
	// - TNTBarrel (1002): intentionally omitted from vanilla Projectile.Kill's ExplodeTiles guard.
	public const int ProjBomb = 28;
	public const int ProjDynamite = 29;
	public const int ProjStickyBomb = 37;
	public const int ProjBombSkeletronPrime = 102;
	public const int ProjExplosives = 108;
	public const int ProjGrenadeII = 136;
	public const int ProjRocketII = 137;
	public const int ProjProximityMineII = 138;
	public const int ProjGrenadeIV = 142;
	public const int ProjRocketIV = 143;
	public const int ProjProximityMineIV = 144;
	public const int ProjRocketSnowmanII = 339;
	public const int ProjRocketSnowmanIV = 341;
	public const int ProjStickyDynamite = 470;
	public const int ProjBouncyBomb = 516;
	public const int ProjBombFish = 519;
	public const int ProjBouncyDynamite = 637;
	public const int ProjCeleb2RocketExplosive = 716;
	public const int ProjCeleb2RocketExplosiveLarge = 718;
	public const int ProjScarabBomb = 773;
	public const int ProjClusterRocketII = 780;
	public const int ProjClusterGrenadeII = 781;
	public const int ProjClusterMineII = 782;
	public const int ProjClusterFragmentsII = 783;
	public const int ProjMiniNukeRocketII = 796;
	public const int ProjMiniNukeGrenadeII = 797;
	public const int ProjMiniNukeMineII = 798;
	public const int ProjClusterSnowmanRocketII = 804;
	public const int ProjMiniNukeSnowmanRocketII = 809;
	public const int ProjClusterSnowmanFragmentsII = 863;

	/// <summary>
	/// Whether <paramref name="projectileType"/> is one of the vanilla explosive projectile types that can
	/// destroy tiles in <c>Terraria.Projectile.Kill</c> (including conditional world-seed cases).
	/// </summary>
	public static bool IsVanillaTileExplosiveCandidate(int projectileType) => projectileType is
		ProjBomb or
		ProjDynamite or
		ProjStickyBomb or
		ProjBombSkeletronPrime or
		ProjExplosives or
		ProjGrenadeII or
		ProjRocketII or
		ProjProximityMineII or
		ProjGrenadeIV or
		ProjRocketIV or
		ProjProximityMineIV or
		ProjRocketSnowmanII or
		ProjRocketSnowmanIV or
		ProjStickyDynamite or
		ProjBouncyBomb or
		ProjBombFish or
		ProjBouncyDynamite or
		ProjCeleb2RocketExplosive or
		ProjCeleb2RocketExplosiveLarge or
		ProjScarabBomb or
		ProjClusterRocketII or
		ProjClusterGrenadeII or
		ProjClusterMineII or
		ProjClusterFragmentsII or
		ProjMiniNukeRocketII or
		ProjMiniNukeGrenadeII or
		ProjMiniNukeMineII or
		ProjClusterSnowmanRocketII or
		ProjMiniNukeSnowmanRocketII or
		ProjClusterSnowmanFragmentsII;

	/// <summary>
	/// Resolves the exact vanilla tile-destroying explosion footprint for <paramref name="projectileType"/>.
	/// Returns false for non-tile-destroying projectiles (grenades, Rocket I/III, liquid rockets, TNTBarrel, etc.)
	/// and for Skeletron Prime's bomb outside For the Worthy (non-Remix) worlds.
	/// </summary>
	public static bool TryGetVanillaBlastSpec(int projectileType, bool isGetGoodWorld, bool isRemixWorld, out TerrariaBlastSpec spec)
	{
		switch (projectileType) {
			case ProjScarabBomb:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.ScarabTunnel, ScarabHalfWidthTiles);
				return true;
			case ProjBombSkeletronPrime:
				if (isGetGoodWorld && !isRemixWorld) {
					spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 4);
					return true;
				}
				spec = default;
				return false;
			case ProjBomb:
			case ProjStickyBomb:
			case ProjBouncyBomb:
			case ProjBombFish:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 4);
				return true;
			case ProjDynamite:
			case ProjStickyDynamite:
			case ProjBouncyDynamite:
			case ProjMiniNukeRocketII:
			case ProjMiniNukeGrenadeII:
			case ProjMiniNukeMineII:
			case ProjMiniNukeSnowmanRocketII:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 7);
				return true;
			case ProjExplosives:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 10);
				return true;
			case ProjGrenadeIV:
			case ProjRocketIV:
			case ProjProximityMineIV:
			case ProjRocketSnowmanIV:
			case ProjCeleb2RocketExplosiveLarge:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 5);
				return true;
			case ProjGrenadeII:
			case ProjRocketII:
			case ProjProximityMineII:
			case ProjRocketSnowmanII:
			case ProjCeleb2RocketExplosive:
			case ProjClusterRocketII:
			case ProjClusterGrenadeII:
			case ProjClusterMineII:
			case ProjClusterFragmentsII:
			case ProjClusterSnowmanRocketII:
			case ProjClusterSnowmanFragmentsII:
				spec = new TerrariaBlastSpec(TerrariaBlastShape.Circle, 3);
				return true;
			default:
				spec = default;
				return false;
		}
	}

	/// <summary>
	/// Snaps the vector from a Scarab Bomb to its owner player into the 8-way tunnel dig direction away from
	/// the owner and its step count, matching vanilla <c>Projectile.GetScarabBombDigDirectionSnap8</c>.
	/// </summary>
	public static (int DirX, int DirY, int Steps) ScarabTunnelDirection(float toOwnerX, float toOwnerY)
	{
		if (!float.IsFinite(toOwnerX) || !float.IsFinite(toOwnerY))
			return (1, 1, ScarabDiagonalSteps);

		int dirX = toOwnerX > 0f ? -1 : 1;
		int dirY = toOwnerY > 0f ? -1 : 1;
		float absX = MathF.Abs(toOwnerX);
		float absY = MathF.Abs(toOwnerY);
		if (absX > absY * 2f)
			dirY = 0;
		else if (absY > absX * 2f)
			dirX = 0;

		int steps = (dirX == 0 || dirY == 0) ? ScarabCardinalSteps : ScarabDiagonalSteps;
		return (dirX, dirY, steps);
	}

	/// <summary>
	/// Whether a Terraria explosive can destroy a <see cref="CellWorld"/> cell of <paramref name="material"/>.
	/// Only non-liquid-bound solids and powders below <see cref="SacredDurabilityThreshold"/> (14) and without
	/// <c>[indestructible]</c> are destructible; liquids (including host-bound honey/shimmer), gases, fire,
	/// sacred rock/bricks, and indestructible materials stay intact.
	/// </summary>
	public static bool CanBlastCell(NoitaMaterials rules, ushort material)
	{
		if (rules == null || material == 0 || material >= rules.Table.Count)
			return false;
		if (rules.Table.Kind[material] is not (CellKind.Solid or CellKind.Powder))
			return false;
		if (rules.LiquidKind[material] > 0)
			return false;
		if (rules.HasTag(material, "[indestructible]"))
			return false;
		return rules.Durability[material] < SacredDurabilityThreshold;
	}

	/// <summary>
	/// Whether a Terraria explosive can remove an eligible rigid-body pixel of <paramref name="material"/>,
	/// honoring optional per-piece/per-pixel explicit durability overrides (which may only raise durability,
	/// never soften a harder base material) and <c>[indestructible]</c>.
	/// </summary>
	public static bool CanBlastRigidPixel(NoitaMaterials rules, ushort material, int explicitDurability = -1)
	{
		if (rules == null || material == 0 || material >= rules.Table.Count)
			return false;
		if (rules.HasTag(material, "[indestructible]"))
			return false;
		int durability = Math.Max(rules.Durability[material], explicitDurability);
		return durability < SacredDurabilityThreshold;
	}

	/// <summary>
	/// Validates that a client-reported Scarab Bomb tunnel direction is one of the 8 unit snap directions
	/// and returns the authoritative vanilla tunnel step count.
	/// </summary>
	public static bool TryValidateScarabDirection(int dirX, int dirY, out int steps)
	{
		if (dirX is < -1 or > 1 || dirY is < -1 or > 1 || (dirX == 0 && dirY == 0)) {
			steps = 0;
			return false;
		}
		steps = (dirX == 0 || dirY == 0) ? ScarabCardinalSteps : ScarabDiagonalSteps;
		return true;
	}

	/// <summary>
	/// Checks whether a client-reported explosion center lies within <paramref name="maxDeltaWorldPx"/>
	/// of the server's tracked projectile center.
	/// </summary>
	public static bool IsReportedCenterWithinLimit(
		float reportedX,
		float reportedY,
		float serverX,
		float serverY,
		float maxDeltaWorldPx = MaxReportedCenterDeltaWorldPx)
	{
		if (!float.IsFinite(reportedX) || !float.IsFinite(reportedY) ||
			!float.IsFinite(serverX) || !float.IsFinite(serverY) ||
			!float.IsFinite(maxDeltaWorldPx) || maxDeltaWorldPx < 0f)
			return false;
		double dx = (double)reportedX - serverX;
		double dy = (double)reportedY - serverY;
		double limit = maxDeltaWorldPx;
		return dx * dx + dy * dy <= limit * limit;
	}

	/// <summary>
	/// Clamps a client-reported modded explosive projectile's radius and tile bounding box to safe
	/// world and anti-cheat limits centered on the reported blast position.
	/// </summary>
	public static bool TryClampModdedBlastArea(
		float centerX,
		float centerY,
		int reportedRadiusTiles,
		int minI,
		int maxI,
		int minJ,
		int maxJ,
		int worldWidthTiles,
		int worldHeightTiles,
		out int effectiveRadiusTiles,
		out int clampedMinI,
		out int clampedMaxI,
		out int clampedMinJ,
		out int clampedMaxJ)
	{
		effectiveRadiusTiles = 0;
		clampedMinI = clampedMaxI = clampedMinJ = clampedMaxJ = 0;
		if (!float.IsFinite(centerX) || !float.IsFinite(centerY) ||
			reportedRadiusTiles <= 0 || worldWidthTiles <= 0 || worldHeightTiles <= 0 ||
			minI > maxI || minJ > maxJ)
			return false;

		int centerTx = (int)MathF.Floor(centerX / WorldScale.TileWorldPixels);
		int centerTy = (int)MathF.Floor(centerY / WorldScale.TileWorldPixels);
		if (centerTx < -MaxModdedBlastRadiusTiles || centerTx >= worldWidthTiles + MaxModdedBlastRadiusTiles ||
			centerTy < -MaxModdedBlastRadiusTiles || centerTy >= worldHeightTiles + MaxModdedBlastRadiusTiles)
			return false;

		effectiveRadiusTiles = Math.Min(reportedRadiusTiles, MaxModdedBlastRadiusTiles);
		int boundMinI = Math.Max(0, centerTx - MaxModdedBlastRadiusTiles);
		int boundMaxI = Math.Min(worldWidthTiles - 1, centerTx + MaxModdedBlastRadiusTiles);
		int boundMinJ = Math.Max(0, centerTy - MaxModdedBlastRadiusTiles);
		int boundMaxJ = Math.Min(worldHeightTiles - 1, centerTy + MaxModdedBlastRadiusTiles);

		clampedMinI = Math.Max(minI, boundMinI);
		clampedMaxI = Math.Min(maxI, boundMaxI);
		clampedMinJ = Math.Max(minJ, boundMinJ);
		clampedMaxJ = Math.Min(maxJ, boundMaxJ);
		return clampedMinI <= clampedMaxI && clampedMinJ <= clampedMaxJ;
	}

	internal static float ReadFiniteCoordinate(BinaryReader reader)
	{
		float value = reader.ReadSingle();
		if (!float.IsFinite(value) || MathF.Abs(value) > MaxWireCoordinate)
			throw new InvalidDataException("nonfinite or excessive explosion coordinate");
		return value;
	}

	/// <summary>
	/// Clears eligible <see cref="CellWorld"/> solid/powder cells within a circular blast footprint
	/// (optionally clamped to a cell bounding box for <c>ExplodeTiles</c> callers with bounded rects),
	/// skipping out-of-bounds and external host-solid cells, waking neighbors, and reporting per-material
	/// cleared pixel counts and touched Terraria tile coordinates.
	/// </summary>
	public static int ClearBlastCircle(
		CellWorld world,
		int centerX,
		int centerY,
		int radiusCells,
		Dictionary<ushort, int> clearedByMaterial = null,
		HashSet<(int tx, int ty)> touchedTiles = null,
		int minCellX = int.MinValue,
		int maxCellX = int.MaxValue,
		int minCellY = int.MinValue,
		int maxCellY = int.MaxValue)
	{
		if (world == null || world.DisplayOnly || world.Rules is not { } rules || radiusCells <= 0)
			return 0;

		long loX = Math.Max((long)centerX - radiusCells, minCellX);
		long hiX = Math.Min((long)centerX + radiusCells, maxCellX);
		long loY = Math.Max((long)centerY - radiusCells, minCellY);
		long hiY = Math.Min((long)centerY + radiusCells, maxCellY);
		if (world.Width > 0) {
			loX = Math.Max(0, loX);
			hiX = Math.Min(world.Width - 1, hiX);
		}
		if (world.Height > 0) {
			loY = Math.Max(0, loY);
			hiY = Math.Min(world.Height - 1, hiY);
		}
		if (loX > hiX || loY > hiY)
			return 0;

		int x0 = (int)loX, x1 = (int)hiX;
		int y0 = (int)loY, y1 = (int)hiY;
		long r2 = (long)radiusCells * radiusCells;
		int cleared = 0;

		for (int y = y0; y <= y1; y++) {
			long dy = (long)y - centerY;
			long dy2 = dy * dy;
			if (dy2 > r2)
				continue;

			int cy = y >> CellChunk.Bits;
			int ly = y & CellChunk.Mask;
			int rowBase = ly << CellChunk.Bits;
			int ty = y >> WorldScale.TileBits;

			for (int x = x0; x <= x1; ) {
				int cx = x >> CellChunk.Bits;
				int chunkEndX = Math.Min(x1, (cx << CellChunk.Bits) + CellChunk.Mask);
				CellChunk chunk = world.GetChunk(cx, cy);
				if (chunk == null || chunk.Population == 0) {
					x = chunkEndX + 1;
					continue;
				}

				for (; x <= chunkEndX; x++) {
					long dx = (long)x - centerX;
					if (dx * dx + dy2 > r2)
						continue;
					int lx = x & CellChunk.Mask;
					if (chunk.IsSolidAt(lx, ly))
						continue;
					ushort mat = chunk.ReadMaterial(rowBase | lx);
					if (mat == 0 || !CanBlastCell(rules, mat))
						continue;
					if (!world.Set(x, y, 0, overwriteSolids: false))
						continue;

					cleared++;
					if (clearedByMaterial != null)
						clearedByMaterial[mat] = clearedByMaterial.GetValueOrDefault(mat) + 1;
					touchedTiles?.Add((x >> WorldScale.TileBits, ty));
				}
			}
		}

		if (cleared > 0) {
			int wakeCenterX = x0 + (x1 - x0) / 2;
			int wakeCenterY = y0 + (y1 - y0) / 2;
			int clampedHalfExtent = Math.Max(x1 - x0, y1 - y0) / 2 + 1;
			int wakeRadius = Math.Min(radiusCells, clampedHalfExtent) + WorldScale.NoitaPixelsPerTile;
			world.WakeAround(wakeCenterX, wakeCenterY, wakeRadius);
		}

		return cleared;
	}

	/// <summary>
	/// Clears eligible <see cref="CellWorld"/> solid/powder cells along a Scarab Bomb tunnel of
	/// <paramref name="steps"/> steps starting at tile (<paramref name="originTileX"/>, <paramref name="originTileY"/>)
	/// in direction (<paramref name="dirX"/>, <paramref name="dirY"/>), clearing a
	/// <c>(2 * halfWidthTiles + 1)</c> square of tiles around each step without re-visiting overlapping tiles.
	/// </summary>
	public static int ClearBlastTunnel(
		CellWorld world,
		int originTileX,
		int originTileY,
		int dirX,
		int dirY,
		int steps,
		int halfWidthTiles = ScarabHalfWidthTiles,
		Dictionary<ushort, int> clearedByMaterial = null,
		HashSet<(int tx, int ty)> touchedTiles = null)
	{
		if (world == null || world.DisplayOnly || world.Rules is not { } rules ||
			steps <= 0 || halfWidthTiles < 0 || (dirX == 0 && dirY == 0))
			return 0;

		var visitedTiles = new HashSet<(int tx, int ty)>();
		List<(int tx, int ty)> wakeTiles = null;
		int cleared = 0;

		for (int step = 0; step < steps; step++) {
			int centerTx = originTileX + dirX * step;
			int centerTy = originTileY + dirY * step;
			for (int ty = centerTy - halfWidthTiles; ty <= centerTy + halfWidthTiles; ty++) {
				for (int tx = centerTx - halfWidthTiles; tx <= centerTx + halfWidthTiles; tx++) {
					if (!visitedTiles.Add((tx, ty)))
						continue;

					int x0 = tx << WorldScale.TileBits;
					int y0 = ty << WorldScale.TileBits;
					CellChunk chunk = world.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits);
					if (chunk == null || chunk.Population == 0)
						continue;

					bool tileCleared = false;
					for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++) {
						int y = y0 + dy;
						int ly = y & CellChunk.Mask;
						int rowBase = ly << CellChunk.Bits;
						for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
							int x = x0 + dx;
							if (!world.InBounds(x, y))
								continue;
							int lx = x & CellChunk.Mask;
							if (chunk.IsSolidAt(lx, ly))
								continue;
							ushort mat = chunk.ReadMaterial(rowBase | lx);
							if (mat == 0 || !CanBlastCell(rules, mat))
								continue;
							if (!world.Set(x, y, 0, overwriteSolids: false))
								continue;

							cleared++;
							tileCleared = true;
							if (clearedByMaterial != null)
								clearedByMaterial[mat] = clearedByMaterial.GetValueOrDefault(mat) + 1;
						}
					}

					if (tileCleared) {
						touchedTiles?.Add((tx, ty));
						(wakeTiles ??= new()).Add((tx, ty));
					}
				}
			}
		}

		if (wakeTiles != null) {
			const int halfTile = WorldScale.NoitaPixelsPerTile / 2;
			foreach (var (tx, ty) in wakeTiles)
				world.WakeAround((tx << WorldScale.TileBits) + halfTile, (ty << WorldScale.TileBits) + halfTile, WorldScale.NoitaPixelsPerTile);
		}

		return cleared;
	}
}

/// <summary>
/// Client-to-server report of an owner-side Terraria <c>ExplodeTiles</c> event, preserving exact
/// detonation coordinates, Scarab Bomb tunnel direction, and modded projectile blast bounds.
/// </summary>
public readonly record struct TerrariaExplosionReport(
	int Identity,
	int ProjectileType,
	TerrariaBlastShape Shape,
	float CenterX,
	float CenterY,
	int RadiusTiles,
	int MinI,
	int MaxI,
	int MinJ,
	int MaxJ,
	sbyte DirX,
	sbyte DirY)
{
	public void Write(BinaryWriter writer)
	{
		writer.Write((short)Identity);
		writer.Write(ProjectileType);
		writer.Write((byte)Shape);
		writer.Write(CenterX);
		writer.Write(CenterY);
		if (Shape == TerrariaBlastShape.ScarabTunnel) {
			writer.Write(DirX);
			writer.Write(DirY);
			return;
		}
		writer.Write((short)Math.Clamp(RadiusTiles, 0, short.MaxValue));
		writer.Write(MinI);
		writer.Write(MaxI);
		writer.Write(MinJ);
		writer.Write(MaxJ);
	}

	public static TerrariaExplosionReport Read(BinaryReader reader)
	{
		int identity = reader.ReadInt16();
		if (identity is < 0 or > TerrariaExplosionRules.MaxExplosionIdentity)
			throw new InvalidDataException("explosion projectile identity");
		int projectileType = reader.ReadInt32();
		if (projectileType <= 0)
			throw new InvalidDataException("explosion projectile type");
		var shape = (TerrariaBlastShape)reader.ReadByte();
		if (shape is not (TerrariaBlastShape.Circle or TerrariaBlastShape.ScarabTunnel))
			throw new InvalidDataException("explosion blast shape");
		float centerX = TerrariaExplosionRules.ReadFiniteCoordinate(reader);
		float centerY = TerrariaExplosionRules.ReadFiniteCoordinate(reader);

		if (shape == TerrariaBlastShape.ScarabTunnel) {
			sbyte dirX = reader.ReadSByte();
			sbyte dirY = reader.ReadSByte();
			if (!TerrariaExplosionRules.TryValidateScarabDirection(dirX, dirY, out _))
				throw new InvalidDataException("explosion scarab direction");
			return new TerrariaExplosionReport(identity, projectileType, shape, centerX, centerY, 0, 0, 0, 0, 0, dirX, dirY);
		}

		int radiusTiles = reader.ReadInt16();
		int minI = reader.ReadInt32();
		int maxI = reader.ReadInt32();
		int minJ = reader.ReadInt32();
		int maxJ = reader.ReadInt32();
		if (radiusTiles <= 0 || minI > maxI || minJ > maxJ)
			throw new InvalidDataException("explosion circle bounds");
		return new TerrariaExplosionReport(identity, projectileType, shape, centerX, centerY, radiusTiles, minI, maxI, minJ, maxJ, 0, 0);
	}
}

/// <summary>
/// Server-side deduplication and race-resolution tracker coordinating client <c>TerrariaExplosion</c>
/// reports against vanilla packet 29 (<c>KillProjectile</c>) execution order, including projectile
/// identity slot reuse and short-window snapshots for recently killed modded explosives.
/// </summary>
public sealed class TerrariaExplosionSyncTracker
{
	public enum PacketDecision : byte
	{
		RejectNoProjectile,
		DuplicateSkip,
		AcceptActive,
		AcceptRecentDeath,
	}

	public readonly record struct RecentDeathSnapshot(int ProjectileType, float CenterX, float CenterY, ulong Tick);

	private enum EntryState : byte
	{
		HandledByPacket,
		HandledByKill,
		RecentModdedDeath,
	}

	private readonly record struct Entry(EntryState State, int ProjectileType, float CenterX, float CenterY, ulong Tick);

	private const int MaxTrackedEntries = 512;
	private readonly Dictionary<(int Owner, int Identity), Entry> _entries = new();
	private ulong _lastPruneTick;

	public int Count => _entries.Count;

	public void Clear()
	{
		_entries.Clear();
		_lastPruneTick = 0;
	}

	/// <summary>
	/// Evaluates an incoming client explosion report without prematurely marking it handled before
	/// caller-side projectile/distance/type validation succeeds.
	/// </summary>
	public PacketDecision EvaluatePacket(
		int owner,
		int identity,
		ulong tick,
		bool hasActiveProjectile,
		out RecentDeathSnapshot recentDeath)
	{
		recentDeath = default;
		PruneIfNeeded(tick);
		var key = (owner, identity);

		if (_entries.TryGetValue(key, out Entry existing)) {
			ulong lifetime = existing.State == EntryState.RecentModdedDeath
				? TerrariaExplosionRules.RecentDeathWindowTicks
				: TerrariaExplosionRules.DedupWindowTicks;
			if (IsExpired(existing.Tick, tick, lifetime)) {
				_entries.Remove(key);
			}
			else if (existing.State == EntryState.HandledByPacket) {
				return PacketDecision.DuplicateSkip;
			}
			else if (existing.State == EntryState.HandledByKill) {
				// Packet 29 already ran fallback OnKill for the dead projectile: consume if no new projectile
				// has taken over this identity, or supersede if a newly spawned projectile is already active.
				_entries.Remove(key);
				if (!hasActiveProjectile)
					return PacketDecision.DuplicateSkip;
			}
			else if (existing.State == EntryState.RecentModdedDeath) {
				if (hasActiveProjectile) {
					_entries.Remove(key);
				}
				else {
					recentDeath = new RecentDeathSnapshot(existing.ProjectileType, existing.CenterX, existing.CenterY, existing.Tick);
					return PacketDecision.AcceptRecentDeath;
				}
			}
		}

		return hasActiveProjectile ? PacketDecision.AcceptActive : PacketDecision.RejectNoProjectile;
	}

	/// <summary>Records that an active projectile's explosion packet was validated and executed.</summary>
	public void MarkPacketHandled(int owner, int identity, ulong tick)
	{
		PruneIfNeeded(tick);
		_entries[(owner, identity)] = new Entry(EntryState.HandledByPacket, 0, 0f, 0f, tick);
		EnforceCapacity(tick);
	}

	/// <summary>Consumes a validated recent-death modded projectile snapshot so replays are rejected.</summary>
	public void ConsumeRecentDeath(int owner, int identity) => _entries.Remove((owner, identity));

	/// <summary>
	/// Server vanilla <c>OnKill</c> entry point: returns false and consumes the entry when a client
	/// explosion packet already handled this projectile; otherwise records <c>HandledByKill</c> and
	/// returns true so fallback detonation executes once.
	/// </summary>
	public bool TryBeginVanillaKill(int owner, int identity, ulong tick)
	{
		PruneIfNeeded(tick);
		var key = (owner, identity);
		if (_entries.TryGetValue(key, out Entry existing)) {
			if (existing.State == EntryState.HandledByPacket && !IsExpired(existing.Tick, tick, TerrariaExplosionRules.DedupWindowTicks)) {
				_entries.Remove(key);
				return false;
			}
		}
		_entries[key] = new Entry(EntryState.HandledByKill, 0, 0f, 0f, tick);
		EnforceCapacity(tick);
		return true;
	}

	/// <summary>
	/// Server modded <c>OnKill</c> entry point: consumes a prior <c>HandledByPacket</c> marker or records
	/// a short-window death snapshot so a reordered client explosion packet can still validate and run.
	/// </summary>
	public void RecordModdedKill(int owner, int identity, int projectileType, float centerX, float centerY, ulong tick)
	{
		PruneIfNeeded(tick);
		var key = (owner, identity);
		if (_entries.TryGetValue(key, out Entry existing) &&
			existing.State == EntryState.HandledByPacket &&
			!IsExpired(existing.Tick, tick, TerrariaExplosionRules.DedupWindowTicks)) {
			_entries.Remove(key);
			return;
		}
		_entries[key] = new Entry(EntryState.RecentModdedDeath, projectileType, centerX, centerY, tick);
		EnforceCapacity(tick);
	}

	private static bool IsExpired(ulong recordedTick, ulong currentTick, ulong windowTicks) =>
		currentTick >= recordedTick && currentTick - recordedTick > windowTicks;

	private void PruneIfNeeded(ulong tick)
	{
		if (_entries.Count == 0 || (tick >= _lastPruneTick && tick - _lastPruneTick < 15 && _entries.Count < MaxTrackedEntries))
			return;
		_lastPruneTick = tick;
		List<(int, int)> expired = null;
		foreach (var (key, entry) in _entries) {
			ulong lifetime = entry.State == EntryState.RecentModdedDeath
				? TerrariaExplosionRules.RecentDeathWindowTicks
				: TerrariaExplosionRules.DedupWindowTicks;
			if (IsExpired(entry.Tick, tick, lifetime))
				(expired ??= new()).Add(key);
		}
		if (expired != null) {
			foreach (var key in expired)
				_entries.Remove(key);
		}
	}

	private void EnforceCapacity(ulong tick)
	{
		if (_entries.Count <= MaxTrackedEntries)
			return;
		PruneIfNeeded(tick);
		if (_entries.Count <= MaxTrackedEntries)
			return;
		// Evict oldest entry when burst traffic exceeds bounded capacity.
		(int, int) oldestKey = default;
		ulong oldestTick = ulong.MaxValue;
		foreach (var (key, entry) in _entries) {
			if (entry.Tick <= oldestTick) {
				oldestTick = entry.Tick;
				oldestKey = key;
			}
		}
		_entries.Remove(oldestKey);
	}
}
