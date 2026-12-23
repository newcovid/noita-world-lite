using System.Collections.Generic;
using Microsoft.Xna.Framework;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Content.Cells;

internal readonly struct PixelHit
{
	private const byte FlagIgnite = 1;
	private const byte FlagInPlace = 2;
	private const byte FlagDirectHeat = 4;
	private const byte FlagHasSpreadHeat = 8;

	public readonly int X, Y;
	private readonly int _spreadHeat;
	public readonly ushort To;
	public readonly ushort NaturalExpected;
	public readonly byte Source;
	private readonly byte _flags;
	public readonly CellCastSource Cast;

	public PixelHit(int x, int y, ushort to, bool ignite, int? spreadHeat, byte source, bool inPlace,
		ushort naturalExpected, bool directHeat, CellCastSource cast)
	{
		X = x;
		Y = y;
		_spreadHeat = spreadHeat.GetValueOrDefault();
		To = to;
		NaturalExpected = naturalExpected;
		Source = source;
		byte flags = 0;
		if (ignite) flags |= FlagIgnite;
		if (inPlace) flags |= FlagInPlace;
		if (directHeat) flags |= FlagDirectHeat;
		if (spreadHeat.HasValue) flags |= FlagHasSpreadHeat;
		_flags = flags;
		Cast = cast;
	}

	public bool Ignite => (_flags & FlagIgnite) != 0;
	public bool InPlace => (_flags & FlagInPlace) != 0;
	public bool DirectHeat => (_flags & FlagDirectHeat) != 0;
	public bool HasSpreadHeat => (_flags & FlagHasSpreadHeat) != 0;
	public int? SpreadHeat => HasSpreadHeat ? _spreadHeat : null;
	public int SpreadHeatValue => _spreadHeat;
}

internal sealed class HostReactionQueue
{
	internal readonly List<PixelHit> PixelHits = new();
	internal readonly Dictionary<Point, (ulong Mask, ulong Wake, CellCastSource Source)> ScratchByTile = new();
	internal readonly List<GroundBites.Bite> ScratchBites = new();
	internal readonly Dictionary<Point, ulong> ScratchTaken = new();
	internal readonly HashSet<Point> ScratchWakeChunks = new();
	internal readonly List<TerminalHostHeat> TerminalHeat = new();
	internal readonly HashSet<(int X, int Y, long Version)> TerminalHeatSites = new();
	internal readonly HashSet<Point> EvaporatedPixels = new();
	internal readonly Dictionary<Point, MatterSystem.TileHits> Whole = new();
	internal void Clear()
	{
		PixelHits.Clear(); ScratchByTile.Clear(); ScratchBites.Clear(); ScratchTaken.Clear(); ScratchWakeChunks.Clear();
		TerminalHeat.Clear(); TerminalHeatSites.Clear(); EvaporatedPixels.Clear(); Whole.Clear();
	}
}

/// <summary>Owns the host's current matter layer and its load handoff. A layer replacement, world departure and
/// mod unload have different scopes; the ModSystem keeps their original callback and physics ordering.</summary>
internal sealed class MatterWorldState
{
	internal CellWorld World;
	private CellWorld _generated;
	internal bool GeneratedLayerPreserved { get; private set; }
	internal bool SolidsStale;
	internal bool SavedLiquidsRestored;
	internal double LastStepMs, LastWorldStepMs, LastEventsMs, LastHitsMs;
	internal int LastEvents;
	internal long LastStepHostUpdate = -1;
	internal readonly HostReactionQueue Reactions = new();
	internal readonly List<(int x0, int y0, int x1, int y1)> Focus = new();

	// Reused scratch and scan phase retain their existing lifetime across layer replacement and world departure.
	internal readonly List<(int X, int Y)> Cameras = new();
	internal readonly List<Point> Requeue = new();
	internal readonly HashSet<Point> LiquidChunks = new();
	internal readonly HashSet<Point> MatterSupportedFallingTiles = new();
	internal readonly List<Point> FallingSupportChecks = new();
	internal readonly HashSet<Point> FallingSupportCheckSet = new();
	internal readonly List<CellChunk> BlockChangedChunks = new();
	internal (int X, int Y) Picked = (-1, -1);
	internal int ScanSlice;

	internal void KeepGeneratedWorld() => _generated = World;
	internal bool BeginWorldLoad() => GeneratedLayerPreserved = _generated != null && _generated == World;
	internal void CompleteWorldLoad() => _generated = null;
	internal void ResetLayer()
	{
		_generated = null;
		World = null;
		LastStepHostUpdate = -1;
		GeneratedLayerPreserved = false;
		SavedLiquidsRestored = false;
		MatterSupportedFallingTiles.Clear();
		FallingSupportChecks.Clear();
		FallingSupportCheckSet.Clear();
		BlockChangedChunks.Clear();
	}
	internal void ClearObservations()
	{
		LastWorldStepMs = LastEventsMs = LastHitsMs = LastStepMs = 0;
		LastEvents = 0;
	}
	internal void ClearWorldQueues()
	{
		Reactions.Clear();
		Focus.Clear();
		Requeue.Clear();
		LiquidChunks.Clear();
		MatterSupportedFallingTiles.Clear();
		FallingSupportChecks.Clear();
		FallingSupportCheckSet.Clear();
		BlockChangedChunks.Clear();
		ScanSlice = 0;
	}
}
