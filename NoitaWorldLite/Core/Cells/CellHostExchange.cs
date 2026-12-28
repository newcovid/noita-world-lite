using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static NoitaWorld.Core.Cells.CellWorld;

namespace NoitaWorld.Core.Cells;

/// <summary>One grid's exchange with host tiles and liquids. Owns flow edges, search budgets and reusable pool
/// scratch state. CellWorld chooses the frame phases; host writes and crystallization callbacks remain synchronous.</summary>
internal sealed partial class CellHostExchange(CellWorld world)
{
	private readonly CellWorld _world = world;
	// Each contact can materialize at most one liquid cell and write its host amount once.
	internal const int GasContactFrameWork = 64;
	internal int GasContactWork { get; private set; }
	internal readonly HashSet<(int X, int Y)> FlowWorkers = new();

	private struct CachedTileSolid
	{
		public int Pass;
		public int TX, TY;
		public ulong Solid;
	}
	private readonly CachedTileSolid[] _flowTileSolids = new CachedTileSolid[1024];
	private int _flowTileSolidPass;

	internal void BeginStep()
	{
		PoolWork = 0;
		SurfaceWork = 0;
		GasContactWork = 0;
		FlowWorkers.Clear();
	}
	internal void MatterChangedAt(int x)
	{
		if (_flowing) _flowColumns.Remove(x >> WorldScale.TileBits);
	}
	internal void Flow()
	{
		_flowColumns.Clear();
		if (++_flowTileSolidPass == 0) {
			Array.Clear(_flowTileSolids);
			_flowTileSolidPass = 1;
		}
		_flowing = true;
		BeginCompactionScope();
		try {
			if (_world.Rules != null && _world.Liquids != null && (!_world.DisplayOnly || _world.DisplayLiquid))
				FlowPass();
		}
		finally {
			EndCompactionScope();
			_flowing = false;
			_flowColumns.Clear();
			_drainSurface.Clear();
		}
	}

	/// <summary>
	/// The chunks <paramref name="pick"/> takes, row by row from the top, each row from the left: passes whose writes reach
	/// other chunks' tiles (a pool's surface spread over its tiles) go in this order on every copy of a world, whatever
	/// order its chunks were made in.
	/// </summary>
	private List<CellChunk> InOrder(Func<CellChunk, bool> pick)
	{
		_ordered.Clear();
		foreach (CellChunk c in _world.ChunkValues)
			if (pick(c))
				_ordered.Add(c);
		_ordered.Sort(static (a, b) => a.CY != b.CY ? a.CY.CompareTo(b.CY) : a.CX.CompareTo(b.CX));
		return _ordered;
	}

	private readonly List<CellChunk> _ordered = new();

	/// <summary>Blocks that changed this frame meet the host liquid in their tile.</summary>
	internal void ExchangeChanged()
	{
		_ordered.Clear();
		while (_world.IncomingHostChanged.TryDequeue(out CellChunk queued)) {
			if (!queued.ChunkRemoved && queued.HasHostChanges)
				_ordered.Add(queued);
		}
		if (_ordered.Count == 0)
			return;
		_ordered.Sort(static (a, b) => a.CY != b.CY ? a.CY.CompareTo(b.CY) : a.CX.CompareTo(b.CX));
		BeginCompactionScope();
		try {
			for (int idx = 0; idx < _ordered.Count; idx++) {
				CellChunk c = _ordered[idx];
				bool compact = c.IsCompacted;
				c.BeginHostExchange();
				for (int word = 0; word < c.ChangedMask.Length; word++) {
					long mask = c.ChangedMask[word];
					if (mask == 0)
						continue;
					c.ChangedMask[word] = 0;
					long gas = c.GasContactMask[word];
					c.GasContactMask[word] = 0;
					long wake = c.HostWakeMask[word];
					c.HostWakeMask[word] = 0;
					while (mask != 0) {
						int b = System.Numerics.BitOperations.TrailingZeroCount(mask);
						mask &= mask - 1;
						int block = word * 64 + b;
						bool simulated = _world.Simulated == null || _world.Simulated(c.CX, c.CY);
						bool contact = (gas >> b & 1) != 0 && simulated;
						if (contact && GasContactWork >= GasContactFrameWork) {
							// Try again even if the blocked gas went to sleep this frame.
							c.GasContactMask[word] |= 1L << b;
							c.RequestHostExchange(block);
							contact = false;
						}
						bool liftRequested = (wake >> b & 1) != 0 && simulated;
						Exchange(c, block, contact, liftRequested);
					}
				}
				if (compact) c.CompactCells();
			}
		}
		finally {
			EndCompactionScope();
		}
	}

	/// <summary>
	/// Noita matter meets a Terraria liquid in one tile: cells of the same liquid join it (Noita water poured into a
	/// Terraria pool becomes part of the pool); matter that can interact lifts any of the four host liquids (water, lava,
	/// honey, shimmer) into cells so it can sink, float, react or boil (sand into water, lava into water → obsidian,
	/// water or lava into shimmer → aetherium).
	/// </summary>
	private void Exchange(CellChunk c, int b, bool gasContact = false, bool liftRequested = false)
	{
		int bx = (b & CellChunk.TileSideMask) << WorldScale.TileBits, by = (b >> CellChunk.TileSideBits) << WorldScale.TileBits;
		using var cast = new CellCastOrigin.BlockScope(c, bx, by);
		int tx = (c.CX << CellChunk.Bits) + bx >> WorldScale.TileBits, ty = (c.CY << CellChunk.Bits) + by >> WorldScale.TileBits;
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (kind == 0 || amount == 0 || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0) {
			c.HostMat[b] = 0;
			c.HostCells[b] = 0;
			if (kind == 0 || amount == 0)
				TakeRestingCells(c, bx, by, tx, ty);
			return;
		}
		_ = CellCastOrigin.Current; // Capture the preimage before transfers change the contributing cells.
		ushort lm = _world.Rules.LiquidMaterial[kind];
		int amt = amount;
		int capacity = HostCapacity(tx, ty);
		if (gasContact && amt >= WorldScale.LiquidPerPixel && kind > 0 &&
			!_world.Liquids.Sealed(tx, ty) && LiftLiquidAboveGas(tx, ty, kind, amount, lm)) {
			GasContactWork++;
			return;
		}
		bool foreign = false;
		if (liftRequested && (!_world.Liquids.Sealed(tx, ty) || AllowsPassage(tx, ty, kind))) {
			if (amt >= WorldScale.LiquidPerPixel) {
				foreign = true;
			}
			else if (amt > 0 && TryMergeSubPixelToSameKindNeighbor(tx, ty, kind, ref amt) > 0) {
				SetHostLiquid(tx, ty, amt > 0 ? kind : (byte)0, (byte)amt);
				return;
			}
		}
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile && !foreign; y++)
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
				ushort m = c.Mat[y << CellChunk.Bits | x];
				// what would sink, float or react in it lifts the liquid into cells; a still solid (rock left by a blast) that
				// nothing happens to just stands in it: lifted, the water ran off, Terraria's ran back in, and so on for good
				// (2026-10-16, the debris test's flooded pocket). What rests as this very liquid joins it (chilly water in a pond)
				if (m != 0 && m != lm && _world.Rules.LiquidKind[m] != kind && (_world.M.Kind[m] is not (CellKind.Gas or CellKind.Solid) || _world.Rules.Reacts(m, lm))) {
					foreign = true;
					break;
				}
			}
		// Host liquid in a native opening keeps its pixel position until it reaches an ordinary pool.
		if (!foreign && kind > 0 && AllowsPassage(tx, ty, kind)) return;
		// the liquid's own cells join it only where nothing else is: with soil resting in a pond, joining them and lifting
		// the pond back out every frame kept the block changing forever (2026-10-16, the blasted ponds that never slept)
		if (!foreign && HasBarrelCandidate(c, bx, by, kind)) {
			JoinBarrelPool(c, bx, by, tx, ty, kind, amt, capacity);
			HostChanged(tx, ty);
			return;
		}
		if (!foreign) {
			int left = 0;
			for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++)
				for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
					int i = y << CellChunk.Bits | x;
					if (!CanJoinHostLiquid(c, x, y, i, kind))
						continue;
					if (amt <= capacity - WorldScale.LiquidPerPixel) {
						amt += WorldScale.LiquidPerPixel;
						CellWorld.ClearCell(c, i);
					}
					else
						left++;
				}
			// in a tile of the pool that is full (already, or with the cells that joined), the rest join it at its surface (the
			// level rises by as much): kept as cells they wandered the floor of the sea for good (2026-10-16, blasted water under
			// Terraria's ocean), or lay over the host's water in a tile that filled as they joined. What joined is written
			// first: the search for the surface may come back down to this tile
			if (amt != amount && left > 0 && amt > capacity - WorldScale.LiquidPerPixel) {
				_world.Liquids.SetLiquid(tx, ty, kind, (byte)amt);
				amount = (byte)amt;
			}
			if (left > 0 && amt > capacity - WorldScale.LiquidPerPixel && RaiseHostPool(tx, ty, kind, left * WorldScale.LiquidPerPixel))
				for (int y = by; y < by + WorldScale.NoitaPixelsPerTile && left > 0; y++)
					for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile && left > 0; x++) {
						int i = y << CellChunk.Bits | x;
						if (CanJoinHostLiquid(c, x, y, i, kind)) {
							CellWorld.ClearCell(c, i);
							left--;
						}
					}
		}
		if (foreign) {
			// fill the block's free cells bottom-up, a row from the middle out, as the liquid sits in the tile (HostLiquid)
			for (int y = by + WorldScale.TileMask; y >= by && amt >= WorldScale.LiquidPerPixel; y--) {
				foreach (int lx in HostLiquid.RowOrder) {
					if (amt < WorldScale.LiquidPerPixel)
						break;
					int x = bx + lx, i = y << CellChunk.Bits | x;
					if (c.Mat[i] != 0 || c.IsSolidAt(x, y))
						continue;
					c.Population++;
					_world.InitCell(c, i, lm, _world.RollCellBirth(lm, ref _world.FactoryRandom));
					amt -= WorldScale.LiquidPerPixel;
				}
			}
			// liquid the matter left no cell for is displaced: up into the tiles above with room, or to the pool's surface
			// (left in place it lay under the matter, the tile holding more than it can: 2026-10-17, sand at a flooded floor)
			if (amt >= WorldScale.LiquidPerPixel && !BlockHasRoom(c, bx, by) &&
				(SettleIntoHost(tx, ty, kind, amt, firstUp: 1) || RaiseHostPool(tx, ty, kind, amt)))
				amt = 0;
			if (amt > 0 && amt < WorldScale.LiquidPerPixel)
				TryMergeSubPixelToSameKindNeighbor(tx, ty, kind, ref amt);
			// only a change wakes the block: liquid the matter holds in and nothing takes stayed and woke it every pass
			if (amt != amount) {
				c.BlockChanged[b] = (int)_world.Frame;
				c.NotifyBlockChanged();
				c.MarkNext(bx - 1, by - 1, bx + WorldScale.NoitaPixelsPerTile, by + WorldScale.NoitaPixelsPerTile);
			}
		}
		if (amt != amount)
			_world.Liquids.SetLiquid(tx, ty, amt > 0 ? kind : (byte)0, (byte)Math.Clamp(amt, 0, 255));
		HostChanged(tx, ty);
	}

	// Recheck after parallel motion: the gas may have moved, condensed or been replaced.
	private bool LiftLiquidAboveGas(int tx, int ty, byte kind, byte amount, ushort liquid)
	{
		int x = tx * WorldScale.NoitaPixelsPerTile, y = ty * WorldScale.NoitaPixelsPerTile;
		ulong projected = HostLiquid.Occupied(TileSolids(tx, ty), amount);
		while (projected != 0) {
			int bit = System.Numerics.BitOperations.TrailingZeroCount(projected);
			projected &= projected - 1;
			int px = x + (bit & WorldScale.TileMask), py = y + (bit >> WorldScale.TileBits);
			if (_world.Get(px, py) != 0 || !GasBelow(px, py) || !_world.Set(px, py, liquid, false, false))
				continue;
			int left = amount - WorldScale.LiquidPerPixel;
			SetHostLiquid(tx, ty, left > 0 ? kind : (byte)0, (byte)left);
			return true;
		}
		return false;
	}

	private bool GasBelow(int x, int y) => _world.M.Kind[_world.Get(x, y + 1)] == CellKind.Gas;

	// Let liquid fall into gas beneath it before handing the liquid back to the host.
	private bool CanJoinHostLiquid(CellChunk c, int x, int y, int i, byte kind) =>
		c.Mat[i] != 0 && _world.Rules.LiquidKind[c.Mat[i]] == kind &&
		(c.Flags[i] & (CellChunk.Burning | CellChunk.EnemyMatter)) == 0 &&
		!GasBelow((c.CX << CellChunk.Bits) + x, (c.CY << CellChunk.Bits) + y);

	/// <summary>
	/// A host liquid's cells in a tile without the host's liquid, lying on the floor or on full tiles of that liquid, join
	/// the host there at once: they can only move along, and on a pool's surface they wandered to and fro and never rested
	/// long enough to settle, the top of the pool flickering for good (2026-10-17). Not with any other matter in the block.
	/// </summary>
	private void TakeRestingCells(CellChunk c, int bx, int by, int tx, int ty)
	{
		byte kind = 0;
		int n = 0;
		bool barrel = false;
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
				int i = y << CellChunk.Bits | x;
				ushort here = c.Mat[i];
				if (here == 0)
					continue;
				byte k = _world.Rules.LiquidKind[here];
				if (k == 0 || kind != 0 && k != kind || !CanJoinHostLiquid(c, x, y, i, k))
					return;
				kind = k;
				barrel |= c.BarrelGeneration(i) != 0;
				n++;
			}
		if (n == 0 || kind > 0 && AllowsPassage(tx, ty, kind) || !Supported(tx, ty, kind))
			return;
		_ = CellCastOrigin.Current;
		int amount = n * WorldScale.LiquidPerPixel;
		if (barrel) {
			if (SettleBarrelBlock(c, bx, by, tx, ty, kind, amount))
				Disturb(tx, ty);
			return;
		}
		if (SettleBlock(tx, ty, kind, amount)) {
			ClearBlock(c, bx, by);
			Disturb(tx, ty);
		}
	}

	private struct HostBatchTile
	{
		public int Tx, Ty;
		public byte Kind, Amount;
		public bool Dirty;
	}

	private int _hostLiquidBatchDepth;
	private readonly Dictionary<CoordKey, HostBatchTile> _hostBatch = new();
	private readonly List<CoordKey> _hostBatchOrder = new();
	private int _compactDeferDepth;
	private readonly HashSet<CellChunk> _recompactSet = new();
	private readonly List<CellChunk> _recompactList = new();

	private void BeginCompactionScope() => _compactDeferDepth++;

	private void EndCompactionScope()
	{
		if (_compactDeferDepth <= 0 || --_compactDeferDepth > 0)
			return;
		if (_recompactList.Count == 0)
			return;
		try {
			for (int i = 0; i < _recompactList.Count; i++) {
				CellChunk c = _recompactList[i];
				if (!c.ChunkRemoved && !c.IsCompacted && c.Population > 0)
					c.CompactCells();
			}
		}
		finally {
			_recompactList.Clear();
			_recompactSet.Clear();
		}
	}

	private ReadOnlySpan<ushort> ReadMaterialsForInspect(CellChunk c, out bool recompactImmediately)
	{
		if (!c.IsCompacted) {
			recompactImmediately = false;
			return c.RawMat is { } raw ? raw : c.ReadMaterials();
		}
		if (_compactDeferDepth > 0) {
			if (_recompactSet.Add(c))
				_recompactList.Add(c);
			recompactImmediately = false;
			return c.ReadMaterials();
		}
		recompactImmediately = true;
		return c.ReadMaterials();
	}

	internal void BeginHostLiquidBatch()
	{
		if (_hostLiquidBatchDepth++ == 0)
			BeginCompactionScope();
	}

	internal void EndHostLiquidBatch()
	{
		if (_hostLiquidBatchDepth <= 0 || --_hostLiquidBatchDepth > 0)
			return;
		try {
			for (int i = 0; i < _hostBatchOrder.Count; i++) {
				CoordKey key = _hostBatchOrder[i];
				if (_hostBatch.TryGetValue(key, out HostBatchTile tile) && tile.Dirty)
					SetHostLiquid(tile.Tx, tile.Ty, tile.Amount > 0 ? tile.Kind : (byte)0, tile.Amount);
			}
		}
		finally {
			_hostBatch.Clear();
			_hostBatchOrder.Clear();
			EndCompactionScope();
		}
	}

	/// <summary>
	/// Takes one cell's worth of the host's liquid when it fills (x, y) and enough volume remains.
	/// When inside a host-liquid batch (<see cref="CellWorld.BatchHostLiquid"/>), debits on the same host tile
	/// are coalesced in memory and flushed once per tile at batch end (preserving exact live solid masks and volume).
	/// </summary>
	public bool TakeHostCell(int x, int y)
	{
		if (_world.Liquids == null || _world.Rules == null)
			return false;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits, bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
		if (_hostLiquidBatchDepth > 0) {
			var key = new CoordKey(tx, ty);
			ref HostBatchTile tile = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_hostBatch, key, out bool exists);
			if (!exists) {
				byte initialKind = _world.Liquids.LiquidAt(tx, ty, out byte initialAmount);
				tile = new HostBatchTile { Tx = tx, Ty = ty, Kind = initialKind, Amount = initialAmount };
				_hostBatchOrder.Add(key);
			}
			if (tile.Kind == 0 || tile.Amount < WorldScale.LiquidPerPixel)
				return false;
			ulong solid = TileSolids(tx, ty);
			if ((HostLiquid.Occupied(solid, tile.Amount) >> bit & 1) == 0)
				return false;
			int rem = tile.Amount - WorldScale.LiquidPerPixel;
			tile.Amount = (byte)rem;
			if (rem == 0)
				tile.Kind = 0;
			tile.Dirty = true;
			// Keep chunk's cached HostMat/HostCells in sync in memory for subsequent pixels of the same tile.
			CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			if (c != null) {
				int bx = x & CellChunk.Mask & ~WorldScale.TileMask, by = y & CellChunk.Mask & ~WorldScale.TileMask;
				int b = CellChunk.BlockOf(bx, by);
				bool ghostSubPixel = tile.Amount < WorldScale.LiquidPerPixel && c.Population > 0 && BlockHasAnyCell(c, bx, by);
				ushort mat = !ghostSubPixel && tile.Kind != 0 && tile.Amount > 0 && tile.Kind < _world.Rules.LiquidMaterial.Length
					? _world.Rules.LiquidMaterial[tile.Kind] : (ushort)0;
				c.HostMat[b] = mat;
				c.HostCells[b] = mat != 0 ? HostLiquid.Occupied(solid, tile.Amount) : 0;
			}
			return true;
		}
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (kind == 0 || amount < WorldScale.LiquidPerPixel || (HostLiquid.Occupied(TileSolids(tx, ty), amount) >> bit & 1) == 0)
			return false;
		int left = amount - WorldScale.LiquidPerPixel;
		SetHostLiquid(tx, ty, left > 0 ? kind : (byte)0, (byte)left);
		return true;
	}

	private sealed class ConversionTile(int x, int y, byte kind, byte amount, ushort product, ulong wet, bool sealedTile)
	{
		public readonly int X = x, Y = y;
		public readonly byte Kind = kind, Amount = amount;
		public readonly ushort Product = product;
		public readonly ulong Wet = wet;
		public readonly bool Sealed = sealedTile;
		public int Remaining = amount;
	}

	/// <summary>Convert eligible host tiles using the exact combined volume of each connected liquid patch. Terraria
	/// stores a full tile as 255 units, so independently converting each tile would cut a repeated hole into the ice.</summary>
	internal int ConvertRegion(IEnumerable<(int X, int Y)> request, ushort[] map)
	{
		if (_world.DisplayOnly || _world.Liquids is not { } liquids || _world.Rules is not { } rules)
			return 0;
		Dictionary<(int, int), ConversionTile> pending = null;
		foreach (var (x, y) in request) {
			byte kind = liquids.LiquidAt(x, y, out byte amount);
			if (kind == 0 || amount == 0 || kind >= rules.LiquidMaterial.Length)
				continue;
			ushort source = rules.LiquidMaterial[kind], product = map[source];
			if (source == 0 || product == 0 || source == product || rules.IsProtectedLiquid(source))
				continue;
			ulong solid = TileSolids(x, y);
			for (ulong bits = WorldScale.FullTileMask & ~solid; bits != 0; bits &= bits - 1) {
				int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
				if (_world.Get((x << WorldScale.TileBits) + (bit & WorldScale.TileMask),
					(y << WorldScale.TileBits) + (bit >> WorldScale.TileBits)) != 0)
					solid |= 1UL << bit;
			}
			var (full, edge, _) = HostLiquid.Surface(solid, amount);
			ulong wet = full | edge;
			if (wet != 0)
				(pending ??= new()).TryAdd((x, y), new(x, y, kind, amount, product, wet, liquids.Sealed(x, y)));
		}
		if (pending == null)
			return 0;

		ulong leftColumn = 0;
		for (int bit = 0; bit < WorldScale.TileArea; bit += WorldScale.NoitaPixelsPerTile)
			leftColumn |= 1UL << bit;
		int made = 0;
		var group = new List<ConversionTile>();
		foreach (ConversionTile start in pending.Values.ToArray()) {
			if (!pending.Remove((start.X, start.Y)))
				continue;
			group.Clear();
			group.Add(start);
			for (int i = 0; i < group.Count; i++) {
				ConversionTile tile = group[i];
				if (tile.Sealed)
					continue;
				Join(tile, tile.X - 1, tile.Y, leftColumn, WorldScale.TileMask);
				Join(tile, tile.X + 1, tile.Y, leftColumn, -WorldScale.TileMask);
				Join(tile, tile.X, tile.Y - 1, WorldScale.TileRowMask, WorldScale.TileArea - WorldScale.NoitaPixelsPerTile);
				Join(tile, tile.X, tile.Y + 1, WorldScale.TileRowMask, -WorldScale.TileArea + WorldScale.NoitaPixelsPerTile);
			}
			made += ConvertConnected(group);
		}
		return made;

		void Join(ConversionTile tile, int x, int y, ulong face, int shift)
		{
			if (!pending.TryGetValue((x, y), out ConversionTile next) ||
				next.Sealed || next.Kind != tile.Kind || next.Product != tile.Product)
				return;
			ulong touching = shift > 0 ? (tile.Wet & face) << shift & next.Wet : tile.Wet >> -shift & face & next.Wet;
			if (touching == 0)
				return;
			pending.Remove((x, y));
			group.Add(next);
		}
	}

	private int ConvertConnected(List<ConversionTile> group)
	{
		int available = group.Sum(t => t.Amount) / WorldScale.LiquidPerPixel;
		if (available == 0)
			return 0;
		// Keep complete interiors when possible and leave the subpixel remainder at the top of the patch.
		group.Sort(static (a, b) => a.Y != b.Y ? b.Y.CompareTo(a.Y) : a.X.CompareTo(b.X));
		int made = 0, owed = 0;
		const int side = WorldScale.NoitaPixelsPerTile;
		foreach (ConversionTile tile in group) {
			int count = 0;
			for (int y = side - 1; y >= 0 && made < available; y--)
				for (int x = 0; x < side && made < available; x++) {
					if ((tile.Wet >> (y * side + x) & 1) == 0)
						continue;
					int px = tile.X * side + x, py = tile.Y * side + y;
					if (_world.Set(px, py, tile.Product)) {
						count++;
						made++;
					}
				}
			int cost = count * WorldScale.LiquidPerPixel;
			tile.Remaining = Math.Max(0, tile.Amount - cost);
			owed += Math.Max(0, cost - tile.Amount);
		}
		foreach (ConversionTile tile in group) {
			int covered = Math.Min(owed, tile.Remaining);
			owed -= covered;
			int amount = tile.Remaining - covered;
			if (amount != tile.Amount)
				SetHostLiquid(tile.X, tile.Y, amount > 0 ? tile.Kind : (byte)0, (byte)amount);
		}
		return made;
	}

	/// <summary>Commit one host liquid pixel and its product together on the owner thread.</summary>
	internal bool TryConvertPixel(int x, int y, ushort expected, ushort product, Func<int, int, bool> permitOutlet = null)
	{
		if (_world.DisplayOnly || _world.Liquids == null || _world.Rules == null ||
			expected == 0 || product == 0 || !_world.InBounds(x, y) || _world.Get(x, y) != 0)
			return false;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		int lx = x & WorldScale.TileMask, bit = (y & WorldScale.TileMask) << WorldScale.TileBits | lx;
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		ushort[] materials = _world.Rules.LiquidMaterial;
		if (kind == 0 || kind >= materials.Length || materials[kind] != expected || amount < WorldScale.LiquidPerPixel ||
			_world.Rules.IsProtectedLiquid(expected))
			return false;
		ulong solid = TileSolids(tx, ty);
		if ((HostLiquid.Occupied(solid, amount) >> bit & 1) == 0)
			return false;

		int left = amount - WorldScale.LiquidPerPixel;
		ulong after = HostLiquid.Occupied(solid, left);
		// A scalar host amount may keep the reacted pixel covered by the rounded surface.
		// Look for the closest exit above it without crossing ground or a different liquid.
		for (int dy = 0; dy <= WorldScale.NoitaPixelsPerTile; dy++) {
			int py = y - dy;
			if (!_world.InBounds(x, py))
				return false;
			int row = py >> WorldScale.TileBits;
			if (row == ty) {
				int at = (py & WorldScale.TileMask) << WorldScale.TileBits | lx;
				if ((solid >> at & 1) != 0) return false;
				if ((after >> at & 1) != 0) {
					if (dy == 0) continue;
					return false;
				}
			}
			else if ((TileSolids(tx, row) >> (((py & WorldScale.TileMask) << WorldScale.TileBits) | lx) & 1) != 0)
				return false;
			ushort current = row == ty ? _world.Get(x, py) : _world.MaterialAt(x, py, out _);
			if (current != 0) {
				if (_world.M.Kind[current] is CellKind.Fire or CellKind.Gas) continue;
				return false;
			}
			if (permitOutlet?.Invoke(x, py) == false || !_world.Set(x, py, product)) return false;
			SetHostLiquid(tx, ty, left > 0 ? kind : (byte)0, (byte)left);
			return true;
		}
		return false;
	}

	/// <summary>Sets the host's liquid in a tile, and what its block knows of it (<see cref="HostChanged"/>).</summary>
	internal void SetHostLiquid(int tx, int ty, byte kind, byte amount)
	{
		FollowColumn(tx, ty, kind != 0 && amount > 0 ? kind : (byte)0);
		_world.Liquids.SetLiquid(tx, ty, kind, amount);
		HostChanged(tx, ty);
	}

	/// <summary>
	/// The host's liquid in tile (tx, ty) may have changed: its block's record of the cells it fills follows
	/// (<see cref="CellChunk.HostMat"/>), and when that changed the cells round it wake (matter resting on a tile that
	/// drained slept on over the water, 2026-10-17).
	/// </summary>
	public void HostChanged(int tx, int ty) => RefreshHost(tx, ty);

	/// <summary>
	/// Reconciles an already-allocated chunk's cached host liquid occupancy for tile (tx, ty) without allocating
	/// empty chunks. Returns true when <see cref="CellChunk.HostMat"/> or <see cref="CellChunk.HostCells"/> changed.
	/// </summary>
	internal bool RefreshHost(int tx, int ty)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits;
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || _world.Rules == null || _world.Liquids == null)
			return false;
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		return RefreshHost(c, tx, ty, kind, amount);
	}

	private bool RefreshHost(CellChunk c, int tx, int ty, byte kind, byte amount)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits;
		int bx = x & CellChunk.Mask, by = y & CellChunk.Mask;
		int b = CellChunk.BlockOf(bx, by);
		// A sub-pixel remainder (< 16 units) cannot yield a whole cell and must not leave a ghost bit over live cells.
		bool ghostSubPixel = amount < WorldScale.LiquidPerPixel && c.Population > 0 && BlockHasAnyCell(c, bx, by);
		ushort mat = !ghostSubPixel && kind != 0 && amount > 0 && kind < _world.Rules.LiquidMaterial.Length ? _world.Rules.LiquidMaterial[kind] : (ushort)0;
		ulong cells = mat != 0 ? HostLiquid.Occupied(BlockSolids(c, bx, by), amount) : 0;
		if (c.HostMat[b] == mat && c.HostCells[b] == cells)
			return false;
		c.HostMat[b] = mat;
		c.HostCells[b] = cells;
		if (mat != 0 && c.RehomeScanGen == _world.StepGeneration)
			c.RehomeHasHost = true;
		_world.WakeAround(x + WorldScale.NoitaPixelsPerTile / 2, y + WorldScale.NoitaPixelsPerTile / 2, WorldScale.NoitaPixelsPerTile);
		return true;
	}

	private bool BlockHasAnyCell(CellChunk c, int bx, int by)
	{
		if (c.Population == 0)
			return false;
		int block = CellChunk.BlockOf(bx, by);
		if (c.TryPeekPoolSummary(block, out _, out int cachedCount) && cachedCount != 255)
			return cachedCount > 0;
		bool recompact = false;
		try {
			ReadOnlySpan<ushort> mat = ReadMaterialsForInspect(c, out recompact);
			if (mat.IsEmpty)
				return false;
			if (c.EnsurePoolSummary(block, out _, out int count))
				return count > 0;
			for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++) {
				int row = ly << CellChunk.Bits;
				for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++)
					if (mat[row | lx] != 0)
						return true;
			}
			return false;
		}
		finally {
			if (recompact) c.CompactCells();
		}
	}

	/// <summary>
	/// Conservatively moves a sub-pixel (&lt; <see cref="WorldScale.LiquidPerPixel"/>) remainder into adjacent
	/// non-sealed same-kind host tiles with available room. Never deletes units; returns how many units moved.
	/// </summary>
	private int TryMergeSubPixelToSameKindNeighbor(int tx, int ty, byte kind, ref int amount)
	{
		if (kind == 0 || amount <= 0 || amount >= WorldScale.LiquidPerPixel || _world.Liquids == null)
			return 0;
		int moved = 0;
		for (int d = 0; d < 4 && amount > 0; d++) {
			int nx = tx + (d == 1 ? -1 : d == 2 ? 1 : 0);
			int ny = ty + (d == 0 ? -1 : d == 3 ? 1 : 0);
			if (!_world.InBounds(nx << WorldScale.TileBits, ny << WorldScale.TileBits))
				continue;
			if (_world.Liquids.Sealed(nx, ny) && !AllowsPassage(nx, ny, kind))
				continue;
			byte nk = _world.Liquids.LiquidAt(nx, ny, out byte na);
			if (nk != kind || na == 0 || na >= byte.MaxValue)
				continue;
			int room = HostLiquidTransfer.AvailableSubPixelRoom(_world, nx, ny, kind, na);
			if (room <= 0)
				continue;
			int give = Math.Min(amount, room);
			SetHostLiquid(nx, ny, kind, (byte)(na + give));
			amount -= give;
			moved += give;
		}
		return moved;
	}

	internal enum HostPlaceOutcome : byte { Blocked, Absorbed, Displaced, Clear }

	/// <summary>
	/// Resolves a lifted cell landing on a host-occupied pixel while preserving volume conservation and single ownership:
	/// same-kind cells keep climbing so shallow pools bulk-settle via <see cref="Exchange"/> (falling back to
	/// <see cref="TryAbsorbSameKindHostCell"/> only when climbing fails in deep or roofed pools); foreign non-fire cells
	/// debit one host cell (16 units) and relocate it to the pool's surface (or hand it back as a displaced cell when
	/// heavier in a sealed full tank).
	/// </summary>
	internal HostPlaceOutcome TryPlaceInHostLiquid(int x, int y, ushort cellMat,
		bool heavierThanHost, out ushort displacedHostMat, out bool sameKindHost)
	{
		displacedHostMat = 0;
		sameKindHost = false;
		if (_world.Liquids == null || _world.Rules == null || (_world.DisplayOnly && !_world.DisplayLiquid))
			return HostPlaceOutcome.Blocked;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (_world.Liquids.Sealed(tx, ty) && !(kind > 0 && AllowsPassage(tx, ty, kind)))
			return HostPlaceOutcome.Blocked;
		if (kind == 0 || amount == 0 || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0) {
			HostChanged(tx, ty);
			return HostPlaceOutcome.Clear;
		}
		ushort hm = _world.Rules.LiquidMaterial[kind];
		if (amount < WorldScale.LiquidPerPixel) {
			int rem = amount;
			if (TryMergeSubPixelToSameKindNeighbor(tx, ty, kind, ref rem) > 0)
				SetHostLiquid(tx, ty, rem > 0 ? kind : (byte)0, (byte)rem);
			return HostPlaceOutcome.Clear;
		}
		if (_world.Rules.LiquidKind[cellMat] == kind) {
			sameKindHost = true;
			return HostPlaceOutcome.Blocked;
		}
		if (_world.M.Kind[cellMat] == CellKind.Fire)
			return HostPlaceOutcome.Blocked;
		int left = amount - WorldScale.LiquidPerPixel;
		FollowColumn(tx, ty, left > 0 ? kind : (byte)0);
		_world.Liquids.SetLiquid(tx, ty, left > 0 ? kind : (byte)0, (byte)left);
		bool relocated = SettleIntoHost(tx, ty, kind, WorldScale.LiquidPerPixel, firstUp: 1, excludeTx: tx, excludeTy: ty) ||
			RaiseHostPool(tx, ty, kind, WorldScale.LiquidPerPixel, excludeTx: tx, excludeTy: ty);
		if (relocated) {
			if (_world.Liquids.LiquidAt(tx, ty, out byte remByte) == kind && remByte > 0 && remByte < WorldScale.LiquidPerPixel) {
				int rem = remByte;
				if (TryMergeSubPixelToSameKindNeighbor(tx, ty, kind, ref rem) > 0)
					_world.Liquids.SetLiquid(tx, ty, rem > 0 ? kind : (byte)0, (byte)rem);
			}
			HostChanged(tx, ty);
			Disturb(tx, ty);
			return HostPlaceOutcome.Clear;
		}
		if (heavierThanHost) {
			HostChanged(tx, ty);
			Disturb(tx, ty);
			displacedHostMat = hm;
			return HostPlaceOutcome.Displaced;
		}
		_world.Liquids.SetLiquid(tx, ty, kind, amount);
		FollowColumn(tx, ty, kind);
		return HostPlaceOutcome.Blocked;
	}

	/// <summary>
	/// Fallback when same-kind liquid cells cannot climb out of a deep (&gt;32-tile) or roofed/body-capped host pool:
	/// absorbs up to <paramref name="cellCount"/> cells (16 units each) in bulk batches into the connected pool without
	/// per-pixel SetLiquid churn. Returns how many cells were absorbed.
	/// </summary>
	internal int TryAbsorbSameKindHostCells(int tx, int ty, byte kind, int cellCount)
	{
		if (cellCount <= 0 || _world.Liquids == null || _world.Rules == null || (_world.DisplayOnly && !_world.DisplayLiquid))
			return 0;
		if (_world.Liquids.Sealed(tx, ty) && !AllowsPassage(tx, ty, kind))
			return 0;
		byte curKind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (curKind != kind || amount == 0 || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0)
			return 0;
		ushort hm = _world.Rules.LiquidMaterial[kind];
		int absorbed = 0;
		int remaining = cellCount;
		int directRoom = Room(tx, ty, amount, hm);
		if (directRoom >= WorldScale.LiquidPerPixel && OnlyLiquidIn(tx, ty, hm)) {
			int direct = Math.Min(remaining, directRoom / WorldScale.LiquidPerPixel);
			if (direct > 0) {
				SetHostLiquid(tx, ty, kind, (byte)(amount + direct * WorldScale.LiquidPerPixel));
				absorbed += direct;
				remaining -= direct;
			}
		}
		int maxChunk = Math.Min(remaining, 15);
		while (remaining > 0 && maxChunk > 0) {
			int chunk = Math.Min(remaining, maxChunk);
			int chunkAmount = chunk * WorldScale.LiquidPerPixel;
			if (SettleIntoHost(tx, ty, kind, chunkAmount, firstUp: 1) || RaiseHostPool(tx, ty, kind, chunkAmount)) {
				absorbed += chunk;
				remaining -= chunk;
				continue;
			}
			maxChunk = chunk >> 1;
		}
		return absorbed;
	}

	private static ulong BlockSolids(CellChunk c, int bx, int by)
	{
		ulong mask = 0;
		for (int row = 0; row < WorldScale.NoitaPixelsPerTile; row++)
			mask |= ((c.Solid[by + row] >> bx) & WorldScale.TileRowMask) << (row * WorldScale.NoitaPixelsPerTile);
		return mask;
	}

	/// <summary>The row of cells under a block (in its own chunk or the one below) is all external solid.</summary>
	private bool SupportedBelow(CellChunk c, int bx, int by)
	{
		int y = (c.CY << CellChunk.Bits) + by + WorldScale.NoitaPixelsPerTile, x0 = (c.CX << CellChunk.Bits) + bx;
		for (int x = x0; x < x0 + WorldScale.NoitaPixelsPerTile; x++)
			if (!_world.IsExternalSolid(x, y))
				return false;
		return true;
	}

	/// <summary>
	/// No solid in the tile's block, and no cells but <paramref name="own"/>'s (0: none at all); how many of those. Without
	/// a chunk there, no cells and the host's word on its solids: a crack's block whose chunk had been freed took the host's
	/// liquid as if it were open, and with its chunk back it took none, so the same water settled one way or the other by
	/// when the chunk came and went (2026-10-21).
	/// </summary>
	private bool BlockHoldsOnly(int tx, int ty, ushort own, out int ownCells, BarrelLiquidPlan plan = null)
	{
		if (plan != null && plan.TryReadRemainingBlock(tx, ty, own, out bool matches, out ownCells))
			return matches;
		ownCells = 0;
		CellChunk c = _world.GetChunk(tx * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits, ty * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits);
		if (c == null)
			return _world.Solids?.SolidCells(tx, ty) is not { } solid || solid == 0;
		int bx = tx * WorldScale.NoitaPixelsPerTile & CellChunk.Mask, by = ty * WorldScale.NoitaPixelsPerTile & CellChunk.Mask;
		return c.BlockHoldsOnly(CellChunk.BlockOf(bx, by), own, out ownCells);
	}

	private static bool BlockHasRoom(CellChunk c, int bx, int by)
	{
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++)
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++)
				if (c.Mat[y << CellChunk.Bits | x] == 0 && !c.IsSolidAt(x, y))
					return true;
		return false;
	}

	/// <summary>
	/// Hands <paramref name="amount"/> of a liquid to the host, lowest first: into the tiles of this liquid right below
	/// with room (a host pool's lower tiles), this tile, and when those are full the ones above, stopping at matter or a
	/// different liquid. All or nothing (false when there is not enough room).
	/// </summary>
	private bool SettleIntoHost(int tx, int ty, byte kind, int amount, int firstUp = 0, BarrelLiquidPlan plan = null,
		int excludeTx = int.MinValue, int excludeTy = int.MinValue)
	{
		const int reach = 16;
		Span<int> room = stackalloc int[2 * reach], dy = stackalloc int[2 * reach];
		int total = 0, tiles = 0;
		ushort own = kind < _world.Rules.LiquidMaterial.Length ? _world.Rules.LiquidMaterial[kind] : (ushort)0;
		// liquid falls: the same liquid's tiles below come first (a block resting on a pool that has room lower down
		// waited for room above it for good, its cells over the tile's own liquid: 2026-10-17)
		int below = 0;
		if (firstUp == 0)
			while (below < reach && !(tx == excludeTx && ty + below + 1 == excludeTy) &&
				ReadAmount(plan, tx, ty + below + 1, out byte b) == kind && b > 0 && !_world.Liquids.Sealed(tx, ty + below + 1) &&
				BlockHoldsOnly(tx, ty + below + 1, own, out _, plan))
				below++;
		for (int d = below; d >= 1 && total < amount; d--) {
			BlockHoldsOnly(tx, ty + d, own, out int cells, plan);
			ReadAmount(plan, tx, ty + d, out byte cur);
			int r = Math.Max(0, HostCapacity(tx, ty + d) - cur - cells * WorldScale.LiquidPerPixel);
			if (r == 0)
				continue;
			room[tiles] = r;
			dy[tiles++] = d;
			total += r;
		}
		for (int k = 0; k < reach && total < amount; k++) {
			int up = firstUp + k;
			int uy = ty - up;
			if (tx == excludeTx && uy == excludeTy)
				break;
			// other matter sits there: host liquid and cells must not overlap. The same liquid's cells may: they join it when
			// their block next changes (a layer of Noita water afloat on a pool goes in from below, 2026-10-16)
			int ownCells = 0;
			if (up > 0 && (_world.Liquids.Sealed(tx, uy) || !BlockHoldsOnly(tx, uy, own, out ownCells, plan)))
				break;
			byte have = ReadAmount(plan, tx, uy, out byte cur);
			if (have != 0 && have != kind && cur > 0)
				break; // a different liquid: Exchange lifts it and the two react
			// the tile's room less what its own cells of this liquid fill: a block full of Noita water over a host
			// pool at 159 has none (counted as room, it was filled over and over, 2026-10-16)
			room[tiles] = Math.Max(0, HostCapacity(tx, uy) - cur - ownCells * WorldScale.LiquidPerPixel);
			dy[tiles] = -up;
			total += room[tiles++];
		}
		if (total < amount)
			return false;
		for (int k = 0; k < tiles && amount > 0; k++) {
			if (room[k] == 0)
				continue;
			int add = Math.Min(room[k], amount);
			ReadAmount(plan, tx, ty + dy[k], out byte cur);
			Deposit(plan, tx, ty + dy[k], kind, (byte)(cur + add));
			amount -= add;
		}
		return true;
	}

	/// <summary>
	/// A resting block of a host liquid's cells, <paramref name="amount"/> of it, goes to the host (<see cref="SettleIntoHost"/>).
	/// A full block, 16 cells of 16 (256), is a unit more than an open tile holds (255): where no tile over or under it has
	/// room (it lies under a full tile of its pool, rock over that) its tile takes its free-pixel capacity and the excess goes in at
	/// the pool's surface (<see cref="RaiseHostPool"/>). Kept as cells there, a column of them stood in a lava pool for
	/// good, its pool full round it (2026-10-22). False, nothing changed, when neither has room.
	/// </summary>
	private bool SettleBlock(int tx, int ty, byte kind, int amount, BarrelLiquidPlan plan = null)
	{
		if (SettleIntoHost(tx, ty, kind, amount, plan: plan))
			return true;
		// only into a tile without the host's liquid: what the search for the surface finds can't be this tile then (its
		// block is full of the cells, the search starts beside it), so the capacity written here is all that comes to it
		int capacity = HostCapacity(tx, ty);
		if (capacity == 0 || amount <= capacity || ReadAmount(plan, tx, ty, out byte cur) != 0 && cur > 0 || !RaiseHostPool(tx, ty, kind, amount - capacity, plan))
			return false;
		Deposit(plan, tx, ty, kind, (byte)capacity);
		return true;
	}

	/// <summary>
	/// Liquid from under a full tile of a host pool of the same kind goes in at the pool's surface: up through its full
	/// tiles (as deep as <see cref="PoolReach"/>) to the first with room, then as <see cref="SettleIntoHost"/>.
	/// </summary>
	private bool RaiseHostPool(int tx, int ty, byte kind, int amount, BarrelLiquidPlan plan = null,
		int excludeTx = int.MinValue, int excludeTy = int.MinValue)
	{
		// the frame's search is spent: the liquid waits as it is for a later one (a sea poured into Terraria's ocean
		// searched it from every block at once, the server stalled for seconds: 2026-10-17)
		if (PoolWork >= PoolFrameWork)
			return false;
		for (int up = 1; up <= PoolReach; up++) {
			// the way up through a deep pool counts against the frame's search too
			if (PoolWork++ >= PoolFrameWork)
				return false;
			if (tx == excludeTx && ty - up == excludeTy)
				break;
			byte have = ReadAmount(plan, tx, ty - up, out byte cur);
			if (have == kind && cur == 255 && !_world.Liquids.Sealed(tx, ty - up) && BlockHoldsOnly(tx, ty - up, _world.Rules.LiquidMaterial[kind], out _, plan))
				continue;
			if (SettleIntoHost(tx, ty, kind, amount, up, plan, excludeTx, excludeTy))
				return true;
			break;
		}
		// no open surface straight up (a flooded cave under its rock, matter afloat on the surface): any tile of the same pool
		// with room, through its full tiles; only into this liquid's own tiles, never ground. A pool found full is not
		// searched again for a while (a sealed pocket of excess water stays cells)
		if (RecentlyFull(tx, ty))
			return false;
		var seen = _poolSeen; var queue = _poolQueue; var full = _poolTiles;
		seen.Begin(tx, ty); queue.Clear(); full.Clear(); seen.Add((tx, ty));
		queue.Enqueue((tx, ty));
		while (queue.Count > 0 && seen.Count < PoolSearch) {
			if (PoolWork >= PoolFrameWork)
				return false; // not searched through: neither found nor full
			var (x, y) = queue.Dequeue();
			full.Add((x, y));
			for (int d = 0; d < 4; d++) {
				int nx = x + (d == 0 ? -1 : d == 1 ? 1 : 0), ny = y + (d == 2 ? -1 : d == 3 ? 1 : 0);
				if ((nx == excludeTx && ny == excludeTy) || !seen.Add((nx, ny)))
					continue;
				PoolWork++;
				if (ReadAmount(plan, nx, ny, out byte cur) != kind || cur == 0 || _world.Liquids.Sealed(nx, ny))
					continue;
				if (!BlockHoldsOnly(nx, ny, _world.Rules.LiquidMaterial[kind], out int n, plan))
					continue;
				if (cur + n * WorldScale.LiquidPerPixel < 255 && SettleIntoHost(nx, ny, kind, amount, plan: plan, excludeTx: excludeTx, excludeTy: excludeTy))
					return true;
				// A tile with too little room may still lead to room elsewhere in the pool.
				if (!RecentlyFull(nx, ny))
					queue.Enqueue((nx, ny));
			}
		}
		if (excludeTx == int.MinValue) {
			if (_poolFull.Count + full.Count > PoolFullMemory)
				_poolFull.Clear();
			foreach (var t in full)
				_poolFull[t] = _world.Frame;
		}
		return false;
	}

	private bool RecentlyFull(int tx, int ty) => _poolFull.TryGetValue((tx, ty), out long when) && _world.Frame - when < PoolRetry;

	private readonly Dictionary<(int, int), long> _poolFull = new();
	private readonly PoolSearchVisits _poolSeen = new();
	private readonly Queue<(int x, int y)> _poolQueue = new();
	private readonly List<(int x, int y)> _poolTiles = new();

	/// <summary>Tiles host pool searches looked at this frame (<see cref="RaiseHostPool"/>), and the most they may.</summary>
	public int PoolWork { get; private set; }

	/// <summary>
	/// Tiles looked at this frame following pools' surfaces as they drain and level (<see cref="LowerHostPool"/>,
	/// <see cref="Spread"/>), and the most they may: a budget of their own, so a sea levelling doesn't starve the pools
	/// taking in their liquid's cells.
	/// </summary>
	public int SurfaceWork { get; private set; }

	/// <summary>
	/// The frame of each <see cref="SettleInterval"/> a chunk's blocks are checked on: a share of the chunks each frame, neighbours
	/// apart (all on one frame, a resting sea over Terraria's ocean took that frame tens of milliseconds: 2026-10-17).
	/// </summary>
	private static int SettlePhase(CellChunk c) => (int)((uint)(c.CX * 11 + c.CY * 7) % SettleInterval);

	/// <summary>
	/// Hands resting matter back to Terraria (fuse, don't replace): a block (one tile) quiet for <see cref="RestFrames"/>
	/// holding only one liquid-bound material becomes Terraria liquid; a full block of one tile-bound material
	/// becomes the Terraria tile. Burning or mixed blocks stay cells.
	/// </summary>
	internal void SettlePass()
	{
		int phase = (int)((ulong)_world.Frame % SettleInterval);
		List<CellChunk> bucket = _world.SettleBuckets[phase];
		if (bucket.Count == 0)
			return;
		_ordered.Clear();
		int keep = 0;
		for (int i = 0; i < bucket.Count; i++) {
			CellChunk c = bucket[i];
			if (c.ChunkRemoved)
				continue;
			bucket[keep++] = c;
			if (c.Population > 0 && (_world.Simulated == null || _world.Simulated(c.CX, c.CY)))
				_ordered.Add(c);
		}
		if (keep < bucket.Count)
			bucket.RemoveRange(keep, bucket.Count - keep);
		if (_ordered.Count == 0)
			return;
		_ordered.Sort(static (a, b) => a.CY != b.CY ? a.CY.CompareTo(b.CY) : a.CX.CompareTo(b.CX));
		BeginCompactionScope();
		try {
			for (int idx = 0; idx < _ordered.Count; idx++) {
				CellChunk c = _ordered[idx];
				for (int b = 0; b < CellChunk.TileCount; b++) {
					// the host's liquid may have flowed into resting matter on its own (Terraria water into a sleeping pile)
					if (_world.Liquids != null)
						Exchange(c, b);
					if (_world.Frame - c.BlockChanged[b] < RestFrames)
						continue;
					int bx = (b & CellChunk.TileSideMask) << WorldScale.TileBits, by = (b >> CellChunk.TileSideBits) << WorldScale.TileBits;
					ushort material = 0;
					int filled = 0;
					bool mixed = false;
					bool motionState = false, barrelSolid = false;
					for (int y = by; y < by + WorldScale.NoitaPixelsPerTile && !mixed; y++) {
						for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
							int i = y << CellChunk.Bits | x;
							ushort m = c.Mat[i];
							if (m == 0)
								continue;
							if ((c.Flags[i] & (CellChunk.Burning | CellChunk.EnemyMatter)) != 0 || material != 0 && material != m) {
								mixed = true;
								break;
							}
							material = m;
							barrelSolid |= c.BarrelGeneration(i) != 0;
							motionState |= (c.Flags[i] & CellChunk.Loose) != 0 ||
								(c.Flags[i] & CellChunk.Stuck) != 0 && !_world.M.Static[m];
							filled++;
						}
					}
					if (mixed || filled == 0)
						continue;
					using var cast = CellCastOrigin.EnterCell(c.BlockSources(bx, by));
					int tx = (c.CX << CellChunk.Bits) + bx >> WorldScale.TileBits, ty = (c.CY << CellChunk.Bits) + by >> WorldScale.TileBits;
					if (_world.Rules.LiquidKind[material] != 0) {
						byte kind = _world.Rules.LiquidKind[material];
						int amount = filled * WorldScale.LiquidPerPixel;
						if (barrelSolid) {
							if (_world.Liquids != null)
								SettleBarrelBlock(c, bx, by, tx, ty, kind, amount);
							continue;
						}
						if (_world.Liquids != null) {
							// all of it, 256 for a full block, over this tile and the ones above, or the unit its tile can't hold
							// at the pool's surface (clamped to 255, a unit was lost with every full block: 2026-10-16)
							if (!SettleBlock(tx, ty, kind, amount))
								continue;
						}
						else {
							// an event carries one tile's worth: a full block (256) puts 255 in its tile and the rest above, as
							// SettleIntoHost does
							_world.Events.Enqueue(new CellEvent(CellEventKind.SettleLiquid, tx, ty, kind, B: Math.Min(amount, 255)));
							if (amount > 255)
								_world.Events.Enqueue(new CellEvent(CellEventKind.SettleLiquid, tx, ty - 1, kind, B: amount - 255));
						}
						ClearBlock(c, bx, by);
						continue;
					}
					// a display copy places no tiles: the server's come with its snapshots
					// A host tile cannot retain a sticky cell's anchor or a static material's released motion.
					// Keep those cells as their owner; ordinary static stillness needs no extra motion state.
					if (barrelSolid || motionState || filled < CrystallizeCells || _world.DisplayOnly || !_world.Rules.TileBound[material] ||
						_world.M.Kind[material] is not (CellKind.Solid or CellKind.Powder))
						continue; // only full blocks: rounding a partly filled block up to a tile would mint matter
					// powders need a solid tile under them, or the host may drop the new tile through the loose matter below
					// (Terraria's falling sand): piles turn into tiles bottom-up
					if (_world.M.Kind[material] == CellKind.Powder && !SupportedBelow(c, bx, by))
						continue;
					if (_world.Tiles != null) {
						// The tile first: if it can't be placed, nothing changes. While the host places it, its solids refresh: its own
						// cells must not be evicted (they become the tile), so eviction is off for the call
						bool placed = _world.CrystallizeHostTile(tx, ty, material);
						if (!placed)
							continue;
						ClearBlock(c, bx, by);
						_world.RefreshSolids(tx * WorldScale.NoitaPixelsPerTile, ty * WorldScale.NoitaPixelsPerTile, tx * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask, ty * WorldScale.NoitaPixelsPerTile + WorldScale.TileMask);
						HostChanged(tx, ty);
						continue;
					}
					_world.Events.Enqueue(new CellEvent(CellEventKind.Crystallize, tx, ty, material));
					ClearBlock(c, bx, by);
				}
			}
		}
		finally {
			EndCompactionScope();
		}
	}

	/// <summary>
	/// Host liquid tiles that may flow out (point 3: Noita moves liquid, the host keeps what rests): disturbed by the
	/// host (a bucket, a pump, a mined tile beside a pool), found by <see cref="ScanForEdges"/>, or beside a tile
	/// whose level this world changed. Each is checked every frame while liquid flows out of it and for <see
	/// cref="EdgeLinger"/> checks after; outside the simulated chunks it waits, frozen, for a scan to find it again.
	/// With more of them than a frame's work (<see cref="FlowFrameWork"/>), each is checked every few frames.
	/// </summary>
	private readonly Dictionary<(int x, int y), int> _edges = new();
	private readonly List<(int x, int y)> _edgeList = new();
	/// <summary>Where in <see cref="_edgeList"/> the next frame's checks go on.</summary>
	private int _edgeNext;
	/// <summary>The first edge checked once a frame's <see cref="SurfaceFrameWork"/> was spent: the next round starts there.</summary>
	private (int x, int y)? _surfaceStarved;
	// Reused only by consecutive cell emissions from one FlowOut. Between them the only host write lowers a recorded
	// top, and the only matter write adds this same liquid. Emptying a top changes connectivity, so it ends the batch.
	private readonly List<(int x, int top)> _drainSurface = new(SurfaceSteps * 2 + 1);
	private int _drainX, _drainTop;
	private bool _flowing;
	private readonly Dictionary<int, (byte kind, int top, int bottom)> _flowColumns = new();

	/// <summary>Host liquid tiles being checked for flowing out.</summary>
	public int EdgeCount => _edges.Count;

	/// <summary>The host's liquid at tile (tx, ty) may have somewhere to go (it was placed, or the tiles round it changed).</summary>
	public void Disturb(int tx, int ty)
	{
		_edges[(tx, ty)] = EdgeLinger;
		HostChanged(tx, ty);
	}

	private void FlowPass()
	{
		if (_edges.Count == 0)
			return;
		// with more edges than a frame's work, a frame goes on from where the last one stopped. Started from the head each
		// frame, the edges listed last waited until all before them had lingered out: every write of the host's liquid lists
		// the tile and its neighbours again, and a lake's levelling kept the edge at its shore waiting for seconds while its
		// pool's inside was checked over and over (2026-10-21)
		if (_edgeNext >= _edgeList.Count) {
			_edgeList.Clear();
			_edgeList.AddRange(_edges.Keys);
			// by place, top row first: the same order on every copy of a world, whatever order its edges were found in
			_edgeList.Sort(static (a, b) => a.y != b.y ? a.y.CompareTo(b.y) : a.x.CompareTo(b.x));
			_edgeNext = 0;
			// the first edge the last round reached with the frame's surface work spent goes first: listed in the same order
			// every frame, the same first edges took that work (a deep pool's every cell walks its surface) and the ones
			// after them never had any, lava over Kolmi's opened ceiling hung there (2026-10-24)
			if (_surfaceStarved is { } first && _edgeList.IndexOf(first) is var at and > 0) {
				var head = _edgeList.GetRange(0, at);
				_edgeList.RemoveRange(0, at);
				_edgeList.AddRange(head);
			}
			_surfaceStarved = null;
		}
		int work = 0;
		for (; _edgeNext < _edgeList.Count; _edgeNext++) {
			var tile = _edgeList[_edgeNext];
			if (!_edges.TryGetValue(tile, out int left))
				continue;
			var (tx, ty) = tile;
			if (_world.Simulated != null && !_world.Simulated(tx << WorldScale.TileBits >> CellChunk.Bits, ty << WorldScale.TileBits >> CellChunk.Bits)) {
				_edges.Remove(tile);
				continue;
			}
			if (work++ >= FlowFrameWork)
				break; // the rest wait for the next frame, still listed
			int flowed = FlowOut(tx, ty);
			if (_surfaceStarved == null && SurfaceWork >= SurfaceFrameWork)
				_surfaceStarved = tile; // the work ran out on this one (or before it)
			if (flowed > 0)
				_edges[tile] = EdgeLinger;
			else if (left <= 1)
				_edges.Remove(tile);
			else
				_edges[tile] = left - 1;
		}
	}

	/// <summary>
	/// Liquid flows out of a host tile. Where a cell its liquid fills (<see cref="HostLiquid.Occupied"/>) has a free cell
	/// below or beside it in another tile, and the liquid would fall on from there, a cell of it comes out there and the
	/// pool's surface goes down by as much (<see cref="LowerHostPool"/>). Where it would rest, it rests as the host's at
	/// once (as a cell it wandered, back into the tile it came from as often as not, and out again): into the tile below
	/// all that fits; sideways under more of the pool into the tiles beside with room, at the surface to its lowest part
	/// near by (<see cref="Spread"/>), so the surface levels out and never flows back. A different liquid in the next tile: both lift into cells
	/// and meet as matter (Terraria's results where the fusion says so). Returns how much moved (cells, or 1 for a rest).
	/// </summary>
	private int FlowOut(int tx, int ty)
	{
		const ulong leftColumn = WorldScale.FullTileMask / WorldScale.TileRowMask;
		const ulong outlets = leftColumn | (leftColumn << WorldScale.TileMask) |
			(WorldScale.TileRowMask << (WorldScale.TileArea - WorldScale.NoitaPixelsPerTile));
		_drainSurface.Clear();
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (kind == 0 || amount == 0 || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0)
			return 0;
		ushort lm = _world.Rules.LiquidMaterial[kind];
		bool passageSource = kind > 0 && AllowsPassage(tx, ty, kind);
		if (!passageSource && _world.Liquids.Sealed(tx, ty))
			return 0;
		for (int d = 0; d < 4; d++) {
			int nx = tx + (d == 0 ? -1 : d == 1 ? 1 : 0), ny = ty + (d == 2 ? -1 : d == 3 ? 1 : 0);
			byte other = _world.Liquids.LiquidAt(nx, ny, out byte oa);
			if (other == 0 || other == kind || oa == 0 || other >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[other] == 0)
				continue;
			if (_world.Liquids.Sealed(nx, ny) && !AllowsPassage(nx, ny, other))
				continue;
			if (amount < WorldScale.LiquidPerPixel && oa < WorldScale.LiquidPerPixel)
				continue;
			int lifted = 0;
			if (amount >= WorldScale.LiquidPerPixel)
				lifted += LiftHostLiquid(tx, ty);
			if (oa >= WorldScale.LiquidPerPixel)
				lifted += LiftHostLiquid(nx, ny);
			if (lifted > 0)
				return 1;
		}
		// A scheduled visit to a wet edge is actual liquid work even if host levelling needs no volume write.
		FlowWorkers.Add((tx >> CellChunk.TileSideBits, ty >> CellChunk.TileSideBits));
		// less than a cell's worth over a free tile drips down into it (out of sight, or a cell hanging in the air)
		if (!passageSource && amount < WorldScale.LiquidPerPixel && !Supported(tx, ty, kind) && RestInto(tx, ty, tx, ty + 1, kind, lm, false))
			return 1;
		ulong occupied = HostLiquid.Occupied(TileSolids(tx, ty), amount) & outlets;
		int x0 = tx << WorldScale.TileBits, y0 = ty << WorldScale.TileBits, emitted = 0;
		CellChunk homeChunk = _world.GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits);
		bool restDown = false;
		while (occupied != 0) {
			// Only side columns and the bottom row reach another tile. Keep the descending pixel order.
			int bit = BitOperations.Log2(occupied);
			occupied ^= 1UL << bit;
			int x = x0 + (bit & WorldScale.TileMask), y = y0 + (bit >> WorldScale.TileBits);
			if (homeChunk != null && homeChunk.Population > 0 && homeChunk.ReadMaterial((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)) != 0)
				continue; // matter where the liquid sits: Exchange lifts it
			for (int d = 0; d < 3; d++) {
				int nx = x + (d == 1 ? -1 : d == 2 ? 1 : 0), ny = y + (d == 0 ? 1 : 0);
				int nextX = nx >> WorldScale.TileBits, nextY = ny >> WorldScale.TileBits;
				if (nextX == tx && nextY == ty) continue;
				bool passageTarget = kind > 0 && AllowsPassageTarget(tx, ty, nextX, nextY, kind, lm);
				if (passageSource || passageTarget) {
					if (!OpenForHostLiquid(nx, ny, passageTarget) ||
						_world.Liquids.LiquidAt(tx, ty, out byte leftLiquid) != kind || leftLiquid < WorldScale.LiquidPerPixel ||
						!PixelMasks.Has(HostLiquid.Occupied(TileSolids(tx, ty), leftLiquid), x & WorldScale.TileMask, y & WorldScale.TileMask) ||
						!_world.Set(nx, ny, lm, false, false)) continue;
					int remaining = leftLiquid - WorldScale.LiquidPerPixel;
					SetHostLiquid(tx, ty, remaining > 0 ? kind : (byte)0, (byte)remaining);
					emitted++;
					break;
				}
				if (!OpenForHostLiquid(nx, ny))
					continue;
				// it would rest there: below, the host's at once; beside, the tiles level out (below). Beside onto a tile held up
				// (a floor, or a full tile of it) it steps over at its level, not falls: as a cell it lay a film there that
				// levelling took back, and the next one came out, for good (2026-10-17, a puddle in the snow)
				bool supported = !OpenForHostLiquid(nx, ny + 1) ||
					_world.Liquids.LiquidAt(nx >> WorldScale.TileBits, ny >> WorldScale.TileBits, out byte fa) == kind && fa > 0 ||
					d != 0 && Supported(nx >> WorldScale.TileBits, ny >> WorldScale.TileBits, kind);
				if (supported && (d == 0 || !ShapedOutlet(nx, ny, d == 1 ? -1 : 1))) {
					restDown |= d == 0;
					continue;
				}
				// it falls on: a cell. Less than a cell's worth goes over into the tile it falls through, as the host's
				if (_world.Liquids.LiquidAt(tx, ty, out byte left) == kind && left < WorldScale.LiquidPerPixel) {
					if (RestInto(tx, ty, nx >> WorldScale.TileBits, ny >> WorldScale.TileBits, kind, lm, false, anywhere: true))
						return emitted + 1;
					continue;
				}
				if (!LowerHostPool(tx, ty, kind, WorldScale.LiquidPerPixel, fromHighest: true, reuseSurface: true))
					return emitted;
				_world.Set(nx, ny, lm, false, false);
				emitted++;
				break;
			}
		}
		if (passageSource) return emitted;
		// the tile below holding this liquid with room rests it too, though its cells look full (drawn whole, a top row
		// more than half filled hid the room left, and the liquid over it stayed where it was)
		if (!restDown && _world.Liquids.LiquidAt(tx, ty + 1, out byte under) == kind && under > 0 && BlockHoldsOnly(tx, ty + 1, lm, out int underCells) &&
			255 - under - underCells * WorldScale.LiquidPerPixel > 0)
			restDown = true;
		if (restDown && RestInto(tx, ty, tx, ty + 1, kind, lm, false))
			emitted++;
		// beside, an empty tile over a tile of this liquid with room: it runs across and down into it as the host's. The
		// free cells of that tile's top row may lie only under the empty tile, out of reach of this tile's cells, and a
		// dip under the surface stayed for good while the layer over it was spread to and fro (2026-10-22, a sea over craters)
		for (int side = -1; side <= 1; side += 2)
			if (emitted == 0 && _world.Liquids.LiquidAt(tx + side, ty, out byte sa) is var sk && (sk == 0 || sa == 0) && TileSolids(tx + side, ty) == 0
				&& !_world.Liquids.Sealed(tx + side, ty) && _world.Liquids.LiquidAt(tx + side, ty + 1, out byte da) == kind && da > 0
				&& RestInto(tx, ty, tx + side, ty + 1, kind, lm, false))
				emitted++;
		// sideways, tile by tile (the cells at the border of two part-filled tiles block each other as often as not): under
		// more of the pool, into the tiles beside with room; at the surface, to the lowest part of it near by
		if (_world.Liquids.LiquidAt(tx, ty - 1, out byte over) == kind && over > 0 && BlockHoldsOnly(tx, ty - 1, lm, out _)) {
			if (RestInto(tx, ty, tx - 1, ty, kind, lm, true))
				emitted++;
			if (RestInto(tx, ty, tx + 1, ty, kind, lm, true))
				emitted++;
		}
		else {
			int levelled = LevelLayer(tx, ty, kind);
			if (levelled < 0)
				levelled = TowardEdge(tx, ty, kind, lm, emitted);
			if (levelled >= 0)
				emitted += levelled;
			else {
				emitted += Spread(tx, ty, kind, lm, -1);
				emitted += Spread(tx, ty, kind, lm, 1);
			}
		}
		return emitted;
	}

	/// <summary>A side entry into a bitten tile can lead down a step even if the first pixel has a floor.</summary>
	private bool ShapedOutlet(int x, int y, int direction)
	{
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		ulong solid = TileSolids(tx, ty);
		if (solid == 0 || solid == WorldScale.FullTileMask) return false;
		const int side = WorldScale.NoitaPixelsPerTile;
		int left = tx << WorldScale.TileBits, first = direction > 0 ? 0 : side - 1;
		int bottom = (ty + 1) << WorldScale.TileBits;
		// Walk the corridor in the flow direction, including downward steps. OpenForHostLiquid also checks other matter,
		// occupied liquid, native sealed slopes and half-blocks. The adjacent tile must have room for a fall.
		int above = 1 << (x - left);
		for (int cy = y; cy < bottom && above != 0; cy++) {
			int reached = 0;
			bool beside = false;
			for (int column = first; (uint)column < side; column += direction) {
				int bit = 1 << column, cx = left + column;
				beside = (beside || (above & bit) != 0) && OpenForHostLiquid(cx, cy);
				if (!beside) continue;
				reached |= bit;
				if (cy + 1 == bottom && OpenForHostLiquid(cx, bottom)) return true;
				if ((uint)(column + direction) >= side && OpenForHostLiquid(cx + direction, cy) &&
					OpenForHostLiquid(cx + direction, cy + 1)) return true;
			}
			above = reached;
		}
		return false;
	}

	/// <summary>
	/// Liquid lying on a floor, or on full tiles of it, as a sheet (nothing above it, nor above the liquid beside it), runs
	/// to the nearest edge along its row (a tile it can't lie in: open below, or over a pool not yet full) within
	/// <see cref="SurfaceSteps"/> tiles: the whole tile's worth a tile nearer each frame, and beside the edge over it, where
	/// it falls on as cells. Less than two rows didn't spread
	/// over bare floor, and a film drawn in the middle of its tile never touched the edge beside it: water stayed on a
	/// shelf beside the hole it should have run into (2026-10-17). Returns 1 when some moved, 0 when it goes off the edge
	/// as cells already (<paramref name="emitted"/>) or the frame's search is spent, -1 when there is no edge near by.
	/// </summary>
	private int TowardEdge(int tx, int ty, byte kind, ushort lm, int emitted)
	{
		if (!Supported(tx, ty, kind) || _world.Liquids.LiquidAt(tx, ty - 1, out byte up) != 0 && up > 0)
			return -1;
		int near = int.MaxValue, dir = 0;
		for (int d = -1; d <= 1; d += 2)
			for (int step = 1; step <= SurfaceSteps && step < near; step++) {
				if (SurfaceWork++ >= SurfaceFrameWork)
					return 0;
				int nx = tx + d * step;
				ulong solid = TileSolids(nx, ty);
				if (solid != 0 && solid != WholeTile)
					SheetsStoppedAtShapedTiles++;
				if (solid != 0 || !OnlyLiquidIn(nx, ty, lm))
					break;
				byte k = _world.Liquids.LiquidAt(nx, ty, out byte a);
				if (k != 0 && a > 0 && k != kind || _world.Liquids.LiquidAt(nx, ty - 1, out byte above) != 0 && above > 0)
					break;
				if (Supported(nx, ty, kind))
					continue;
				if (!GoesDown(nx, ty, kind, lm))
					break; // held up by other matter: it lies as it is
				near = step;
				dir = d;
			}
		if (dir == 0)
			return -1;
		// a sheet, not a pool's bottom: liquid over any of it the other way means a pool, going down at its surface (its
		// bottom ran to the hole while the rows above still held water)
		for (int step = 1; step <= SurfaceSteps; step++) {
			if (SurfaceWork++ >= SurfaceFrameWork)
				return 0;
			int nx = tx - dir * step;
			if (TileSolids(nx, ty) != 0 || _world.Liquids.LiquidAt(nx, ty, out byte a) != kind || a == 0)
				break;
			if (_world.Liquids.LiquidAt(nx, ty - 1, out byte above) == kind && above > 0)
				return -1;
		}
		if (near == 1) {
			if (emitted > 0)
				return 0;
			// nothing of it touched the edge (a film in the middle of its tile): over the edge as the host's, falling on from there
			if (!RestInto(tx, ty, tx + dir, ty, kind, lm, false, anywhere: true))
				return 0;
			Disturb(tx + dir, ty);
			return 1;
		}
		_world.Liquids.LiquidAt(tx, ty, out byte amount);
		byte nk = _world.Liquids.LiquidAt(tx + dir, ty, out byte na);
		int have = nk == kind ? na : 0, move = Math.Min(amount, Room(tx + dir, ty, have, lm));
		if (move <= 0)
			return 0;
		SetHostLiquid(tx, ty, amount > move ? kind : (byte)0, (byte)(amount - move));
		SetHostLiquid(tx + dir, ty, kind, (byte)(have + move));
		Disturb(tx + dir, ty);
		return 1;
	}

	private const ulong WholeTile = WorldScale.TileArea == 64 ? ulong.MaxValue : (1UL << WorldScale.TileArea) - 1;

	/// <summary>
	/// Sheets that stopped at a tile only part solid (Noita ground, a bitten block) on the way to an edge (<see cref="TowardEdge"/>),
	/// counted for a one-time note: a film lying in such tiles stays, where Noita's cells would run on over the pixels.
	/// </summary>
	public int SheetsStoppedAtShapedTiles;

	/// <summary>The tiles of layers found level this frame (<see cref="LevelLayer"/>): each is levelled once a frame.</summary>
	private readonly HashSet<(int, int)> _levelled = new();
	/// <summary>
	/// The tiles of rows found this frame to be no such layer: every edge along a lava sea's broken surface walked the row
	/// back to where it stopped being a layer, up to <see cref="LayerReach"/> tiles each, and the frame's surface work went
	/// on that over Kolmi's opened ceiling (2026-10-28).
	/// </summary>
	private readonly HashSet<(int, int)> _notLayer = new();
	private long _levelledFrame = -1;

	/// <summary>
	/// The top layer of a pool, or liquid lying on a floor, levels out in whole rows of cells. Along the row of tile
	/// (tx, ty) from wall to wall, when each tile of it lies on the floor or on full tiles of the liquid, with nothing
	/// above, no matter in it and no other liquid, and there are at most <see cref="LayerReach"/> of them, its liquid is
	/// shared out as <see cref="LayerShares"/> says. Levelled by halves, neighbours ended a cell or two apart and the
	/// surface showed a row up here and down there all along (2026-10-17). Returns 1 when some moved, 0 when level, -1
	/// when the row is no such layer (it flows on: <see cref="Spread"/>).
	/// </summary>
	private int LevelLayer(int tx, int ty, byte kind)
	{
		if (_levelledFrame != _world.Frame) {
			_levelledFrame = _world.Frame;
			_levelled.Clear();
			_notLayer.Clear();
		}
		if (_levelled.Contains((tx, ty)))
			return 0;
		if (_notLayer.Contains((tx, ty)) || !InLayer(tx, ty, kind, out _))
			return -1;
		int left = tx, right = tx;
		int NotLayer()
		{
			for (int x = left; x <= right; x++)
				_notLayer.Add((x, ty));
			return -1;
		}
		for (bool wall = false; !wall;) {
			if (right - left + 1 > LayerReach)
				return NotLayer();
			if (SurfaceWork++ >= SurfaceFrameWork)
				return 0; // the frame's search is spent: as it is for now
			if (InLayer(left - 1, ty, kind, out wall))
				left--;
			else if (!wall)
				return NotLayer();
		}
		for (bool wall = false; !wall;) {
			if (right - left + 1 > LayerReach)
				return NotLayer();
			if (SurfaceWork++ >= SurfaceFrameWork)
				return 0;
			if (InLayer(right + 1, ty, kind, out wall))
				right++;
			else if (!wall)
				return NotLayer();
		}
		int n = right - left + 1, total = 0;
		Span<int> have = n <= 256 ? stackalloc int[n] : new int[n], want = n <= 256 ? stackalloc int[n] : new int[n];
		bool onLiquid = false;
		for (int i = 0; i < n; i++) {
			_world.Liquids.LiquidAt(left + i, ty, out byte a);
			have[i] = a;
			total += a;
			onLiquid |= !OnFloor(left + i, ty);
			_levelled.Add((left + i, ty));
		}
		LayerShares(have, want, total, onLiquid, left, ty);
		bool moved = false;
		for (int i = 0; i < n; i++)
			if (want[i] != have[i]) {
				SetHostLiquid(left + i, ty, want[i] > 0 ? kind : (byte)0, (byte)want[i]);
				moved = true;
			}
		return moved ? 1 : 0;
	}

	/// <summary>
	/// A layer's liquid shared out over its tiles (<see cref="LevelLayer"/>, tiles from <paramref name="left"/> on row
	/// <paramref name="ty"/>): the same whole rows in each. On a pool, or a floor it covers, the cells over lie scattered
	/// along the layer (<see cref="ScatterOver"/>). On a floor with too little to cover it (a puddle) the rows over lie
	/// side by side and less than a row at one end of them, where that moves the least liquid, so a puddle stays about where
	/// it fell; a part too small to count as a row beside a single row goes on top of it (counted as a row of its own, a
	/// lone part ran off and back for good: 2026-10-17). Either way a layer shared out is shared out the same again.
	/// </summary>
	public static void LayerShares(ReadOnlySpan<int> have, Span<int> want, int total, bool onLiquid, int left = 0, int ty = 0)
	{
		int n = have.Length, rows = Math.Min(3, total / (RowAmount * n)), under = rows * RowAmount;
		if (onLiquid || rows > 0) {
			ScatterOver(want, under, total - under * n, left, ty);
			return;
		}
		const int cap = RowAmount;
		int full = total / cap, part = total % cap;
		bool onTop = full > 0 && part > 0 && HostLiquid.Occupied(0, cap + part) == HostLiquid.Occupied(0, cap);
		int block = full + (part > 0 && !onTop ? 1 : 0), endAmount = part == 0 ? cap : onTop ? cap + part : part;
		// what each placement moves: every tile as an empty one, less what each tile of the block saves as a full one
		Span<int> saved = n < 256 ? stackalloc int[n + 1] : new int[n + 1];
		int plain = 0;
		for (int i = 0; i < n; i++) {
			plain += have[i];
			saved[i + 1] = saved[i] + have[i] - Math.Abs(cap - have[i]);
		}
		int best = int.MaxValue, bestStart = 0, bestEnd = 0;
		for (int start = 0; block > 0 && start + block <= n; start++)
			for (int side = 0; side < (part > 0 ? 2 : 1); side++) {
				int end = side == 0 ? start : start + block - 1;
				int moved = plain - (saved[start + block] - saved[start]) - Math.Abs(cap - have[end]) + Math.Abs(endAmount - have[end]);
				if (moved < best) {
					best = moved;
					bestStart = start;
					bestEnd = end;
				}
			}
		for (int i = 0; i < n; i++)
			want[i] = block > 0 && i == bestEnd ? endAmount : block > 0 && i >= bestStart && i < bestStart + block ? cap : 0;
	}

	/// <summary>
	/// The liquid over a layer's whole rows (<see cref="LayerShares"/>) as cells scattered along it: the columns of the
	/// layer that rank first by a hash of their place get a cell each, a tile at most a row of them; less than a cell goes
	/// with the tile holding least. Noita's last row of a pool lies so (measured 2026-10-19: 40 cells over a basin
	/// 101 wide lay in 23-32 runs, half on each side, moving all the time, never gathered at a wall). Depends on the
	/// layer's place and total alone, so a level layer shares out the same again and sleeps.
	/// </summary>
	private static void ScatterOver(Span<int> want, int under, int over, int left, int ty)
	{
		int n = want.Length, columns = n * WorldScale.NoitaPixelsPerTile;
		int perTile = Math.Min(WorldScale.NoitaPixelsPerTile, (255 - under) / WorldScale.LiquidPerPixel);
		int cells = Math.Min(over / WorldScale.LiquidPerPixel, perTile * n), rest = over - cells * WorldScale.LiquidPerPixel;
		want.Fill(under);
		Span<ulong> rank = columns <= 1024 ? stackalloc ulong[columns] : new ulong[columns];
		for (int j = 0; j < columns; j++)
			rank[j] = (ulong)CellWorld.Hash(left * WorldScale.NoitaPixelsPerTile + j, ty, 0x0C45) << 32 | (uint)j;
		rank.Sort();
		for (int k = 0; k < columns && cells > 0; k++) {
			int i = (int)(uint)rank[k] / WorldScale.NoitaPixelsPerTile;
			if (want[i] - under >= perTile * WorldScale.LiquidPerPixel)
				continue;
			want[i] += WorldScale.LiquidPerPixel;
			cells--;
		}
		// less than a cell: with the tile holding least, where it shows a cell at most (on a tile with a whole row over, a
		// column stood two cells above the rest)
		while (rest > 0) {
			int low = 0;
			for (int i = 1; i < n; i++)
				if (want[i] < want[low])
					low = i;
			int add = Math.Min(rest, 255 - want[low]);
			if (add <= 0)
				break;
			want[low] += add;
			rest -= add;
		}
	}

	/// <summary>
	/// Tile (tx, ty) is part of a layer of <paramref name="kind"/> (<see cref="LevelLayer"/>): no solid, no matter, nothing
	/// but that liquid in it and none above, on the floor or on a full tile of it. A wall ends the layer.
	/// </summary>
	private bool InLayer(int tx, int ty, byte kind, out bool wall)
	{
		ulong solid = TileSolids(tx, ty);
		wall = solid == WorldScale.FullTileMask || solid != 0 && _world.Liquids.Sealed(tx, ty);
		if (solid != 0)
			return false;
		byte k = _world.Liquids.LiquidAt(tx, ty, out byte a);
		if (k != 0 && a > 0 && k != kind || _world.Liquids.LiquidAt(tx, ty - 1, out byte up) != 0 && up > 0)
			return false;
		return BlockHoldsOnly(tx, ty, 0, out _) && Supported(tx, ty, kind);
	}

	/// <summary>
	/// The surface of a pool levels out: from the top tile (tx, ty), along its row one way, up to
	/// <see cref="SurfaceSteps"/> tiles, each column's surface (up its column of the liquid, or down onto the liquid or
	/// the floor below an empty tile) until a wall, another liquid, other matter or a drop, to the lowest of them; when that
	/// is a cell's worth lower or more, half the difference goes there at once, taken from the highest part of the surface
	/// near by (<see cref="SurfaceAbove"/>), so a pool's bottom row stays full while water lies above it anywhere: taken from
	/// the tile itself, the bottom tiles bare between the last lumps of a draining pool ran into the tile over the hole
	/// while the lumps still stood (2026-10-19). Liquid moved a tile at a time levelled a wide pool like heat spreads: a
	/// lava sea over two craters wrote 470 tiles a frame for 90 seconds, and a slope of less than a cell a tile added up
	/// over the width (2026-10-17). Returns 1 when some moved.
	/// </summary>
	private int Spread(int tx, int ty, byte kind, ushort lm, int dir)
	{
		_world.Liquids.LiquidAt(tx, ty, out byte amount);
		// less than a row on the floor is a film: it joins the liquid beside it rather than lying a cell to a tile (a spilt
		// tile of lava lay over the floor as a dotted line, 2026-10-17). On a pool it is the pool's top, levelled as such
		if (amount < RowAmount && OnFloor(tx, ty) && _world.Liquids.LiquidAt(tx + dir, ty, out byte na0) == kind && na0 >= amount && !_world.Liquids.Sealed(tx + dir, ty) && BlockHoldsOnly(tx + dir, ty, lm, out _) &&
			ColumnTop(tx + dir, ty, kind) == ty && Room(tx + dir, ty, na0, lm) >= amount) {
			SetHostLiquid(tx + dir, ty, kind, (byte)(na0 + amount));
			SetHostLiquid(tx, ty, 0, 0);
			Disturb(tx + dir, ty);
			return 1;
		}
		long start = -(long)ty * 256 + amount, best = start;
		int bx = 0, brow = 0;
		for (int step = 1; step <= SurfaceSteps && SurfaceWork < SurfaceFrameWork; step++) {
			SurfaceWork++;
			int nx = tx + dir * step;
			if (TileSolids(nx, ty) == WorldScale.FullTileMask || _world.Liquids.Sealed(nx, ty) || !OnlyLiquidIn(nx, ty, lm))
				break;
			byte k = _world.Liquids.LiquidAt(nx, ty, out byte na);
			if (k != 0 && na > 0 && k != kind)
				break; // another liquid: they meet as matter
			int r;
			long level;
			if (k == kind && na > 0) {
				r = ColumnTop(nx, ty, kind);
				_world.Liquids.LiquidAt(nx, r, out byte nt);
				level = -(long)r * 256 + nt;
			}
			else {
				// down through the empty tiles to the liquid or the floor (a few tiles; deeper is a drop the liquid falls into)
				r = ty;
				level = long.MinValue;
				for (int down = 0; down < 4; down++) {
					if (_world.Liquids.Sealed(nx, r + 1)) {
						// on a block: a floor
						level = amount >= 2 * RowAmount ? -(long)r * 256 : long.MinValue;
						break;
					}
					if (_world.Liquids.LiquidAt(nx, r + 1, out byte nb) == kind && nb > 0 && nb < 255 && BlockHoldsOnly(nx, r + 1, lm, out _)) {
						r++;
						level = -(long)r * 256 + nb;
						break;
					}
					if (Supported(nx, r, kind)) {
						// onto bare floor only what leaves both a row deep or more: liquid spreads as a layer, not a cell a tile
						level = amount >= 2 * RowAmount || !OnFloor(nx, r) ? -(long)r * 256 : long.MinValue;
						break;
					}
					if (TileSolids(nx, r + 1) == WorldScale.FullTileMask || !OnlyLiquidIn(nx, r + 1, lm) || _world.Liquids.LiquidAt(nx, r + 1, out byte nk) != 0 && nk > 0)
						break;
					r++;
				}
				if (level == long.MinValue)
					break; // a drop: the liquid falls there as cells
			}
			if (level < best) {
				best = level;
				bx = nx;
				brow = r;
			}
		}
		if (start - best < WorldScale.LiquidPerPixel)
			return 0;
		_world.Liquids.LiquidAt(bx, brow, out byte fa);
		int move = (int)Math.Min(Math.Min((start - best) / 2, Room(bx, brow, fa, lm)), amount);
		if (move <= 0 || !LowerHostPool(tx, ty, kind, move, fromHighest: true))
			return 0;
		fa = _world.Liquids.LiquidAt(bx, brow, out byte now) == kind ? now : (byte)0;
		SetHostLiquid(bx, brow, kind, (byte)(fa + move));
		Disturb(bx, brow);
		return 1;
	}

	/// <summary>
	/// Host liquid from tile (tx, ty) rests in tile (fx, fy) as the host's: below, all that fits; beside, half the
	/// difference when that is a cell's worth or more (a pool's column above the source counting as a tile more). Not into
	/// a tile with other matter or another liquid. True when some moved.
	/// </summary>
	private bool RestInto(int tx, int ty, int fx, int fy, byte kind, ushort lm, bool beside, bool anywhere = false)
	{
		byte fk = _world.Liquids.LiquidAt(fx, fy, out byte fa);
		if (fk != 0 && fa > 0 && fk != kind || TileSolids(fx, fy) == WorldScale.FullTileMask || _world.Liquids.Sealed(fx, fy) || !OnlyLiquidIn(fx, fy, lm))
			return false;
		// beside, only onto something that holds it up: over a drop it falls on as cells
		if (beside && !anywhere && !Supported(fx, fy, kind))
			return false;
		if (fk != kind)
			fa = 0;
		_world.Liquids.LiquidAt(tx, ty, out byte amount);
		int move;
		if (beside) {
			int level = amount + (_world.Liquids.LiquidAt(tx, ty - 1, out byte up) == kind && up > 0 && BlockHoldsOnly(tx, ty - 1, lm, out _) ? 256 : 0);
			if (level - fa < WorldScale.LiquidPerPixel)
				return false;
			move = Math.Min((level - fa) / 2, Room(fx, fy, fa, lm));
		}
		else
			move = Math.Min(amount + (_world.Liquids.LiquidAt(tx, ty - 1, out byte up) == kind && up > 0 ? 256 : 0), Room(fx, fy, fa, lm));
		if (move <= 0 || !LowerHostPool(tx, ty, kind, move))
			return false;
		// read again: below, the pool's column may reach into the tile it rests in, and some may have come from there
		// (written back as it was, that much was made: 2026-10-17)
		fa = _world.Liquids.LiquidAt(fx, fy, out byte now) == kind ? now : (byte)0;
		SetHostLiquid(fx, fy, kind, (byte)(fa + move));
		return true;
	}

	/// <summary>
	/// Liquid in tile (tx, ty) goes on down: the tile below isn't all solid, holds no other matter, and has room for more of
	/// this liquid, its host's amount and the liquid's own cells in its block counted (<see cref="Room"/>). A block full of
	/// the liquid's cells is no drop: taken for one, the tile over it was the edge of the sheet beside it, the sheet run
	/// towards it a tile a frame while the tile itself took nothing, and levelled back (<see cref="Spread"/>) as often, for
	/// good (a lava pool over a column of its own cells after blasts, 2026-10-22). A tile part solid takes it only as cells,
	/// through a free cell of its top row that its own liquid doesn't fill: the host's liquid rests into no such tile, and
	/// one whose free cells its liquid filled was the edge of every sheet beside it, filled from the sheet each frame and
	/// levelled back into it each frame, for minutes (a cave's top row under a lake, 2026-10-21).
	/// </summary>
	private bool GoesDown(int tx, int ty, byte kind, ushort lm)
	{
		ulong solid = TileSolids(tx, ty + 1);
		if (solid == WorldScale.FullTileMask || _world.Liquids.Sealed(tx, ty + 1) || !OnlyLiquidIn(tx, ty + 1, lm))
			return false;
		byte k = _world.Liquids.LiquidAt(tx, ty + 1, out byte b);
		if (k != 0 && b > 0 && k != kind)
			return false;
		if (solid == 0)
			return Room(tx, ty + 1, k == kind ? b : 0, lm) > 0;
		int x0 = tx << WorldScale.TileBits, y = (ty + 1) << WorldScale.TileBits;
		for (int x = x0; x < x0 + WorldScale.NoitaPixelsPerTile; x++)
			if (OpenForHostLiquid(x, y))
				return true;
		return false;
	}

	/// <summary>Tile (tx, ty) stands on a floor: the tile below is solid across its top row.</summary>
	private bool OnFloor(int tx, int ty)
	{
		const ulong topRow = (1UL << WorldScale.NoitaPixelsPerTile) - 1;
		return (TileSolids(tx, ty + 1) & topRow) == topRow || _world.Liquids.Sealed(tx, ty + 1);
	}

	/// <summary>Liquid in tile (tx, ty) is held up: the tile below is solid across its top row, full of the same liquid,
	/// or stably blocked across its top row by a denser, non-reactive foreign pixel liquid.</summary>
	private bool Supported(int tx, int ty, byte kind)
	{
		const ulong topRow = (1UL << WorldScale.NoitaPixelsPerTile) - 1;
		if ((TileSolids(tx, ty + 1) & topRow) == topRow || _world.Liquids.Sealed(tx, ty + 1))
			return true;
		if (_world.Liquids.LiquidAt(tx, ty + 1, out byte b) == kind && b > 255 - WorldScale.LiquidPerPixel)
			return true;
		return TopRowBlockedByForeignLiquid(tx, ty, kind);
	}

	private bool IsBlockingForeignLiquid(ushort m, byte hostKind, ushort hostMat)
	{
		if (m == 0 || m == hostMat || _world.M.Kind[m] != CellKind.Liquid)
			return false;
		if (_world.Rules != null) {
			if (_world.Rules.LiquidKind[m] == hostKind)
				return false;
			if (hostMat != 0 && (_world.M.Density[hostMat] > _world.M.Density[m] || _world.Rules.Reacts(hostMat, m)))
				return false;
		}
		return true;
	}

	private bool TopRowBlockedByForeignLiquid(int tx, int ty, byte kind)
	{
		int x0 = tx << WorldScale.TileBits, y = (ty + 1) << WorldScale.TileBits;
		if (!_world.InBounds(x0, y))
			return true;
		CellChunk c = _world.GetChunk(x0 >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || c.Population == 0)
			return false;
		int lx0 = x0 & CellChunk.Mask, ly = y & CellChunk.Mask;
		int block = CellChunk.BlockOf(lx0, ly);
		ushort lm = _world.Rules != null && kind < _world.Rules.LiquidMaterial.Length ? _world.Rules.LiquidMaterial[kind] : (ushort)0;
		if (c.TryPeekPoolSummary(block, out ushort pMat, out int pCount) && pCount != 255) {
			if (pCount == 0)
				return false;
			if (pCount == WorldScale.TileArea)
				return IsBlockingForeignLiquid(pMat, kind, lm);
			if (!IsBlockingForeignLiquid(pMat, kind, lm))
				return false;
		}
		int row = ly << CellChunk.Bits;
		bool recompact = false;
		try {
			ReadOnlySpan<ushort> mat = ReadMaterialsForInspect(c, out recompact);
			if (mat.IsEmpty)
				return false;
			if (c.EnsurePoolSummary(block, out ushort uMat, out int uCount)) {
				if (uCount == 0)
					return false;
				if (uCount == WorldScale.TileArea)
					return IsBlockingForeignLiquid(uMat, kind, lm);
				if (!IsBlockingForeignLiquid(uMat, kind, lm))
					return false;
			}
			bool anyForeignLiquid = false;
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int lx = lx0 + dx;
				if (c.IsSolidAt(lx, ly))
					continue;
				if (!IsBlockingForeignLiquid(mat[row | lx], kind, lm))
					return false;
				anyForeignLiquid = true;
			}
			return anyForeignLiquid;
		}
		finally {
			if (recompact) c.CompactCells();
		}
	}

	private bool SideColumnBlockedByForeignLiquid(int tx, int ty, int side, byte kind)
	{
		int nx = tx + side;
		int x0 = nx << WorldScale.TileBits, y0 = ty << WorldScale.TileBits;
		int colX = side > 0 ? x0 : x0 + WorldScale.TileMask;
		if (!_world.InBounds(colX, y0))
			return true;
		CellChunk c = _world.GetChunk(colX >> CellChunk.Bits, y0 >> CellChunk.Bits);
		if (c == null || c.Population == 0)
			return false;
		int lx = colX & CellChunk.Mask, ly0 = y0 & CellChunk.Mask;
		int block = CellChunk.BlockOf(lx, ly0);
		ushort lm = _world.Rules != null && kind < _world.Rules.LiquidMaterial.Length ? _world.Rules.LiquidMaterial[kind] : (ushort)0;
		if (c.TryPeekPoolSummary(block, out ushort pMat, out int pCount) && pCount != 255) {
			if (pCount == 0)
				return false;
			if (pCount == WorldScale.TileArea)
				return IsBlockingForeignLiquid(pMat, kind, lm);
			if (!IsBlockingForeignLiquid(pMat, kind, lm))
				return false;
		}
		bool recompact = false;
		try {
			ReadOnlySpan<ushort> mat = ReadMaterialsForInspect(c, out recompact);
			if (mat.IsEmpty)
				return false;
			if (c.EnsurePoolSummary(block, out ushort uMat, out int uCount)) {
				if (uCount == 0)
					return false;
				if (uCount == WorldScale.TileArea)
					return IsBlockingForeignLiquid(uMat, kind, lm);
				if (!IsBlockingForeignLiquid(uMat, kind, lm))
					return false;
			}
			bool anyForeignLiquid = false;
			for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++) {
				int ly = ly0 + dy;
				if (c.IsSolidAt(lx, ly))
					continue;
				if (!IsBlockingForeignLiquid(mat[ly << CellChunk.Bits | lx], kind, lm))
					return false;
				anyForeignLiquid = true;
			}
			return anyForeignLiquid;
		}
		finally {
			if (recompact) c.CompactCells();
		}
	}

	/// <summary>
	/// Host storage in Noita ground or a bitten tile cannot exceed its free pixels. Sealed Terraria blocks retain
	/// their native liquid storage; an open tile retains the native 255-unit cap.
	/// </summary>
	private int HostCapacity(int tx, int ty) => _world.Liquids.Sealed(tx, ty) ? 255 : Math.Min(255,
		(WorldScale.TileArea - System.Numerics.BitOperations.PopCount(TileSolids(tx, ty))) * WorldScale.LiquidPerPixel);

	/// <summary>
	/// Room for more of the host's liquid in tile (tx, ty), holding <paramref name="amount"/>: its capacity less a cell's worth for
	/// each cell of the liquid already in its block (filled over them, a crater's tiles held a full tile's worth and the
	/// cells besides, and the cells went on looking for room: 2026-10-17).
	/// </summary>
	private int Room(int tx, int ty, int amount, ushort liquid)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits, own = 0;
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c != null && c.Population > 0) {
			int bx = x & CellChunk.Mask, by = y & CellChunk.Mask;
			int block = CellChunk.BlockOf(bx, by);
			if (c.EnsurePoolSummary(block, out ushort mat, out int cnt)) {
				if (cnt > 0 && mat == liquid) own = cnt;
			}
			else {
				for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++)
					for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++)
						if (c.ReadMaterial(ly << CellChunk.Bits | lx) == liquid)
							own++;
			}
		}
		return Math.Max(0, HostCapacity(tx, ty) - amount - own * WorldScale.LiquidPerPixel);
	}

	/// <summary>No cells in tile (tx, ty)'s block but <paramref name="liquid"/>'s.</summary>
	private bool OnlyLiquidIn(int tx, int ty, ushort liquid)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits;
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || c.Population == 0)
			return true;
		int bx = x & CellChunk.Mask, by = y & CellChunk.Mask;
		int block = CellChunk.BlockOf(bx, by);
		if (c.EnsurePoolSummary(block, out ushort mat, out int cnt))
			return cnt == 0 || mat == liquid;
		for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++)
			for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++) {
				ushort m = c.ReadMaterial(ly << CellChunk.Bits | lx);
				if (m != 0 && m != liquid)
					return false;
			}
		return true;
	}

	/// <summary>A cell liquid may flow into: in the world, not solid, no matter, not where its tile's own host liquid sits.</summary>
	private bool OpenForHostLiquid(int x, int y, bool waterPassage = false)
	{
		if (!_world.InBounds(x, y))
			return false;
		// no chunk made for the asking: one made and freed again over and over woke for nothing
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits, bit = (y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask);
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		ulong solid = TileSolids(tx, ty);
		if ((solid >> bit & 1) != 0 || c != null && c.Population > 0 && c.ReadMaterial((y & CellChunk.Mask) << CellChunk.Bits | x & CellChunk.Mask) != 0 ||
			!waterPassage && _world.Liquids.Sealed(tx, ty))
			return false;
		if (_world.Liquids.LiquidAt(tx, ty, out byte a) == 0 || a == 0)
			return true;
		return (HostLiquid.Occupied(solid, a) >> bit & 1) == 0;
	}

	/// <summary>
	/// Takes <paramref name="amount"/> of a liquid from the pool tile (tx, ty) is in, at its surface: from the top of its
	/// column of that liquid (up to <see cref="PoolReach"/> tiles) downwards. With <paramref name="fromHighest"/>, from the
	/// highest part of the surface near it instead (<see cref="SurfaceAbove"/>): a pool draining through a hole goes down
	/// level, as Noita's does, where taking it from the column over the hole left a dip that spread a tile at a time
	/// (a lava sea over two blast craters took 90 seconds to level, writing 470 tiles a frame: 2026-10-17). All or
	/// nothing. The tiles beside the ones that went down may flow into them now.
	/// </summary>
	private bool LowerHostPool(int tx, int ty, byte kind, int amount, bool fromHighest = false, bool reuseSurface = false)
	{
		if (SurfaceWork >= SurfaceFrameWork)
			return false;
		int top;
		if (reuseSurface && _drainSurface.Count > 0)
			(tx, top) = HighestDrainSurface();
		else {
			top = ColumnTop(tx, ty, kind);
			if (fromHighest)
				(tx, top) = SurfaceAbove(tx, top, kind, reuseSurface);
			if (fromHighest && SurfaceWork >= SurfaceFrameWork) {
				_drainSurface.Clear();
				return false; // the search was cut short: what it found may be lower than the surface's highest part
			}
		}
		int have = 0;
		for (int y = top; have < amount && y - top <= PoolReach; y++) {
			if (_world.Liquids.LiquidAt(tx, y, out byte a) != kind || a == 0 || _world.Liquids.Sealed(tx, y))
				break;
			have += a;
		}
		if (have < amount)
			return false;
		// the column's cached top (ColumnTop) follows the liquid taken from it, rather than being walked again
		int cachedBottom = _flowing && _flowColumns.TryGetValue(tx, out var column) && column.kind == kind && column.top == top ? column.bottom : int.MinValue;
		for (int y = top; amount > 0; y++) {
			_world.Liquids.LiquidAt(tx, y, out byte a);
			int take = Math.Min(a, amount);
			if (take == 0)
				continue;
			SetHostLiquid(tx, y, a > take ? kind : (byte)0, (byte)(a - take));
			if (a == take)
				_drainSurface.Clear();
			amount -= take;
			for (int side = -1; side <= 1; side += 2)
				if (_world.Liquids.LiquidAt(tx + side, y, out byte s) != 0 && s > 0)
					Disturb(tx + side, y);
		}
		if (cachedBottom != int.MinValue) {
			int newTop = top;
			while (newTop <= cachedBottom && (_world.Liquids.LiquidAt(tx, newTop, out byte left) != kind || left == 0))
				newTop++;
			if (newTop <= cachedBottom)
				_flowColumns[tx] = (kind, newTop, cachedBottom);
		}
		return true;
	}

	/// <summary>
	/// The cached column of x <paramref name="tx"/> (<see cref="ColumnTop"/>) after tile (tx, ty) comes to hold
	/// <paramref name="kind"/> (0: none). A write elsewhere than its top, or just above it, keeps the part above it;
	/// dropping the whole column made every column a levelled sea's top row went through be walked again, up to
	/// <see cref="PoolReach"/> tiles each, and that walk took a third of a frame's surface work over Kolmi's opened
	/// ceiling (2026-10-28).
	/// </summary>
	private void FollowColumn(int tx, int ty, byte kind)
	{
		if (!_flowColumns.TryGetValue(tx, out var column) || ty < column.top - 1 || ty > column.bottom)
			return;
		if (ty == column.top - 1) {
			if (kind == column.kind)
				_flowColumns.Remove(tx); // the column may reach higher now
		}
		else if (kind == column.kind)
			return; // still part of it
		else if (ty > column.top)
			_flowColumns[tx] = (column.kind, column.top, ty - 1);
		else if (ty < column.bottom)
			_flowColumns[tx] = (column.kind, ty + 1, column.bottom);
		else
			_flowColumns.Remove(tx);
	}

	/// <summary>The top tile of the column of <paramref name="kind"/> that tile (tx, ty) is in (up to <see cref="PoolReach"/> tiles).</summary>
	private int ColumnTop(int tx, int ty, byte kind)
	{
		// Only the flow pass reuses columns. Host writes and emitted matter invalidate their column; the cache is
		// discarded before cells move. A reach-limited walk has not found a top and must never seed this cache.
		if (_flowing && _flowColumns.TryGetValue(tx, out var column) && column.kind == kind && ty >= column.top && ty <= column.bottom) {
			SurfaceWork++;
			return column.top;
		}
		// below the cached part of the column: up to its bottom, then its top
		var (cachedTop, cachedBottom) = _flowing && _flowColumns.TryGetValue(tx, out column) && column.kind == kind && ty > column.bottom ? (column.top, column.bottom) : (0, int.MinValue);
		int top = ty;
		while (ty - top < PoolReach) {
			SurfaceWork++;
			if (_world.Liquids.LiquidAt(tx, top - 1, out byte above) != kind || above == 0 || _world.Liquids.Sealed(tx, top - 1) || !BlockHoldsOnly(tx, top - 1, _world.Rules.LiquidMaterial[kind], out _))
				break;
			top--;
			if (top == cachedBottom) {
				_flowColumns[tx] = (kind, cachedTop, ty);
				return cachedTop;
			}
		}
		if (_flowing && ty - top < PoolReach)
			_flowColumns[tx] = (kind, top, ty);
		return top;
	}

	/// <summary>
	/// The highest part of the pool's surface near the column whose top is (tx, top): the columns of the pool through
	/// that row, up to <see cref="SurfaceSteps"/> each way, the highest top (a tile higher, or more liquid in the top
	/// tile); among level ones one picked by the frame, so a level pool goes down all over. Climbing from column to
	/// higher column stopped at the first rise past a dip: a draining pool took the last of it from its bottom row beside
	/// the hole while the rows above it still stood further along (2026-10-17).
	/// </summary>
	private (int x, int top) SurfaceAbove(int tx, int top, byte kind, bool remember = false)
	{
		if (remember) {
			_drainSurface.Clear();
			_drainX = tx;
			_drainTop = top;
			_drainSurface.Add((tx, top));
		}
		_world.Liquids.LiquidAt(tx, top, out byte a);
		int row = top, bestX = tx, bestTop = top, ties = 1;
		long best = -(long)top * 256 + a;
		uint pick = CellWorld.Hash(tx, top, (int)_world.Frame);
		for (int d = -1; d <= 1; d += 2)
			for (int step = 1; step <= SurfaceSteps && SurfaceWork < SurfaceFrameWork; step++) {
				int nx = tx + d * step;
				SurfaceWork++;
				if (_world.Liquids.LiquidAt(nx, row, out byte n) != kind || n == 0 || _world.Liquids.Sealed(nx, row))
					break;
				int nTop = ColumnTop(nx, row, kind);
				if (remember)
					_drainSurface.Add((nx, nTop));
				_world.Liquids.LiquidAt(nx, nTop, out byte nt);
				long l = -(long)nTop * 256 + nt;
				if (l > best) {
					best = l;
					bestX = nx;
					bestTop = nTop;
					ties = 1;
				}
				else if (l == best && (pick = pick * 1664525 + 1013904223) % (uint)++ties == 0) {
					bestX = nx;
					bestTop = nTop;
				}
			}
		return (bestX, bestTop);
	}

	/// <summary>
	/// The same highest-column choice as SurfaceAbove, with current amounts and its original tie order. No column is
	/// walked again while all the recorded tops still contain liquid: lowering those tops cannot change the scan's
	/// connected row or expose a new column. The next FlowOut (or an emptied top) starts a fresh scan.
	/// </summary>
	private (int x, int top) HighestDrainSurface()
	{
		var bestTile = _drainSurface[0];
		long best = long.MinValue;
		int ties = 0;
		uint pick = CellWorld.Hash(_drainX, _drainTop, (int)_world.Frame);
		foreach (var tile in _drainSurface) {
			_world.Liquids.LiquidAt(tile.x, tile.top, out byte amount);
			long level = -(long)tile.top * 256 + amount;
			if (level > best) {
				best = level;
				bestTile = tile;
				ties = 1;
			}
			else if (level == best && (pick = pick * 1664525 + 1013904223) % (uint)++ties == 0)
				bestTile = tile;
		}
		return bestTile;
	}

	/// <summary>A host tile's liquid becomes cells where it sits (<see cref="HostLiquid.Occupied"/>); what finds no free cell stays.</summary>
	private int LiftHostLiquid(int tx, int ty)
	{
		byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
		if (kind == 0 || amount < WorldScale.LiquidPerPixel || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0)
			return 0;
		ushort lm = _world.Rules.LiquidMaterial[kind];
		ulong occupied = HostLiquid.Occupied(TileSolids(tx, ty), amount);
		int amt = amount, lifted = 0;
		for (int bit = WorldScale.TileArea - 1; bit >= 0 && amt >= WorldScale.LiquidPerPixel; bit--) {
			if ((occupied >> bit & 1) == 0)
				continue;
			int x = (tx << WorldScale.TileBits) + (bit & WorldScale.TileMask), y = (ty << WorldScale.TileBits) + (bit >> WorldScale.TileBits);
			if (_world.Get(x, y) == 0 && _world.Set(x, y, lm, false, false)) {
				amt -= WorldScale.LiquidPerPixel;
				lifted++;
			}
		}
		if (amt > 0 && amt < WorldScale.LiquidPerPixel)
			TryMergeSubPixelToSameKindNeighbor(tx, ty, kind, ref amt);
		if (amt != amount)
			SetHostLiquid(tx, ty, amt > 0 ? kind : (byte)0, (byte)amt);
		return lifted;
	}

	/// <summary>Which of tile (tx, ty)'s native cells are solid: its chunk's walls, the host's word without one, else a new chunk's.</summary>
	internal ulong TileSolids(int tx, int ty)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits;
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null && _world.Solids != null) {
			if (_flowing) {
				int slot = (((tx * 73856093) ^ (ty * 19349663)) & 0x7fffffff) & (_flowTileSolids.Length - 1);
				ref CachedTileSolid cached = ref _flowTileSolids[slot];
				if (cached.Pass == _flowTileSolidPass && cached.TX == tx && cached.TY == ty)
					return cached.Solid;
				if (_world.Solids.SolidCells(tx, ty) is { } hostCached) {
					cached = new CachedTileSolid { Pass = _flowTileSolidPass, TX = tx, TY = ty, Solid = hostCached };
					return hostCached;
				}
			}
			else if (_world.Solids.SolidCells(tx, ty) is { } host)
				return host;
		}
		c ??= _world.GetOrCreateChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return WorldScale.FullTileMask;
		return BlockSolids(c, x & CellChunk.Mask, y & CellChunk.Mask);
	}

	/// <summary>
	/// Host liquid tiles in tiles [tx0, tx1] × [ty0, ty1] that may flow out are checked from the next step: the tile below
	/// isn't a full tile of the same liquid and isn't all solid, or a tile beside it holds a cell's worth less (or another
	/// liquid) and isn't all solid. A pool's inside and its level surface are not. Also reconciles cached host-liquid
	/// occupancy on already-allocated chunks so externally drained or mutated host tiles never leave stale caches.
	/// Returns how many were found.
	/// </summary>
	public int ScanForEdges(int tx0, int ty0, int tx1, int ty1, Action<int, int> prepareWaterBank = null)
	{
		if (_world.Rules == null)
			return 0;
		int found = 0;
		BeginCompactionScope();
		try {
			if (_world.Liquids != null) {
				CellChunk chunk = null;
				int chunkX = int.MinValue, chunkY = int.MinValue;
				for (int ty = ty0; ty <= ty1; ty++) {
					int cy = ty >> CellChunk.TileSideBits;
					for (int tx = tx0; tx <= tx1; tx++) {
						int cx = tx >> CellChunk.TileSideBits;
						if (cx != chunkX || cy != chunkY) {
							chunkX = cx;
							chunkY = cy;
							chunk = _world.GetChunk(cx, cy);
						}
						byte kind = _world.Liquids.LiquidAt(tx, ty, out byte amount);
						if (chunk != null)
							RefreshHost(chunk, tx, ty, kind, amount);
						if (kind == 0 || amount == 0 || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0)
							continue;
						prepareWaterBank?.Invoke(tx, ty);
						if (_edges.ContainsKey((tx, ty))) continue;
						if (MayFlow(tx, ty, kind, amount)) {
							Disturb(tx, ty);
							found++;
						}
					}
				}
			}
			if (prepareWaterBank != null)
				PreparePixelLiquidBanks(tx0, ty0, tx1, ty1, prepareWaterBank);
		}
		finally {
			EndCompactionScope();
		}
		return found;
	}

	private void PreparePixelLiquidBanks(int tx0, int ty0, int tx1, int ty1, Action<int, int> prepareBank)
	{
		if (tx0 > tx1 || ty0 > ty1 || _world.Rules is not { } rules)
			return;
		int cx0 = tx0 >> CellChunk.TileSideBits, cx1 = tx1 >> CellChunk.TileSideBits;
		int cy0 = ty0 >> CellChunk.TileSideBits, cy1 = ty1 >> CellChunk.TileSideBits;
		CellKind[] kinds = rules.Table.Kind;
		byte[] liquidKinds = rules.LiquidKind;
		for (int cy = cy0; cy <= cy1; cy++)
			for (int cx = cx0; cx <= cx1; cx++) {
				CellChunk c = _world.GetChunk(cx, cy);
				if (c == null || c.Population <= 0)
					continue;
				bool recompact = false;
				try {
					ReadOnlySpan<ushort> mat = ReadMaterialsForInspect(c, out recompact);
					if (mat.IsEmpty)
						continue;
					int baseX = cx << CellChunk.TileSideBits, baseY = cy << CellChunk.TileSideBits;
					int startX = Math.Max(tx0, baseX), endX = Math.Min(tx1, baseX + CellChunk.TilesPerSide - 1);
					int startY = Math.Max(ty0, baseY), endY = Math.Min(ty1, baseY + CellChunk.TilesPerSide - 1);
					for (int ty = startY; ty <= endY; ty++) {
						int by = (ty - baseY) << WorldScale.TileBits;
						for (int tx = startX; tx <= endX; tx++) {
							int bx = (tx - baseX) << WorldScale.TileBits;
							if (BlockHasPixelLiquid(mat, bx, by, kinds, liquidKinds))
								prepareBank(tx, ty);
						}
					}
				}
				finally {
					if (recompact) c.CompactCells();
				}
			}
	}

	private static bool BlockHasPixelLiquid(ReadOnlySpan<ushort> mat, int bx, int by, CellKind[] kinds, byte[] liquidKinds)
	{
		for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++) {
			int row = ly << CellChunk.Bits;
			for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++) {
				ushort m = mat[row | lx];
				if (m != 0 && (kinds[m] == CellKind.Liquid || liquidKinds[m] > 0))
					return true;
			}
		}
		return false;
	}

	/// <summary>
	/// Pure read of the cell-emission gates of FlowOut. Does not flow, scan the pool surface, spend work, cache
	/// anything, or allocate chunks. A falling candidate still needs the normal surface debit; resting/levelling
	/// branches are not predicted. Missing provider data is reported as unknown, never materialised for a probe.
	/// </summary>
	public FlowEdgeRead ReadFlowEdge(int tx, int ty)
	{
		byte amount = 0, kind = _world.Liquids == null ? (byte)0 : _world.Liquids.LiquidAt(tx, ty, out amount);
		bool listed = _edges.ContainsKey((tx, ty));
		bool simulated = _world.Simulated?.Invoke(tx * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits, ty * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits) ?? true;
		int free = 0, falling = 0;
		bool unknown = false;
		ulong? SolidsAt(int x, int y)
		{
			CellChunk c = _world.GetChunk(x * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits, y * WorldScale.NoitaPixelsPerTile >> CellChunk.Bits);
			if (c == null) return _world.Solids?.SolidCells(x, y);
			ulong mask = 0;
			for (int b = 0; b < WorldScale.TileArea; b++)
				if (c.IsSolidAt((x * WorldScale.NoitaPixelsPerTile + (b & WorldScale.TileMask)) & CellChunk.Mask,
					(y * WorldScale.NoitaPixelsPerTile + (b >> WorldScale.TileBits)) & CellChunk.Mask)) mask |= 1UL << b;
			return mask;
		}
		bool Open(int x, int y)
		{
			if (!_world.InBounds(x, y) || _world.Get(x, y) != 0) return false;
			int xt = x >> WorldScale.TileBits, yt = y >> WorldScale.TileBits;
			ushort lm = _world.Rules != null && kind > 0 && kind < _world.Rules.LiquidMaterial.Length ? _world.Rules.LiquidMaterial[kind] : (ushort)0;
			if (_world.Liquids.Sealed(xt, yt) && !(kind > 0 && (xt == tx && yt == ty ? AllowsPassage(xt, yt, kind) : AllowsPassageTarget(tx, ty, xt, yt, kind, lm)))) return false;
			ulong? solid = SolidsAt(xt, yt);
			if (!solid.HasValue) { unknown = true; return false; }
			ulong bit = 1UL << ((y & WorldScale.TileMask) * WorldScale.NoitaPixelsPerTile + (x & WorldScale.TileMask));
			if ((solid.Value & bit) != 0) return false;
			byte k = _world.Liquids.LiquidAt(xt, yt, out byte a);
			return k == 0 || a == 0 || (HostLiquid.Occupied(solid.Value, a) & bit) == 0;
		}
		string reason;
		if (kind == 0 || amount == 0) reason = "no_host_liquid";
		else if (_world.Rules == null || kind >= _world.Rules.LiquidMaterial.Length || _world.Rules.LiquidMaterial[kind] == 0) reason = "unmapped_liquid";
		else if (!simulated) reason = "outside_simulation";
		else if (_world.Liquids.Sealed(tx, ty) && !(kind > 0 && AllowsPassage(tx, ty, kind))) reason = "sealed_host_tile";
		else if (SolidsAt(tx, ty) is not { } solid) reason = "unknown_terrain";
		else {
			ulong occupied = HostLiquid.Occupied(solid, amount);
			for (int bit = 0; bit < WorldScale.TileArea; bit++) {
				if ((occupied >> bit & 1) == 0) continue;
				int x = tx * WorldScale.NoitaPixelsPerTile + (bit & WorldScale.TileMask), y = ty * WorldScale.NoitaPixelsPerTile + (bit >> WorldScale.TileBits);
				if (_world.Get(x, y) != 0) continue;
				for (int d = 0; d < 3; d++) {
					int nx = x + (d == 1 ? -1 : d == 2 ? 1 : 0), ny = y + (d == 0 ? 1 : 0);
					if (nx >> WorldScale.TileBits == tx && ny >> WorldScale.TileBits == ty || !Open(nx, ny)) continue;
					free++;
					if (Open(nx, ny + 1) && !(_world.Liquids.LiquidAt(nx >> WorldScale.TileBits, ny >> WorldScale.TileBits, out byte a) == kind && a > 0)) falling++;
				}
			}
			reason = unknown ? "unknown_terrain" : free == 0 ? "exits_occupied_or_walled" : falling == 0 ? "exits_supported_or_occupied_below" :
				SurfaceWork >= SurfaceFrameWork ? "surface_budget_spent" : "fall_candidate_surface_and_side_support_unchecked";
		}
		return new(tx, ty, kind, amount, listed, simulated, reason, free, falling, SurfaceWork, SurfaceFrameWork);
	}

	/// <summary>Side-effect-free diagnostic text; use ReadFlowEdge for structured output.</summary>
	public string EdgeState(int tx, int ty) => ReadFlowEdge(tx, ty).ToString();

	private bool MayFlow(int tx, int ty, byte kind, int amount)
	{
		if (_world.Liquids.Sealed(tx, ty))
			return kind > 0 && amount >= WorldScale.LiquidPerPixel && AllowsPassage(tx, ty, kind);
		byte below = _world.Liquids.LiquidAt(tx, ty + 1, out byte b);
		bool belowDifferentHost = below != 0 && below != kind && b > 0 && (amount >= WorldScale.LiquidPerPixel || b >= WorldScale.LiquidPerPixel);
		if (belowDifferentHost && !_world.Liquids.Sealed(tx, ty + 1))
			return true;
		if (!(below == kind && b == 255) && TileSolids(tx, ty + 1) != WorldScale.FullTileMask && !_world.Liquids.Sealed(tx, ty + 1) &&
			!TopRowBlockedByForeignLiquid(tx, ty, kind) && !(below != 0 && below != kind && amount < WorldScale.LiquidPerPixel && b < WorldScale.LiquidPerPixel))
			return true;
		for (int side = -1; side <= 1; side += 2) {
			byte k = _world.Liquids.LiquidAt(tx + side, ty, out byte s);
			if (TileSolids(tx + side, ty) == WorldScale.FullTileMask || _world.Liquids.Sealed(tx + side, ty))
				continue;
			if (k != 0 && k != kind && s > 0) {
				if (amount >= WorldScale.LiquidPerPixel || s >= WorldScale.LiquidPerPixel)
					return true;
				continue;
			}
			if ((k != kind || s + WorldScale.LiquidPerPixel <= amount) && !SideColumnBlockedByForeignLiquid(tx, ty, side, kind))
				return true;
		}
		if (kind == 0 || amount < WorldScale.LiquidPerPixel || _world.Rules == null || kind >= _world.Rules.LiquidMaterial.Length)
			return false;
		ushort lm = _world.Rules.LiquidMaterial[kind];
		return lm != 0 &&
			(AllowsPassageTarget(tx, ty, tx, ty + 1, kind, lm) ||
				AllowsPassageTarget(tx, ty, tx - 1, ty, kind, lm) ||
				AllowsPassageTarget(tx, ty, tx + 1, ty, kind, lm));
	}

	private bool AllowsPassage(int tx, int ty, byte kind) =>
		kind > 0 && _world.Liquids.LiquidPassage(tx, ty, kind);

	/// <summary>
	/// Whether host liquid <paramref name="kind"/> at (<paramref name="srcTx"/>, <paramref name="srcTy"/>) may enter a
	/// native passage tile (<paramref name="dstTx"/>, <paramref name="dstTy"/>). Inert passages and genuine through-flow
	/// slopes/half-blocks pass normally; dead-end pockets inside a reactive solid bank (e.g. stone, snow, ice, mud, or
	/// wax beside a resting pool) are refused so resting pools never pull live reactive cells into sealed shores.
	/// </summary>
	private bool AllowsPassageTarget(int srcTx, int srcTy, int dstTx, int dstTy, byte kind, ushort lm)
	{
		if (!AllowsPassage(dstTx, dstTy, kind))
			return false;
		if (lm == 0 || _world.Rules == null)
			return true;
		ushort solidMat = TileSolidMaterial(dstTx, dstTy);
		if (solidMat == 0 || !_world.Rules.Reacts(lm, solidMat))
			return true;
		return HasExternalPassageExit(srcTx, srcTy, dstTx, dstTy, kind);
	}

	private ushort TileSolidMaterial(int tx, int ty)
	{
		int x = tx << WorldScale.TileBits, y = ty << WorldScale.TileBits;
		if (!_world.InBounds(x, y))
			return 0;
		CellChunk c = _world.GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c != null) {
			int bx = x & CellChunk.Mask, by = y & CellChunk.Mask;
			for (int ly = by; ly < by + WorldScale.NoitaPixelsPerTile; ly++) {
				ulong row = c.Solid[ly];
				if (row == 0) continue;
				for (int lx = bx; lx < bx + WorldScale.NoitaPixelsPerTile; lx++)
					if ((row >> lx & 1UL) != 0) {
						ushort sm = c.SolidMatAt(ly << CellChunk.Bits | lx);
						if (sm != 0) return sm;
					}
			}
			return 0;
		}
		return _world.Solids?.SolidMaterial(tx, ty) ?? 0;
	}

	private bool HasExternalPassageExit(int srcTx, int srcTy, int dstTx, int dstTy, byte kind)
	{
		const ulong leftCol = WorldScale.FullTileMask / WorldScale.TileRowMask;
		const ulong rightCol = leftCol << WorldScale.TileMask;
		const ulong topRow = WorldScale.TileRowMask;
		const ulong bottomRow = topRow << (WorldScale.TileArea - WorldScale.NoitaPixelsPerTile);
		ulong open = ~TileSolids(dstTx, dstTy) & WorldScale.FullTileMask;
		if (open == 0)
			return false;
		if ((open & bottomRow) != 0 && !(dstTx == srcTx && dstTy + 1 == srcTy) && CanReceivePassageExit(dstTx, dstTy + 1, kind)) {
			ulong dstOpen = ~TileSolids(dstTx, dstTy + 1) & topRow;
			if (((open >> (WorldScale.TileArea - WorldScale.NoitaPixelsPerTile)) & dstOpen) != 0)
				return true;
		}
		if ((open & leftCol) != 0 && !(dstTx - 1 == srcTx && dstTy == srcTy) && CanReceivePassageExit(dstTx - 1, dstTy, kind)) {
			ulong dstOpen = (~TileSolids(dstTx - 1, dstTy) & rightCol) >> WorldScale.TileMask;
			if ((open & dstOpen) != 0)
				return true;
		}
		if ((open & rightCol) != 0 && !(dstTx + 1 == srcTx && dstTy == srcTy) && CanReceivePassageExit(dstTx + 1, dstTy, kind)) {
			ulong dstOpen = (~TileSolids(dstTx + 1, dstTy) & leftCol) << WorldScale.TileMask;
			if ((open & dstOpen) != 0)
				return true;
		}
		return false;
	}

	private bool CanReceivePassageExit(int tx, int ty, byte kind)
	{
		if (!_world.InBounds(tx << WorldScale.TileBits, ty << WorldScale.TileBits))
			return false;
		if (_world.Liquids.Sealed(tx, ty) && !AllowsPassage(tx, ty, kind))
			return false;
		return !(_world.Liquids.LiquidAt(tx, ty, out byte amount) == kind && amount > 255 - WorldScale.LiquidPerPixel);
	}

	private static void ClearBlock(CellChunk c, int bx, int by)
	{
		for (int y = by; y < by + WorldScale.NoitaPixelsPerTile; y++) {
			for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
				int i = y << CellChunk.Bits | x;
				if (c.Mat[i] != 0)
					c.Population--;
				c.SetBarrelWater(i,false);
				c.Mat[i] = 0;
				c.Life[i] = 0;
				c.Fall[i] = c.Rest[i] = c.Flags[i] = 0;
				c.SetVerticalSpeedBits(i, 0);
				c.Heat[i] = 0;
				c.Vx[i] = 0;
			}
		}
		c.RenderDirty = true;
		c.ProjectionDirty = true;
		c.InvalidatePool(CellChunk.BlockOf(bx, by));
	}
}
