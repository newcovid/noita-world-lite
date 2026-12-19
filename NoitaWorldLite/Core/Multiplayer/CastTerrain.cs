using System;
using System.Collections.Generic;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

[Flags]
public enum PredictedTileFlags : byte
{
	Solid = 1, Platform = 2, Falling = 4, Actuated = 8, Invisible = 16, Fullbright = 32, Bitten = 64
}

/// <summary>Source pixels retained while a private crystallization waits for Terraria and material metadata.</summary>
public record CastGroundLook(uint[] Made, uint[] Stain, TileFragmentLook[] Fragments);

/// <summary>Actual stains changed by one host operation. A zero value restores the pixel's made colour.</summary>
public sealed record CastGroundStains(ushort Mask, uint[] Values)
{
	internal CastGroundLook Apply(CastGroundLook basis)
	{
		var stains = basis?.Stain == null ? new uint[WorldScale.TileArea] : (uint[])basis.Stain.Clone();
		for (int i = 0; i < WorldScale.TileArea; i++) if ((Mask & 1 << i) != 0) stains[i] = Values[i];
		return new(basis?.Made, stains, basis?.Fragments);
	}
	internal static bool Equal(CastGroundLook a, CastGroundLook b, ushort mask)
	{
		for (int i = 0; i < WorldScale.TileArea; i++)
			if ((mask & 1 << i) != 0 && (a?.Stain?[i] ?? 0) != (b?.Stain?[i] ?? 0)) return false;
		return true;
	}
}

/// <summary>A value copy of one foreground. Terraria.Tile itself only contains an index into shared storage.</summary>
public readonly record struct PredictedTerrainTile(ushort Type, ulong Pixels, int Shape, ushort Material,
	PredictedTileFlags Flags, byte Paint = 0, short FrameX = 0, short FrameY = 0)
{
	public CastGroundLook Look { get; init; }
	public static readonly PredictedTerrainTile Empty = new(ushort.MaxValue, 0, PixelMasks.None, 0, 0);
	public bool HasTile => Type != ushort.MaxValue;
	public bool Active => HasTile && (Flags & PredictedTileFlags.Actuated) == 0;
	public bool BlocksRay => Active && (Flags & (PredictedTileFlags.Solid | PredictedTileFlags.Platform)) == PredictedTileFlags.Solid;
	internal ushort RayPixels => BlocksRay ? (ushort)Pixels : (ushort)0;
	public bool Falling => (Flags & PredictedTileFlags.Falling) != 0;
	public bool SameForeground(PredictedTerrainTile other) => Type == other.Type && Pixels == other.Pixels &&
		Shape == other.Shape && Material == other.Material && Flags == other.Flags && Paint == other.Paint &&
		((Flags & PredictedTileFlags.Platform) == 0 || FrameY == other.FrameY);

	public PredictedTerrainTile Cut(ulong remove, out ulong taken, out ulong crumbled)
	{
		taken = Pixels & remove;
		crumbled = 0;
		if (taken == 0) return this;
		ulong left = Pixels & ~taken;
		int shape = PixelMasks.AfterBite(left, Falling);
		if (shape >= 0) return this with { Pixels = left, Shape = shape, Flags = Flags | PredictedTileFlags.Bitten };
		crumbled = left;
		return Empty;
	}
}

/// <summary>Private writes consumed in simulation order by every local cast and movement query. A matching
/// authoritative foreground can arrive in a small receipt before the native tile packet catches up.</summary>
public sealed class CastTerrain
{
	private readonly record struct Write(CastEventKey Event, bool Placement, ulong Remove, PredictedTerrainTile Value, CastGroundStains Stains = null,
		ushort ChangedRay = 0, bool ChangedPresence = false)
	{
		public PredictedTerrainTile Apply(PredictedTerrainTile current)
		{
			if (Stains != null) return current.Type == Value.Type && current.Material == Value.Material && (current.Pixels & Stains.Mask) != 0
				? current with { Look = Stains.Apply(current.Look ?? Value.Look) } : current;
			return Placement ? current.HasTile ? current : Value : current.Cut(Remove, out _, out _);
		}
	}

	private sealed class Cell(PredictedTerrainTile raw)
	{
		public PredictedTerrainTile Raw = raw, Base = raw, Current = raw;
		public bool AwaitingNative;
		public ushort StainFence;
		public uint NativeAfter;
		public readonly List<Write> Writes = new(2);
		public List<CastGroundChange> Future;
	}

	private readonly Dictionary<(int X, int Y), Cell> _cells = new();
	private readonly Dictionary<(int X, int Y), HashSet<(int X, int Y)>> _chunks = new();
	private readonly Dictionary<CastEventKey, HashSet<(int X, int Y)>> _written = new();
	private readonly List<(int X, int Y)> _obsolete = new();
	public int Count => _cells.Count;
	public bool Tracks(int x, int y) => _cells.ContainsKey((x, y));
	internal bool TracksWrite(CastEventKey key, int x, int y) =>
		_written.TryGetValue(key.ForegroundIdentity, out var tiles) && tiles.Contains((x, y));
	public bool NeedsLook(int x, int y) => _cells.TryGetValue((x, y), out var cell) && (cell.StainFence != 0 || cell.Current.Look != null);
	internal bool RetainsRawLook(int x, int y) => !_cells.TryGetValue((x, y), out var cell) ||
		!cell.AwaitingNative && cell.Base.SameForeground(cell.Raw) && !cell.Writes.Exists(static w => w.Placement);
	public IEnumerable<(int X, int Y)> Positions => _cells.Keys;

	public void Clear() { _cells.Clear(); _chunks.Clear(); _written.Clear(); _obsolete.Clear(); }

	private void TrackWrite(CastEventKey key, int x, int y)
	{
		key = key.ForegroundIdentity;
		if (!_written.TryGetValue(key, out var tiles)) _written.Add(key, tiles = new());
		tiles.Add((x, y));
	}

	private void UntrackWrite(CastEventKey key, (int X, int Y) at)
	{
		if (_written.TryGetValue(key, out var tiles) && tiles.Remove(at) && tiles.Count == 0) _written.Remove(key);
	}

	private void ClearWrites((int X, int Y) at, Cell cell)
	{
		foreach (var write in cell.Writes) UntrackWrite(write.Event.ForegroundIdentity, at);
		cell.Writes.Clear();
	}

	private static (int X, int Y) Chunk(int x, int y) => (x >> CellChunk.TileSideBits, y >> CellChunk.TileSideBits);
	public bool MayTouch(int x, int y, int margin)
	{
		if (_cells.Count == 0) return false;
		var left = Chunk(x - margin, y - margin);
		var right = Chunk(x + margin, y + margin);
		for (int cy = left.Y; cy <= right.Y; cy++)
			for (int cx = left.X; cx <= right.X; cx++)
				if (_chunks.ContainsKey((cx, cy))) return true;
		return false;
	}
	public void CopyChunk(int cx, int cy, List<(int X, int Y)> target)
	{
		if (_chunks.TryGetValue((cx, cy), out var points)) target.AddRange(points);
	}

	public bool TryRead(int x, int y, out PredictedTerrainTile value)
	{
		if (_cells.TryGetValue((x, y), out var cell)) {
			value = cell.Current;
			return cell.Future != null || cell.AwaitingNative || value != cell.Raw;
		}
		value = default;
		return false;
	}

	public void ReadDependencies(int x, int y, ISet<CastEventKey> result, ushort colourPixels = 0)
	{
		if (!_cells.TryGetValue((x, y), out var cell)) return;
		foreach (var write in cell.Writes)
			if (write.Stains == null || (write.Stains.Mask & colourPixels) != 0) result.Add(write.Event);
	}

	internal void ReadRayDependencies(int x, int y, ushort pixels, ISet<CastEventKey> result, bool presence = false)
	{
		if (!_cells.TryGetValue((x, y), out var cell)) return;
		foreach (var write in cell.Writes)
			if ((write.ChangedRay & pixels) != 0 || presence && write.ChangedPresence) result.Add(write.Event);
	}

	// A completed server lifetime seals even events which never existed there. Receipted writes
	// have already become Base, including those waiting for Terraria's ordinary tile stream.
	public void Unconfirmed(CastInputKey input, ISet<CastEventKey> result)
	{
		foreach (var cell in _cells.Values)
			foreach (var write in cell.Writes)
				if (write.Event.Cast == input) result.Add(write.Event);
	}

	private Cell At(int x, int y, PredictedTerrainTile raw)
	{
		if (_cells.TryGetValue((x, y), out var cell)) return cell;
		_cells.Add((x, y), cell = new(raw));
		var key = Chunk(x, y);
		if (!_chunks.TryGetValue(key, out var points)) _chunks.Add(key, points = new());
		points.Add((x, y));
		return cell;
	}

	// A native tile update can reach the owner on either side of the field receipt. Keep the
	// foreground immediately preceding the earliest future mutation until local common code reaches it.
	public void Hold(CastGroundChange change, PredictedTerrainTile raw)
	{
		if (change.Before is not { } before || before.SameForeground(change.Tile)) return;
		var cell = At(change.X, change.Y, raw);
		var future = cell.Future ??= new(1);
		int i = future.Count;
		while (i > 0 && future[i - 1].Serial > change.Serial) i--;
		if (i > 0 && future[i - 1].Serial == change.Serial) return;
		future.Insert(i, change);
		if (i != 0 || cell.AwaitingNative) return;
		// An unrelated native replacement is already the current wall. It must never be painted over
		// by the preimage of an older cast. Native snapshots equal to a staged transition are classifiable.
		if (MatchesFuture(cell, raw)) {
			var look = before.Type == cell.Base.Type ? cell.Base.Look : null;
			if (raw.Type == before.Type && raw.Look is { } style && (look == null || ReferenceEquals(look, style)))
				look = new(style.Made?.AsSpan().ToArray(), style.Stain?.AsSpan().ToArray(), style.Fragments?.AsSpan().ToArray());
			cell.Base = before with { Look = look };
			Rebuild(cell);
		}
	}

	private static bool MatchesFuture(Cell cell, PredictedTerrainTile observed)
	{
		if (cell.Future == null) return false;
		foreach (var change in cell.Future)
			if (observed.SameForeground(change.Tile) || change.Before is { } before && observed.SameForeground(before)) return true;
		return false;
	}

	public bool ExpectedNative(int x, int y, PredictedTerrainTile observed) =>
		_cells.TryGetValue((x, y), out var cell) &&
		(MatchesFuture(cell, observed) || cell.AwaitingNative && observed.SameForeground(cell.Base));

	public ulong LatestHeld(int x, int y) => _cells.TryGetValue((x, y), out var cell) && cell.Future != null ? cell.Future[^1].Serial : 0;

	public void ReleaseThrough(int x, int y, ulong serial)
	{
		if (!_cells.TryGetValue((x, y), out var cell) || cell.Future is not { } future) return;
		int count = 0;
		while (count < future.Count && future[count].Serial <= serial) count++;
		if (count != 0) future.RemoveRange(0, count);
		if (future.Count == 0) cell.Future = null;
		// Commit follows this operation and rebuilds over the accepted mutation.
	}

	public void ReplaceWrites(int x, int y)
	{
		if (!_cells.TryGetValue((x, y), out var cell)) return;
		ClearWrites((x, y), cell);
		cell.StainFence = 0;
	}

	public bool Cut(CastEventKey origin, int x, int y, PredictedTerrainTile raw, ulong remove, out ulong taken, out ulong crumbled)
	{
		var current = TryRead(x, y, out var changed) ? changed : raw;
		var after = current.Cut(remove, out taken, out crumbled);
		if (taken == 0) return false;
		var cell = At(x, y, raw);
		TrackWrite(origin, x, y);
		cell.Writes.Add(new(origin, false, remove, default, ChangedRay: (ushort)(current.RayPixels ^ after.RayPixels),
			ChangedPresence: current.BlocksRay != after.BlocksRay));
		cell.Current = after;
		return true;
	}

	public bool Place(CastEventKey origin, int x, int y, PredictedTerrainTile raw, PredictedTerrainTile tile)
	{
		var current = TryRead(x, y, out var changed) ? changed : raw;
		if (current.HasTile || !tile.HasTile || tile.Pixels == 0) return false;
		var cell = At(x, y, raw);
		TrackWrite(origin, x, y);
		cell.Writes.Add(new(origin, true, 0, tile, ChangedRay: tile.RayPixels, ChangedPresence: tile.BlocksRay));
		cell.Current = tile;
		return true;
	}

	public void Stain(CastEventKey origin, int x, int y, PredictedTerrainTile raw, PredictedTerrainTile before, int pixel, uint value)
	{
		var cell = At(x, y, raw);
		TrackWrite(origin, x, y);
		ushort mask = (ushort)(1 << pixel);
		bool same = cell.Writes.Count > 0 && cell.Writes[^1] is { Stains: not null } prior && prior.Event == origin;
		var previous = same ? cell.Writes[^1] : default;
		var values = previous.Stains?.Values ?? new uint[WorldScale.TileArea];
		values[pixel] = value;
		var change = new Write(origin, false, 0, same ? previous.Value : before, new((ushort)(mask | (previous.Stains?.Mask ?? 0)), values));
		if (same) cell.Writes[^1] = change;
		else cell.Writes.Add(change);
		cell.Current = change.Apply(before);
	}

	/// <summary>Commit only this event. Other shots still operate on the new base, in their original order.</summary>
	public void Commit(CastEventKey origin, int x, int y, PredictedTerrainTile raw, PredictedTerrainTile official, uint nativeAfter = 0, CastGroundStains stains = null)
	{
		var cell = At(x, y, raw);
		var identity = origin.ForegroundIdentity;
		if (cell.Base.Type != official.Type || cell.Base.Material != official.Material) cell.StainFence = 0;
		if (cell.Current.Look != null && cell.Current.Type == official.Type && cell.Current.Material == official.Material &&
			cell.Writes.Exists(w => w.Event.ForegroundIdentity == identity && w.Placement)) official = official with { Look = cell.Current.Look };
		else if (cell.StainFence != 0) official = official with { Look = cell.Base.Look };
		if (stains != null) {
			cell.StainFence |= stains.Mask;
			official = official with { Look = stains.Apply(official.Look ?? cell.Base.Look ?? raw.Look) };
		}
		if (cell.Writes.RemoveAll(write => write.Event.ForegroundIdentity == identity) != 0) UntrackWrite(identity, (x,y));
		cell.Raw = raw;
		cell.Base = official;
		cell.NativeAfter = nativeAfter;
		cell.AwaitingNative = !raw.SameForeground(official) || !CastGroundStains.Equal(raw.Look, official.Look, cell.StainFence);
		Refresh((x, y), cell);
	}

	/// <summary>A successful native replacement can have the same type, shape, paint and pixels.
	/// The caller marks that operation explicitly instead of inferring identity from the tile value.</summary>
	public void NativeChanged(int x, int y, PredictedTerrainTile raw, bool replaced, uint captureRevision = 0)
	{
		if (!_cells.TryGetValue((x, y), out var cell)) return;
		if (MatchesFuture(cell, raw)) { cell.Raw = raw; return; }
		if (replaced) {
			Remove((x, y));
			return;
		}
		if (raw == cell.Raw && !cell.AwaitingNative) return;
		cell.Raw = raw;
		bool passedReceipt = cell.NativeAfter != 0 && captureRevision > cell.NativeAfter;
		if (!cell.AwaitingNative || passedReceipt || raw.SameForeground(cell.Base) && CastGroundStains.Equal(raw.Look, cell.Base.Look, cell.StainFence)) {
			if ((cell.Base.Type != raw.Type || (raw.Pixels & ~cell.Base.Pixels) != 0) && !Intermediate(cell, raw))
				ClearWrites((x, y), cell);
			cell.Base = raw;
			cell.AwaitingNative = false;
			cell.StainFence = 0;
		}
		Refresh((x, y), cell);
	}

	public void Reject(CastInputKey input) => RemoveWrites(w => w.Event.Cast == input);
	public void Finish(CastEventKey origin)
	{
		var identity = origin.ForegroundIdentity;
		if (!_written.Remove(identity, out var tiles)) return;
		foreach (var at in tiles)
			if (_cells.TryGetValue(at, out var cell) && cell.Writes.RemoveAll(w => w.Event.ForegroundIdentity == identity) != 0)
				Refresh(at, cell);
	}
	public void RejectEvents(IReadOnlySet<CastEventKey> events) => RemoveWrites(w => events.Contains(w.Event));

	private void RemoveWrites(Predicate<Write> remove)
	{
		_obsolete.Clear();
		foreach (var (at, cell) in _cells) {
			bool changed = false;
			for (int i = cell.Writes.Count - 1; i >= 0; i--) {
				if (!remove(cell.Writes[i])) continue;
				var identity = cell.Writes[i].Event.ForegroundIdentity;
				cell.Writes.RemoveAt(i);
				if (!cell.Writes.Exists(w => w.Event.ForegroundIdentity == identity)) UntrackWrite(identity, at);
				changed = true;
			}
			if (!changed) continue;
			if (cell.Writes.Count == 0 && !cell.AwaitingNative && cell.Future == null) _obsolete.Add(at);
			else Rebuild(cell);
		}
		foreach (var at in _obsolete) Remove(at);
		_obsolete.Clear();
	}

	private void Refresh((int X, int Y) at, Cell cell)
	{
		if (cell.Writes.Count == 0 && !cell.AwaitingNative && cell.Future == null) Remove(at);
		else Rebuild(cell);
	}

	private void Remove((int X, int Y) at)
	{
		if (_cells.Remove(at, out var cell)) ClearWrites(at, cell);
		var key = Chunk(at.X, at.Y);
		var points = _chunks[key];
		points.Remove(at);
		if (points.Count == 0) _chunks.Remove(key);
	}

	private static void Rebuild(Cell cell)
	{
		var current = cell.Base;
		for (int i = 0; i < cell.Writes.Count; i++) {
			var write = cell.Writes[i];
			var next = write.Apply(current);
			ushort ray = (ushort)(current.RayPixels ^ next.RayPixels);
			bool presence = current.BlocksRay != next.BlocksRay;
			if (write.ChangedRay != ray || write.ChangedPresence != presence) cell.Writes[i] = write with { ChangedRay = ray, ChangedPresence = presence };
			current = next;
		}
		cell.Current = current;
	}

	private static bool Intermediate(Cell cell, PredictedTerrainTile observed)
	{
		var state = cell.Base;
		foreach (var write in cell.Writes) {
			state = write.Apply(state);
			if (state.SameForeground(observed)) return true;
		}
		return false;
	}
}
