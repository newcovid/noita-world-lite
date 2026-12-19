using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;

namespace NoitaWorld.Content.Multiplayer;

internal static partial class TerrainPrediction
{
	private static readonly CastTerrain LocalGround = new();
	private static readonly List<(int X, int Y)> NativeChecks = new();
	private static readonly HashSet<CastEventKey> TintReads = new();
	[ThreadStatic] private static int _simulationDepth;
	[ThreadStatic] private static CellWorld _simulationMatter;
	[ThreadStatic] private static (int X, int Y)? _missing;
	internal static (int X, int Y)? Missing => _missing;
	internal static CellWorld SimulationMatter => _simulationMatter;
	internal static Func<int, int, CellWorld> PlayerMatterAt;
	internal static Func<Rectangle, List<(float X0, float Y0, float X1, float Y1, Vector2 Moved)>> PlayerBodiesAt;
	internal static CellWorld PlayerCellWorld(int cellX, int cellY) =>
		PlayerMatterAt?.Invoke(cellX >> WorldScale.TileBits, cellY >> WorldScale.TileBits);

	internal readonly struct SimulationScope : IDisposable
	{
		private readonly CellWorld _previous;
		internal SimulationScope(CellWorld matter)
		{
			_previous = _simulationMatter;
			_simulationMatter = matter ?? _previous;
			if (_simulationDepth++ == 0) _missing = null;
		}
		public void Dispose() { _simulationDepth--; _simulationMatter = _previous; }
	}

	internal static SimulationScope BeginSimulation(CellWorld matter = null) => new(matter);
	internal static bool Simulating => _simulationDepth > 0 && Main.netMode == NetmodeID.MultiplayerClient;

	internal static bool TryRead(int x, int y, out PredictedTerrainTile tile)
	{
		tile = default;
		if (!Known(x, y)) { if (Simulating) _missing ??= (x, y); return false; }
		if (!TryLocalChange(x, y, out tile)) tile = ReadNative(x, y);
		return true;
	}

	// A complete page remains usable while the current viewport waits for unrelated pages.
	internal static bool Known(int x, int y) => Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Client != null &&
		WorldGen.InWorld(x, y) && Main.sectionManager.TileLoaded(x, y) &&
		NetworkSession.Replica?.Get(new ChunkKey((ushort)(x >> CellChunk.TileSideBits), (ushort)(y >> CellChunk.TileSideBits))) is { Revision: > 0 };

	internal static bool TryLocalChange(int x, int y, out PredictedTerrainTile result)
	{
		result = default;
		return Main.netMode == NetmodeID.MultiplayerClient && LocalGround.TryRead(x, y, out result) && Known(x, y);
	}

	// This view is queried only by the caster's simulation / local movement. Remote actors retain their own geometry.
	internal static bool TryCollisionChange(int x, int y, out PredictedTerrainTile result) => TryLocalChange(x, y, out result);
	internal static bool RetainsRawLook(int x, int y) => LocalGround.RetainsRawLook(x, y);

	internal static bool ReadCollision(int x, int y, out PredictedTerrainTile result, bool observe = true)
	{
		if (Simulating && !Known(x, y)) {
			_missing ??= (x, y);
			throw new PredictionTerrainUnavailableException(x, y);
		}
		if (observe && Runtime.OwnerCastReconciliation.ReadingTerrain) Runtime.OwnerCastReconciliation.ObserveRead(x, y);
		return TryCollisionChange(x, y, out result);
	}

	internal static PredictedTerrainTile ReadNative(int x, int y) => ReadNative(x, y, LocalGround.NeedsLook(x, y));
	private static PredictedTerrainTile ReadNative(int x, int y, bool look)
	{
		Tile tile = Main.tile[x, y];
		if (!tile.HasTile) return PredictedTerrainTile.Empty;
		ushort type = tile.TileType;
		var flags = Flags(type);
		if (GroundBites.TryGetBite(x, y, out _)) flags |= PredictedTileFlags.Bitten;
		if (tile.IsActuated) flags |= PredictedTileFlags.Actuated;
		if (tile.IsTileInvisible) flags |= PredictedTileFlags.Invisible;
		if (tile.IsTileFullbright) flags |= PredictedTileFlags.Fullbright;
		var result = new PredictedTerrainTile(type, GroundBites.MaskOf(x, y, tile), tile.IsHalfBlock ? PixelMasks.Half : (int)tile.Slope,
			MatterSystem.MaterialOfTile(x, y, tile), flags, tile.TileColor, tile.TileFrameX, tile.TileFrameY);
		return look && World.NoitaTileData.MaterialAt(x, y) != 0 ? result with { Look = new(World.NoitaTileData.VisualAt(x, y),
			World.NoitaTileData.StainsAt(x, y), World.NoitaTileData.FragmentsAt(x, y)) } : result;
	}

	internal static bool TryRecolour(CastEventKey key, int x, int y, Func<uint, uint, uint> next)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		if (!MayWrite(key, tx, ty) || MatterSystem.Rules is not { } rules) return false;
		var raw = ReadNative(tx, ty, true);
		var before = TryLocalChange(tx, ty, out var changed) ? changed : raw;
		int b = (y & WorldScale.TileMask) << WorldScale.TileBits | (x & WorldScale.TileMask);
		ushort bit = (ushort)(1 << b);
		if (!before.HasTile || (before.Pixels & bit) == 0) return false;
		var look = before.Look ?? (raw.Type == before.Type ? raw.Look : null);
		ushort material = look == null || before.Material == 0 ? World.NoitaTileData.MaterialAt(tx, ty) : before.Material;
		if (material == 0 || !rules.Stainable[material] || look == null && !World.NoitaTileKinds.IsNoitaTile(before.Type)) return false;
		uint made = look?.Made?[b] ?? 0;
		if (made >> 24 == 0) made = MatterRenderer.CellColor(material, x, y);
		uint old = look?.Stain?[b] is > 0 and var stained ? stained : made;
		uint now = next(made, old);
		if (old == now) return true;
		TintReads.Clear();
		LocalGround.ReadDependencies(tx, ty, TintReads, bit);
		foreach (var source in TintReads) Runtime.OwnerCastReconciliation.ReadFrom(source, key);
		LocalGround.Stain(key, tx, ty, raw, before with { Look = look }, b, now == made ? 0 : now);
		Invalidate();
		return true;
	}

	private static PredictedTileFlags Flags(ushort type)
	{
		PredictedTileFlags flags = 0;
		if (Main.tileSolid[type]) flags |= PredictedTileFlags.Solid;
		if (Main.tileSolidTop[type]) flags |= PredictedTileFlags.Platform;
		if (TileID.Sets.Falling[type] || Main.tileSand[type]) flags |= PredictedTileFlags.Falling;
		return flags;
	}

	internal static bool TryCut(CastEventKey origin, int x, int y, ulong remove, out ulong taken)
	{
		int detailed = 0;
		return TryCut(origin, x, y, remove, ref detailed, out taken, out _);
	}

	internal static bool TryCut(CastEventKey origin, int x, int y, ulong remove, ref int detailed, out ulong taken, out ulong crumbled)
	{
		taken = crumbled = 0;
		if (!MayWrite(origin, x, y) || !NoitaWorldConfig.TerrainDestruction) return false;
		var raw = ReadNative(x, y);
		var before = CastOwnerGround.IsClient && LocalGround.TryRead(x, y, out var current) ? current : raw;
		if (!LocalGround.Cut(origin, x, y, raw, remove, out taken, out crumbled)) return false;
		if (CastOwnerGround.IsClient && LocalGround.TryRead(x, y, out var after)) {
			bool nativeBreak = before.HasTile && !after.HasTile && GroundBites.UseDetailedKill(before.Type, ref detailed);
			CastOwnerGround.Record(origin, x, y, before, after, nativeBreak);
		}
		Invalidate();
		return true;
	}

	internal static bool TryPlace(CastEventKey origin, int x, int y, ushort type, ushort material, ulong pixels)
		=> TryPlaceStyled(origin, x, y, type, material, pixels, 0);

	internal static bool TryReplace(CastEventKey origin, int x, int y, ushort type, ushort material)
	{
		if (type >= Main.tileSolid.Length || !MayWrite(origin, x, y) || !TryRead(x, y, out var before) || !before.HasTile) return false;
		var raw = ReadNative(x, y);
		var replacement = before with { Type = type, Material = material, Look = null, Flags = Flags(type) |
			(before.Flags & (PredictedTileFlags.Actuated | PredictedTileFlags.Invisible | PredictedTileFlags.Fullbright | PredictedTileFlags.Bitten)) };
		if (!LocalGround.Cut(origin, x, y, raw, PixelMasks.Full, out _, out _) || !LocalGround.Place(origin, x, y, raw, replacement)) return false;
		if (CastOwnerGround.IsClient && LocalGround.TryRead(x, y, out var after)) CastOwnerGround.Record(origin, x, y, before, after);
		Invalidate();
		return true;
	}

	internal static bool TryPlaceStyled(CastEventKey origin, int x, int y, ushort type, ushort material, ulong pixels, uint skin, CastGroundLook look = null)
	{
		if (type >= Main.tileSolid.Length || !MayWrite(origin, x, y) || pixels == 0 || (pixels & ~PixelMasks.Full) != 0) return false;
		int shape = PixelMasks.Fit(pixels);
		var flags = Flags(type);
		byte paint = 0;
		if (skin != 0) {
			paint = (byte)CellSkin.Paint(skin);
			if (CellSkin.Fullbright(skin)) flags |= PredictedTileFlags.Fullbright;
			if (CellSkin.Invisible(skin)) flags |= PredictedTileFlags.Invisible;
		}
		var raw = ReadNative(x, y);
		var before = CastOwnerGround.IsClient && LocalGround.TryRead(x, y, out var current) ? current : raw;
		if (shape == PixelMasks.None || !LocalGround.Place(origin, x, y, raw,
			new(type, pixels, shape, material, flags, paint) { Look = look })) return false;
		if (CastOwnerGround.IsClient && LocalGround.TryRead(x, y, out var after)) CastOwnerGround.Record(origin, x, y, before, after);
		Invalidate();
		return true;
	}

	private static bool MayWrite(CastEventKey origin, int x, int y)
	{
		if (!Known(x, y)) { if (Simulating) _missing ??= (x, y); return false; }
		return !Runtime.OwnerCastReconciliation.Abandoned(origin) &&
			(!Runtime.OwnerCastReconciliation.Closed(origin.Cast) || Runtime.OwnerCastReconciliation.TracksGround(origin)) &&
			!EventSettled(origin) && origin.Cast.IsValid && origin.Cast.WorldSession == NetworkSession.Client.Guard.World.Session &&
			origin.Cast.ActorSession == NetworkSession.Client.Guard.ActorSession;
	}

	internal static void ReadDependencies(int x, int y, ISet<CastEventKey> result) => LocalGround.ReadDependencies(x, y, result);
	internal static void ReadRayDependencies(int x, int y, ushort pixels, ISet<CastEventKey> result, bool presence) =>
		LocalGround.ReadRayDependencies(x, y, pixels, result, presence);
	internal static void Unconfirmed(CastInputKey input, ISet<CastEventKey> result) => LocalGround.Unconfirmed(input, result);

	internal static void Reject(CastInputKey input)
	{
		CastOwnerGround.Forget(input);
		CloseGround(input);
		if (LocalGround.Count == 0) return;
		LocalGround.Reject(input);
		Invalidate();
	}

	internal static void Finish(CastEventKey key)
	{
		if (LocalGround.Count == 0) return;
		LocalGround.Finish(key);
		Invalidate();
	}

	internal static void RejectEvents(IReadOnlySet<CastEventKey> events)
	{
		if (events.Count == 0) return;
		if (FutureGround.Count > 0) {
			foreach (var key in events) ReleaseGround(key, false);
		}
		if (LocalReached.Count > 0) {
			if (events.Count > LocalReached.Count) LocalReached.RemoveWhere(events.Contains);
			else foreach (var key in events) LocalReached.Remove(key);
		}
		if (LocalGround.Count == 0) return;
		LocalGround.RejectEvents(events); Invalidate();
	}

	internal static bool MayTouch(int x, int y, int margin) => LocalGround.MayTouch(x, y, margin);
	internal static void ObserveRegion(int x, int y, int width, int height)
	{
		if (width <= 0 || height <= 0) return;
		// Building wall changes affect protection (and ReadNative.Material) up to 1 tile outside the changed square.
		int x0 = Math.Max(0, x - BuildingProtection.BorderTiles);
		int y0 = Math.Max(0, y - BuildingProtection.BorderTiles);
		int x1 = Math.Min(Main.maxTilesX - 1, x + width - 1 + BuildingProtection.BorderTiles);
		int y1 = Math.Min(Main.maxTilesY - 1, y + height - 1 + BuildingProtection.BorderTiles);
		if (x1 < x0 || y1 < y0) return;
		Runtime.OwnerCastReconciliation.RegionChanged(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
		if (LocalGround.Count == 0) return;
		for (int cy = y0 >> CellChunk.TileSideBits; cy <= y1 >> CellChunk.TileSideBits; cy++)
			for (int cx = x0 >> CellChunk.TileSideBits; cx <= x1 >> CellChunk.TileSideBits; cx++)
				LocalGround.CopyChunk(cx, cy, NativeChecks);
		foreach (var (tx, ty) in NativeChecks)
			if (tx >= x0 && tx <= x1 && ty >= y0 && ty <= y1) Observed(tx, ty);
		NativeChecks.Clear();
	}

	internal static void ObserveReplica(ReplicaWorld replica, IReadOnlySet<ChunkKey> foreground)
	{
		bool watching = Runtime.OwnerCastReconciliation.Watching;
		if (LocalGround.Count == 0 && !watching) return;
		foreach (var key in replica.Forgotten) LocalGround.CopyChunk(key.X, key.Y, NativeChecks);
		foreach (var (x, y) in NativeChecks) LocalGround.NativeChanged(x, y, default, true);
		NativeChecks.Clear();
		foreach (var key in foreground) {
			int x0 = Math.Max(0, key.X * CellChunk.TilesPerSide - BuildingProtection.BorderTiles);
			int y0 = Math.Max(0, key.Y * CellChunk.TilesPerSide - BuildingProtection.BorderTiles);
			int x1 = Math.Min(Main.maxTilesX - 1, (key.X + 1) * CellChunk.TilesPerSide - 1 + BuildingProtection.BorderTiles);
			int y1 = Math.Min(Main.maxTilesY - 1, (key.Y + 1) * CellChunk.TilesPerSide - 1 + BuildingProtection.BorderTiles);
			if (x1 < x0 || y1 < y0) continue;
			if (watching)
				Runtime.OwnerCastReconciliation.RegionChanged(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
			if (LocalGround.Count == 0) continue;
			uint revision = replica.Get(key)?.Revision ?? 0;
			int minCx = x0 >> CellChunk.TileSideBits, maxCx = x1 >> CellChunk.TileSideBits;
			int minCy = y0 >> CellChunk.TileSideBits, maxCy = y1 >> CellChunk.TileSideBits;
			for (int cy = minCy; cy <= maxCy; cy++)
				for (int cx = minCx; cx <= maxCx; cx++) {
					LocalGround.CopyChunk(cx, cy, NativeChecks);
					bool sameChunk = cx == key.X && cy == key.Y;
					foreach (var (x, y) in NativeChecks)
						if (sameChunk || (x >= x0 && x <= x1 && y >= y0 && y <= y1))
							Observed(x, y, sameChunk ? revision : 0);
					NativeChecks.Clear();
				}
		}
	}

	internal static void ObserveFastGround(int x, int y, uint revision)
	{
		// A whole-tile clear can consume the accepted overlay before the later viewport square arrives.
		// Advance watchers while they can still identify that tile as the native echo of the receipt.
		Runtime.OwnerCastReconciliation.RegionChanged(x, y, 1, 1);
		Observed(x, y, revision);
	}

	private static void Observed(int x, int y, uint revision = 0)
	{
		if (!LocalGround.Tracks(x, y) || !WorldGen.InWorld(x, y, 0)) return;
		var raw = ReadNative(x, y);
		ObserveUnrelated(x, y, raw);
		LocalGround.NativeChanged(x, y, raw, replaced: false, revision);
		Invalidate();
	}
}

internal sealed class PredictionTerrainUnavailableException(int x, int y, bool workerPhase = false) : Exception(workerPhase
	? $"Predicted matter at ({x}, {y}) has no synchronized worker phase."
	: $"Predicted terrain at ({x}, {y}) has no synchronized baseline.")
{
	internal int X { get; } = x;
	internal int Y { get; } = y;
	internal CellCastSource Causes { get; } = CellCastOrigin.Current;
	internal string Phase;
}
