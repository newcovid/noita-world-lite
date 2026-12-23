using System;
using System.Runtime.CompilerServices;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Lite;

/// <summary>
/// Pure Terraria-independent rules for client info-accessory overlays:
/// concentric near-first dangerous-liquid scanning over resident non-compacted chunks,
/// and directory/token-whitelisted entity and replica sprite classifiers.
/// </summary>
public static class InfoOverlayRules
{
	public const float SensorRangePx = 960f;
	public const int SensorRangeTiles = (int)((SensorRangePx + WorldScale.TileWorldPixels - 1f) / WorldScale.TileWorldPixels);

	// Worst-case chunk span across a (2 * SensorRangeTiles + 1)-tile window: ceil(121 / 16) + 1 = 9 chunks per axis.
	private const int MaxChunkSpanPerAxis = (SensorRangeTiles * 2) / CellChunk.TilesPerSide + 2;
	private const int MaxCachedChunks = MaxChunkSpanPerAxis * MaxChunkSpanPerAxis;

	// Max sub-tile pixel offset between a player's center within its tile [0, 16) and any cell center in a tile [2, 14].
	private const float MaxSubTileOffsetPx = WorldScale.TileWorldPixels - WorldScale.WorldPixelsPerNoitaPixel * 0.5f;

	[ThreadStatic]
	private static CellChunk[] t_residentChunkCache;

	public readonly record struct DangerMaterials(ushort Acid, ushort Lava, ushort Radioactive, ushort Poison)
	{
		public bool Any => (Acid | Lava | Radioactive | Poison) != 0;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool Contains(ushort material) =>
			material != 0 && (material == Acid || material == Lava || material == Radioactive || material == Poison);
	}

	public readonly record struct DangerCellHit(int CellX, int CellY, float WorldX, float WorldY, ushort Material);

	/// <summary>
	/// Scans exposed dangerous Noita matter cells within <see cref="SensorRangePx"/> in deterministic
	/// near-to-far Chebyshev rings (<c>r = 0..SensorRangeTiles</c>).
	/// Uses only already-resident, non-compacted, populated chunks (<see cref="CellWorld.ResidentChunk"/>),
	/// never invoking <c>LoadPage</c> or decompressing cold compacted chunks.
	/// </summary>
	public static int ScanDangerCells(
		CellWorld cells,
		float centerWorldX,
		float centerWorldY,
		int maxTilesX,
		int maxTilesY,
		DangerMaterials materials,
		int phaseX,
		int phaseY,
		ref int budget,
		Span<DangerCellHit> hits)
	{
		if (cells == null || !materials.Any || budget <= 0 || hits.IsEmpty ||
			!float.IsFinite(centerWorldX) || !float.IsFinite(centerWorldY)) {
			return 0;
		}

		int worldMaxTilesX = cells.Width > 0 ? cells.Width >> WorldScale.TileBits : maxTilesX;
		int worldMaxTilesY = cells.Height > 0 ? cells.Height >> WorldScale.TileBits : maxTilesY;
		int centerTileX = (int)MathF.Floor(centerWorldX / WorldScale.TileWorldPixels);
		int centerTileY = (int)MathF.Floor(centerWorldY / WorldScale.TileWorldPixels);

		var box = WeatherAndPowderPolicy.ClampTileBox(
			centerTileX - SensorRangeTiles, centerTileY - SensorRangeTiles,
			centerTileX + SensorRangeTiles, centerTileY + SensorRangeTiles,
			worldMaxTilesX, worldMaxTilesY);
		if (!box.Valid)
			return 0;

		int minChunkX = box.X0 >> CellChunk.TileSideBits;
		int maxChunkX = box.X1 >> CellChunk.TileSideBits;
		int minChunkY = box.Y0 >> CellChunk.TileSideBits;
		int maxChunkY = box.Y1 >> CellChunk.TileSideBits;
		int chunkSpanX = maxChunkX - minChunkX + 1;
		int chunkSpanY = maxChunkY - minChunkY + 1;
		int chunkCount = chunkSpanX * chunkSpanY;

		CellChunk[] chunkCache = t_residentChunkCache;
		if (chunkCache == null || chunkCache.Length < chunkCount)
			t_residentChunkCache = chunkCache = new CellChunk[Math.Max(chunkCount, MaxCachedChunks)];

		bool anyPopulated = false;
		for (int cy = minChunkY; cy <= maxChunkY; cy++) {
			int rowOff = (cy - minChunkY) * chunkSpanX;
			for (int cx = minChunkX; cx <= maxChunkX; cx++) {
				CellChunk chunk = cells.ResidentChunk(cx, cy);
				if (chunk != null && chunk.Population > 0 && !chunk.IsCompacted && chunk.RawMat != null) {
					chunkCache[rowOff + (cx - minChunkX)] = chunk;
					anyPopulated = true;
				}
				else {
					chunkCache[rowOff + (cx - minChunkX)] = null;
				}
			}
		}

		if (!anyPopulated)
			return 0;

		int subX = phaseX & WorldScale.TileMask;
		int subY = phaseY & WorldScale.TileMask;
		const float rangeSq = SensorRangePx * SensorRangePx;
		int count = 0;

		try {
			// Ring r = 0 (player's own tile)
			if (centerTileX >= box.X0 && centerTileX <= box.X1 &&
				centerTileY >= box.Y0 && centerTileY <= box.Y1) {
				CellChunk centerChunk = chunkCache[((centerTileY >> CellChunk.TileSideBits) - minChunkY) * chunkSpanX +
					((centerTileX >> CellChunk.TileSideBits) - minChunkX)];
				if (centerChunk != null &&
					TrySampleTile(cells, centerChunk, centerTileX, centerTileY, subX, subY,
						centerWorldX, centerWorldY, rangeSq, materials, ref budget, hits, ref count) &&
					(budget <= 0 || count >= hits.Length)) {
					return count;
				}
			}

			// Concentric Chebyshev rings r = 1..SensorRangeTiles (near-to-far, circularly pruned)
			for (int r = 1; r <= SensorRangeTiles && budget > 0 && count < hits.Length; r++) {
				int maxOrtho = MaxOrthoTilesForRing(r);
				if (maxOrtho < 0)
					break;

				// 1. Top edge (ty = centerTileY - r)
				int topY = centerTileY - r;
				if (topY >= box.Y0 && topY <= box.Y1) {
					if (ScanHorizontalEdge(cells, chunkCache, minChunkX, minChunkY, chunkSpanX,
						topY, Math.Max(box.X0, centerTileX - maxOrtho), Math.Min(box.X1, centerTileX + maxOrtho),
						subX, subY, centerWorldX, centerWorldY, rangeSq, materials, ref budget, hits, ref count)) {
						return count;
					}
				}

				// 2. Bottom edge (ty = centerTileY + r)
				int bottomY = centerTileY + r;
				if (bottomY >= box.Y0 && bottomY <= box.Y1) {
					if (ScanHorizontalEdge(cells, chunkCache, minChunkX, minChunkY, chunkSpanX,
						bottomY, Math.Max(box.X0, centerTileX - maxOrtho), Math.Min(box.X1, centerTileX + maxOrtho),
						subX, subY, centerWorldX, centerWorldY, rangeSq, materials, ref budget, hits, ref count)) {
						return count;
					}
				}

				int verticalSpan = Math.Min(r - 1, maxOrtho);
				if (verticalSpan < 0)
					continue;
				int yStart = Math.Max(box.Y0, centerTileY - verticalSpan);
				int yEnd = Math.Min(box.Y1, centerTileY + verticalSpan);
				if (yStart > yEnd)
					continue;

				// 3. Left edge (tx = centerTileX - r, excluding corners already covered by top/bottom)
				int leftX = centerTileX - r;
				if (leftX >= box.X0 && leftX <= box.X1) {
					if (ScanVerticalEdge(cells, chunkCache, minChunkX, minChunkY, chunkSpanX,
						leftX, yStart, yEnd, subX, subY, centerWorldX, centerWorldY, rangeSq, materials,
						ref budget, hits, ref count)) {
						return count;
					}
				}

				// 4. Right edge (tx = centerTileX + r, excluding corners already covered by top/bottom)
				int rightX = centerTileX + r;
				if (rightX >= box.X0 && rightX <= box.X1) {
					if (ScanVerticalEdge(cells, chunkCache, minChunkX, minChunkY, chunkSpanX,
						rightX, yStart, yEnd, subX, subY, centerWorldX, centerWorldY, rangeSq, materials,
						ref budget, hits, ref count)) {
						return count;
					}
				}
			}
		}
		finally {
			Array.Clear(chunkCache, 0, chunkCount);
		}

		return count;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int MaxOrthoTilesForRing(int r)
	{
		float minAxisPx = MathF.Max(0f, r * WorldScale.TileWorldPixels - MaxSubTileOffsetPx);
		float remSq = SensorRangePx * SensorRangePx - minAxisPx * minAxisPx;
		if (remSq < 0f)
			return -1;
		int maxOrtho = (int)((MathF.Sqrt(remSq) + MaxSubTileOffsetPx) / WorldScale.TileWorldPixels);
		return Math.Min(r, maxOrtho);
	}

	private static bool ScanHorizontalEdge(
		CellWorld cells,
		CellChunk[] chunkCache,
		int minChunkX,
		int minChunkY,
		int chunkSpanX,
		int ty,
		int xStart,
		int xEnd,
		int subX,
		int subY,
		float centerWorldX,
		float centerWorldY,
		float rangeSq,
		DangerMaterials materials,
		ref int budget,
		Span<DangerCellHit> hits,
		ref int count)
	{
		if (xStart > xEnd)
			return false;
		int chunkRowOff = ((ty >> CellChunk.TileSideBits) - minChunkY) * chunkSpanX;
		for (int tx = xStart; tx <= xEnd;) {
			int chunkX = tx >> CellChunk.TileSideBits;
			CellChunk chunk = chunkCache[chunkRowOff + (chunkX - minChunkX)];
			int nextChunkStart = (chunkX + 1) << CellChunk.TileSideBits;
			if (chunk == null) {
				tx = nextChunkStart;
				continue;
			}
			int segEnd = Math.Min(xEnd, nextChunkStart - 1);
			for (; tx <= segEnd; tx++) {
				if (TrySampleTile(cells, chunk, tx, ty, subX, subY, centerWorldX, centerWorldY,
					rangeSq, materials, ref budget, hits, ref count) &&
					(budget <= 0 || count >= hits.Length)) {
					return true;
				}
			}
		}
		return false;
	}

	private static bool ScanVerticalEdge(
		CellWorld cells,
		CellChunk[] chunkCache,
		int minChunkX,
		int minChunkY,
		int chunkSpanX,
		int tx,
		int yStart,
		int yEnd,
		int subX,
		int subY,
		float centerWorldX,
		float centerWorldY,
		float rangeSq,
		DangerMaterials materials,
		ref int budget,
		Span<DangerCellHit> hits,
		ref int count)
	{
		if (yStart > yEnd)
			return false;
		int chunkCol = (tx >> CellChunk.TileSideBits) - minChunkX;
		for (int ty = yStart; ty <= yEnd;) {
			int chunkY = ty >> CellChunk.TileSideBits;
			CellChunk chunk = chunkCache[(chunkY - minChunkY) * chunkSpanX + chunkCol];
			int nextChunkStart = (chunkY + 1) << CellChunk.TileSideBits;
			if (chunk == null) {
				ty = nextChunkStart;
				continue;
			}
			int segEnd = Math.Min(yEnd, nextChunkStart - 1);
			for (; ty <= segEnd; ty++) {
				if (TrySampleTile(cells, chunk, tx, ty, subX, subY, centerWorldX, centerWorldY,
					rangeSq, materials, ref budget, hits, ref count) &&
					(budget <= 0 || count >= hits.Length)) {
					return true;
				}
			}
		}
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool TrySampleTile(
		CellWorld cells,
		CellChunk chunk,
		int tx,
		int ty,
		int subX,
		int subY,
		float centerWorldX,
		float centerWorldY,
		float rangeSq,
		DangerMaterials materials,
		ref int budget,
		Span<DangerCellHit> hits,
		ref int count)
	{
		int cellX = (tx << WorldScale.TileBits) + subX;
		int cellY = (ty << WorldScale.TileBits) + subY;
		if (!cells.InBounds(cellX, cellY))
			return false;
		int lx = cellX & CellChunk.Mask;
		int ly = cellY & CellChunk.Mask;
		if (chunk.IsSolidAt(lx, ly))
			return false;
		ushort mat = chunk.RawMat[(ly << CellChunk.Bits) | lx];
		if (!materials.Contains(mat))
			return false;
		float worldX = (cellX + 0.5f) * WorldScale.WorldPixelsPerNoitaPixel;
		float worldY = (cellY + 0.5f) * WorldScale.WorldPixelsPerNoitaPixel;
		float dx = worldX - centerWorldX;
		float dy = worldY - centerWorldY;
		if (dx * dx + dy * dy > rangeSq)
			return false;
		if (count >= hits.Length || !WeatherAndPowderPolicy.TryConsumeOverlayHint(ref budget))
			return true;
		hits[count++] = new DangerCellHit(cellX, cellY, worldX, worldY, mat);
		return true;
	}

	/// <summary>
	/// Singleplayer danger-sense classifier for live Noita entities.
	/// Rejects enemies, pickups, and spell cards; matches explicit trap/explosive tags and whitelisted trap/explosive XML paths.
	/// </summary>
	public static bool IsTrapEntity(NoitaEntity entity)
	{
		if (entity == null)
			return false;
		if (entity.HasTag("enemy") || entity.HasTag("card_action") || entity.HasTag("item_pickup"))
			return false;
		if (IsExcludedTrapEntityPath(entity.FilePath))
			return false;
		if (entity.HasTag("trap") || entity.HasTag("wand_trap") || entity.HasTag("mine") || entity.HasTag("explosive_prop"))
			return true;
		return IsTrapEntityPath(entity.FilePath);
	}

	/// <summary>
	/// Pure XML path classifier for trap/explosive entities using directory whitelists and underscore token boundaries.
	/// Excludes animals (<c>miner*</c>, <c>scavenger_mine</c>), spell cards (<c>custom_cards/*</c>), and harmless mine props
	/// (<c>minecart</c>, <c>coalmine_*</c>, <c>mining_lamp</c>).
	/// </summary>
	public static bool IsTrapEntityPath(string filePath)
	{
		if (string.IsNullOrEmpty(filePath) || IsExcludedTrapEntityPath(filePath))
			return false;

		SplitPath(filePath, out ReadOnlySpan<char> normalized, out ReadOnlySpan<char> stem);
		if (stem.IsEmpty)
			return false;

		if (PathStartsWith(normalized, "data/entities/buildings/"))
			return HasTrapToken(stem);

		if (PathStartsWith(normalized, "data/entities/props/")) {
			return HasToken(stem, "trap") ||
				HasToken(stem, "seamine") ||
				HasToken(stem, "propane") ||
				HasToken(stem, "tnt") ||
				HasToken(stem, "explosive");
		}

		if (PathStartsWith(normalized, "data/entities/projectiles/")) {
			if (stem.Equals("mine_explosion", StringComparison.OrdinalIgnoreCase))
				return false;
			return HasToken(stem, "mine") ||
				HasToken(stem, "tnt") ||
				HasToken(stem, "tntbox") ||
				HasToken(stem, "propane") ||
				HasToken(stem, "trap");
		}

		return false;
	}

	/// <summary>
	/// Multiplayer replica danger-sense sprite classifier using directory whitelists and token boundaries.
	/// Excludes enemy sprites (<c>miner*</c>, <c>scavenger_mine</c>) except the explicit mine projectile sprites
	/// (<c>enemies_gfx/mine.png</c> and <c>enemies_gfx/mine_emissive.png</c>), as well as harmless mine props,
	/// template placeholders (<c>temp/landmine.png</c>), in-hand sprites, and UI icons.
	/// </summary>
	public static bool IsReplicaTrapImage(string image)
	{
		if (string.IsNullOrEmpty(image))
			return false;

		SplitPath(image, out ReadOnlySpan<char> normalized, out ReadOnlySpan<char> stem);
		if (stem.IsEmpty)
			return false;

		if (PathStartsWith(normalized, "data/buildings_gfx/"))
			return HasTrapToken(stem);

		if (PathStartsWith(normalized, "data/props_gfx/")) {
			return HasToken(stem, "trap") ||
				HasToken(stem, "seamine") ||
				HasToken(stem, "tnt") ||
				HasToken(stem, "propane");
		}

		if (PathStartsWith(normalized, "data/projectiles_gfx/"))
			return HasToken(stem, "mine") || HasToken(stem, "tnt");

		if (PathStartsWith(normalized, "data/enemies_gfx/")) {
			return stem.Equals("mine", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("mine_emissive", StringComparison.OrdinalIgnoreCase);
		}

		return false;
	}

	/// <summary>
	/// Multiplayer replica treasure classifier guarding on <see cref="EntityLook.Thing"/> so projectile entities
	/// (e.g. orb spells) are never highlighted as treasure.
	/// </summary>
	public static bool IsReplicaTreasure(byte entityLookKind, string image) =>
		entityLookKind == EntityLook.Thing && IsReplicaTreasureImage(image);

	/// <summary>
	/// Multiplayer replica treasure sprite classifier using directory whitelists and exact stems.
	/// Excludes projectile orbs, Lukki limbs (<c>chest_limb*</c>), mimic enemies (<c>chest_mimic</c>, <c>mimic_potion</c>),
	/// aggressive thrown potions (<c>potion_alchemist</c>), boss floating wands, in-hand sprites, particles, and UI icons.
	/// </summary>
	public static bool IsReplicaTreasureImage(string image)
	{
		if (string.IsNullOrEmpty(image))
			return false;

		SplitPath(image, out ReadOnlySpan<char> normalized, out ReadOnlySpan<char> dir, out ReadOnlySpan<char> stem);
		if (stem.IsEmpty)
			return false;

		if (PathStartsWith(normalized, "data/items_gfx/wands/") ||
			PathStartsWith(normalized, "data/entities/items/wands/")) {
			return true;
		}

		if (PathStartsWith(normalized, "data/items_gfx/orbs/")) {
			return !stem.Equals("orb_picked", StringComparison.OrdinalIgnoreCase) &&
				!stem.StartsWith("orb_small", StringComparison.OrdinalIgnoreCase);
		}

		if (PathStartsWith(normalized, "data/items_gfx/easter/"))
			return stem.StartsWith("golden_idol", StringComparison.OrdinalIgnoreCase);

		if (PathEquals(dir, "data/items_gfx")) {
			return HasToken(stem, "wand") ||
				stem.Equals("poisonwand", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("wandstone", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("orb", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("orb_greed", StringComparison.OrdinalIgnoreCase) ||
				stem.StartsWith("goldnugget", StringComparison.OrdinalIgnoreCase) ||
				stem.StartsWith("bloodmoney", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("emerald_tablet", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("laboratory_tablet", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("potion", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("potion_normals", StringComparison.OrdinalIgnoreCase);
		}

		if (PathEquals(dir, "data/buildings_gfx")) {
			return stem.Equals("chest_random", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("chest_random_super", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("chest_dark", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("chest_light", StringComparison.OrdinalIgnoreCase) ||
				stem.Equals("chest_steel", StringComparison.OrdinalIgnoreCase);
		}

		return false;
	}

	private static bool IsExcludedTrapEntityPath(string filePath)
	{
		if (string.IsNullOrEmpty(filePath))
			return false;
		ReadOnlySpan<char> trimmed = TrimLeadingSeparators(filePath.AsSpan());
		return PathStartsWith(trimmed, "data/entities/animals/") ||
			PathStartsWith(trimmed, "data/entities/misc/custom_cards/") ||
			PathStartsWith(trimmed, "data/entities/particles/") ||
			PathStartsWith(trimmed, "data/entities/items/");
	}

	private static ReadOnlySpan<char> TrimLeadingSeparators(ReadOnlySpan<char> path)
	{
		int start = 0;
		while (start < path.Length && (path[start] == '/' || path[start] == '\\'))
			start++;
		return path[start..];
	}

	private static void SplitPath(string raw, out ReadOnlySpan<char> normalized, out ReadOnlySpan<char> stem) =>
		SplitPath(raw, out normalized, out _, out stem);

	private static void SplitPath(string raw, out ReadOnlySpan<char> normalized, out ReadOnlySpan<char> dir, out ReadOnlySpan<char> stem)
	{
		ReadOnlySpan<char> span = TrimLeadingSeparators(raw.AsSpan());
		normalized = span;
		int lastSep = span.LastIndexOfAny('/', '\\');
		ReadOnlySpan<char> fileName;
		if (lastSep >= 0) {
			dir = span[..lastSep];
			fileName = span[(lastSep + 1)..];
		}
		else {
			dir = ReadOnlySpan<char>.Empty;
			fileName = span;
		}
		int dot = fileName.LastIndexOf('.');
		stem = dot >= 0 ? fileName[..dot] : fileName;
	}

	private static bool PathStartsWith(ReadOnlySpan<char> path, string asciiLowerPrefix)
	{
		if (path.Length < asciiLowerPrefix.Length)
			return false;
		for (int i = 0; i < asciiLowerPrefix.Length; i++) {
			char c = path[i];
			if (c == '\\') c = '/';
			else if ((uint)(c - 'A') <= ('Z' - 'A')) c = (char)(c + ('a' - 'A'));
			if (c != asciiLowerPrefix[i])
				return false;
		}
		return true;
	}

	private static bool PathEquals(ReadOnlySpan<char> path, string asciiLowerTarget) =>
		path.Length == asciiLowerTarget.Length && PathStartsWith(path, asciiLowerTarget);

	private static bool HasToken(ReadOnlySpan<char> stem, string token)
	{
		int start = 0;
		while (start <= stem.Length) {
			int next = stem[start..].IndexOf('_');
			ReadOnlySpan<char> seg = next >= 0 ? stem.Slice(start, next) : stem[start..];
			if (seg.Equals(token, StringComparison.OrdinalIgnoreCase))
				return true;
			if (next < 0)
				break;
			start += next + 1;
		}
		return false;
	}

	// Matches explicit "trap" token or compound trap stems like "arrowtrap", "firetrap", "spittrap", "thundertrap", "fungitrap".
	private static bool HasTrapToken(ReadOnlySpan<char> stem)
	{
		int start = 0;
		while (start <= stem.Length) {
			int next = stem[start..].IndexOf('_');
			ReadOnlySpan<char> seg = next >= 0 ? stem.Slice(start, next) : stem[start..];
			if (seg.EndsWith("trap", StringComparison.OrdinalIgnoreCase))
				return true;
			if (next < 0)
				break;
			start += next + 1;
		}
		return false;
	}
}
