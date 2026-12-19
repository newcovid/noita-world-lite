using System;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.Cells;

public static class CellCastOrigin
{
	[ThreadStatic] private static object _origin; // resolved source or a foreground block awaiting its first read
	[ThreadStatic] private static int _blockOffset;
	[ThreadStatic] private static CastEventKey? _callback;
	[ThreadStatic] private static CellWorld _world;
	[ThreadStatic] private static CastEventKey? _write;
	[ThreadStatic] private static CastStamp _writeStamp;
	internal static CastEventKey? DirectWrite => _write;
	internal static CastStamp CarryWrite() => _write is { } key ? _writeStamp ??= new(key) : null;
	public static CellCastSource Current {
		get {
			if (_origin is CellCastSource current) return current;
			if (_origin is CellChunk block) {
				var causes = block.BlockSources(_blockOffset & CellChunk.Mask, _blockOffset >> CellChunk.Bits);
				_origin = causes;
				if (causes != null) return causes;
			}
			if (_callback is not { } key) return null;
			var source = _world?.CastSource(key) ?? new(key);
			_origin = source;
			return source;
		}
	}
	// Exchange inspects many dry, non-liquid blocks. Only a dependent read or a physical write
	// needs the union of the sixteen input pixels, taken before any of them change.
	internal readonly struct BlockScope : IDisposable
	{
		private readonly object _prior;
		private readonly int _priorOffset;
		internal BlockScope(CellChunk chunk, int x, int y)
		{
			_prior = _origin;
			_priorOffset = _blockOffset;
			_origin = chunk.HasCastRows ? chunk : null;
			_blockOffset = (y << CellChunk.Bits) + x;
		}
		public void Dispose() { _origin = _prior; _blockOffset = _priorOffset; }
	}
	internal readonly struct WorkerScope : IDisposable
	{
		private readonly object _prior;
		internal WorkerScope(CellCastSource source) { _prior = _origin; _origin = source; }
		public void Dispose() => _origin = _prior;
	}
	internal static WorkerScope EnterCell(CellCastSource source) => new(source);
	public static Scope Enter(CellCastSource source) => new(source, null, _world, _write, _writeStamp);
	internal static Scope EnterCast(CastEventKey? key, CellWorld world = null) => new(null, key, world, key);
	internal static Scope EnterPlacement(CellCastSource source, CastStamp write) => new(source, null, _world, write?.Key, write);
	public readonly struct Scope : IDisposable
	{
		private readonly object _prior;
		private readonly CastEventKey? _priorKey, _priorWrite;
		private readonly CastStamp _priorStamp;
		private readonly CellWorld _priorWorld;
		internal Scope(CellCastSource source, CastEventKey? key, CellWorld world, CastEventKey? write, CastStamp stamp = null)
		{
			_prior = _origin; _priorKey = _callback; _priorWorld = _world; _priorWrite = _write;
			_priorStamp = _writeStamp;
			_origin = source; _callback = key; _world = world; _write = write; _writeStamp = stamp;
		}
		public void Dispose() { _origin = _prior; _callback = _priorKey; _world = _priorWorld; _write = _priorWrite; _writeStamp = _priorStamp; }
	}
}

public sealed partial class CellChunk
{
	// Ordinary pages have only this null pointer. Workers allocate one 64-entry row per touched row.
	private CellCastSource[][] _castRows;
	// A removed support belongs to its position even while gas passes through it.
	private CellCastSource[][] _castSites;
	internal CellWorld CastWorld;
	internal bool HasCastRows => _castRows != null;
	internal CellCastSource CastAt(int i)
	{
		var raw = _castRows?[i >> Bits]?[i & Mask];
		return raw == null || CastWorld == null ? raw : CastWorld.ActiveSources(raw);
	}
	internal CellCastSource CastSiteAt(int i)
	{
		var raw = _castSites?[i >> Bits]?[i & Mask];
		return raw == null ? null : CastWorld.ActiveSources(raw);
	}

	internal void SetMaterialCast(int i, CellCastSource source, ushort before, ushort after) =>
		SetCast(i, source, source != null && CastWorld?.CooperativeGasTransport == true && before != after &&
			(IsContactMaterial(before) || IsContactMaterial(after)));

	private bool IsContactMaterial(ushort material) => material != 0 && CastWorld.M.Kind[material] != CellKind.Gas;

	internal void SetCast(int i, CellCastSource source, bool retainSite = false)
	{
		if (source != null && CastWorld != null) source = CastWorld.ImportCastSource(CastWorld.ActiveSources(source));
		int y = i >> Bits;
		if (source == null && _castSites?[y] is { } sites)
			sites[i & Mask] = null;
		else if (source != null && retainSite) {
			var anchors = LazyInitializer.EnsureInitialized(ref _castSites, static () => new CellCastSource[Size][]);
			var siteRow = LazyInitializer.EnsureInitialized(ref anchors[y], static () => new CellCastSource[Size]);
			siteRow[i & Mask] = source;
		}
		var rows = _castRows;
		if (rows == null) {
			if (source == null) return;
			var fresh = new CellCastSource[Size][];
			rows = Interlocked.CompareExchange(ref _castRows, fresh, null) ?? fresh;
			if (rows == fresh) CastWorld?.TrackSources(this);
		}
		var row = rows[y];
		if (row == null) {
			if (source == null) return;
			var fresh = new CellCastSource[Size];
			row = Interlocked.CompareExchange(ref rows[y], fresh, null) ?? fresh;
		}
		row[i & Mask] = source;
	}
	internal void ResetCastSources()
	{
		if (_castRows == null) return;
		_castSites = null;
		_castRows = null;
		CastWorld?.ForgetSources(this);
	}
	internal bool PruneCastRow(int y)
	{
		if (_castRows == null) return true;
		if (_castRows[y] is { } row) {
			bool any = false;
			var sites = _castSites?[y];
			for (int x = 0; x < Size; x++) {
				if (row[x] != null) row[x] = CastWorld.ActiveSources(row[x]);
				if (sites?[x] != null) sites[x] = CastWorld.ActiveSources(sites[x]);
				any |= row[x] != null;
			}
			if (!any) {
				_castRows[y] = null;
				if (sites != null) _castSites[y] = null;
			}
		}
		if (y == Mask && Array.TrueForAll(_castRows, static row => row == null)) ResetCastSources();
		return false;
	}
	[System.Runtime.CompilerServices.InlineArray(WorldScale.TileArea)]
	private struct BlockCasts { private CellCastSource _first; }
	internal CellCastSource BlockSources(int x0, int y0)
	{
		if (_castRows == null) return null;
		BlockCasts sources = default;
		int count = 0;
		for (int y = y0; y < y0 + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = x0; x < x0 + WorldScale.NoitaPixelsPerTile; x++) {
				int i = y << Bits | x;
				if (Mat[i] == 0 || CastAt(i) is not { } source) continue;
				int j = 0;
				while (j < count && sources[j] != source) j++;
				if (j == count) sources[count++] = source;
			}
		return CellCastSource.JoinBlock(sources[..count]);
	}
	internal void NotifyCast(int i, CastStamp landing = null, bool carried = false)
	{
		if (CastWorld?.CastPageWrite is { } notify && CastAt(i) is { } source)
			notify(CX, CY, source);
		if (CastWorld?.CastDirectPageWrite is { } direct && (carried ? landing?.Key : CellCastOrigin.DirectWrite) is { } key)
			direct(CX, CY, key);
	}
}

public sealed partial class CellWorld
{
	private CellCastDomain _castDomain;
	private CellCastDomain CastDomain => LazyInitializer.EnsureInitialized(ref _castDomain, static () => new());
	internal void UseInputLineage() => _castDomain ??= new(true);
	internal CellCastSource CastSource(CastEventKey key) => CastDomain.Source(key);
	internal CellCastSource ImportCastSource(CellCastSource source) => source == null ? null : CastDomain.Import(source);

	/// <summary>A physical write made a lineage observable in this chunk. Workers may report concurrently.</summary>
	internal Action<int, int, CellCastSource> CastPageWrite;
	internal bool SkipInPageCastSwapReports;
	internal bool CooperativeGasTransport;
	internal Func<int, int, bool> GasNeighbourPending;
	internal int DeferredGasVisits;
	internal Action<int, int, CastEventKey> CastDirectPageWrite;
	internal CellCastSource SourcesAt(int x, int y) => GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)?
		.CastAt((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask));
	public CastEventKey? CastSourceAt(int x, int y) => SourcesAt(x, y)?.First;
	public void CollectCastSources(int x0, int y0, int x1, int y1, ISet<CastEventKey> result)
	{
		for (int cy = y0 >> CellChunk.Bits; cy <= y1 >> CellChunk.Bits; cy++)
			for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits; cx++) {
				if (GetChunk(cx, cy) is not { HasCastRows: true } c) continue;
				int px = cx << CellChunk.Bits, py = cy << CellChunk.Bits;
				for (int y = Math.Max(y0, py); y <= Math.Min(y1, py + CellChunk.Mask); y++)
					for (int x = Math.Max(x0, px); x <= Math.Min(x1, px + CellChunk.Mask); x++)
						c.CastAt((y - py) << CellChunk.Bits | (x - px))?.Collect(result);
			}
	}
}
