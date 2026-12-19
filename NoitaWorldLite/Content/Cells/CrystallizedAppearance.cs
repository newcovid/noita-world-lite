using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Content.World;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Cells;

/// <summary>Original material colours carried into host tiles by crystallization, using the existing terrain metadata.</summary>
internal static class CrystallizedAppearance
{
	internal sealed record Snapshot(uint[] Made, uint[] Stain, TileFragmentLook[] Fragments) : CastGroundLook(Made, Stain, Fragments);
	private sealed class Candidates
	{
		internal int Version = -1;
		internal NoitaMaterials Rules;
		internal readonly List<int>[] Regions = new List<int>[16];
		internal readonly uint[] HashFrame = new uint[16];
		internal readonly int[] HashStainVersion = new int[16];
		internal readonly ulong[] CachedHash = new ulong[16];
	}
	private static readonly ConditionalWeakTable<NoitaTileData.Chunk, Candidates> Cache = new();
	private static bool Native(ushort material) => material != 0 && MatterSystem.Rules is { } rules &&
		material < rules.NativeCount && MatterSystem.TryCrystalTile(material, out _);
	private static bool Carrier(ushort material, ushort tile) => MatterSystem.TryCrystalTile(material, out ushort carrier) &&
		(tile == carrier || carrier == TileID.Grass && tile == TileID.Dirt);
	internal static bool Enabled => !Main.dedServ && !Main.gameMenu &&
		ModContent.GetInstance<NoitaWorldClientConfig>().NativeCrystalAppearance;

	/// <summary>One host tile can retain a uniform block skin. Mixed native/host looks remain separate cells.</summary>
	internal static bool TrySourceSkin(int tx, int ty, out uint skin)
	{
		skin = 0;
		if (MatterSystem.World is not { } world) return false;
		for (int b = 0; b < WorldScale.TileArea; b++) {
			int x = tx * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask);
			int y = ty * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
			uint stain = world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)?.StainAt(
				(y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask)) ?? 0;
			uint look = CellSkin.Is(stain) ? stain : 0;
			if (b == 0) skin = look;
			else if (look != skin) return false;
		}
		return true;
	}

	/// <summary>Called before placing the host tile, while its source cells still belong to the matter world.</summary>
	internal static Snapshot Capture(int tx, int ty, ushort material)
	{
		if (!Native(material) || MatterSystem.World is not { } world)
			return null;
		var made = new uint[WorldScale.TileArea];
		uint[] stains = null;
		TileFragmentLook[] fragments = null;
		for (int b = 0; b < made.Length; b++) {
			int x = tx * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask);
			int y = ty * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
			CellChunk c = world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
			uint stain = c?.StainAt(i) ?? 0;
			// Cells carrying a Terraria block skin retain that block's appearance when they settle again.
			if (CellSkin.Is(stain) && !CellSkin.HasNativeSource(stain))
				return null;
			uint origin = c != null && c.Mat[i] == material ? c.Origin[i] : (uint)x | (uint)y << 16;
			made[b] = c != null && c.Mat[i] == material ? world.MadeColourAt(c, i) :
				MatterRenderer.CellColor(material, (int)(origin & 0xFFFF), (int)(origin >> 16));
			if (stain != 0 && !CellSkin.Is(stain) && c.Mat[i] == material)
				(stains ??= new uint[WorldScale.TileArea])[b] = stain;
			if (c != null && c.Mat[i] == material && c.FragmentAt(i) is { IsPresent: true } fragment)
				(fragments ??= new TileFragmentLook[WorldScale.TileArea])[b] = fragment;
		}
		return new(made, stains, fragments);
	}

	internal static void Record(int x, int y, ushort material, Snapshot snapshot)
	{
		if (snapshot != null) {
			NoitaTileData.Set(x, y, material, WorldScale.FullTileMask, NoitaTileData.BiomeAt(x, y), snapshot.Made, snapshot.Stain, snapshot.Fragments);
			if (!Main.dedServ && !Lighting.UpdateEveryFrame) Main.renderNow = true;
		}
	}

	/// <summary>A newly placed or removed ordinary tile no longer carries its predecessor's appearance.</summary>
	internal static void Forget(int x, int y)
	{
		if (!Authority.IsOwner || !WorldGen.InWorld(x, y) || NoitaTileKinds.IsNoitaTile(Main.tile[x, y].TileType))
			return;
		if (HasRecord(x, y))
			NoitaTileData.Set(x, y, 0, 0, NoitaTileData.BiomeAt(x, y));
	}

	internal static bool HasRecord(int x, int y) => Native(NoitaTileData.MaterialAt(x, y)) &&
		NoitaTileData.VisualAt(x, y) is { Length: WorldScale.TileArea };

	/// <summary>The recorded native identity of this host carrier, independent of paint or display settings.</summary>
	internal static ushort MaterialOf(int x, int y, ushort tileType)
	{
		ushort material = NoitaTileData.MaterialAt(x, y);
		return Native(material) && Carrier(material, tileType) &&
			NoitaTileData.VisualAt(x, y) is { Length: WorldScale.TileArea } ? material : (ushort)0;
	}

	/// <summary>These tiles are drawn once by the material renderer. Paint and coatings use the host renderer.</summary>
	internal static bool Draws(int x, int y) => Enabled && (!TerrainPrediction.TryLocalChange(x, y, out var tile) ||
		tile.HasTile && tile.Type == Main.tile[x, y].TileType && tile.Look == null) &&
		(HasNativeColours(x, y) || DisplayOwnsTile(x, y));

	// A live vanilla tile square can arrive before its appearance batch. Keep the display copy's native pixels
	// as the sole visible owner until that batch supplies the settled tile's colours.
	private static bool DisplayOwnsTile(int x, int y)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient || !WorldGen.InWorld(x, y) ||
			ClientMatter.World is not { } world) return false;
		Tile tile = Main.tile[x, y];
		if (!tile.HasTile || tile.IsActuated || tile.TileColor != PaintID.None ||
			tile.IsTileFullbright || tile.IsTileInvisible) return false;
		ushort material = world.Get(x * WorldScale.NoitaPixelsPerTile, y * WorldScale.NoitaPixelsPerTile);
		if (!Native(material) || !Carrier(material, tile.TileType)) return false;
		for (int b = 0; b < WorldScale.TileArea; b++) {
			int px = x * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask);
			int py = y * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
			if (world.Get(px, py) != material) return false;
			var chunk = world.GetChunk(px >> CellChunk.Bits, py >> CellChunk.Bits);
			int index = (py & CellChunk.Mask) * CellChunk.Size + (px & CellChunk.Mask);
			uint stain = chunk?.StainAt(index) ?? 0;
			if (CellSkin.Is(stain) || stain == 0 && (chunk?.MadeAt(index) ?? 0) == 0) return false;
		}
		return true;
	}

	/// <summary>Authoritative source colours remain available independently of the client's appearance setting.</summary>
	internal static bool HasNativeColours(int x, int y)
	{
		if (!WorldGen.InWorld(x, y)) return false;
		Tile tile = Main.tile[x, y];
		return tile.HasTile && !tile.IsActuated && tile.TileColor == PaintID.None &&
			!tile.IsTileFullbright && !tile.IsTileInvisible && MaterialOf(x, y, tile.TileType) != 0;
	}

	private static List<int> Region(int cx, int cy, out NoitaTileData.Chunk metadata, out Candidates cached, out int regionIndex)
	{
		int tx = cx * CellChunk.TilesPerSide, ty = cy * CellChunk.TilesPerSide;
		metadata = NoitaTileData.GetChunk(tx >> NoitaTileData.Bits, ty >> NoitaTileData.Bits);
		if (metadata == null) {
			cached = null;
			regionIndex = 0;
			return null;
		}
		cached = Cache.GetValue(metadata, static _ => new Candidates());
		if (cached.Version != metadata.Version || cached.Rules != MatterSystem.Rules) {
			foreach (var list in cached.Regions) list?.Clear();
			Array.Fill(cached.HashFrame, uint.MaxValue);
			if (metadata.Visual is { } visual) {
				ushort[] materials = metadata.Mat;
				foreach (int k in visual.Keys)
					if (Native(materials[k])) {
						int region = ((k >> NoitaTileData.Bits) / CellChunk.TilesPerSide) * 4 +
							(k & NoitaTileData.ChunkMask) / CellChunk.TilesPerSide;
						(cached.Regions[region] ??= new()).Add(k);
					}
			}
			cached.Version = metadata.Version;
			cached.Rules = MatterSystem.Rules;
		}
		regionIndex = ((ty & NoitaTileData.ChunkMask) / CellChunk.TilesPerSide) * 4 +
			(tx & NoitaTileData.ChunkMask) / CellChunk.TilesPerSide;
		return cached.Regions[regionIndex];
	}

	private static bool DrawsIndexed(int x, int y, NoitaTileData.Chunk metadata, int k)
	{
		if (!WorldGen.InWorld(x, y)) return false;
		Tile tile = Main.tile[x, y];
		if (TerrainPrediction.TryLocalChange(x, y, out var local) &&
			!(local.HasTile && local.Type == tile.TileType && local.Look == null))
			return false;
		bool nativeTile = tile.HasTile && !tile.IsActuated && tile.TileColor == PaintID.None &&
			!tile.IsTileFullbright && !tile.IsTileInvisible && Carrier(metadata.Mat[k], tile.TileType) &&
			metadata.Visual.TryGetValue(k, out var vis) && vis.Length == WorldScale.TileArea;
		return nativeTile || DisplayOwnsTile(x, y);
	}

	private static ulong Mask(int x, int y) => TerrainPrediction.TryMask(x, y, out ulong predicted) ? predicted :
		GroundBites.MaskOf(x, y, Main.tile[x, y]);

	/// <summary>Only recorded native tiles are scanned. Masks, paint and activation invalidate the material upload.</summary>
	internal static ulong Hash(int cx, int cy)
	{
		if (!Enabled || Region(cx, cy, out var metadata, out var cached, out int regIdx) is not { Count: > 0 } indices) return 0;
		uint frame = Main.GameUpdateCount;
		if (!Main.gamePaused && !TerrainPrediction.Simulating &&
			cached.HashFrame[regIdx] == frame && cached.HashStainVersion[regIdx] == metadata.StainVersion)
			return cached.CachedHash[regIdx];
		ulong hash = ((ulong)(uint)metadata.Version << 32 | (uint)metadata.StainVersion) + 0xCBF29CE484222325UL;
		bool any = false;
		int baseX = metadata.CX * NoitaTileData.Size, baseY = metadata.CY * NoitaTileData.Size;
		for (int idx = 0; idx < indices.Count; idx++) {
			int k = indices[idx];
			int x = baseX + (k & NoitaTileData.ChunkMask);
			int y = baseY + (k >> NoitaTileData.Bits);
			if (!DrawsIndexed(x, y, metadata, k)) continue;
			any = true;
			hash = (hash ^ (uint)k ^ Mask(x, y)) * 0x100000001B3UL;
		}
		ulong result = any ? hash | 1 : 0;
		cached.HashFrame[regIdx] = frame;
		cached.HashStainVersion[regIdx] = metadata.StainVersion;
		cached.CachedHash[regIdx] = result;
		return result;
	}

	internal static void Fill(int cx, int cy, uint[] pixels, bool[] filled, ref bool pendingPaint)
	{
		if (!Enabled || Region(cx, cy, out var metadata, out _, out _) is not { Count: > 0 } indices) return;
		int x0 = cx * CellChunk.TilesPerSide, y0 = cy * CellChunk.TilesPerSide;
		int baseX = metadata.CX * NoitaTileData.Size, baseY = metadata.CY * NoitaTileData.Size;
		for (int idx = 0; idx < indices.Count; idx++) {
			int k = indices[idx];
			int x = baseX + (k & NoitaTileData.ChunkMask);
			int y = baseY + (k >> NoitaTileData.Bits);
			if (!DrawsIndexed(x, y, metadata, k)) continue;
			ulong mask = Mask(x, y);
			uint[] made = metadata.Visual[k];
			uint[] stain = metadata.Stain?.GetValueOrDefault(k);
			TileFragmentLook[] fragments = metadata.Fragments?.GetValueOrDefault(k);
			for (int b = 0; b < WorldScale.TileArea; b++) {
				if ((mask >> b & 1) == 0) continue;
				int lx = (x - x0) * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask);
				int ly = (y - y0) * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits);
				int i = ly * CellChunk.Size + lx;
				if (pixels[i] != 0) continue;
				if (stain?[b] is > 0 and var s) pixels[i] = s;
				else if (fragments?[b] is { IsPresent: true } fragment) {
					pixels[i] = TileSkins.FragmentColour(fragment, made[b], out bool waiting);
					pendingPaint |= waiting;
				}
				else pixels[i] = made[b];
			}
			filled[(y - y0) * CellChunk.TilesPerSide + x - x0] |= mask != 0;
		}
	}
}
