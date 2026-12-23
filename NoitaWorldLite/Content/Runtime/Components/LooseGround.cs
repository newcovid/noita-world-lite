using System;
using System.Collections.Generic;
using System.Linq;
using Box2D.NetStandard.Dynamics.Bodies;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using NoitaWorld.Core.Physics;
using Terraria;

namespace NoitaWorld.Content.Runtime;

/// <summary>
/// LooseGroundComponent runs two independent native branches each frame:
/// branch 1 loosens an irregular 32-sector patch of static/stuck sand into falling grains,
/// and branch 2 cuts a collapse mask with a 1-px debris release border into detached rigid bodies.
/// </summary>
public sealed class LooseGroundBehaviour() : NoitaComponent("LooseGroundComponent"), IOrdered
{
	public int Order => 72;
	public static long DetachedPixels;
	public static long LoosenedPixels;
	public static int Chunks;
	private static readonly List<GroundBites.Bite> ScratchRemains = new();
	private static readonly List<Point> ScratchSettleTiles = new();
	private static readonly Dictionary<(int x, int y), (ulong Mask, ushort Material)> ScratchTileEligibility = new();
	private static readonly Dictionary<(int x, int y), ulong> ScratchTileCuts = new();
	private static readonly Dictionary<(int x, int y), TileFragmentLook> ScratchTileFragments = new();
	private static readonly List<(int X, int Y)> ScratchCellRemovals = new();
	private static readonly List<(int X, int Y, ushort Material, uint Colour, TileFragmentLook Fragment)> ScratchBorderDebris = new();
	public string LastAttempt { get; private set; } = "not updated";
	public int Attempts { get; private set; }

	private static ushort TileMaterial(int i, int j, Tile tile) =>
		GroundBites.TerrainBitable(i, j, tile, out ushort material) ? material : (ushort)0;

	private const string DefaultCollapseImages = "data/procedural_gfx/collapse_big/$[0-14].png";

	internal static string ResolveChunkMaterial(string configured)
	{
		string trimmed = configured?.Trim();
		if (!string.IsNullOrEmpty(trimmed)) {
			if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int id)) {
				if (id > 0 && MatterSystem.Rules is { } rules && id < rules.Table.Count) {
					string byId = rules.Table.Name((ushort)id);
					if (!string.IsNullOrEmpty(byId))
						return byId;
				}
			}
			else if (Matter.Id(trimmed) != 0) {
				return trimmed;
			}
		}
		return "concrete_collapsed";
	}

	private static (ulong Mask, ushort Material) CachedTileEligibility(int tx, int ty, float maxDurability, NoitaEntity source, bool loosenBranch)
	{
		var key = (tx, ty);
		if (ScratchTileEligibility.TryGetValue(key, out var cached))
			return cached;
		(ulong Mask, ushort Material) result = default;
		if (WorldGen.InWorld(tx, ty, 10) && TerrainProtection.CanDamageTile(tx, ty, source)) {
			Tile tile = Main.tile[tx, ty];
			if (GroundBites.TerrainBitable(tx, ty, tile, out ushort material)) {
				bool native = NoitaTileKinds.IsNoitaTile(tile.TileType);
				float durability = native ? MatterSystem.Rules.Durability[material] : Balance.TileDurability(tx, ty, tile);
				bool materialAllowed = !loosenBranch ||
					MatterSystem.Rules.Sand[material] ||
					MatterSystem.LooseOf(material) != 0;
				if (materialAllowed && GroundCollapse.Allowed(native, durability, maxDurability,
					WorldGen.CanKillTile(tx, ty), native || Terraria.ModLoader.TileLoader.CanExplode(tx, ty))) {
					result = (GroundBites.MaskOf(tx, ty, tile), material);
				}
			}
		}
		ScratchTileEligibility[key] = result;
		return result;
	}

	private static bool CanLoosenCell(CellWorld cells, int wx, int wy, float maxDurability, out ushort material)
	{
		material = 0;
		if (cells == null || cells.Rules == null || !cells.InBounds(wx, wy))
			return false;
		CellChunk chunk = cells.GetChunk(wx >> CellChunk.Bits, wy >> CellChunk.Bits);
		if (chunk is not { Population: > 0 })
			return false;
		int idx = (wy & CellChunk.Mask) << CellChunk.Bits | (wx & CellChunk.Mask);
		ushort m = chunk.ReadMaterial(idx);
		if (m == 0 || cells.M.Rigid[m] || !cells.Rules.Sand[m] || cells.Rules.Durability[m] > maxDurability)
			return false;
		byte flags = chunk.Flags[idx];
		bool staticOrStuck = (flags & CellChunk.Stuck) != 0 || (cells.M.Static[m] && (flags & CellChunk.Loose) == 0);
		if (!staticOrStuck)
			return false;
		material = m;
		return true;
	}

	private static bool CanCutCell(CellWorld cells, int wx, int wy, float maxDurability, out ushort material)
	{
		material = 0;
		if (cells == null || cells.Rules == null || !cells.InBounds(wx, wy))
			return false;
		CellChunk chunk = cells.GetChunk(wx >> CellChunk.Bits, wy >> CellChunk.Bits);
		if (chunk is not { Population: > 0 })
			return false;
		int idx = (wy & CellChunk.Mask) << CellChunk.Bits | (wx & CellChunk.Mask);
		ushort m = chunk.ReadMaterial(idx);
		if (m == 0 || cells.M.Rigid[m] || !cells.Rules.Sand[m] || cells.Rules.SandNeverBox2D[m] ||
			cells.Rules.Durability[m] > maxDurability)
			return false;
		if (!cells.AttachedOrResting(m, chunk.Flags[idx], chunk.Fall[idx], chunk.Rest[idx], chunk.Born[idx] == (uint)cells.Frame))
			return false;
		material = m;
		return true;
	}

	private static bool EligiblePixel(int wx, int wy, float maxDurability, NoitaEntity source, bool loosenBranch, out ushort material, out bool fromCell)
	{
		material = 0;
		fromCell = false;
		int tx = wx >> WorldScale.TileBits, ty = wy >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 10) || !TerrainProtection.CanDamageTile(tx, ty, source))
			return false;
		if (BodyCells.TryCell(wx, wy, out _, out _))
			return false;
		CellWorld cells = MatterSystem.World;
		if (cells != null && cells.InBounds(wx, wy)) {
			CellChunk chunk = cells.GetChunk(wx >> CellChunk.Bits, wy >> CellChunk.Bits);
			if (chunk is { Population: > 0 }) {
				int idx = (wy & CellChunk.Mask) << CellChunk.Bits | (wx & CellChunk.Mask);
				if (chunk.ReadMaterial(idx) != 0) {
					bool ok = loosenBranch
						? CanLoosenCell(cells, wx, wy, maxDurability, out material)
						: CanCutCell(cells, wx, wy, maxDurability, out material);
					fromCell = ok;
					return ok;
				}
			}
		}
		var (mask, tileMat) = CachedTileEligibility(tx, ty, maxDurability, source, loosenBranch);
		if (mask == 0 || tileMat == 0)
			return false;
		ulong bit = 1UL << ((wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask));
		if ((mask & bit) == 0)
			return false;
		material = tileMat;
		return true;
	}

	private static TileFragmentLook CachedFragment(int tx, int ty, Tile tile)
	{
		var key = (tx, ty);
		if (ScratchTileFragments.TryGetValue(key, out TileFragmentLook cached))
			return cached;
		TileFragmentLook look = !NoitaTileKinds.IsNoitaTile(tile.TileType) && !CrystallizedAppearance.HasNativeColours(tx, ty)
			? TileSkins.CaptureFragment(tx, ty, tile)
			: default;
		ScratchTileFragments[key] = look;
		return look;
	}

	private static uint SamplePixelVisual(CellWorld cells, int wx, int wy, bool fromCell, ushort material, out TileFragmentLook fragment)
	{
		fragment = default;
		uint fallback = MatterRenderer.AverageColor(material);
		if (fromCell && cells != null && cells.GetChunk(wx >> CellChunk.Bits, wy >> CellChunk.Bits) is { } chunk) {
			int idx = (wy & CellChunk.Mask) << CellChunk.Bits | (wx & CellChunk.Mask);
			fragment = chunk.FragmentAt(idx);
			if (fragment.IsPresent)
				return TileSkins.FragmentColour(fragment, fallback, out _) | 0xFF000000;
			uint stained = chunk.ColourStainAt(idx);
			if (stained != 0)
				return stained | 0xFF000000;
			uint made = cells.MadeColourAt(chunk, idx);
			return (made != 0 ? made : fallback) | 0xFF000000;
		}
		int tx = wx >> WorldScale.TileBits, ty = wy >> WorldScale.TileBits;
		int bit = (wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask);
		Tile tile = Main.tile[tx, ty];
		if (NoitaTileKinds.IsNoitaTile(tile.TileType) || CrystallizedAppearance.HasNativeColours(tx, ty)) {
			uint shownPixel = NoitaTileData.ShownAt(tx, ty) is { } shown ? shown[bit] : 0u;
			uint cellColour = (shownPixel >> 24) != 0 ? 0u : MatterRenderer.CellColor(material, wx, wy);
			return GroundCollapse.ResolveNativePixelColour(shownPixel, cellColour, fallback);
		}
		if (NoitaTileData.FragmentsAt(tx, ty) is { } tileFrags && tileFrags[bit].IsPresent) {
			fragment = tileFrags[bit];
			return TileSkins.FragmentColour(fragment, fallback, out _) | 0xFF000000;
		}
		TileFragmentLook look = CachedFragment(tx, ty, tile);
		if (look.IsPresent) {
			fragment = look.At(bit);
			return TileSkins.FragmentColour(fragment, fallback, out _) | 0xFF000000;
		}
		return fallback | 0xFF000000;
	}

	private static bool IsBranch1SurfaceObstacle(int wx, int wy)
	{
		int tx = wx >> WorldScale.TileBits, ty = wy >> WorldScale.TileBits;
		if (!WorldGen.InWorld(tx, ty, 10))
			return false;
		if (BodyCells.TryCell(wx, wy, out _, out _))
			return true;
		CellWorld cells = MatterSystem.World;
		if (cells != null && cells.InBounds(wx, wy) && cells.GetChunk(wx >> CellChunk.Bits, wy >> CellChunk.Bits) is { Population: > 0 } chunk) {
			int idx = (wy & CellChunk.Mask) << CellChunk.Bits | (wx & CellChunk.Mask);
			ushort m = chunk.ReadMaterial(idx);
			if (m != 0) {
				if (cells.M.Rigid[m])
					return true;
				if (cells.Rules != null && cells.Rules.Sand[m] &&
					cells.AttachedOrResting(m, chunk.Flags[idx], chunk.Fall[idx], chunk.Rest[idx], chunk.Born[idx] == (uint)cells.Frame))
					return true;
			}
		}
		Tile tile = Main.tile[tx, ty];
		if (tile.HasTile && !tile.IsActuated && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]) {
			ulong bit = 1UL << ((wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask));
			if ((GroundBites.MaskOf(tx, ty, tile) & bit) != 0)
				return true;
		}
		return false;
	}

	private static bool TryLoosenPatch(TWorld w, NoitaEntity source, float maxDistance, float maxAngle, int minRadius, int maxRadius, float maxDurability)
	{
		if (MatterSystem.World == null)
			return false;
		float angle = -maxAngle + 2f * maxAngle * w.RollEngineUnit();
		ScratchTileEligibility.Clear();
		ushort hitMaterial = 0;
		var hit = GroundCollapse.TraceSurfaceThenCheck(
			new(source.X, source.Y),
			new(source.X + MathF.Sin(angle) * maxDistance, source.Y - MathF.Cos(angle) * maxDistance),
			IsBranch1SurfaceObstacle,
			(wx, wy) => {
				if (!EligiblePixel(wx, wy, maxDurability, source, loosenBranch: true, out ushort mat, out _))
					return false;
				hitMaterial = mat;
				return true;
			});
		if (hit == null || hitMaterial == 0) {
			ScratchTileEligibility.Clear();
			return false;
		}
		int hx = (int)hit.Value.X, hy = (int)hit.Value.Y;
		var patch = GroundCollapse.BuildLoosenPatch(hx, hy, minRadius, maxRadius, w.EngineDraw);
		if (patch.Count == 0) {
			ScratchTileEligibility.Clear();
			return false;
		}
		CellWorld cells = MatterSystem.World;
		ScratchTileCuts.Clear();
		ScratchTileFragments.Clear();
		bool anyCellLoosened = false;
		for (int p = 0; p < patch.Count; p++) {
			var (px, py) = patch[p];
			if (!EligiblePixel(px, py, maxDurability, source, loosenBranch: true, out ushort mat, out bool fromCell) || mat != hitMaterial)
				continue;
			if (fromCell && cells != null && cells.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits) is { } chunk) {
				int lx = px & CellChunk.Mask, ly = py & CellChunk.Mask;
				int idx = ly << CellChunk.Bits | lx;
				chunk.Flags[idx] = (byte)((chunk.Flags[idx] & ~(CellChunk.Stuck | CellChunk.FallPaused)) |
					(cells.M.Static[mat] ? CellChunk.Loose : 0));
				chunk.Vx[idx] = 0;
				chunk.Fall[idx] = 0;
				chunk.SetVerticalSpeedBits(idx, 0);
				chunk.Rest[idx] = 0;
				chunk.MarkBlock(lx, ly, (int)cells.Frame, cells.Liquids != null);
				chunk.RenderDirty = true;
				chunk.ProjectionDirty = true;
				cells.WakeAround(px, py);
				cells.MarkForced(px - 1, py - 2, px + 1, py + 1);
				LoosenedPixels++;
				anyCellLoosened = true;
			}
			else if (!fromCell) {
				var tileKey = (px >> WorldScale.TileBits, py >> WorldScale.TileBits);
				ulong bit = 1UL << ((py & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (px & WorldScale.TileMask));
				ScratchTileCuts[tileKey] = ScratchTileCuts.GetValueOrDefault(tileKey) | bit;
			}
		}
		bool anyTileLoosened = false;
		if (ScratchTileCuts.Count > 0) {
			int detailed = 0;
			ScratchRemains.Clear();
			ScratchSettleTiles.Clear();
			foreach (var (at, cut) in ScratchTileCuts) {
				Tile tile = Main.tile[at.x, at.y];
				ushort material = TileMaterial(at.x, at.y, tile);
				if (material == 0)
					continue;
				bool noita = NoitaTileKinds.IsNoitaTile(tile.TileType);
				bool native = noita || CrystallizedAppearance.HasNativeColours(at.x, at.y);
				TileFragmentLook frag = CachedFragment(at.x, at.y, tile);
				uint[] colours = native && NoitaTileData.VisualAt(at.x, at.y) is { } vis ? (uint[])vis.Clone() : null;
				uint[] stains = native && NoitaTileData.StainsAt(at.x, at.y) is { } st ? st.AsSpan().ToArray() : null;
				uint skin = noita || colours != null ? 0 : CellSkin.Encode(tile.TileType, tile.TileColor, tile.IsTileFullbright);
				var bite = GroundBites.Take(at.x, at.y, cut, ref detailed, silent: true);
				if (bite.Taken == 0)
					continue;
				bite.Material = material;
				if (!bite.Fragment.IsPresent)
					bite.Fragment = frag;
				bite.Colours ??= colours;
				bite.Stains ??= stains;
				if (bite.Skin == 0)
					bite.Skin = skin;
				ScratchRemains.Add(bite);
				ScratchSettleTiles.Add(new Point(at.x, at.y));
				LoosenedPixels += System.Numerics.BitOperations.PopCount(bite.Taken);
				anyTileLoosened = true;
			}
			if (ScratchSettleTiles.Count > 0) {
				GroundBites.SettleTiles(ScratchSettleTiles);
				GroundBites.Scatter(ScratchRemains, blasted: false, loosen: true, scatterTaken: true);
			}
			ScratchRemains.Clear();
			ScratchSettleTiles.Clear();
		}
		ScratchTileCuts.Clear();
		ScratchTileFragments.Clear();
		ScratchTileEligibility.Clear();
		return anyCellLoosened || anyTileLoosened;
	}

	internal static bool DetachChunk(TWorld w, PngImage img, int hitX, int hitY, float maxDurability, string chunkMaterial, NoitaEntity source,
		Action<string> note = null)
	{
		if (img == null || PhysicsSystem.World == null || MatterSystem.Rules == null)
			return false;
		CellWorld cells = MatterSystem.World;
		ScratchTileEligibility.Clear();
		ScratchTileCuts.Clear();
		ScratchTileFragments.Clear();
		ScratchCellRemovals.Clear();
		ScratchBorderDebris.Clear();
		var cutout = GroundCollapse.CutPixels(img, hitX, hitY,
			(wx, wy) => EligiblePixel(wx, wy, maxDurability, source, loosenBranch: false, out _, out _));
		note?.Invoke($", cut=({cutout.X},{cutout.Y}) pixels={cutout.Count} border={cutout.Border.Count}");
		if (cutout.Count == 0) {
			ScratchTileEligibility.Clear();
			return false;
		}
		int x0 = cutout.X, y0 = cutout.Y;
		int wImg = img.Width, hImg = img.Height;
		bool[,] mask = cutout.Pixels;
		var rgba = new uint[wImg * hImg];
		for (int y = 0; y < hImg; y++)
			for (int x = 0; x < wImg; x++) {
				if (!mask[x, y])
					continue;
				int wx = x0 + x, wy = y0 + y;
				if (!EligiblePixel(wx, wy, maxDurability, source, loosenBranch: false, out ushort mat, out bool fromCell))
					continue;
				rgba[y * wImg + x] = SamplePixelVisual(cells, wx, wy, fromCell, mat, out _);
				if (fromCell) {
					ScratchCellRemovals.Add((wx, wy));
				}
				else {
					var tileKey = (wx >> WorldScale.TileBits, wy >> WorldScale.TileBits);
					ulong bit = 1UL << ((wy & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (wx & WorldScale.TileMask));
					ScratchTileCuts[tileKey] = ScratchTileCuts.GetValueOrDefault(tileKey) | bit;
				}
			}
		for (int b = 0; b < cutout.Border.Count; b++) {
			var (bx, by) = cutout.Border[b];
			if (!EligiblePixel(bx, by, maxDurability, source, loosenBranch: false, out ushort mat, out bool fromCell))
				continue;
			uint colour = SamplePixelVisual(cells, bx, by, fromCell, mat, out TileFragmentLook frag);
			ScratchBorderDebris.Add((bx, by, mat, colour, frag));
			if (fromCell) {
				ScratchCellRemovals.Add((bx, by));
			}
			else {
				var tileKey = (bx >> WorldScale.TileBits, by >> WorldScale.TileBits);
				ulong bit = 1UL << ((by & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (bx & WorldScale.TileMask));
				ScratchTileCuts[tileKey] = ScratchTileCuts.GetValueOrDefault(tileKey) | bit;
			}
		}
		int cutMinX = int.MaxValue, cutMinY = int.MaxValue, cutMaxX = int.MinValue, cutMaxY = int.MinValue;
		if (cells != null) {
			for (int i = 0; i < ScratchCellRemovals.Count; i++) {
				var (cx, cy) = ScratchCellRemovals[i];
				if (cells.Set(cx, cy, 0)) {
					DetachedPixels++;
					if (cx < cutMinX) cutMinX = cx;
					if (cx > cutMaxX) cutMaxX = cx;
					if (cy < cutMinY) cutMinY = cy;
					if (cy > cutMaxY) cutMaxY = cy;
				}
			}
		}
		if (ScratchTileCuts.Count > 0) {
			int detailed = 0;
			ScratchRemains.Clear();
			ScratchSettleTiles.Clear();
			foreach (var (at, cut) in ScratchTileCuts) {
				Tile tile = Main.tile[at.x, at.y];
				ushort material = TileMaterial(at.x, at.y, tile);
				TileFragmentLook frag = CachedFragment(at.x, at.y, tile);
				var bite = GroundBites.Take(at.x, at.y, cut, ref detailed, silent: true);
				if (bite.Taken == 0)
					continue;
				bite.Material = material;
				if (!bite.Fragment.IsPresent)
					bite.Fragment = frag;
				ScratchRemains.Add(bite);
				ScratchSettleTiles.Add(new Point(at.x, at.y));
				DetachedPixels += System.Numerics.BitOperations.PopCount(bite.Taken);
				int bx0 = at.x << WorldScale.TileBits, by0 = at.y << WorldScale.TileBits;
				if (bx0 < cutMinX) cutMinX = bx0;
				if (bx0 + WorldScale.TileMask > cutMaxX) cutMaxX = bx0 + WorldScale.TileMask;
				if (by0 < cutMinY) cutMinY = by0;
				if (by0 + WorldScale.TileMask > cutMaxY) cutMaxY = by0 + WorldScale.TileMask;
			}
			GroundBites.SettleTiles(ScratchSettleTiles);
			GroundBites.Scatter(ScratchRemains, blasted: false, loosen: true);
			ScratchRemains.Clear();
			ScratchSettleTiles.Clear();
		}
		if (cutMinX <= cutMaxX && cutMinY <= cutMaxY)
			PhysicsSystem.World.SyncTerrainArea(cutMinX, cutMinY, cutMaxX, cutMaxY);
		if (cells != null && ScratchBorderDebris.Count > 0) {
			for (int i = 0; i < ScratchBorderDebris.Count; i++) {
				var (bx, by, mat, colour, frag) = ScratchBorderDebris[i];
				float vx = (-40f + 80f * w.RollEngineUnit()) / NoitaScale.TicksPerSecondF;
				float vy = (-40f + 80f * w.RollEngineUnit()) / NoitaScale.TicksPerSecondF;
				float seconds = 5f + 5f * w.RollEngineUnit();
				cells.Particles.Add(bx + 0.5f, by + 0.5f, vx, vy, mat, life: (int)(60f * seconds),
					bounces: true, carriesCell: false, drawOnGrid: true, bounded: true, fragment: frag, birthColour: colour);
			}
		}
		var islands = PhysicsWorld.SplitGridBody(mask);
		string resolvedMaterial = ResolveChunkMaterial(chunkMaterial);
		ushort resolvedId = Matter.Id(resolvedMaterial);
		BodyType initialType = resolvedId != 0 && resolvedId < MatterSystem.Rules.Defs.Count &&
			MatterSystem.Rules.Defs[resolvedId].F("solid_static_type") > 0
			? BodyType.Static : BodyType.Dynamic;
		byte originFlags = TerrainProtection.OriginOf(source);
		bool envSource = TerrainProtection.FromEnvironment || TerrainProtection.HasEnvironmentTag(source);
		int spawned = 0;
		for (int i = 0; i < islands.Count; i++) {
			var trimmed = GroundCollapse.TrimIsland(islands[i].mask);
			if (trimmed == null)
				continue;
			int tw = trimmed.Pixels.GetLength(0), th = trimmed.Pixels.GetLength(1);
			var islandRgba = new uint[tw * th];
			for (int iy = 0; iy < th; iy++)
				for (int ix = 0; ix < tw; ix++)
					if (trimmed.Pixels[ix, iy])
						islandRgba[iy * tw + ix] = rgba[(trimmed.OffsetY + iy) * wImg + trimmed.OffsetX + ix];
			var entity = w.Register(new NoitaEntity { X = x0 + trimmed.OffsetX, Y = y0 + trimmed.OffsetY });
			Damage.InheritDpsOwner(entity, source);
			TerrainProtection.Inherit(entity, source);
			var falling = new FallingGround(trimmed.Pixels, islandRgba) {
				SourceFile = source?.FilePath ?? "",
				Material = resolvedMaterial,
				Origin = originFlags,
				EnvironmentSource = envSource,
				InitialType = initialType,
				DamagesPlayer = true,
				AutoFreezeStatic = true,
				SkipClearTerrainOnCreate = true,
				CellReactions = false,
			};
			w.AddComponent(entity, falling);
			w.Activate(entity);
			if (falling.Body != null && resolvedId != 0)
				BodyCells.PublishImageBirth(falling.Body, falling, trimmed.Pixels, falling.Pivot, resolvedId);
			spawned++;
		}
		if (spawned > 0) {
			// Noita shakes the camera by 2-10 at the collapse point.
			Cosmetics.Shake(NoitaScale.ToWorld(hitX, hitY), 2f + 8f * w.RollEngineUnit());
			Chunks += spawned;
		}
		ScratchTileEligibility.Clear();
		ScratchTileCuts.Clear();
		ScratchTileFragments.Clear();
		ScratchCellRemovals.Clear();
		ScratchBorderDebris.Clear();
		return spawned > 0;
	}

	/// <summary>Lua LooseChunk(world_pos_x, world_pos_y, image_filename, max_durability).</summary>
	internal static bool LooseChunk(TWorld w, float x, float y, string imageFile, int maxDurability, NoitaEntity source)
	{
		if (!Authority.Write() || !NoitaWorldConfig.TerrainDestruction || PhysicsSystem.World == null ||
			w == null || string.IsNullOrWhiteSpace(imageFile))
			return false;
		using var scope = TerrainProtection.Enter(source);
		string resolved = GroundCollapse.ResolveVariantPath(imageFile.Trim(), w.EngineDraw);
		var img = NoitaRuntime.Image(resolved);
		var prepared = GroundCollapse.PrepareLuaChunkImage(img);
		if (prepared is not { } chunk)
			return false;
		int hitX = (int)MathF.Floor(x + chunk.OffsetX + chunk.Image.Width * 0.5f);
		int hitY = (int)MathF.Floor(y + chunk.OffsetY + chunk.Image.Height * 0.5f);
		return DetachChunk(w, chunk.Image, hitX, hitY, maxDurability, "concrete_collapsed", source);
	}

	public override void Update()
	{
		bool allowed = Authority.Write();
		if (Attempts++ == 0) LastAttempt = $"at ({Entity.X},{Entity.Y}), role={Authority.Role()}, write={allowed}, terrain={NoitaWorldConfig.TerrainDestruction}, physics={PhysicsSystem.World != null}";
		if (!allowed) return;
		if (!NoitaWorldConfig.TerrainDestruction || PhysicsSystem.World == null || World is not TWorld w)
			return;
		float length = F("max_distance", 256f);
		float maxDurability = F("max_durability", int.MaxValue);

		// Branch 1: independent ground loosening into falling sand/grains.
		float loosenProbability = F("probability");
		if (loosenProbability > 0f && w.RollEngineUnit() < loosenProbability) {
			TryLoosenPatch(w, Entity, length, F("max_angle", 1.57f), I("min_radius", 3), I("max_radius", 8), maxDurability);
		}

		// Branch 2: independent chunk detachment into rigid bodies (never gated on probability).
		int chunkLimit = I("chunk_count", -1);
		float chunkProbability = F("chunk_probability");
		if ((chunkLimit >= 0 && I("mChunkCount") >= chunkLimit) || !(chunkProbability > 0f) || w.RollEngineUnit() >= chunkProbability)
			return;

		float chunkMaxAngle = F("chunk_max_angle", 0.7f);
		float angle = -chunkMaxAngle + 2f * chunkMaxAngle * w.RollEngineUnit();
		ScratchTileEligibility.Clear();
		var hit = GroundCollapse.TracePixel(
			new(Entity.X, Entity.Y),
			new(Entity.X + MathF.Sin(angle) * length, Entity.Y - MathF.Cos(angle) * length),
			(wx, wy) => EligiblePixel(wx, wy, maxDurability, Entity, loosenBranch: false, out _, out _));
		if (Attempts == 1) {
			var raw = GroundCollapse.Trace(new(Entity.X, Entity.Y), new(Entity.X, Entity.Y - length),
				(i, j) => WorldGen.InWorld(i, j, 10) ? GroundBites.MaskOf(i, j, Main.tile[i, j]) : 0);
			LastAttempt += $", ray={length}, max_durability={maxDurability}, hit={hit}, raw={raw}";
			if (raw is { } p) {
				int i = (int)p.X >> WorldScale.TileBits, j = (int)p.Y >> WorldScale.TileBits;
				Tile tile = Main.tile[i, j];
				LastAttempt += $", tile=({i},{j}) type={tile.TileType} solid={Main.tileSolid[tile.TileType]} frame={Main.tileFrameImportant[tile.TileType]} ore={FusionMap.DropsInsteadOfMatter(tile.TileType)} material={TileMaterial(i, j, tile)} chemistry={MatterSystem.MaterialOfTile(i, j, tile)}";
			}
		}
		if (hit == null) {
			ScratchTileEligibility.Clear();
			return;
		}
		string rawImages = S("collapse_images");
		if (string.IsNullOrWhiteSpace(rawImages))
			rawImages = DefaultCollapseImages;
		string[] files = rawImages.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (files.Length == 0) {
			ScratchTileEligibility.Clear();
			return;
		}
		string file = GroundCollapse.ResolveVariantPath(files[w.RollEngine15() % files.Length], w.EngineDraw);
		var img = NoitaRuntime.Image(file);
		if (Attempts == 1) LastAttempt += $", mask={file} image={img != null}";
		if (img == null) {
			ScratchTileEligibility.Clear();
			return;
		}
		string chunkMaterial = ResolveChunkMaterial(S("chunk_material"));
		bool spawned = DetachChunk(w, img, (int)hit.Value.X, (int)hit.Value.Y, maxDurability, chunkMaterial, Entity,
			Attempts == 1 ? note => LastAttempt += note : null);
		if (spawned)
			Set("mChunkCount", I("mChunkCount") + 1);
	}
}

public sealed partial class FallingGround : NoitaComponent, IEntityDrawable, IOrdered
{
	private bool[,] _mask;
	private uint[] _rgba;
	/// <summary>The colours as the piece was made, kept from the first stain or scorch on (null till then).</summary>
	private uint[] _made;
	private RuntimeImage _image;

	public FallingGround(bool[,] mask, Color[] colors) : this(mask, Array.ConvertAll(colors, c => c.PackedValue)) { }

	/// <summary>A piece from its pixels and their colours (packed RGBA, row by row).</summary>
	public FallingGround(bool[,] mask, uint[] rgba, NormalImageSurface surface = null, uint[] made = null) : base("FallingGround")
	{
		_mask = mask;
		_rgba = rgba;
		_made = made == null ? null : (uint[])made.Clone();
		Surface = surface;
		_image = new RuntimeImage(mask.GetLength(0), mask.GetLength(1), rgba, surface);
	}

	/// <summary>Its pixels and colours now, for the stash and the world save (<see cref="BodyKeep"/>).</summary>
	public bool[,] Mask => _mask;
	public uint[] Pixels => _rgba;
	internal uint[] MadeColours => _made;
	public NormalImageSurface Surface { get; private set; }
	public byte NormalFlags { get; init; }
	public uint NormalColor { get; init; }
	internal NormalBodyStyle NormalStyle => new(_body?.GetAngularVelocity() ?? Spin, NormalFlags, NormalColor, Characters: CharacterVisibility);
	public Body Body => _body;
	internal void Cleaned() => _body = null;
	public ulong CreatedTick { get; private set; }
	/// <summary>Authoritative world frame from which corpse auto-despawn counts (refreshed while held or raised).</summary>
	internal long DespawnAnchorFrame { get; set; }

	public string SourceFile { get; init; } = "";
	/// <summary>A death-generated corpse or its fragments; sprite corpses keep their actual atlas path as the source.</summary>
	public bool IsCorpse { get; init; }
	/// <summary>Listed ragdolls use native group -1; retained through cutting and current-format saves.</summary>
	public short CollisionGroup { get; init; }
	/// <summary>The material of a piece cut off a body (characters stand on it as on the body, <see cref="BodyContacts.Carries"/>); collapsed ground uses concrete_collapsed.</summary>
	private string _material = "";
	public string Material { get => _material; init => _material = value; }
	private ushort[] _pixelMaterials;
	public ushort[] PixelMaterials { get => _pixelMaterials; init => _pixelMaterials = value; }
	/// <summary>The physics bridge self-reaction gate, inherited by cuts; LooseGround clears it at creation.</summary>
	public bool CellReactions { get; init; } = true;
	public bool RetainedSleepConversion { get; init; }
	internal MatterClearance SourceClearance { get; init; }
	internal ushort MaterialAt(int x, int y) => PixelMaterials?[y * Mask.GetLength(0) + x] ?? Matter.Id(Material);
	public byte Origin { get; init; }
	internal bool EnvironmentSource { get; init; }
	internal Guid NaturalRoot { get; init; }
	internal double? RetainedGravity { get; init; }
	internal double? RetainedLinearDamping { get; init; }
	/// <summary>Native LooseGround bridge auto-freeze delay (frames) and max linear speed (m/s, 10 Noita px/s) in physics bridge.</summary>
	public const int AutoFreezeStaticFrames = 600;
	public const float AutoFreezeStaticMaxSpeed = 1f;
	private const int StuckGuardMinAgeFrames = 15;
	private const int StuckToiLowThreshold = 2;
	private const int StuckToiHighThreshold = 4;
	private const int StuckToiScoreLimit = 12;
	private const float StuckToiMaxSpeedSquared = 0.25f;
	private const float StuckEjectionMaxSpeedSquared = 4f;
	private const float StuckEjectionJumpPx = 5f;
	private const float StuckEjectionAngleRad = 0.25f;
	private const int StuckJitterMinAgeFrames = 45;
	private const int StuckJitterMinFrames = 45;
	private const int StuckJitterMinReversals = 10;
	private const float StuckJitterMaxSpeedSquared = 1f;
	private const float StuckJitterRadiusPx = 1.5f;
	private const float StuckJitterAngleRad = 0.20f;
	private const float StuckJitterBounceDeltaVel = 0.04f;
	private const int ManipulatedGraceFrames = 120;

	/// <summary>LooseGround creation's bridge birth mark. New fragments do not inherit it.</summary>
	public bool DamagesPlayer { get; init; }
	/// <summary>LooseGround creation's auto-freeze static flag, inherited by split fragments and saves.</summary>
	public bool AutoFreezeStatic { get; init; }
	/// <summary>Authoritative world frame when this loose piece (or its parent chunk) was created.</summary>
	public long CreatedFrame { get; init; } = -1;
	/// <summary>When terrain in the carved area was already synced incrementally, skip the destructive full-chunk ClearTerrain wipe.</summary>
	internal bool SkipClearTerrainOnCreate { get; init; }
	private long _createdFrame;
	private int _stuckToiStreak;
	private int _jitterFrames, _jitterReversals;
	private float _jitterAnchorX, _jitterAnchorY, _jitterAnchorAngle;
	private bool _hasJitterAnchor;
	private float _prevCenterX, _prevCenterY, _prevAngle, _prevVx, _prevVy, _prevSpeedSq, _prevAngVel;
	private float _prevDx, _prevDy, _prevDa;
	private bool _hasPrevPose, _hasPrevDelta;
	/// <summary>
	/// Explicitly supplied durability; -1 uses <see cref="Material"/>.
	/// </summary>
	public int Hardness { get; init; } = -1;
	/// <summary>
	/// Explicitly supplied durability of each pixel (row by row, as <see cref="Pixels"/>), so a blast breaks
	/// the cells it can and leaves the harder ones; null: <see cref="Hardness"/> for all.
	/// </summary>
	public int[] PixelHardness { get; init; }
	/// <summary>Explicitly supplied hp of each pixel (as <see cref="PixelHardness"/>), which a blast's rays spend themselves on; null: its material's.</summary>
	private int[] _pixelHp;
	public int[] PixelHp { get => _pixelHp; init => _pixelHp = value; }
	/// <summary>Which kept piece it is (0: none), for the joints between the pieces of a wreck (<see cref="BodyKeep"/>).</summary>
	public int Key { get; set; }
	/// <summary>Its kept joints whose other piece is not back in the world yet (<see cref="BodyKeep.Restore"/>).</summary>
	public System.Collections.Generic.List<BodyKeep.PieceJoint> PendingJoints { get; } = new();
	/// <summary>The picture's pixel at the body origin, and how the body starts: a piece broken off a body keeps its turn and motion.</summary>
	public Vector2 Pivot { get; init; }
	public float Angle { get; init; }
	public Vector2 Velocity { get; init; }
	public float Spin { get; init; }
	/// <summary>The body's angular damping, including listed joints and automatic main-body damping.</summary>
	public float AngularDamping { get; init; }
	/// <summary>The actual retained body's state, independent of its material's static-type marker.</summary>
	public BodyType InitialType { get; init; } = BodyType.Dynamic;
	public bool InitiallyAwake { get; init; } = true;
	public bool SleepingAllowed { get; init; } = true;
	public int Order => 36;
	public bool Glow => false;
	private readonly BodyMaterialCharacters _characters = new();
	private NormalBodyVisibility CharacterVisibility {
		get { if (PixelMaterials == null) return null; _characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this)); return _characters.Visibility; }
	}
	private bool CarriesCharacters {
		get { if (PixelMaterials == null) return !EdibleRagdolls.IsCorpse(this) && BodyContacts.Carries(Material);
			_characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this)); return _characters.Any; }
	}
	private void RefreshCharacters()
	{
		if (_body == null || _world == null) return;
		if (PixelMaterials == null) {
			_world.SetCharacterImages(_body, CarriesCharacters ? new[] { (Mask, Pivot.X, Pivot.Y) } : Array.Empty<(bool[,], float, float)>());
			return;
		}
		_characters.Update(Mask, PixelMaterials, EdibleRagdolls.IsCorpse(this));
		_world.SetCharacterImages(_body, new[] { (_characters.Mask, Pivot.X, Pivot.Y) });
	}
	private Body _body;
	private PhysicsWorld _world;
	internal Body ReleaseBody() { Body body = _body; _body = null; return body; }
	internal void AdoptBody(Body body) { _body = body; ResetPoseTracking(); }
	internal void ResetPoseTracking()
	{
		_hasPrevPose = false;
		_hasPrevDelta = false;
		_prevDx = _prevDy = _prevDa = 0f;
		_stuckToiStreak = 0;
		_jitterFrames = 0;
		_jitterReversals = 0;
		_hasJitterAnchor = false;
	}
	public override void OnAdded()
	{
		using var origin = Core.Cells.CellOrigin.Enter(Origin);
		if (EnvironmentSource) TerrainProtection.MarkEnvironment(Entity);
		TerrainProtection.Inherit(Entity, null);
		CreatedTick = Main.GameUpdateCount;
		long frameNow = World?.Frame ?? (long)Main.GameUpdateCount;
		_createdFrame = CreatedFrame >= 0 ? CreatedFrame : frameNow;
		DespawnAnchorFrame = frameNow;
		if (IsCorpse && World is TWorld hostWorld)
			hostWorld.TrackCorpse(this);
		_world = PhysicsSystem.World;
		if (_body != null) {
			_body.SetUserData(Entity);
			Entity.Rotation = _body.GetAngle();
			RefreshCharacters();
			return; // Ownership transfer preserves the actual fixtures, joints, motion and damping.
		}
		var (friction, restitution) = _world?.Surface(Matter.Id(Material)) ?? (PhysicsWorld.DefaultFriction, PhysicsWorld.DefaultRestitution);
		_body = _world?.CreateBody(_mask, Pivot.X, Pivot.Y, Entity.X, Entity.Y, Angle, InitialType,
			density: BodyCellRule.FixtureDensity(BodyRig.DensityOf(Matter.Id(Material))), friction: friction, restitution: restitution,
			userData: Entity, carries: CarriesCharacters, group: CollisionGroup, clearTerrain: !SkipClearTerrainOnCreate);
		if (_body != null) BodyRig.SetCollisionFilter(_body, Material, null);
		BodyCells.ObserveMaterial(_body, Matter.Id(Material), RetainedSleepConversion);
		Entity.Rotation = Angle;
		_body?.SetLinearVelocity(new System.Numerics.Vector2(Velocity.X, Velocity.Y) / PhysicsWorld.PxPerMeter);
		_body?.SetAngularVelocity(Spin);
		_body?.SetAngularDamping(AngularDamping);
		_body?.SetGravityScale(RetainedGravity ?? BodyRig.GravityScaleOf(Material));
		if (RetainedLinearDamping is { } linearDamping) _body?.SetLinearDampling(linearDamping);
		_body?.SetSleepingAllowed(SleepingAllowed);
		_body?.SetAwake(InitiallyAwake);
		RecordPoseSnapshot();
		RefreshCharacters();
	}

	private void RecordPoseSnapshot()
	{
		if (_body == null) {
			ResetPoseTracking();
			return;
		}
		var wc = _body.GetWorldCenter() * PhysicsWorld.PxPerMeter;
		var vel = _body.GetLinearVelocity();
		_prevCenterX = wc.X;
		_prevCenterY = wc.Y;
		_prevAngle = _body.GetAngle();
		_prevVx = vel.X;
		_prevVy = vel.Y;
		_prevSpeedSq = vel.LengthSquared();
		_prevAngVel = _body.GetAngularVelocity();
		_hasPrevPose = true;
	}
	/// <summary>
	/// The piece keeps only these of its pixels (a blast took the others, <see cref="BodyDamage"/>): its body and picture are
	/// made again from them, as a body's are.
	/// </summary>
	public void Keep(bool[,] pixels)
	{
		bool[,] before = _mask;
		var rgba = new uint[_rgba.Length];
		int w = pixels.GetLength(0);
		for (int y = 0; y < pixels.GetLength(1); y++)
			for (int x = 0; x < w; x++)
				if (pixels[x, y])
					rgba[y * w + x] = _rgba[y * w + x];
				else if (_made != null)
					_made[y * w + x] = 0;
		_mask = pixels;
		BodyCells.ImageChanged(_body, this, before, pixels);
		if (PixelMaterials != null) {
			bool found = false;
			for (int y = 0; y < pixels.GetLength(1) && !found; y++) for (int x = 0; x < w; x++)
				if (pixels[x, y]) { _material = MatterSystem.Rules.Table.Name(MaterialAt(x, y)); found = true; break; }
		}
		_rgba = rgba;
		BodyCells.ObserveMaterial(_body, Matter.Id(Material));
		Surface = Surface?.Keep(pixels);
		_image?.Dispose();
		_image = new RuntimeImage(w, pixels.GetLength(1), rgba, Surface);
		if (_body != null) {
			_world?.Reshape(_body, new[] { (pixels, Pivot.X, Pivot.Y, CarriesCharacters) }, group: CollisionGroup,
				material: (BodyCellRule.FixtureDensity(BodyRig.DensityOf(Matter.Id(Material))),
					_world.Surface(Matter.Id(Material)).friction, _world.Surface(Matter.Id(Material)).restitution));
			ResetPoseTracking();
		}
		RefreshCharacters();
	}
	/// <summary>
	/// Gives the pixel (ix, iy) the colour <paramref name="next"/> makes of (its colour as made, its colour now), as a body
	/// cell takes a stain or scorch in Noita's grid; true when it changed (the picture is made again by <see cref="Redraw"/>).
	/// </summary>
	public bool Recolour(int ix, int iy, Func<uint, uint, uint> next)
	{
		int k = iy * _mask.GetLength(0) + ix;
		bool normal = Surface?.Encoded(k) == true;
		uint shown = normal ? Surface.Colors[k] : _rgba[k], now = next(_made?[k] ?? shown, shown);
		if (now == shown)
			return false;
		RememberMade();
		if (normal) Surface.Colors[k] = now;
		else _rgba[k] = now;
		return true;
	}

	private void RememberMade()
	{
		if (_made != null) return;
		_made = (uint[])_rgba.Clone();
		if (Surface != null)
			for (int i = 0; i < _made.Length; i++) if (Surface.Encoded(i)) _made[i] = Surface.Colors[i];
	}

	/// <summary>The picture made again from the pixels' colours now.</summary>
	public void Redraw()
	{
		_image?.Dispose();
		_image = new RuntimeImage(_mask.GetLength(0), _mask.GetLength(1), _rgba, Surface);
	}
	internal void ChangeMaterial(int x, int y, ushort material, uint colour)
	{
		int width = Mask.GetLength(0), k = y * width + x;
		if (_pixelMaterials == null) { _pixelMaterials = new ushort[Mask.Length]; Array.Fill(_pixelMaterials, Matter.Id(Material)); }
		if (_pixelHp == null) {
			_pixelHp = new int[Mask.Length];
			for (int i = 0; i < _pixelHp.Length; i++) _pixelHp[i] = MatterSystem.Rules.Hp[_pixelMaterials[i]];
		}
		_pixelMaterials[k] = material; _pixelHp[k] = MatterSystem.Rules.Hp[material];
		if (PixelHardness != null) PixelHardness[k] = MatterSystem.Rules.Durability[material];
		RememberMade(); _made[k] = _rgba[k] = colour;
		if (Surface != null) {
			if (MatterSystem.Rules.NormalMapped[material]) Surface.Normals[k >> 3] |= (byte)(1 << (k & 7));
			else Surface.Normals[k >> 3] &= (byte)~(1 << (k & 7));
			Surface.Colors[k] = colour;
		}
		_characters.Invalidate();
	}
	internal void CommitMaterialChanges() { BodyCells.MaterialChanged(_body, Mask, MaterialAt); RefreshCharacters(); }

	internal long EffectiveCreatedFrame => _createdFrame;

	public override void Update()
	{
		if (_body == null) return;
		var p = _body.GetPosition() * PhysicsWorld.PxPerMeter;
		float angle = _body.GetAngle();
		if (AutoFreezeStatic && _body.Type() == BodyType.Dynamic && _world != null && World != null) {
			if (_body.GetJointList() != null || Perks.LitePerkMovement.IsBodyHeldByAnyPlayer(_body)) {
				ResetPoseTracking();
				Entity.X = p.X; Entity.Y = p.Y; Entity.Rotation = angle;
				return;
			}
			long age = World.Frame - _createdFrame;
			var vel = _body.GetLinearVelocity();
			float speedSq = vel.LengthSquared();
			float angVel = _body.GetAngularVelocity();
			var wc = _body.GetWorldCenter() * PhysicsWorld.PxPerMeter;
			var credit = Perks.LitePerkMovement.BodyCredit(_body);
			bool recentlyManipulated = credit.Frame != int.MinValue && unchecked((int)World.Frame - credit.Frame) is >= 0 and < ManipulatedGraceFrames;
			bool froze = false;
			float dx = _hasPrevPose ? wc.X - _prevCenterX : 0f;
			float dy = _hasPrevPose ? wc.Y - _prevCenterY : 0f;
			float da = _hasPrevPose ? angle - _prevAngle : 0f;
			if (age > AutoFreezeStaticFrames && speedSq < AutoFreezeStaticMaxSpeed * AutoFreezeStaticMaxSpeed) {
				_world.SetStatic(_body, true);
				_body.ResetToiIteration();
				ResetPoseTracking();
				froze = true;
			}
			else if (!recentlyManipulated && _hasPrevPose && speedSq < StuckEjectionMaxSpeedSquared && _prevSpeedSq < StuckEjectionMaxSpeedSquared) {
				// Velocity-consistent solver ejection check: catches both SolveTOI and non-TOI Island position-solver
				// ejections (e.g., Overlapped rock pockets or squeezed pile contacts) when single-frame pose jumps far
				// exceed what velocity integration could physically produce.
				float maxSpeedPx = MathF.Sqrt(MathF.Max(speedSq, _prevSpeedSq)) * PhysicsWorld.PxPerMeter;
				float moveBudget = maxSpeedPx * Core.WorldScale.FixedDeltaSeconds + StuckEjectionJumpPx;
				float expectedRot = MathF.Max(MathF.Abs(angVel), MathF.Abs(_prevAngVel)) * Core.WorldScale.FixedDeltaSeconds;
				if (dx * dx + dy * dy > moveBudget * moveBudget || MathF.Abs(da) > expectedRot + StuckEjectionAngleRad) {
					_body.SetTransform(PhysicsWorld.ToMetersPrecise(Entity.X, Entity.Y), Entity.Rotation);
					_world.SetStatic(_body, true);
					_body.ResetToiIteration();
					ResetPoseTracking();
					p = new System.Numerics.Vector2(Entity.X, Entity.Y);
					angle = Entity.Rotation;
					froze = true;
				}
			}
			if (!froze && !recentlyManipulated && age >= StuckGuardMinAgeFrames) {
				int toiCount = _body.LastToiCount;
				if (_body.IsAwake() && toiCount >= StuckToiLowThreshold && speedSq < StuckToiMaxSpeedSquared) {
					_stuckToiStreak += toiCount >= StuckToiHighThreshold ? 2 : 1;
					if (_stuckToiStreak >= StuckToiScoreLimit) {
						_world.SetStatic(_body, true);
						_body.ResetToiIteration();
						ResetPoseTracking();
						froze = true;
					}
				}
				else if (!_body.IsAwake() || toiCount == 0 || speedSq >= StuckToiMaxSpeedSquared) {
					_stuckToiStreak = 0;
				}
			}
			if (!froze && !recentlyManipulated && age >= StuckJitterMinAgeFrames) {
				if (!_body.IsAwake() || speedSq >= StuckJitterMaxSpeedSquared) {
					_jitterFrames = 0;
					_jitterReversals = 0;
					_hasJitterAnchor = false;
				}
				else if (!_hasJitterAnchor) {
					_jitterAnchorX = wc.X;
					_jitterAnchorY = wc.Y;
					_jitterAnchorAngle = angle;
					_jitterFrames = 1;
					_jitterReversals = 0;
					_hasJitterAnchor = true;
				}
				else {
					float adx = wc.X - _jitterAnchorX, ady = wc.Y - _jitterAnchorY;
					if (adx * adx + ady * ady > StuckJitterRadiusPx * StuckJitterRadiusPx ||
						MathF.Abs(angle - _jitterAnchorAngle) > StuckJitterAngleRad) {
						_jitterAnchorX = wc.X;
						_jitterAnchorY = wc.Y;
						_jitterAnchorAngle = angle;
						_jitterFrames = 1;
						_jitterReversals = 0;
					}
					else {
						_jitterFrames++;
						bool poseReversed = _hasPrevDelta && (
							dx * _prevDx < -1e-6f ||
							dy * _prevDy < -1e-6f ||
							da * _prevDa < -1e-6f);
						bool velReversed = _hasPrevPose && (
							vel.X * _prevVx < 0f ||
							vel.Y * _prevVy < 0f ||
							angVel * _prevAngVel < 0f ||
							vel.Y < _prevVy - StuckJitterBounceDeltaVel);
						if (poseReversed || velReversed) {
							_jitterReversals++;
						}
						if (_jitterFrames >= StuckJitterMinFrames && _jitterReversals >= StuckJitterMinReversals) {
							_world.SetStatic(_body, true);
							_body.ResetToiIteration();
							ResetPoseTracking();
							froze = true;
						}
					}
				}
			}
			if (!froze) {
				if (_hasPrevPose) {
					_prevDx = dx;
					_prevDy = dy;
					_prevDa = da;
					_hasPrevDelta = true;
				}
				_prevCenterX = wc.X;
				_prevCenterY = wc.Y;
				_prevAngle = angle;
				_prevVx = vel.X;
				_prevVy = vel.Y;
				_prevSpeedSq = speedSq;
				_prevAngVel = angVel;
				_hasPrevPose = true;
			}
		}
		Entity.X = p.X; Entity.Y = p.Y; Entity.Rotation = angle;
	}
	/// <summary>Its picture is made at run time: remote clients get the pixels once (<see cref="RuntimeImage"/>) and stand on it.</summary>
	public void Draw(IDrawTarget target, float intensity)
	{
		if (_image != null && Surface != null)
			target.NormalBodyTexture(_image, NoitaScale.ToWorld(Entity), Entity.Rotation, Pivot, new Vector2(NoitaScale.Px), Color.White * intensity,
				true, CarriesCharacters,
				NormalBodyVisual.At(NormalStyle, _body, NoitaScale.ToWorld(Entity), Entity.Rotation, Mask));
		else if (_image != null)
			target.BodyTexture(_image, NoitaScale.ToWorld(Entity), Entity.Rotation, Pivot, new Vector2(NoitaScale.Px), Color.White * intensity, true,
				solid: CarriesCharacters);
	}
	public override void OnUnloaded() { if (_body != null) _world?.Destroy(_body); _body = null; _image?.Dispose(); _image = null; }
	public override void OnEntityDeath() => OnUnloaded();
}
