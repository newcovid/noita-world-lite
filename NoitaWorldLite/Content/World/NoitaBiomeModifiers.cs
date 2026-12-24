using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Multiplayer;
using NoitaWorld.Core;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>The authority resolves the installed modifier script once per ordinary world.</summary>
public sealed class NoitaBiomeModifiers : ModSystem
{
	private const int BlockSide = 32;
	private const string SaveKey = "modifiers";
	internal BiomeModifierState Saved { get; private set; }
	private sealed record Block(uint Expires, BiomeRegion[] Regions);
	private static readonly ConcurrentDictionary<CoordKey, Block> Blocks = new();
	private static uint _clearEpoch;
	[ThreadStatic] private static BiomeRegionScan t_scanner;
	[ThreadStatic] private static int t_blockKeyX, t_blockKeyY;
	[ThreadStatic] private static uint t_blockClearEpoch;
	[ThreadStatic] private static Block t_cachedBlock;
	private static readonly HashSet<string> Noted = new(StringComparer.Ordinal);

	internal static BiomeAtmosphereProfile AuthorityProfile { get; private set; } = BiomeAtmosphereProfile.Empty;
	internal static BiomeAtmosphereProfile Profile => Main.netMode == NetmodeID.MultiplayerClient
		? NetworkSession.ClientBiomeProfile ?? BiomeAtmosphereProfile.Empty : AuthorityProfile;

	public override void ClearWorld() => OnWorldLoad();

	public override void OnWorldLoad()
	{
		Blocks.Clear();
		unchecked { _clearEpoch++; }
		t_cachedBlock = null;
		Saved = null;
		AuthorityProfile = BiomeAtmosphereProfile.Empty;
	}

	public override void LoadWorldData(TagCompound tag)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient || !tag.ContainsKey(SaveKey)) return;
		try {
			Saved = BiomeModifierState.Decode(tag.GetByteArray(SaveKey));
		}
		catch (Exception ex) when (ex is System.IO.InvalidDataException or System.IO.EndOfStreamException or System.IO.IOException or ArgumentException) {
			Saved = null;
			(Mod ?? NoitaWorldMod.Instance)?.Logger.Warn("NoitaBiomeModifiers: discarded unreadable saved biome modifiers; re-resolving from world seed.", ex);
		}
	}

	public override void PostWorldLoad()
	{
		EnsureSaved();
		AuthorityProfile = Saved.Profile.WithGameplay(!Main.remixWorld &&
			ModContent.GetInstance<NoitaWorldServerConfig>().NativeBiomeGameplay);
	}

	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<NoitaBiomeModifiers>(tag)) return;
		if (Main.netMode == NetmodeID.MultiplayerClient) return;
		Runtime.NativeGoldSaving.Capture(() => {
			EnsureSaved();
			tag[SaveKey] = Saved.Encode();
		});
	}

	private void EnsureSaved() => Saved ??= BiomeModifierState.Resolve(NoitaRuntime.Vfs,
		unchecked((uint)Main.ActiveWorldFileData.Seed), NoitaRuntime.DataVersion);

	public override void OnWorldUnload()
	{
		AuthorityProfile = BiomeAtmosphereProfile.Empty;
		Saved = null;
		Blocks.Clear();
		unchecked { _clearEpoch++; }
		t_cachedBlock = null;
	}

	internal static BiomeGameplay AtTile(int x, int y)
	{
		BiomeAtmosphereProfile profile = Profile;
		return profile.HasGameplay && TryRegion(x, y, out var region)
			? profile.At(region).Gameplay ?? BiomeGameplay.Neutral : BiomeGameplay.Neutral;
	}

	internal static BiomeGameplay AtNoita(float x, float y) =>
		AtTile((int)MathF.Floor(x / WorldScale.NoitaPixelsPerTile), (int)MathF.Floor(y / WorldScale.NoitaPixelsPerTile));

	public static bool Conductive(int x, int y)
	{
		BiomeAtmosphereProfile profile = Profile;
		return profile.HasConductive && TryRegion(x >> WorldScale.TileBits, y >> WorldScale.TileBits, out var region) &&
			profile.At(region).Gameplay?.Conductive == true;
	}

	public static CellModifiers CellRules(int x, int y)
	{
		BiomeAtmosphereProfile profile = Profile;
		return profile.HasCellModifiers && TryRegion(x >> WorldScale.TileBits, y >> WorldScale.TileBits, out var region)
			? (profile.At(region).Gameplay?.Cells ?? default) : default;
	}

	internal static bool TryRegion(Vector2 center, out BiomeRegion region) =>
		TryRegion((int)MathF.Floor(center.X / WorldScale.TileWorldPixels), (int)MathF.Floor(center.Y / WorldScale.TileWorldPixels), out region);

	internal static bool TryRegion(int x, int y, out BiomeRegion region)
	{
		region = BiomeRegion.None;
		if ((uint)x >= (uint)Main.maxTilesX || (uint)y >= (uint)Main.maxTilesY) return false;
		int kx = x >> 5, ky = y >> 5;
		uint now = Main.GameUpdateCount;
		uint epoch = _clearEpoch;
		Block block = t_cachedBlock;
		if (block == null || t_blockClearEpoch != epoch || t_blockKeyX != kx || t_blockKeyY != ky || unchecked((int)(block.Expires - now)) <= 0) {
			var key = new CoordKey(kx, ky);
			// Invariant: Main.tile and Main.wallDungeon remain read-only during parallel particle/projectile steps.
			if (!Blocks.TryGetValue(key, out block)) {
				block = Blocks.GetOrAdd(key, static (k, tick) => ReadBlock(k, tick), now);
			}
			else if (unchecked((int)(block.Expires - now)) <= 0) {
				var fresh = ReadBlock(key, now);
				if (Blocks.TryUpdate(key, fresh, block) || !Blocks.TryGetValue(key, out block))
					block = fresh;
			}
			t_cachedBlock = block;
			t_blockClearEpoch = epoch;
			t_blockKeyX = kx;
			t_blockKeyY = ky;
		}
		if (block.Regions == null) return false;
		region = block.Regions[(x & 31) + (y & 31) * BlockSide];
		return true;
	}

	private static Block ReadBlock(CoordKey key, uint now)
	{
		Rectangle points = new(key.X * BlockSide, key.Y * BlockSide, BlockSide, BlockSide);
		if (!BiomeRegionScan.TryGetArea(points, out Rectangle area))
			return new(unchecked(now + 5), null);
		BiomeRegionScan scanner = t_scanner ??= new BiomeRegionScan();
		scanner.Scan(area);
		var regions = new BiomeRegion[BlockSide * BlockSide];
		for (int y = 0; y < BlockSide; y++)
			for (int x = 0; x < BlockSide; x++)
				regions[x + y * BlockSide] = scanner.At(points.X + x, points.Y + y);
		// Stagger the refreshes so neighboring blocks need not rebuild on the same update.
		uint expires = unchecked(now + 45u + (uint)((key.X * 3 + key.Y * 7) % 17));
		return new(expires, regions);
	}

	public static void Note(string key, string message)
	{
		lock (Noted)
			if (!Noted.Add(key)) return;
		NoitaWorldMod.Instance?.Logger.Warn($"Lite runtime [{key}]: {message}");
	}
}
