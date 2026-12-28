using System;
using System.Runtime.CompilerServices;
using System.Threading;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// Updates one chunk's dirty rectangle for one frame, by Noita's cell rules (motion; the rules' sources are listed
/// in). Like one of Noita's update workers, a chunk scans its rows from the bottom up, each row in a random
/// direction, and every 11th frame is a full frame (each chunk at its own phase): resting cells wake, stuck cells
/// check their hold, and normal reactions run; other frames run only fast reactions. A chunk where a cell was made
/// or cleared last frame also has a full frame (<see cref="CellWorld.MarkForced"/>). Cells may move or react into
/// the eight neighbour chunks near the shared edges (at most <see cref="MaxReach"/> cells), which the checkerboard
/// passes keep free of other workers.
/// </summary>
internal struct CellUpdater
{
	[InlineArray(9)] private struct Neighbours { private CellChunk _first; }
	[InlineArray(36)] private struct NeighbourMarks { private int _first; }
	/// <summary>
	/// Furthest a cell reaches (a fall or a sideways run in one frame, reaction blobs). Chunks of one pass are two apart, so
	/// two workers can both write into the chunk between them only from opposite sides: anything below half a chunk (32)
	/// can't collide. Noita bounds a move by its worker's area the same way.
	/// </summary>
	public const int MaxReach = 30;

	/// <summary>
	/// Updates a powder or slime cell rests before it sleeps between full frames; every cell marks itself for update the
	/// first <see cref="RestAwake"/>, where a liquid's count stops (Noita's liquids never sleep between full frames).
	/// </summary>
	public const int SleepRest = 49, RestCap = 51, RestAwake = 5;

	/// <summary>
	/// Times the flow may turn a liquid back (push it against the way it moves) without a fall before it stops pushing it,
	/// unless liquid presses on it from above. Noita's small puddles slosh between their walls for good; here a still
	/// surface sleeps and goes over to the host's liquid.
	/// </summary>
	public const int WanderLimit = 16;

	/// <summary>A chunk's updates between full frames, counting the full one (<see cref="CellChunk.Updates"/>).</summary>
	public const int FullEvery = 11;

	private static readonly sbyte[] OX = { 0, 0, -1, 1 };
	private static readonly sbyte[] OY = { -1, 1, 0, 0 };

	private readonly CellWorld _w;
	private readonly CellChunk _c;
	private readonly CellCastSource.SweepUnions _sweepUnions;
	private Neighbours _nb;
	private int _outsideNeighbours;
	private int _testedGasNeighbours, _pendingGasNeighbours;
	private readonly CellMaterialTable _m;
	private readonly NoitaMaterials _r;
	private readonly ushort[] _fastFlags;
	private readonly ushort _stamp;
	private readonly bool _full;
	/// <summary>
	/// A forced full update (<see cref="CellWorld.ForceFullUpdates"/>): resting cells are visited for their reactions,
	/// freezing, melting and stuck checks; liquids handed back to the host's tiles stay settled there.
	/// </summary>
	private readonly bool _forced;
	/// <summary>
	/// Fanning flames between steps (<see cref="CellWorld.FanFlames"/>): Noita runs these burning updates on the world
	/// itself, which hands a gas it makes the burning cell's heat, where a worker only queues the cell.
	/// </summary>
	private readonly bool _fanning;
	private readonly int _moveRight, _moveBottom; // exclusive worker-local limits
	private uint _rng;
	private int _minX, _minY, _maxX, _maxY; // own-chunk dirty marks, applied at the end
	private int _dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1; // worker's unexpanded points, including its move margin
	/// <summary>Dirty marks for the eight neighbours (minX, minY, maxX, maxY in their coordinates), applied at the end.</summary>
	private NeighbourMarks _nbMarks;
	/// <summary>A move was refused only by the roll for pushing a lighter liquid aside: the cell tries again next frame.</summary>
	private bool _rolled;
	/// <summary>The cell being updated merged and left the grid (<see cref="Merges"/>).</summary>
	private bool _lifted;
	/// <summary>The neighbours (bit k for <see cref="_nb"/>[k]) whose next step is a full frame (<see cref="Force"/>).</summary>
	private int _fullMask;
	/// <summary>The biome modifiers this update works with (Noita copies them into each worker from the middle of its area).</summary>
	private CellModifiers _mods;

	public CellUpdater(CellWorld w, CellChunk c, ushort stamp, bool fanning = false, bool empty = false,
		CellCastSource.SweepUnions sweepUnions = null)
	{
		_w = w;
		_c = c;
		_sweepUnions = sweepUnions;
		_m = w.M;
		_r = w.Rules;
		_fastFlags = _r?.FastFlags;
		_stamp = stamp;
		// the worker's exclusive range ends at the last stored coordinate.
		_moveRight = w.Width > 0 ? w.Width - 1 - (c.CX << CellChunk.Bits) : int.MaxValue;
		_moveBottom = w.Height > 0 ? w.Height - 1 - (c.CY << CellChunk.Bits) : int.MaxValue;
		_nb = default;
		if (!empty) {
			for (int dy = -1; dy <= 1; dy++)
				for (int dx = -1; dx <= 1; dx++)
					_nb[(dy + 1) * 3 + dx + 1] = w.LoadPage == null ? w.GetChunk(c.CX + dx, c.CY + dy) : w.ResidentChunk(c.CX + dx, c.CY + dy);
		}
		// Workers use their own stream. A converter operates on the owning the cell grid's stream instead.
		_rng = fanning ? 0 : w.WorkerRngSalt == 0 ? w.GetWorkerSeed(c) : CellWorld.Hash(c.CX, c.CY, (int)w.Frame) ^ w.WorkerRngSalt;
		_fanning = fanning;
		if (!fanning) {
			// An empty worker's phase affects cells that enter it later and is replicated even with unchanged pixels.
			c.PhaseDirty = true;
			_forced = c.ForcedFull;
			// every 11th update of the chunk is a full frame, and the update after a forced area (its count starts again)
			bool counted = c.CurFull || ++c.Updates >= FullEvery;
			if (counted)
				c.Updates = 0;
			_full = _forced || counted;
			c.ForcedFull = false;
		}
		_minX = _minY = CellChunk.Size;
		_maxX = _maxY = -1;
		_dirtyX0 = _dirtyY0 = int.MaxValue;
		_dirtyX1 = _dirtyY1 = int.MinValue;
		_nbMarks = default;
		for (int k = 0; k < 9; k++) {
			_nbMarks[k * 4] = _nbMarks[k * 4 + 1] = CellChunk.Size;
			_nbMarks[k * 4 + 2] = _nbMarks[k * 4 + 3] = -1;
		}
		_rolled = false;
		_fullMask = 0;
	}

	// ---- randomness (Noita's worker generator: 15 bits per draw) -------------------------------------------------------

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int Rand()
	{
		ref uint random = ref (_fanning ? ref _w.FactoryRandom : ref _rng);
		return NoitaRandom.EngineRoll15(ref random);
	}

	/// <summary>0..100, the roll Noita compares with its percentages.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private int R101() => Rand() % 101;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private float R01() => Rand() / NoitaRandom.LcgScale;

	/// <summary>0..max inclusive.</summary>
	private int RandUpTo(int max) => Rand() % (max + 1); // The native pass consumes one 15-bit draw, including a zero range

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private CellChunk ChunkOf(int x, int y)
	{
		if (((uint)x | (uint)y) < CellChunk.Size) return _c;
		int dx = x >> CellChunk.Bits, dy = y >> CellChunk.Bits;
		int index = (dy + 1) * 3 + dx + 1;
		if (_nb[index] is { } resident) return resident;
		return _w.LoadPage == null || (_outsideNeighbours & 1 << index) != 0 ? null : ReadNeighbour(dx, dy, index);
	}

	private CellChunk ReadNeighbour(int dx, int dy, int index)
	{
		var page = _w.GetOrCreateWallChunk(_c.CX + dx, _c.CY + dy);
		if (page == null) _outsideNeighbours |= 1 << index;
		return _nb[index] = page;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private CellChunk MovementChunk(int x, int y) => x < _moveRight && y < _moveBottom ? ChunkOf(x, y) : null;

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static int Index(int x, int y) => (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool SolidAt(CellChunk t, int x, int y) => (t.Solid[y & CellChunk.Mask] >> (x & CellChunk.Mask) & 1UL) != 0;

	public void Run(bool empty = false)
	{
		CellChunk c = _c;
		int x0 = Math.Max(0, c.CurMinX), x1 = Math.Min(CellChunk.Mask, c.CurMaxX);
		int y0 = Math.Max(0, c.CurMinY), y1 = Math.Min(CellChunk.Mask, c.CurMaxY);
		// The native passes convert the same exclusive limits to inclusive scan endpoints.
		x1 = Math.Min(x1, _moveRight - 1);
		y1 = Math.Min(y1, _moveBottom - 1);
		if (!empty) _mods = _w.ModifiersAt?.Invoke(WorldX((x0 + x1) / 2), WorldY((y0 + y1) / 2)) ?? default;
		(c.RanStamp, c.ScanX0, c.ScanY0, c.ScanX1, c.ScanY1, c.ScanFull) = (_stamp, x0, y0, x1, y1, _full);
		bool thawCarriers = !empty && _full && _mods.Unfreeze != 0 && !_w.DisplayOnly && c.HasThawableCarriers;
		bool rigidIndexed = _w.HasRigidIndex;
		bool visitRigid = !empty && (rigidIndexed ? Volatile.Read(ref c.HasActiveRigid) : _w.RigidCells?.Count > 0 && (_w.RigidWorkerChunks == null || _w.RigidWorkerChunks.Contains((c.CX, c.CY))));
		if (empty || !visitRigid && !thawCarriers && c.ReadMaterials().IsEmpty) {
			// The native pass chooses every row's direction, including when a sparse page has no cells to visit.
			if (_w.WorkerRngSalt == 0)
				c.WorkerSeed = AdvanceEmptyRows(_rng, y1 - y0 + 1);
			return;
		}
		ushort[] mat = c.Mat, stamp = c.Stamp;
		bool hasRigidVisited = _w.RigidVisited != null;
		for (int y = y1; y >= y0; y--) {
			bool leftToRight = (Rand() & 1) != 0;
			for (int k = 0; k <= x1 - x0; k++) {
				int x = leftToRight ? x0 + k : x1 - k;
				int i = y << CellChunk.Bits | x;
				ushort m = mat[i];
				if (m == 0) {
					if (rigidIndexed) {
						if (Volatile.Read(ref c.HasActiveRigid) && (c.RigidActiveMask[y] >> x & 1UL) != 0 && _w.RigidAt(c, x, y) is { } bodyCell) {
							if (bodyCell.Fire.Burning || bodyCell.Reactions || hasRigidVisited)
								UpdateRigid(x, y, bodyCell);
						}
						else if (thawCarriers && !c.HasRigidAt(x, y) && c.SolidMatAt(i) is var carrier and not 0 && c.IsThawableCarrier(x, y) &&
							CarrierWarmthTarget(x, y, carrier) is var thawed and not 0)
							_w.Events.Enqueue(new(CellEventKind.CarrierThawed, WorldX(x), WorldY(y), thawed, B: carrier));
					}
					else if (visitRigid && _w.RigidAt(WorldX(x), WorldY(y)) is { } bodyCell) {
						if (bodyCell.Fire.Burning || bodyCell.Reactions || hasRigidVisited)
							UpdateRigid(x, y, bodyCell);
					}
					else if (thawCarriers && c.SolidMatAt(i) is var carrier and not 0 && c.IsThawableCarrier(x, y) &&
						CarrierWarmthTarget(x, y, carrier) is var thawed and not 0)
						_w.Events.Enqueue(new(CellEventKind.CarrierThawed, WorldX(x), WorldY(y), thawed, B: carrier));
					continue;
				}
				if (stamp[i] == _stamp && _m.Kind[m] != CellKind.Fire) {
					// liquid cell marks before rejecting a repeated visit, including after a swap across workers.
					if ((c.Flags[i] & CellChunk.SeaFlash) != 0 && LiquidClass(m)) Touch(x, y);
					continue;
				}
				Update(x, y, m, i);
			}
		}
		Flush();
		if (_w.WorkerRngSalt == 0) c.WorkerSeed = _rng;
	}

	internal static uint AdvanceEmptyRows(uint seed, int rows)
	{
		for (int n = 0; n < rows; n++) NoitaRandom.EngineRoll15(ref seed);
		return seed;
	}

	/// <summary>Hands this update's dirty marks to the next step.</summary>
	private void Flush()
	{
		if (_dirtyX1 >= _dirtyX0) {
			// The native pass marks exact points. The scheduler expands their union only for other workers; the worker
			// itself scans its unexpanded rectangle.
			_c.MarkNext(_dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1);
			for (int sy = -1; sy <= 1; sy++) for (int sx = -1; sx <= 1; sx++) {
				if ((sx != 0 || sy != 0) && _nb[(sy + 1) * 3 + sx + 1] is { } t)
					t.MarkNext(_dirtyX0 - 1 - sx * 64, _dirtyY0 - 1 - sy * 64,
						_dirtyX1 + 1 - sx * 64, _dirtyY1 + 1 - sy * 64);
			}
		}
		if (_maxX >= 0)
			_c.MarkNext(_minX, _minY, _maxX, _maxY);
		// what spilled into the neighbours is only read by the next step, so it is handed over once
		for (int k = 0; k < 9; k++)
			if (_nbMarks[k * 4 + 2] >= 0 && _nb[k] != null)
				_nb[k].MarkNext(_nbMarks[k * 4], _nbMarks[k * 4 + 1], _nbMarks[k * 4 + 2], _nbMarks[k * 4 + 3]);
		for (int k = 0; k < 9; k++)
			if ((_fullMask >> k & 1) != 0 && _nb[k] != null)
				_nb[k].NextFull = true;
	}

	// A fire cell's burning check returns true even after the native pass clears the burning flag.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsCellBurning(ushort m, byte flags) => _m.Kind[m] == CellKind.Fire || (flags & CellChunk.Burning) != 0;

	/// <summary>
	/// MagicConvertMaterialComponent's fan_the_flames: the burning cell at (x, y) (in this chunk) runs its burning update
	/// up to <paramref name="times"/> times. A cell that disappears or cools during the loop ends this converter visit.
	/// </summary>
	internal bool Fan(int x, int y, int times)
	{
		int i = Index(x, y);
		ushort initial = _c.Mat[i];
		if (initial == 0 || !IsCellBurning(initial, _c.Flags[i]))
			return initial != 0;
		using var source = CellOrigin.Enter((byte)(CellOrigin.Flags | _c.Flags[i]));
		for (int k = 0; k < times; k++) {
			ushort m = _c.Mat[i];
			if (m == 0 || !IsCellBurning(m, _c.Flags[i]))
				break;
			BurnTick(x, y, m, _c, i);
		}
		Flush();
		ushort after = _c.Mat[i];
		return after != 0 && IsCellBurning(after, _c.Flags[i]);
	}

	private void Update(int x, int y, ushort m, int i)
	{
		if (!_c.HasCastRows && _c.Flags[i] == 0 && CellOrigin.Flags == 0 && CellCastOrigin.Current == null) {
			switch (_m.Kind[m]) {
				case CellKind.Gas:
					UpdateGas(x, y, m, i);
					return;
				case CellKind.Fire:
					UpdateFire(x, y, m);
					return;
			}
			if (IsStuck(m, 0))
				UpdateStuck(x, y, m, i);
			else
				UpdateMoving(x, y, m, i);
			return;
		}
		using var cast = CellCastOrigin.EnterCell(_c.CastAt(i));
		using var source = CellOrigin.Enter(_c.Flags[i]);
		switch (_m.Kind[m]) {
			case CellKind.Gas:
				UpdateGas(x, y, m, i);
				return;
			case CellKind.Fire:
				UpdateFire(x, y, m);
				return;
		}
		// Liquid cell update marks this before the sleep and last-updated tests.
		if ((_c.Flags[i] & CellChunk.SeaFlash) != 0)
			Touch(x, y);
		if (IsStuck(m, _c.Flags[i]))
			UpdateStuck(x, y, m, i);
		else
			UpdateMoving(x, y, m, i);
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsStuck(ushort m, byte flags)
	{
		if (_fastFlags is { } ff) {
			ushort f = ff[m];
			return (f & NoitaMaterials.FlagRigid) != 0 || (flags & CellChunk.Stuck) != 0 ||
				((f & NoitaMaterials.FlagStatic) != 0 && (flags & CellChunk.Loose) == 0);
		}
		return _m.Rigid[m] || (flags & CellChunk.Stuck) != 0 || _m.Static[m] && (flags & CellChunk.Loose) == 0;
	}

	// ---- per-cell state ------------------------------------------------------------------------------------------

	private CellCastSource JoinSources(CellCastSource a, CellCastSource b) =>
		_sweepUnions == null ? CellCastSource.Join(a, b) : _sweepUnions.Join(a, b);

	/// <summary>Swaps two cells completely (local coordinates, either may lie in a neighbour).</summary>
	private void Swap(int x, int y, int tx, int ty, bool wakeSource = true)
	{
		CellChunk a = ChunkOf(x, y), b = ChunkOf(tx, ty);
		int ia = Index(x, y), ib = Index(tx, ty);
		ushort am = a.Mat[ia], bm = b.Mat[ib];
		CellCastSource causes = null, arrived = null, backfill = null;
		if (a.HasCastRows || b.HasCastRows) {
			var src = a.CastAt(ia);
			var dst = b.CastAt(ib);
			if (_w.CooperativeGasTransport && _m.Kind[am] == CellKind.Gas &&
				(bm == 0 || _m.Kind[bm] == CellKind.Gas)) {
				// A gas carries its own history and the contact changes it actually used. Its
				// displaced neighbour has its own history. A cleared support stays at its site.
				var site = a.CastSiteAt(ia);
				backfill = bm == 0 ? site : JoinSources(dst, site);
				arrived = JoinSources(src, b.CastSiteAt(ib));
				a.SetCast(ia, backfill);
				b.SetCast(ib, arrived);
			}
			else {
				// Crossing a previously cleared pixel also depends on what opened it.
				causes = JoinSources(src, dst);
				a.SetMaterialCast(ia, causes, am, bm);
				b.SetMaterialCast(ib, causes, bm, am);
			}
		}
		if (_w.MovedByMaterial is { } moved) {
			if (am != 0) Interlocked.Increment(ref moved[am]);
			if (bm != 0) Interlocked.Increment(ref moved[bm]);
		}
		bool barrelA = a.BarrelGeneration(ia) != 0, barrelB = b.BarrelGeneration(ib) != 0;
		if (barrelA || barrelB) {
			a.SetBarrelWater(ia,barrelB);
			b.SetBarrelWater(ib,barrelA);
		}
		a.Mat[ia] = bm;
		b.Mat[ib] = am;
		(a.Life[ia], b.Life[ib]) = (b.Life[ib], a.Life[ia]);
		(a.Born[ia], b.Born[ib]) = (b.Born[ib], a.Born[ia]);
		bool aHeat = a.HasNaturalBoxHeat(ia), bHeat = b.HasNaturalBoxHeat(ib);
		bool aTerminal = a.HasTerminalBoxHeat(ia), bTerminal = b.HasTerminalBoxHeat(ib);
		if (aTerminal != bTerminal) {
			a.SetTerminalBoxHeat(ia, bTerminal);
			b.SetTerminalBoxHeat(ib, aTerminal);
		}
		if (aHeat) a.InvalidateNaturalBurnout(ia);
		if (bHeat) b.InvalidateNaturalBurnout(ib);
		if (aHeat != bHeat) {
			a.SetNaturalBoxHeat(ia, bHeat);
			b.SetNaturalBoxHeat(ib, aHeat);
		}
		if (((a.Flags[ia] | b.Flags[ib]) & CellChunk.SeaFlash) != 0) {
			uint af = a.FlashStart(ia), bf = b.FlashStart(ib);
			a.SetFlashStart(ia, bf);
			b.SetFlashStart(ib, af);
		}
		(a.Heat[ia], b.Heat[ib]) = (b.Heat[ib], a.Heat[ia]);
		(a.Vx[ia], b.Vx[ib]) = (b.Vx[ib], a.Vx[ia]);
		(a.Rest[ia], b.Rest[ib]) = (b.Rest[ib], a.Rest[ia]);
		(a.Fall[ia], b.Fall[ib]) = (b.Fall[ib], a.Fall[ia]);
		if (a.VerticalSpeeds != null || b.VerticalSpeeds != null) {
			uint first = a.VerticalSpeedBits(ia), second = b.VerticalSpeedBits(ib);
			a.SetVerticalSpeedBits(ia, second);
			b.SetVerticalSpeedBits(ib, first);
		}
		(a.Origin[ia], b.Origin[ib]) = (b.Origin[ib], a.Origin[ia]);
		if (a.Charge != null || b.Charge != null) {
			var first = a.ChargeAt(ia); var second = b.ChargeAt(ib);
			a.SetCharge(ia, second); b.SetCharge(ib, first);
		}
		if (a.Damage != null || b.Damage != null) {
			int da = a.DamageAt(ia), db = b.DamageAt(ib);
			if (da != db) { a.SetDamage(ia, db); b.SetDamage(ib, da); }
		}
		if (a.Made != null || b.Made != null) {
			uint ma = a.MadeAt(ia), mb = b.MadeAt(ib);
			a.SetMade(ia, mb);
			b.SetMade(ib, ma);
		}
		if (a.Fragments != null || b.Fragments != null) {
			var first = a.FragmentAt(ia);
			a.SetFragment(ia, b.FragmentAt(ib));
			b.SetFragment(ib, first);
		}
		if (a.Stain != null || b.Stain != null) {
			uint sa = a.StainAt(ia), sb = b.StainAt(ib);
			a.SetStain(ia, sb);
			b.SetStain(ib, sa);
		}
		CellChunk.SwapGroundDecorations(a, ia, b, ib);
		(a.Flags[ia], b.Flags[ib]) = (b.Flags[ib], a.Flags[ia]);
		// SetPosition changes coordinates, not the displaced cell's last-updated frame.
		a.Stamp[ia] = b.Stamp[ib];
		b.Stamp[ib] = _stamp;
		int frame = (int)_w.Frame;
		bool track = _w.Liquids != null;
		a.MarkBlock(x & CellChunk.Mask, y & CellChunk.Mask, frame, track);
		b.MarkBlock(tx & CellChunk.Mask, ty & CellChunk.Mask, frame, track);
		if (a != b && (am == 0) != (bm == 0)) {
			if (am == 0) {
				Interlocked.Increment(ref a.Population);
				Interlocked.Decrement(ref b.Population);
			}
			else {
				Interlocked.Decrement(ref a.Population);
				Interlocked.Increment(ref b.Population);
			}
		}
		if (wakeSource)
			Touch(x, y);
		else if (a != b) {
			// A destination-only wake still publishes the vacated pixel across a page boundary.
			a.RenderDirty = true;
			a.ProjectionDirty = true;
			a.InvalidatePool(CellChunk.BlockOf(x & CellChunk.Mask, y & CellChunk.Mask));
		}
		Touch(tx, ty);
		// Both operands of an in-page swap are already indexed by the owner's page ledger.
		// Keep their per-cell origins, and report them when a swap can extend to another page.
		if (_w.CastPageWrite is { } notify) {
			if (a != b) {
				if ((causes ?? backfill) is { } left) notify(a.CX, a.CY, left);
				if ((causes ?? arrived) is { } entered) notify(b.CX, b.CY, entered);
			}
			else if (causes != null && !_w.SkipInPageCastSwapReports)
				notify(a.CX, a.CY, causes);
		}
	}

	/// <summary>Turns a cell into another material (0 clears). External solids report to the host instead.</summary>
	private void Become(int x, int y, ushort mat, ushort naturalExpected = 0)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null)
			return;
		int i = Index(x, y);
		if (_w.RigidAt(t, x & CellChunk.Mask, y & CellChunk.Mask) != null) {
			if (_w.ChangeRigid(WorldX(x), WorldY(y), mat)) Touch(x, y);
			return;
		}
		if (SolidAt(t, x, y)) {
			if (t.SolidMatAt(i) != mat)
				_w.Events.Enqueue(new CellEvent(CellEventKind.SolidChanged, WorldX(x), WorldY(y), mat) {
					NaturalBoxHeat = naturalExpected != 0, NaturalExpected = naturalExpected
				});
			return;
		}
		ushort old = t.Mat[i];
		if (old == mat)
			return;
		bool inPlace = _w.CanChangeDefinition(old, mat, (t.Flags[i] & CellChunk.Burning) != 0);
		if (mat != 0 && !inPlace && _r != null && !_r.TextureAllowsCreation(mat, WorldX(x), WorldY(y))) {
			if (old == 0)
				return;
			mat = 0;
		}
		if (old == 0)
			Interlocked.Increment(ref t.Population);
		else if (mat == 0)
			Interlocked.Decrement(ref t.Population);
		// The native pass changes the existing definition without marking an unvisited neighbour as updated.
		if (inPlace) _w.ChangeDefinition(t, i, old, mat);
		else {
			ref uint random = ref (_fanning ? ref _w.FactoryRandom : ref _rng);
			_w.InitCell(t, i, mat, _w.RollCellBirth(mat, ref random));
			t.Stamp[i] = _stamp;
		}
		if (t.HasCastRows) t.NotifyCast(i);
		t.MarkBlock(x & CellChunk.Mask, y & CellChunk.Mask, (int)_w.Frame, _w.Liquids != null);
		if (inPlace && _m.Kind[old] == CellKind.Gas) {
			// A gas cell's publishes the new definition without extending the worker's next scan.
			t.RenderDirty = true;
			return;
		}
		Touch(x, y);
		// Noita changes a cell in place only within its type; a cell made or cleared (a flame, smoke, a lifetime's end) or
		// a change of type is a write on its world, which marks the spot as CellWorld.Set does
		if (old != 0 && !inPlace)
			Force(x - 1, y - 2, x + 1, y + 1);
		else if (old == 0 && !_m.Rigid[mat])
			Force(x - 1, y - 1, x + 1, y + 1);
	}

	/// <summary>
	/// A forced AABB from this update (<see cref="CellWorld.MarkForced"/>): the chunks the rectangle touches update it, with
	/// their dirty cells, as a full frame next step.
	/// </summary>
	private void Force(int x0, int y0, int x1, int y1)
	{
		_w.QueueForcedPoints(WorldX(x0 + 1), WorldY(y0 + 1), WorldX(x1 - 1), WorldY(y1 - 1));
		Mark(x0, y0, x1, y1);
		for (int sy = y0 >> CellChunk.Bits; sy <= y1 >> CellChunk.Bits; sy++)
			for (int sx = x0 >> CellChunk.Bits; sx <= x1 >> CellChunk.Bits; sx++)
				if (sx >= -1 && sx <= 1 && sy >= -1 && sy <= 1)
					_fullMask |= 1 << (sy + 1) * 3 + sx + 1;
	}

	private int WorldX(int x) => (_c.CX << CellChunk.Bits) + x;
	private int WorldY(int y) => (_c.CY << CellChunk.Bits) + y;

	/// <summary>Marks the exact point on this worker; its rectangle spills one cell into other workers at Flush.</summary>
	private void Touch(int x, int y)
	{
		_dirtyX0 = Math.Min(_dirtyX0, x);
		_dirtyY0 = Math.Min(_dirtyY0, y);
		_dirtyX1 = Math.Max(_dirtyX1, x);
		_dirtyY1 = Math.Max(_dirtyY1, y);
	}

	private void Mark(int x0, int y0, int x1, int y1)
	{
		if (x0 >= 0 && x1 <= CellChunk.Mask && y0 >= 0 && y1 <= CellChunk.Mask) {
			if (x0 < _minX)
				_minX = x0;
			if (x1 > _maxX)
				_maxX = x1;
			if (y0 < _minY)
				_minY = y0;
			if (y1 > _maxY)
				_maxY = y1;
			return;
		}
		for (int sy = y0 >> CellChunk.Bits; sy <= y1 >> CellChunk.Bits; sy++) {
			for (int sx = x0 >> CellChunk.Bits; sx <= x1 >> CellChunk.Bits; sx++) {
				if (sx < -1 || sx > 1 || sy < -1 || sy > 1)
					continue;
				int k = (sy + 1) * 3 + sx + 1;
				CellChunk t = _nb[k];
				if (t == null)
					continue;
				int ox = sx << CellChunk.Bits, oy = sy << CellChunk.Bits;
				if (t == _c) {
					_minX = Math.Min(_minX, Math.Max(0, x0));
					_maxX = Math.Max(_maxX, Math.Min(CellChunk.Mask, x1));
					_minY = Math.Min(_minY, Math.Max(0, y0));
					_maxY = Math.Max(_maxY, Math.Min(CellChunk.Mask, y1));
				}
				else {
					Span<int> r = _nbMarks;
					int ax0 = Math.Max(0, x0 - ox), ay0 = Math.Max(0, y0 - oy), ax1 = Math.Min(CellChunk.Mask, x1 - ox), ay1 = Math.Min(CellChunk.Mask, y1 - oy);
					if (ax0 > ax1 || ay0 > ay1)
						continue;
					k *= 4;
					if (ax0 < r[k]) r[k] = ax0;
					if (ay0 < r[k + 1]) r[k + 1] = ay0;
					if (ax1 > r[k + 2]) r[k + 2] = ax1;
					if (ay1 > r[k + 3]) r[k + 3] = ay1;
				}
			}
		}
	}

	/// <summary>
	/// Noita wakes the neighbours a move disturbs (the cell above a falling one, behind a sideways one, below where it
	/// lands): liquid-class neighbours have their rest counter capped at 45 so the sleep threshold no longer skips them.
	/// </summary>
	private void Wake(int x, int y)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null || SolidAt(t, x, y))
			return;
		int i = Index(x, y);
		if (t.Mat[i] == 0)
			return;
		// The native pass marks only an occupied neighbour; liquid cell wake caps rest at 45. A gas cell's virtual method
		// is empty. Host liquids keep their explicit settling behaviour.
		if (LiquidClass(t.Mat[i]))
			t.Rest[i] = HostLiquid(t.Mat[i]) ? (byte)0 : Math.Min(t.Rest[i], (byte)45);
		Touch(x, y);
	}

	/// <summary>
	/// Does turning this cell into mat wait for the end of the frame? Noita converts in place only within a cell type
	/// (and a burning cell only into something burnable); anything else is a new cell made after the frame's update.
	/// </summary>
	private bool Waits(int x, int y, ushort mat)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null || SolidAt(t, x, y))
			return false;
		int i = Index(x, y);
		ushort cur = t.Mat[i];
		return cur != mat && !_w.CanChangeDefinition(cur, mat, (t.Flags[i] & CellChunk.Burning) != 0);
	}

	// ---- who gives way -------------------------------------------------------------------------------------------

	/// <summary>Noita's liquid class: liquids, powders and static ground (not rigid-body cells, gases or fire).</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool LiquidClass(ushort o) => _fastFlags is { } ff
		? (ff[o] & NoitaMaterials.FlagLiquidClass) != 0
		: !_m.Rigid[o] && _m.Kind[o] is CellKind.Liquid or CellKind.Powder or CellKind.Solid;
	/// <summary>Only these cells settle into the host's native liquids; Noita-only liquids retain the native motion.</summary>
	private bool HostLiquid(ushort m) => _w.Liquids != null && _r != null && _r.LiquidKind[m] != 0;

	/// <summary>
	/// Can a liquid, powder or slime of material m move into (x, y)? Empty, gas and fire always give way; a liquid-class
	/// cell only on a quarter of tries (26 in 101), when m is denser, and never a powder to a powder. Where the host's
	/// liquid of the same material sits there is no room (it is already full of it).
	/// </summary>
	private bool CanDisplace(int x, int y, ushort m)
	{
		CellChunk t = MovementChunk(x, y);
		if (t == null)
			return false;
		if (SolidAt(t, x, y)) {
			// The native pass rolls once for a placed rigid pixel before rejecting its class.
			if (_w.HasRigidIndex) {
				if (t.HasRigidAt(x & CellChunk.Mask, y & CellChunk.Mask))
					Rand();
			}
			else if (_w.RigidCells is { Count: > 0 } && _w.RigidAt(WorldX(x), WorldY(y)) != null)
				Rand();
			return false;
		}
		int i = Index(x, y);
		ushort o = t.Mat[i];
		CellKind ok = _m.Kind[o];
		if (ok == CellKind.Gas)
			return true; // A real gas cell occupies the pixel even if host liquid projects over it.
		if (o == 0) {
			if (_w.Liquids != null) {
				int lx = i & CellChunk.Mask, ly = i >> CellChunk.Bits;
				ushort hm = t.HostAt(lx, ly);
				if (hm != 0) {
					if (hm == m || (_r != null && _r.LiquidKind[m] != 0 && _r.LiquidKind[m] == _r.LiquidKind[hm]))
						return false;
					bool displacesHost = R101() >= 75;
					if (!LiquidClass(hm) || _m.Sand[m] && _m.Sand[hm] || _m.Density[m] <= _m.Density[hm])
						return false;
					if (displacesHost && (!_w.DisplayOnly || _w.DisplayLiquid))
						t.RequestHostLift(lx, ly);
					_rolled = true;
					return false;
				}
			}
			return true;
		}
		if (ok == CellKind.Fire)
			return true;
		// The native pass draws before testing class, sand and density, even against the same material.
		bool displaces = R101() >= 75;
		if (!LiquidClass(o) || _m.Sand[m] && _m.Sand[o] || _m.Density[m] <= _m.Density[o])
			return false;
		if (displaces)
			return true;
		_rolled = true;
		return false;
	}

	/// <summary>
	/// Can a gas of material m move into (x, y)? Empty always; another gas only on a quarter of tries and when it is
	/// denser (light gas rises through heavy). Host liquid occupies its projected pixels too.
	/// </summary>
	private bool GasCanEnter(int x, int y, ushort m)
	{
		CellChunk t = MovementChunk(x, y);
		if (t == null || SolidAt(t, x, y))
			return false;
		int i = Index(x, y);
		ushort o = t.Mat[i];
		if (o == 0)
			return t.HostAt(x & CellChunk.Mask, y & CellChunk.Mask) == 0;
		CellKind kind = _m.Kind[o];
		if (o == m || kind is not (CellKind.Gas or CellKind.Fire))
			return false;
		// The native pass samples the worker before checking whether an occupied fire cell is gas.
		return R101() >= 75 && kind == CellKind.Gas && _m.Density[o] > _m.Density[m];
	}

	/// <summary>Empty: no cell, no tile, and none of the host's liquid.</summary>
	private bool IsVacant(int x, int y, bool moving = false)
	{
		CellChunk t = moving ? MovementChunk(x, y) : ChunkOf(x, y);
		if (t == null || SolidAt(t, x, y))
			return false;
		int i = Index(x, y);
		return t.Mat[i] == 0 && t.HostAt(i & CellChunk.Mask, i >> CellChunk.Bits) == 0;
	}

	/// <summary>
	/// Something a sticky powder can hold on to: ground (a tile, a stuck or static cell), or a sticky powder that has
	/// rested 20 updates.
	/// </summary>
	private bool Supports(int x, int y)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null)
			return false;
		if (SolidAt(t, x, y))
			return true;
		int i = Index(x, y);
		ushort o = t.Mat[i];
		if (o == 0 || !LiquidClass(o))
			return false;
		if (IsStuck(o, t.Flags[i]))
			return _m.Sand[o] || (t.Flags[i] & CellChunk.Stuck) != 0;
		return _m.Sand[o] && _m.Sticks[o] > 0 && CellChunk.FallStopped(t.Fall[i], t.Flags[i]) && t.Rest[i] >= 20;
	}

	// ---- liquids, powders, slime ---------------------------------------------------------------------------------

	private void UpdateMoving(int x, int y, ushort m, int i)
	{
		CellChunk c = _c;
		if (!_full && c.Rest[i] > SleepRest)
			return;
		c.Stamp[i] = _stamp;
		if (_r != null && _r.LiquidStains[m] != 0)
			StainBeside(x, y, m, i);
		bool powder = _m.Sand[m] || _m.Slime[m];
		// a cell at rest goes when it is next updated (a full frame, or the area waking), as Noita's does
		if (_m.Lifetime[m] > 0 && AgeOf(c, i) >= _m.Lifetime[m]) {
			_w.LiquidExpired?.Invoke(m, _full, _forced, c.CurFull);
			ConvertCell(x, y, 0);
			return;
		}
		int nx = x, ny = y;
		_rolled = _lifted = false;
		// A forced scan still runs motion for cells that belong to the grid.
		bool moved = _m.Sand[m] ? MovePowder(ref nx, ref ny, m) : _m.Slime[m] ? MoveSlime(ref nx, ref ny, m) : MoveLiquid(ref nx, ref ny, m);
		if (_lifted) {
			ReactLifted(m);
			return;
		}
		CellChunk t = ChunkOf(nx, ny);
		int j = Index(nx, ny);
		if (moved) {
			t.Rest[j] = 0;
			Wake(nx, ny + 1);
		}
		else if (_rolled && HostLiquid(m))
			Touch(nx, ny);
		else {
			// only powders and slime count on to RestCap and then wait for full frames; a liquid stops at RestAwake and
			// is updated whenever its area is awake (a burning pool keeps its area awake and burns every frame)
			if (t.Rest[j] < RestAwake)
				Touch(nx, ny);
			if (t.Rest[j] < (powder ? RestCap : RestAwake))
				t.Rest[j]++;
		}
		if (_r != null && (t.Flags[j] & CellChunk.Burning) != 0) {
			BurnTick(nx, ny, m, t, j);
			// burnt out: the cell turns into its flame
			int hp = _r.FireHp[m];
			if (hp >= 0 && RandUpTo(hp) == 0) {
				BurnToFlame(nx, ny, m, t, j);
				return;
			}
		}
		// The native pass publishes the vegetation request instead of checking the cell's reactions on this visit.
		if (_r?.Vegetation[m] != null && AgeOf(t, j) > 2 && t.GroundSprite(j) == null) {
			_w.QueueGroundVegetation(_c, t, j, m);
			return;
		}
		React(nx, ny, m, t, j, _full);
	}

	/// <summary>
	/// Noita's stain pass (<see cref="CellStains"/>): on its roll the cell recolours the cell left of, right of or
	/// below it, unless that is empty, a gas or fire, not stainable, or a liquid (not a sand) of another material, or
	/// of its own when the material doesn't stain itself. The stain is the material's custom colour or the cell's own
	/// shown colour. A tile's pixel goes to the host as an event, and so does a moving body's pixel (a wall of the
	/// step without a material).
	/// </summary>
	private void StainBeside(int x, int y, ushort m, int i)
	{
		if (!CellStains.Goes(Rand()))
			return;
		var (dx, dy) = CellStains.Neighbour(Rand());
		int nx = x + dx, ny = y + dy;
		CellChunk t = ChunkOf(nx, ny);
		if (t == null)
			return;
		int j = Index(nx, ny);
		bool solid = SolidAt(t, nx, ny);
		ushort n = solid ? t.SolidMatAt(j) : t.Mat[j];
		uint stain;
		if (solid && n == 0) {
			// a moving body's pixel (a wall for the step without a material): the host stains it if it is stainable, as
			// Noita's stain pass does a body cell (not a liquid cell, so the sand check doesn't apply)
			stain = _r.StainColor[m];
			if (stain == 0)
				stain = _c.ColourStainAt(i) is var mine and not 0 ? mine : _w.MadeColourAt(_c, i);
			_w.Events.Enqueue(new CellEvent(CellEventKind.Stain, WorldX(nx), WorldY(ny), _r.LiquidStains[m], B: unchecked((int)stain)));
			return;
		}
		if (n == 0 || _m.Kind[n] is CellKind.Gas or CellKind.Fire || !_r.Stainable[n])
			return;
		if (!(_r.StainsSelf[m] && n == m) && _r.LiquidCell[n] && !_r.Sand[n])
			return;
		if (!solid && _m.Rigid[n])
			return;
		stain = _r.StainColor[m];
		if (stain == 0)
			stain = _c.ColourStainAt(i) is var own and not 0 ? own : _w.MadeColourAt(_c, i);
		if (solid) {
			_w.Events.Enqueue(new CellEvent(CellEventKind.Stain, WorldX(nx), WorldY(ny), _r.LiquidStains[m], B: unchecked((int)stain)));
			return;
		}
		uint made = _w.MadeColourAt(t, j), shown = t.ColourStainAt(j) is var s and not 0 ? s : made;
		uint next = CellStains.Next(_r.LiquidStains[m], stain, made, shown);
		if (next == shown)
			return;
		t.SetStain(j, next == made ? 0 : next);
		t.RenderDirty = true;
	}

	/// <summary>Cells per frame beyond the first: f = speed − 1, a step per started 2.</summary>
	private static int ExtraSteps(float vy) => vy <= 1 ? 0 : (int)MathF.Ceiling((vy - 1) / 2);

	/// <summary>
	/// The sideways step of a falling cell, rolled again on some of its steps: with little sideways speed −1, 0 or +1
	/// (1/8, 6/8, 1/8), otherwise its direction.
	/// </summary>
	private int RollDx(float vx)
	{
		if (MathF.Abs(vx) >= 1)
			return Math.Sign(vx);
		int r = Rand() & 7;
		return r == 1 ? -1 : r == 2 ? 1 : 0;
	}

	private enum FallingSound { None, Grain, Liquid }
	private const byte EndedFirstLiquidFall = byte.MaxValue;

	/// <summary>
	/// A fall: the first step into (x + firstDx, y + 1), already found open, then the further steps for speed vy (down or
	/// diagonally down); returns false when one of those was blocked. Steps through empty cells are made as one swap at
	/// the end of the run (the same cells end up where stepping would put them). A cell that <paramref name="merges"/>
	/// leaves the grid where a step is blocked by a falling cell not yet updated (<see cref="Merges"/>).
	/// </summary>
	private bool Fall(ref int x, ref int y, ushort m, int firstDx, float vy, float vx, int reroll128, bool merges,
		FallingSound sound, float previousSpeed, bool ordinaryLiquid = false)
	{
		Wake(x, y - 1);
		int sx = x, sy = y;
		if (!IsEmptyFor(x + firstDx, y + 1, m)) {
			Swap(x, y, x + firstDx, y + 1);
			sx += firstDx;
			sy++;
		}
		x += firstDx;
		y++;
		// The first move sees the stored speed. Later steps see this update's increased fall speed.
		if (previousSpeed > 1f)
			AddFallingSound(sound, x, y, previousSpeed);
		bool trackSteps = sound != FallingSound.None && vy > 1f;
		int dx = firstDx, steps = ExtraSteps(vy);
		bool open = true;
		for (int s = 0; s < steps && s < MaxReach - 1; s++) {
			if ((Rand() & 127) < reroll128)
				dx = RollDx(vx);
			int tx = x + dx, ty = y + 1;
			if (IsEmptyFor(tx, ty, m)) {
				if (trackSteps)
					AddFallingSound(sound, tx, ty, vy);
				x = tx;
				y = ty;
				continue;
			}
			if (x != sx || y != sy) {
				Swap(sx, sy, x, y);
				sx = x;
				sy = y;
			}
			if (!CanDisplace(tx, ty, m)) {
				open = false;
				if (ordinaryLiquid && ChunkOf(tx, ty) != null)
					EndFirstLiquidFall(x, y, impact: true);
				if (merges && Merges(x, y, tx, ty))
					return false;
				break;
			}
			Swap(x, y, tx, ty);
			if (trackSteps)
				AddFallingSound(sound, tx, ty, vy);
			x = sx = tx;
			y = sy = ty;
		}
		if (x != sx || y != sy)
			Swap(sx, sy, x, y);
		return open;
	}

	private void EndFirstLiquidFall(int x, int y, bool impact)
	{
		CellChunk chunk = ChunkOf(x, y);
		int i = Index(x, y);
		int age = chunk.LiquidFallAge(i);
		if (age == EndedFirstLiquidFall)
			return;
		// The native pass admits the first blocked extra step only after at least 16 updates of falling.
		if (impact && age >= 16 && _w.TrackLiquidFlowSound)
			_c.LiquidDropletSound += new System.Numerics.Vector3(WorldX(x), WorldY(y), 1f);
		chunk.SetLiquidMotion(i, chunk.LiquidTurns(i), EndedFirstLiquidFall);
		chunk.ProjectionDirty = true;
	}

	/// <summary>
	/// Noita's last-updated frame, written after the sleep check, moved or not, and carried when displaced.
	/// </summary>
	private bool Updated(CellChunk b, int i) => b.Stamp[i] == _stamp;

	/// <summary>
	/// Noita's merge of a falling cell: a blocker with positive downward speed and an older update stamp lifts the
	/// cell at (x, y) from the grid. The world places it again above after the passes (<see
	/// cref="CellWorld.Rehome"/>). Nothing marks the spot it leaves.
	/// </summary>
	private bool Merges(int x, int y, int bx, int by)
	{
		CellChunk b = ChunkOf(bx, by);
		if (b == null || SolidAt(b, bx, by))
			return false;
		int bi = Index(bx, by);
		ushort bm = b.Mat[bi];
		if (bm == 0 || !LiquidClass(bm) || Updated(b, bi) || !HasDownwardSpeed(b, bi, bm))
			return false;
		CellChunk t = ChunkOf(x, y);
		int i = Index(x, y);
		_c.Lifted.Add(LiftedCell.Of(t, i, WorldX(x), WorldY(y)));
		t.TakeGroundSprite(i);
		t.SetNaturalBoxHeat(i, false);
		t.SetTerminalBoxHeat(i, false);
		t.SetBarrelWater(i,false);
		t.Mat[i] = 0;
		t.Life[i] = t.Rest[i] = t.Fall[i] = t.Flags[i] = 0;
		t.SetVerticalSpeedBits(i, 0);
		t.Heat[i] = 0;
		t.Vx[i] = 0;
		t.Born[i] = 0;
		t.SetCharge(i, null);
		t.SetDamage(i, 0);
		t.SetMade(i, 0);
		t.SetFragment(i, default);
		t.SetStain(i, 0);
		Interlocked.Decrement(ref t.Population);
		t.MarkBlock(x & CellChunk.Mask, y & CellChunk.Mask, (int)_w.Frame, _w.Liquids != null);
		t.InvalidatePool(CellChunk.BlockOf(x & CellChunk.Mask, y & CellChunk.Mask));
		t.ProjectionDirty = t.RenderDirty = true;
		_lifted = true;
		return true;
	}

	// The native pass reads the stored vertical speed. Powder and slime move their first pixel at zero speed.
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool HasDownwardSpeed(CellChunk chunk, int i, ushort material) =>
		chunk.VerticalSpeedBits(i) != 0 || _m.Gravity[material] > 0 && chunk.Fall[i] > (_m.KeepsPausedFall(material) ? 1 : 0);

	/// <summary>No cell, no tile, and no host liquid at (x, y).</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool IsEmptyFor(int x, int y, ushort m)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null || SolidAt(t, x, y))
			return false;
		int i = Index(x, y);
		return t.Mat[i] == 0 && (_w.Liquids == null || t.HostAt(i & CellChunk.Mask, i >> CellChunk.Bits) == 0);
	}

	private bool MoveLiquid(ref int x, ref int y, ushort m)
	{
		int y0 = y;
		int i = Index(x, y);
		CellChunk c = ChunkOf(x, y);
		float g = _m.Gravity[m];
		int n = c.Fall[i];
		float exactSpeed = c.ExplicitVerticalSpeed(i);
		float vx = c.Vx[i];
		bool fell = false, side = false;
		// turns since the last fall
		int wander = c.LiquidTurns(i);
		bool hostLiquid = HostLiquid(m);
		bool wanders = !hostLiquid || wander < WanderLimit || Pressed(x, y);
		// fall: one cell regardless of gravity, then a quarter of liquid_gravity more speed per frame
		bool below;
		// already falling: its speed at least a quarter of its gravity before this move
		bool falling = g <= 0 || n > 0;
		FallingSound sound = LiquidSoundKind;
		float sideSoundSpeed = 0f;
		if (CanDisplace(x, y + 1, m)) {
			float previousSpeed = sound != FallingSound.None ? exactSpeed > 0 ? exactSpeed : _m.FallSpeed(m, n) : 0f;
			int dropAge = c.LiquidFallAge(i);
			if (dropAge < EndedFirstLiquidFall - 1)
				c.SetLiquidMotion(i, wander, dropAge + 1);
			n = Math.Min(n + 1, 254);
			// The native pass publishes the increased speed before an extra step can queue the cell.
			c.Fall[i] = (byte)n;
			float speed = _m.FallSpeed(m, n);
			if (exactSpeed > 0) {
				exactSpeed += g * 0.25f;
				speed = exactSpeed;
				c.SetVerticalSpeed(i, exactSpeed);
			}
			if (!Fall(ref x, ref y, m, 0, speed, vx, 64, falling, sound, previousSpeed, ordinaryLiquid: true)) {
				n = 0;
				exactSpeed = 0;
			}
			// Preserve the movement helper's vy for an immediately following side step, even when the host will settle it.
			else if (sound != FallingSound.None)
				sideSoundSpeed = speed;
			if (_lifted)
				return true;
			fell = true;
			below = CanDisplace(x, y + 1, m);
		}
		else if (falling && Merges(x, y, x, y + 1))
			return true;
		else {
			// The native pass clears the blocked fall before the independent surface-flow check.
			n = 0;
			exactSpeed = 0;
			below = CanDisplace(x, y + 1, m);
		}
		if (!below) {
			if (ChunkOf(x, y + 1) != null)
				EndFirstLiquidFall(x, y, impact: false);
			// flow: only one side open pushes the cell that way (puddles spread from their edges); not on a falling liquid
			CellChunk b = ChunkOf(x, y + 1);
			int bi = Index(x, y + 1);
			bool liquidBelow = b != null && !SolidAt(b, x, y + 1) && b.Mat[bi] != 0 && LiquidClass(b.Mat[bi]);
			bool fallingBelow = liquidBelow && HasDownwardSpeed(b, bi, b.Mat[bi]);
			if (!fallingBelow && wanders) {
				// The native pass tries right first, then tests each side again for leftward flow. Each density test against an
				// occupied cell advances the worker RNG.
				if (CanDisplace(x + 1, y, m) && !CanDisplace(x - 1, y, m)) {
					if (vx < 0) wander++;
					vx += _m.FlowSpeed[m];
					if (vx >= 1) {
						Wake(x - 1, y);
						Swap(x, y, x + 1, y);
						x++;
						if (sideSoundSpeed > 1f)
							AddFallingSound(sound, x, y, sideSoundSpeed);
						vx *= _m.Damping[m];
						side = true;
					}
				}
				else if (CanDisplace(x - 1, y, m) && !CanDisplace(x + 1, y, m)) {
					if (vx > 0) wander++;
					vx -= _m.FlowSpeed[m];
					if (vx <= -1) {
						Wake(x + 1, y);
						Swap(x, y, x - 1, y);
						x--;
						if (sideSoundSpeed > 1f)
							AddFallingSound(sound, x, y, sideSoundSpeed);
						vx *= _m.Damping[m];
						side = true;
					}
				}
			}
		}
		if (!wanders)
			vx = 0;
		// momentum: keeps going while fast enough; a wall leaves the speed for the next frame. Steps through empty cells
		// are made as one swap at the end of the run
		int rx = x;
		for (int s = 0; MathF.Abs(vx) >= 1 && s < MaxReach; s++) {
			int d = Math.Sign(vx);
			if (!IsEmptyFor(x + d, y, m)) {
				if (x != rx) {
					Swap(rx, y, x, y);
					rx = x;
				}
				if (!CanDisplace(x + d, y, m))
					break;
				if (s == 0)
					Wake(x - d, y);
				Swap(x, y, x + d, y);
				rx = x + d;
			}
			else if (s == 0)
				Wake(x - d, y);
			x += d;
			if (sideSoundSpeed > 1f)
				AddFallingSound(sound, x, y, sideSoundSpeed);
			vx *= _m.Damping[m];
			side = true;
		}
		if (x != rx)
			Swap(rx, y, x, y);
		// The native pass samples below again before considering a diagonal, even when the earlier flow check could enter.
		if (!fell && !side && MathF.Abs(vx) < 1 && !CanDisplace(x, y + 1, m)) {
			int d = (Rand() & 1) == 0 ? 1 : -1;
			for (int pass = 0; pass < 2; pass++, d = -d) {
				if (CanDisplace(x + d, y + 1, m)) {
					// The native pass wakes the diagonal opposite the landing direction.
					Wake(x - d, y - 1);
					Swap(x, y, x + d, y + 1);
					x += d;
					y++;
					vx = d;
					side = true;
					break;
				}
			}
		}
		c = ChunkOf(x, y);
		i = Index(x, y);
		c.Fall[i] = (byte)n;
		if (c.VerticalSpeeds != null) c.SetVerticalSpeed(i, exactSpeed);
		c.Vx[i] = vx;
		bool down = fell || y != y0;
		if (!down) EndFirstLiquidFall(x, y, impact: false);
		c.SetLiquidMotion(i, down ? 0 : Math.Min(WanderLimit, wander), c.LiquidFallAge(i));
		return fell || side;
	}

	/// <summary>Liquid or powder right above (with it on top, the cell goes on spreading).</summary>
	private bool Pressed(int x, int y)
	{
		CellChunk t = ChunkOf(x, y - 1);
		if (t == null || SolidAt(t, x, y - 1))
			return false;
		ushort o = t.Mat[Index(x, y - 1)];
		return o != 0 && _m.Kind[o] is CellKind.Liquid or CellKind.Powder;
	}

	private FallingSound LiquidSoundKind => _w.TrackLiquidFlowSound ? FallingSound.Liquid : FallingSound.None;

	private void AddFallingSound(FallingSound sound, int x, int y, float speed)
	{
		var weighted = new System.Numerics.Vector3(WorldX(x) * speed, WorldY(y) * speed, speed);
		if (sound == FallingSound.Grain)
			_c.GrainSound += weighted;
		else {
			_c.LiquidFlowSound += weighted;
			_c.LiquidFlowSoundMoves++;
		}
	}

	private bool MovePowder(ref int x, ref int y, ushort m)
	{
		int i = Index(x, y);
		CellChunk c = ChunkOf(x, y);
		if (_m.Sticks[m] > 0 && TryStick(x, y, c, i))
			return false;
		float g = _m.Gravity[m];
		byte n = c.Fall[i];
		float exactSpeed = c.ExplicitVerticalSpeed(i);
		bool descending = !CellChunk.FallStopped(n, c.Flags[i]);
		// a falling grain hesitates now and then, the lighter the more (sand 5%, soil 25%)
		if (descending && R01() < (1 - g) * 0.5f) {
			Touch(x, y);
			return false;
		}
		FallingSound sound = _w.TrackGrainSound ? FallingSound.Grain : FallingSound.None;
		float previousSpeed = sound != FallingSound.None ? exactSpeed > 0 ? exactSpeed : _m.SpeedFromFall(m, n) : 0f;
		bool moved = false;
		if (CanDisplace(x, y + 1, m)) {
			// the first frame of a fall is one cell at speed 0; a grain that starts falling merges into a falling cell
			// right below its first step, one already falling where a further step is blocked
			bool started = !descending;
			descending = true;
			n = started ? (byte)1 : (byte)Math.Min(n + 1, 254);
			// The native pass stores the accelerated speed before an extra step can lift the grain.
			c.Fall[i] = n;
			c.Flags[i] &= unchecked((byte)~CellChunk.FallPaused);
			if (exactSpeed > 0) {
				exactSpeed = started ? 0 : exactSpeed + g * 0.25f;
				c.SetVerticalSpeed(i, exactSpeed);
			}
			float speed = exactSpeed > 0 ? exactSpeed : _m.FallSpeed(m, n - 1);
			if (!Fall(ref x, ref y, m, 0, speed, 0, 64, !started, sound, previousSpeed)) {
				n = 1;
				exactSpeed = 0;
			}
			if (_lifted || started && Merges(x, y, x, y + 1))
				return true;
			moved = true;
		}
		else if (_m.Viscosity[m] < 100 && R101() < _m.Viscosity[m]) {
			// a pile's slope: down-left first, then down-right
			for (int d = -1; d <= 1; d += 2) {
				if (CanDisplace(x + d, y + 1, m)) {
					Wake(x, y - 1);
					Swap(x, y, x + d, y + 1);
					x += d;
					y++;
					if (previousSpeed > 1f)
						AddFallingSound(sound, x, y, previousSpeed);
					n = Math.Max(n, (byte)1); // The native passes set the falling mode and keep the stored speed.
					descending = true;
					moved = true;
					break;
				}
			}
		}
		// The native pass changes the movement mode while leaving the raw speed for later arrivals to read.
		if (!moved && !IsVacant(x + 1, y) && !IsVacant(x - 1, y))
			descending = false;
		c = ChunkOf(x, y);
		i = Index(x, y);
		c.Fall[i] = n;
		if (c.VerticalSpeeds != null) c.SetVerticalSpeed(i, exactSpeed);
		c.Flags[i] = (byte)((c.Flags[i] & ~CellChunk.FallPaused) | (!descending && n != 0 ? CellChunk.FallPaused : 0));
		return moved;
	}

	private bool SlimeGroundAt(int x, int y)
	{
		CellChunk c = ChunkOf(x, y);
		if (c == null) return false;
		if (SolidAt(c, x, y)) return _w.HasRigidIndex
			? !c.HasRigidAt(x & CellChunk.Mask, y & CellChunk.Mask)
			: _w.RigidAt(c, x & CellChunk.Mask, y & CellChunk.Mask) == null;
		int i = Index(x, y);
		ushort m = c.Mat[i];
		return m != 0 && LiquidClass(m) && (IsStuck(m, c.Flags[i]) ||
			_m.Sand[m] && _r?.SandNeverBox2D[m] != true && CellChunk.FallStopped(c.Fall[i], c.Flags[i]));
	}

	private bool MoveSlime(ref int x, ref int y, ushort m)
	{
		int i = Index(x, y);
		CellChunk c = ChunkOf(x, y);
		int n = c.Fall[i];
		float exactSpeed = c.ExplicitVerticalSpeed(i);
		bool descending = (c.Flags[i] & CellChunk.FallPaused) == 0;
		float vx = c.Vx[i];
		FallingSound sound = LiquidSoundKind;
		float previousSpeed = sound != FallingSound.None ? exactSpeed > 0 ? exactSpeed : _m.SpeedFromFall(m, (byte)n) : 0f;
		int dx = 0;
		// creeps diagonally along whatever is beside it
		int first = (Rand() & 1) == 0 ? 1 : -1;
		for (int pass = 0, s = first; pass < 2; pass++, s = -s) {
			if (!IsVacant(x + s, y) && CanDisplace(x + s, y + 1, m)) {
				vx = dx = s;
				break;
			}
		}
		bool moved = false;
		if (CanDisplace(x + dx, y + 1, m)) {
			// The native pass checks the ground just above the new position after moving one pixel. On a straight swap, the
			// displaced pixel will be there. On a diagonal, the side pixel is already there.
			bool underGround = SlimeGroundAt(x + dx, dx == 0 ? y + 1 : y);
			float speed = 0;
			if (!underGround) {
				n = descending ? Math.Min(n + 1, 254) : 1;
				if (exactSpeed > 0) exactSpeed = descending ? exactSpeed + _m.Gravity[m] * 0.25f : 0;
				descending = true;
				speed = exactSpeed > 0 ? exactSpeed : _m.FallSpeed(m, n - 1);
			}
			// The slime path keeps the cell in the grid and resets its speed when a further step is blocked. Slime keeps its
			// first diagonal until a reroll, then samples a direction independently of its stored vx.
			if (!Fall(ref x, ref y, m, dx, speed, 0f, 12, merges: false, sound, previousSpeed)) {
				n = 1;
				exactSpeed = 0;
			}
			moved = true;
		}
		else if (!(_m.Viscosity[m] < 100 && R101() < _m.Viscosity[m])) {
			for (int d = -1; d <= 1; d += 2) {
				if (CanDisplace(x + d, y + 1, m)) {
					Wake(x, y - 1);
					Swap(x, y, x + d, y + 1);
					x += d;
					y++;
					if (previousSpeed > 1f)
						AddFallingSound(sound, x, y, previousSpeed);
					n = Math.Max(n, 1); // The native passes keep the stored speed on the slope.
					descending = true;
					moved = true;
					break;
				}
			}
			if (!moved) {
				// The native pass nudges slime away from its one blocked side after both slopes fail.
				bool leftVacant = IsVacant(x - 1, y), rightVacant = IsVacant(x + 1, y);
				if (leftVacant != rightVacant) {
					descending = false;
					int side = rightVacant ? 1 : -1;
					vx += side * .9f;
					if (MathF.Abs(vx) >= 1f) {
						Swap(x, y, x + side, y);
						x += side;
						vx -= side;
						moved = true;
					}
				}
				else if (!leftVacant)
					descending = false;
			}
		}
		c = ChunkOf(x, y);
		i = Index(x, y);
		// The native passes change the movement mode while retaining.
		c.Fall[i] = (byte)n;
		if (c.VerticalSpeeds != null) c.SetVerticalSpeed(i, exactSpeed);
		c.Flags[i] = (byte)((c.Flags[i] & ~CellChunk.FallPaused) |
			(!descending && n != 0 ? CellChunk.FallPaused : 0));
		c.Vx[i] = vx;
		return moved;
	}

	/// <summary>
	/// A sticky powder holds on: a fixed hash of its position picks the ceiling (2 in 3) or a wall (left on even rows,
	/// right on odd), and it sticks when that neighbour supports it.
	/// </summary>
	private bool TryStick(int x, int y, CellChunk c, int i)
	{
		// The native pass chooses support from the absolute grid position without advancing the worker.
		int wx = WorldX(x), wy = WorldY(y);
		int position = unchecked(wx + 0x67577458 + wy * 91);
		int state = unchecked((position ^ (position >> 13)) * (int)NoitaRandom.EngineMultiplier + (int)NoitaRandom.EngineIncrement);
		int bits = (state ^ (state >> ((wx & 15) + 1))) & NoitaRandom.LcgMask;
		int side = bits % 3 != 0 ? 0 : (wy & 1) == 0 ? -1 : 1;
		if (!Supports(x + side, side == 0 ? y - 1 : y))
			return false;
		c.Flags[i] = (byte)((c.Flags[i] & ~CellChunk.FallPaused) | CellChunk.Stuck);
		c.Vx[i] = side;
		c.Fall[i] = 0;
		c.SetVerticalSpeedBits(i, 0);
		return true;
	}

	// ---- stuck and static cells ----------------------------------------------------------------------------------

	private void UpdateStuck(int x, int y, ushort m, int i)
	{
		CellChunk c = _c;
		bool rigid = _m.Rigid[m];
		if (_full && R101() <= 19) {
			if (_m.Sticks[m] > 0 && !rigid) {
				int side = (c.Flags[i] & CellChunk.Stuck) != 0 ? Math.Sign(c.Vx[i]) : 0;
				// The native pass releases a cell and ends this visit. With support it can also drop into an empty cell below.
				if (!Supports(x + side, side == 0 ? y - 1 : y) || R101() < _m.Sticks[m] && IsVacant(x, y + 1)) {
					c.Flags[i] = (byte)((c.Flags[i] & ~(CellChunk.Stuck | CellChunk.FallPaused)) | (_m.Static[m] ? CellChunk.Loose : 0));
					c.Vx[i] = 0;
					c.Fall[i] = 0;
					c.SetVerticalSpeedBits(i, 0);
					c.Rest[i] = 0;
					Touch(x, y);
					return;
				}
			}
			if (_r != null && _r.NormalMax[m] > 0 && R101() < 50) {
				React(x, y, m, c, i, normal: true);
				return;
			}
		}
		else if (_r != null && _r.FastMax[m] > 0) {
			React(x, y, m, c, i, normal: false);
			return;
		}
		bool burning = (c.Flags[i] & CellChunk.Burning) != 0;
		// a lone static pixel with nothing on any side disappears
		if (!burning && _full && !rigid && IsVacant(x, y - 1) && IsVacant(x, y + 1) && IsVacant(x - 1, y) && IsVacant(x + 1, y)) {
			// The native pass qualifies the pixel; its conversion queues removal on the worker. At a Terraria pool's moving
			// sub-tile surface return its frozen volume to the liquid below.
			ushort liquid = PoolLiquidUnderIce(x, y, m);
			ConvertCell(x, y, liquid);
			if (liquid == 0) Interlocked.Increment(ref _w.LonePixelsGone);
			return;
		}
		if (burning && _r != null) {
			BurnTick(x, y, m, c, i);
			// a moist biome puts the fire out now and then (fire_extinguish_chance F: rand % 100 + 1 < F)
			if (_mods.Extinguish > 0 && Rand() % 100 + 1 < _mods.Extinguish) {
				c.Flags[i] &= unchecked((byte)~CellChunk.Burning);
				c.SetNaturalBoxHeat(i, false);
				c.SetTerminalBoxHeat(i, false);
				Touch(x, y);
			}
			int hp = _r.FireHp[m];
			if (hp < 0)
				return;
			// burns out at 1 / (fire_hp + 1); an exposed one far more often (30 / (fire_hp + 1) with air on the side it looks at)
			if (RandUpTo(hp) == 0 || RandUpTo(hp) <= 29 && ExposedSide(x, y))
				BurnToFlame(x, y, m, c, i);
		}
	}

	private bool ExposedSide(int x, int y)
	{
		int d = WorkerSide(x, y);
		return IsVacant(x + OX[d], y + OY[d]);
	}

	// The grid worker tries the opposite side if its first pick is outside the worker.
	private int WorkerSide(int x, int y)
	{
		int d = (Rand() & 3) ^ 2;
		return ChunkOf(x + OX[d], y + OY[d]) == null ? d ^ 1 : d;
	}

	// ---- gases ---------------------------------------------------------------------------------------------------

	private bool GasPagePending(int dx, int dy, Func<int, int, bool> pending)
	{
		int index = (dy + 1) * 3 + dx + 1;
		if (_nb[index] != null) return false;
		int bit = 1 << index;
		if ((_testedGasNeighbours & bit) == 0) {
			_testedGasNeighbours |= bit;
			if (pending(_c.CX + dx, _c.CY + dy)) _pendingGasNeighbours |= bit;
		}
		return (_pendingGasNeighbours & bit) != 0;
	}

	private bool GasNeedsBaseline(int x, int y, Func<int, int, bool> pending)
	{
		int dx = x == 0 ? -1 : x == CellChunk.Mask ? 1 : 0;
		int dy = y == 0 ? -1 : y == CellChunk.Mask ? 1 : 0;
		return dx != 0 && GasPagePending(dx, 0, pending) || dy != 0 && GasPagePending(0, dy, pending) ||
			dx != 0 && dy != 0 && GasPagePending(dx, dy, pending);
	}

	private void UpdateGas(int x, int y, ushort m, int i)
	{
		CellChunk c = _c;
		c.Stamp[i] = _stamp;
		// A cooperative plume at an unloaded edge has no local destination yet. Keep this
		// cell pending before reactions or the movement roll can modify either page.
		if (_w.GasNeighbourPending is { } pending && GasNeedsBaseline(x, y, pending)) {
			Interlocked.Increment(ref _w.DeferredGasVisits);
			Touch(x, y);
			return;
		}
		// a gas's lifetime counts its own moves
		if (_m.Lifetime[m] > 0 && c.Life[i] == 0) {
			ConvertCell(x, y, 0);
			return;
		}
		// Liquid above the gas must become a cell before it can fall into this opening.
		if (_r != null && _w.Liquids != null && (!_w.DisplayOnly || _w.DisplayLiquid) &&
			ChunkOf(x, y - 1) is { } above && !SolidAt(above, x, y - 1)) {
			int lx = x & CellChunk.Mask, ly = (y - 1) & CellChunk.Mask;
			if (above.Mat[Index(x, y - 1)] == 0 && _r.LiquidKind[above.HostAt(lx, ly)] > 0)
				above.RequestGasContact(lx, ly);
		}
		bool still = _m.Static[m];
		int idle = c.Fall[i];
		if (!_full && idle >= 100)
			return;
		int nx = x, ny = y;
		bool moved = false;
		// The native pass reads the current idle byte before the native pass marks a static gas as dormant.
		if (still)
			idle = 100;
		else {
			if (R101() > _m.GasSpeed[m]) {
				// the speed roll lost: no move and no reactions this update; awake under an open cell
				if (GasCanEnter(x, y - 1, m))
					Touch(x, y);
				return;
			}
			else {
				// a hot gas (smoke from fanned flames) cools by 0–2 a move; its heat is its fire's and spreads fire
				int hot = c.Rest[i];
				if (hot > 0 && _r != null) {
					hot = Math.Max(0, hot - Rand() % 3);
					c.Rest[i] = (byte)hot;
					c.Heat[i] = (sbyte)Math.Min(hot, sbyte.MaxValue);
					if (R101() < hot)
						Spread(x, y, hot);
				}
				if ((c.Flags[i] & CellChunk.Burning) != 0)
					BurnTick(x, y, m, c, i);
				if (c.Mat[i] != m)
					return;
				int dir = c.Vx[i] >= 0 ? 1 : -1;
				if (R101() < _m.GasUp[m] && GasCanEnter(x, y - 1, m)) {
					ny--;
					moved = true;
					idle = 0;
				}
				else if (R101() < _m.GasSide[m]) {
					if (GasCanEnter(x + dir, y, m)) {
						nx += dir;
						moved = true;
					}
					else if (GasCanEnter(x - dir, y, m)) {
						dir = -dir;
						nx += dir;
						moved = true;
					}
				}
				if (!moved && R101() < _m.GasDown[m] && IsVacant(x, y + 1, moving: true)) {
					ny++;
					moved = true;
					idle = 0;
				}
				if (moved) {
					// Gas cell movement schedules the destination after the swap.
					Swap(x, y, nx, ny, wakeSource: false);
					CellChunk t = ChunkOf(nx, ny);
					int j = Index(nx, ny);
					t.Vx[j] = dir;
					if (_m.Lifetime[m] > 0 && t.Life[j] > 0)
						t.Life[j]--;
					else if (_m.Lifetime[m] == 0 && t.Life[j] < ushort.MaxValue)
						t.Life[j]++;
				}
				else {
					c.Vx[i] = dir;
					idle = Math.Min(idle + 1, 100);
				}
			}
		}
		CellChunk g = ChunkOf(nx, ny);
		int k = Index(nx, ny);
		g.Fall[k] = (byte)idle;
		// only a gas that couldn't move reacts (the native pass returns after a move): rising alcohol gas doesn't
		// evaporate into the air it rises through
		if (moved)
			return;
		// The native pass keeps a stopped gas active only when it can enter the cell above.
		if (idle < 100 && GasCanEnter(nx, ny - 1, m))
			Touch(nx, ny);
		React(nx, ny, m, g, k, _full);
	}

	// ---- fire ----------------------------------------------------------------------------------------------------

	/// <summary>
	/// A fire cell spreads twice per visit and tries to rise on 35 in 101 draws. A rise can be visited again during
	/// the same bottom-up sweep. The stationary reaction path first tests a one-in-sixteen removal.
	/// </summary>
	private void UpdateFire(int x, int y, ushort m)
	{
		int index = Index(x, y);
		sbyte heat = _c.Heat[index];
		bool naturalHeat = _c.HasNaturalBoxHeat(index), terminalHeat = _c.HasTerminalBoxHeat(index);
		Spread(x, y, heat, naturalHeat, terminalHeat);
		Spread(x, y, heat, naturalHeat, terminalHeat);
		if (R101() < 35) {
			if (IsVacant(x, y - 1, moving: true)) {
				// Fire cell movement marks its new position after publishing both slots.
				Swap(x, y, x, y - 1, wakeSource: false);
				return;
			}
			if (R101() < 35)
				return;
			int d = R101() < 50 ? -1 : 1;
			if (IsVacant(x + d, y, moving: true)) {
				Swap(x, y, x + d, y, wakeSource: false);
				return;
			}
			if (IsVacant(x - d, y, moving: true)) {
				Swap(x, y, x - d, y, wakeSource: false);
				return;
			}
			ScorchAboveFire(x, y);
		}
		Touch(x, y);
		if ((Rand() & 15) == 0) {
			ConvertCell(x, y, 0);
			return;
		}
		React(x, y, m, _c, index, normal: true);
	}

	// The native pass darkens up to six sand or rigid pixels when fire cannot rise or move sideways.
	private void ScorchAboveFire(int x, int y)
	{
		if (!ScorchableSurface(x, y - 1, out var chunk, out var body, out int i) || R101() >= 20) return;
		float amount = .2f + (.35f - .2f) * R01();
		int depth = 1 + Rand() % 6;
		Darken(chunk, i, body, amount);
		for (int step = 2; step <= depth; step++) {
			amount *= .6f + (.8f - .6f) * R01();
			int col = x + Rand() % 3 - 1;
			if (!ScorchableSurface(col, y - step, out chunk, out body, out i)) break;
			Darken(chunk, i, body, amount);
		}
	}

	private bool ScorchableSurface(int col, int row, out CellChunk c, out RigidCell rigid, out int cell)
	{
		c = ChunkOf(col, row);
		cell = Index(col, row);
		rigid = c != null ? _w.RigidAt(c, col & CellChunk.Mask, row & CellChunk.Mask) : _w.RigidAt(WorldX(col), WorldY(row));
		return rigid != null || c != null && c.Mat[cell] != 0 && _m.Sand[c.Mat[cell]];
	}

	private void Darken(CellChunk c, int i, RigidCell rigid, float amount)
	{
		if (rigid != null) {
			uint next = CellStains.Scorch(rigid.Colour, amount);
			if (next != rigid.Colour) {
				rigid.Colour = next;
				_w.MarkRigidMutated();
			}
			return;
		}
		uint made = _w.MadeColourAt(c, i);
		uint shown = c.ColourStainAt(i) is var tint and not 0 ? tint : made;
		uint scorched = CellStains.Scorch(shown, amount);
		if (scorched == shown) return;
		c.SetStain(i, scorched == made ? 0 : scorched);
		c.RenderDirty = true;
	}

	// ---- burning -------------------------------------------------------------------------------------------------

	private void AddFireSound(int x, int y, ushort material)
	{
		if (!_w.TrackFireSound || _fanning)
			return;
		var sample = new System.Numerics.Vector3(WorldX(x), WorldY(y), 1f);
		if (_m.Kind[material] == CellKind.Gas)
			_c.GasFireSound += sample;
		else
			_c.WoodFireSound += sample;
	}

	/// <summary>
	/// A burning cell's update: a flame above it now and then (generates_flames), which is also how it gets air; without
	/// air its fire cools a degree a frame and goes out (requires_oxygen); then smoke, an explosive material's blast,
	/// or spread. Workers share one queued blast per frame. A converter submits straight to the owning world.
	/// </summary>
	private void BurnTick(int x, int y, ushort m, CellChunk c, int i)
	{
		bool naturalHeat = c.HasNaturalBoxHeat(i);
		if (naturalHeat && _fanning) { _w.NoteNaturalHeatBoundary(); return; }
		bool terminalHeat = c.HasTerminalBoxHeat(i);
		BurnTick(x, y, m, ref c.Flags[i], ref c.Heat[i], _m.Rigid[m], _fanning,
			naturalHeat: naturalHeat, terminalHeat: terminalHeat);
		if (terminalHeat && (c.Flags[i] & CellChunk.Burning) == 0)
			c.SetTerminalBoxHeat(i, false);
		if (naturalHeat && (c.Flags[i] & CellChunk.Burning) == 0)
			c.SetNaturalBoxHeat(i, false);
	}

	private void BurnTick(int x, int y, ushort m, ref byte flags, ref sbyte temperature, bool rigid, bool warmGas, bool naturalHeat = false, bool terminalHeat = false)
	{
		if (_r == null)
			return;
		int heat = temperature;
		bool placed = false;
		if (_r.GeneratesFlames[m] > 0 && R101() < _r.GeneratesFlames[m]) {
			float warm = 0.75f + 0.54f * R01();
			int fx = x - 1 + Rand() % 3;
			if (IsVacant(fx, y - 1)) {
				if (!naturalHeat || _m.Kind[_r.FlameMaterial[m]] == CellKind.Fire)
					Make(fx, y - 1, _r.FlameMaterial[m], false, naturalHeat, terminalHeat);
				// The fire event is at the new flame, but the worker audio sample is at its burning source.
				_w.EmitFire(WorldX(fx), WorldY(y - 1), 1, deferred: !_fanning);
				AddFireSound(x, y, m);
				placed = true;
				if (warmGas)
					Warm(fx, y - 1, heat * warm);
			}
		}
		if (_r.RequiresOxygen[m]) {
			heat = placed ? _r.TemperatureOfFire[m] : unchecked((sbyte)(heat - 1));
			if (heat < 1)
				flags &= unchecked((byte)~CellChunk.Burning);
		}
		temperature = (sbyte)heat;
		if (_r.GeneratesSmoke[m] > 0 && R101() < _r.GeneratesSmoke[m]) {
			float warm = 0.75f + 0.54f * R01();
			int sx = x - 1 + Rand() % 3;
			if (IsVacant(sx, y - 1)) {
				Make(sx, y - 1, _r.SmokeMaterial[m], true);
				if (warmGas)
					Warm(sx, y - 1, heat * warm);
			}
		}
		if (!naturalHeat && !rigid && _r.ExplodesWhenBurnt[m] && (_fanning || Volatile.Read(ref _w.BurnExplosionQueued) == 0)) {
			float need = _r.ExplosionDamageRequired[m];
			// The native pass reads the count once. The native pass records the request before incrementing it.
			if (R01() * Math.Min(need + 0.5f, 100) >= need) {
				float radius = NoitaMaterials.BurnExplosionRadius(_r.ExplosionPower[m], R01());
				_w.EmitBurnExplosion(WorldX(x), WorldY(y), m, radius, _fanning ? null : _c);
				return;
			}
		}
		Touch(x, y);
		if ((flags & CellChunk.Burning) != 0)
			Spread(x, y, heat, naturalHeat, terminalHeat);
	}

	private void UpdateRigid(int x, int y, RigidCell cell)
	{
		if (_r == null) return;
		_w.RigidVisited?.Invoke(WorldX(x), WorldY(y), cell.Material, _full);
		using var source = CellOrigin.Enter(cell.Origin);
		if (cell.Fire.Burning && !BurnRigid(x, y, cell)) return;
		if (!cell.Removed && !cell.RemoveRequested && cell.Reactions)
			React(x, y, cell.Material, _c, Index(x, y), _full, cell);
	}

	private bool BurnRigid(int x, int y, RigidCell cell)
	{
		byte flags = CellChunk.Burning;
		// Worker creation is deferred and returns no gas to warm; it still consumes the native heat sample.
		BurnTick(x, y, cell.Material, ref flags, ref cell.Fire.Heat, rigid: true, warmGas: false);
		cell.Fire.Burning = (flags & CellChunk.Burning) != 0;
		uint quench = _mods.Extinguish != 0 ? (uint)Rand() << 16 : 0;
		uint prevColour = cell.Colour;
		var end = cell.Fire.FinishTick(_w.Frame, _r.FireHp[cell.Material], _mods.Extinguish, quench,
			cell.RemovalGuard, ref cell.Colour);
		if (end == BodyBurnEnd.Remove) {
			cell.Removed = true;
			_c.Solid[y] &= ~(1UL << x);
			_c.ClearRigidBit(x, y);
			_w.MarkRigidMutated();
		}
		else if (cell.Colour != prevColour) {
			_w.MarkRigidMutated();
		}
		if (end != BodyBurnEnd.Continue) return false;
		// Expired guarded pixels skip this branch too. Extinguishing during the shared tick does not.
		if ((_w.Frame & 31) != 0 || _w.DisplayOnly ||
			!_r.ExplodesWhenBurnt[cell.Material] || !(cell.Fire.Age > _r.ExplosionDamageRequired[cell.Material]) ||
			Volatile.Read(ref _w.BurnExplosionQueued) != 0) return true;
		if (BodyBurnExplosion.Plan(cell.BurnSource, _r.ExplosionPower[cell.Material], _r.ExplosionRadiusMin[cell.Material]) is not { } blast ||
			Interlocked.CompareExchange(ref _w.BurnExplosionQueued, 1, 0) != 0) return false;
		_w.Events.Enqueue(new CellEvent(CellEventKind.BodyExplode, WorldX(x), WorldY(y), cell.Material) { BodyExplosion = blast });
		return false;
	}

	internal bool FanRigid(int x, int y, RigidCell cell, int times)
	{
		if (!cell.Fire.Burning)
			return !cell.Removed;
		using var source = CellOrigin.Enter(cell.Origin);
		for (int n = 0; n < times && cell.Fire.Burning && !cell.Removed; n++) {
			byte flags = CellChunk.Burning;
			BurnTick(x, y, cell.Material, ref flags, ref cell.Fire.Heat, rigid: true, warmGas: true);
			cell.Fire.Burning = (flags & CellChunk.Burning) != 0;
		}
		Flush();
		return !cell.Removed && cell.Fire.Burning;
	}

	/// <summary>A gas cell made at (x, y) takes this heat (its heat counter, kept in <see cref="CellChunk.Rest"/>).</summary>
	private void Warm(int x, int y, float heat)
	{
		CellChunk t = ChunkOf(x, y);
		int j = Index(x, y);
		if (t != null && t.Mat[j] != 0 && _m.Kind[t.Mat[j]] == CellKind.Gas)
			t.Rest[j] = (byte)Math.Clamp((int)heat, 0, byte.MaxValue);
	}

	/// <summary>
	/// Fire reaching out: on (heat + 1) in 101 tries it looks at one side; a burnable cell there catches with chance
	/// (100 − its autoignition_temperature) in 101, at this fire's heat. A tile's material is lit by the host.
	/// </summary>
	private void Spread(int x, int y, int heat, bool naturalHeat = false, bool terminalHeat = false)
	{
		if (_r == null || R101() > heat)
			return;
		int d = (Rand() & 3) ^ 2; // The native pass orders the draws left, right, up, down
		int nx = x + OX[d], ny = y + OY[d];
		CellChunk t = ChunkOf(nx, ny);
		if (t == null)
			return;
		int ni = Index(nx, ny);
		if (SolidAt(t, nx, ny)) {
			ushort sm = t.SolidMatAt(ni);
			if (sm == 0 && _w.RigidAt(t, nx & CellChunk.Mask, ny & CellChunk.Mask) is { } bodyCell) {
				if (naturalHeat) { _w.NoteNaturalHeatBoundary(); return; }
				uint nextColour = CellStains.Scorch(bodyCell.Colour, 0.0045f + 0.001f * R01());
				if (nextColour != bodyCell.Colour) {
					bodyCell.Colour = nextColour;
					_w.MarkRigidMutated();
				}
				if (_r.Burnable[bodyCell.Material] && !bodyCell.Fire.Burning) {
					if (bodyCell.Fire.TryIgnite(_r.AutoignitionTemperature[bodyCell.Material], heat, (uint)Rand() << 16)) {
						bodyCell.ConvertTo = _r.OnFireConvertTo[bodyCell.Material];
						if (bodyCell.ConvertTo != 0) _w.MarkRigidMutated();
						if (_w.HasRigidIndex) t.MarkRigidActive(nx & CellChunk.Mask, ny & CellChunk.Mask);
						_w.EmitFire(WorldX(nx), WorldY(ny), 2, deferred: true);
						AddFireSound(nx, ny, bodyCell.Material);
					}
					// Spread marks the attempted target even when TryIgnite's roll fails.
					Touch(nx, ny);
				}
				return;
			}
			if (sm != 0 && _r.Burnable[sm] && R101() < 100 - _r.AutoignitionTemperature[sm] &&
				(!naturalHeat || sm == _r.Id("wood_static"))) {
				_w.Events.Enqueue(new CellEvent(CellEventKind.SolidIgnited, WorldX(nx), WorldY(ny), sm, B: heat) {
					NaturalBoxHeat = naturalHeat, TerminalBoxHeat = terminalHeat,
				});
			}
			return;
		}
		ushort o = t.Mat[ni];
		// Liquid ground check is the sand bit, including static sand-class ground. Fire darkens its shown colour first.
		if (o != 0 && _m.Sand[o]) Darken(t, ni, null, 0.0045f + 0.001f * R01());
		if (o == 0 || !_r.Burnable[o] || IsCellBurning(o, t.Flags[ni]))
			return;
		if (R101() >= 100 - _r.AutoignitionTemperature[o]) {
			// Spread marks the attempted target even when TryIgnite's roll fails.
			Touch(nx, ny);
			return;
		}
		if (naturalHeat && o != _r.Id("wood_static"))
			return;
		_w.EmitFire(WorldX(nx), WorldY(ny), 2, deferred: true);
		AddFireSound(nx, ny, o);
		ushort to = _r.OnFireConvertTo[o];
		if (naturalHeat && to != 0 && to != o) {
			_w.NoteNaturalHeatBoundary();
			return;
		}
		if (to != 0 && to != o) {
			int wx = WorldX(nx), wy = WorldY(ny);
			if (_fanning) _w.QueueConnectedFireConversion?.Invoke(wx, wy, o, to, false);
			else (_c.FireConversions ??= new()).Add((wx, wy, o, to, CellOrigin.Flags, CellCastOrigin.Current));
		}
		t.Flags[ni] |= CellChunk.Burning;
		t.Heat[ni] = (sbyte)Math.Clamp(heat, sbyte.MinValue, sbyte.MaxValue);
		if (naturalHeat) t.SetNaturalBoxHeat(ni, true);
		if (terminalHeat) t.SetTerminalBoxHeat(ni, true);
		Touch(nx, ny);
	}

	// ---- reactions -----------------------------------------------------------------------------------------------

	/// <summary>
	/// A cell's reaction check: the normal one (on full frames) with its ReqReactions and normal reactions, or the fast
	/// one. A burning cell reacts as fire (one that is on fire by nature uses its own reactions half the time).
	/// </summary>
	private void ReactLifted(ushort material)
	{
		if (_r == null) return;
		LiftedCell cell = _c.Lifted[^1];
		if ((cell.Flags & CellChunk.Burning) != 0) return;
		if (cell.BarrelWater) {
			// Ownership of a barrel's water is settled when the cell is placed back in the grid.
			if (_full || _r.FastMax[material] > 0) Rand();
			return;
		}
		int x = cell.X - WorldX(0), y = cell.Y - WorldY(0);
		React(x, y, material, ChunkOf(x, y), Index(x, y), _full, lifted: true);
	}

	private void React(int x, int y, ushort m, CellChunk c, int i, bool normal, RigidCell rigid = null, bool lifted = false)
	{
		if (_r == null || rigid == null && !lifted && c.Mat[i] != m)
			return;
		bool burning = (rigid?.Fire.Burning ?? (!lifted && IsCellBurning(m, c.Flags[i]))) && _w.Fire != 0;
		if (normal) {
			bool asFire = burning && !(_r.OnFireByDefault[m] && R101() < 50);
			int r = Rand() % 10001;
			if (asFire) {
				if (r <= _r.NormalMax[_w.Fire])
					ReactPair(x, y, _w.Fire, m, _r.Pairs, r, c, i, asFire: true);
				return;
			}
			if (_mods.Any) {
				bool settled = lifted ? _c.Lifted[^1].Fall == 0 && _c.Lifted[^1].Rest > 0 : c.Fall[i] == 0 && c.Rest[i] > 0;
				if (TryBiomePhase(x, y, m, _m.Kind[m] != CellKind.Liquid || settled, out ushort phase)) {
					if (phase != 0) {
						if (lifted) ApplyLifted(phase);
						else ChangeBiomeTemperature(x, y, c, i, m, phase);
					}
					return;
				}
			}
			if (_r.Requirements[m] is { } reqs && r < _r.RequirementMax[m] && Requirement(x, y, reqs, m, r, lifted))
				return;
			if (r <= _r.NormalMax[m])
				ReactPair(x, y, m, m, _r.Pairs, r, c, i, lifted: lifted);
			else if (r <= _r.HostPairMax[m])
				ReactPair(x, y, m, m, _r.Pairs, r, c, i, hostOverrideOnly: true, lifted: lifted);
		}
		else if (_r.FastMax[m] > 0) {
			int r = Rand() % 10001;
			if (r <= _r.FastMax[m])
				ReactPair(x, y, m, m, _r.FastPairs, r, c, i, lifted: lifted);
		}
	}

	/// <summary>
	/// The native pass rolls the normal reaction first, then both climate chances. A selected climate branch shares
	/// one neighbour draw, gives freezing priority, and takes the place of ordinary chemistry even if the neighbour
	/// rejects it.
	/// </summary>
	private bool TryBiomePhase(int x, int y, ushort m, bool canFreeze, out ushort target)
	{
		ushort frozen = _r.ColdFreezesTo[m], thawed = _r.WarmthMeltsTo[m];
		bool freeze = _mods.Freeze > 0 && frozen != 0 && Rand() % (_r.ColdFreezesChanceRev[m] + 1) < _mods.Freeze && canFreeze;
		bool melt = _mods.Unfreeze > 0 && thawed != 0 && Rand() % (_r.WarmthMeltsChanceRev[m] + 1) < _mods.Unfreeze;
		target = 0;
		if (!freeze && !melt)
			return false;
		// The native pass orders the four directions left, right, up, down.
		int d = (Rand() & 3) ^ 2;
		int nx = x + OX[d], ny = y + OY[d];
		if (ChunkOf(nx, ny) == null)
			return true;
		ushort neighbor = MaterialAt(nx, ny);
		if (freeze ? (!LiquidClass(neighbor) || _m.Sand[neighbor]) && !UnderHostReservoir(x, y, m) : neighbor != m)
			target = freeze ? frozen : thawed;
		return true;
	}

	private bool UnderHostReservoir(int x, int y, ushort material)
	{
		// A partly exchanged Terraria tile can leave an empty subcell beside a free water cell deep in a pond.
		// Freeze that water from its surface, as FreezeHostLiquid does for the part still owned by Terraria.
		if (!HostLiquid(material) || MaterialAt(x, y - 1) != material) return false;
		int upperY = (y & ~WorldScale.TileMask) - 1;
		return ChunkOf(x, upperY)?.HostAt(x & CellChunk.Mask, upperY & CellChunk.Mask) == material;
	}

	private ushort PoolLiquidUnderIce(int x, int y, ushort ice)
	{
		if (_w.Liquids == null || _r == null) return 0;
		for (int depth = 1; depth <= WorldScale.NoitaPixelsPerTile; depth++) {
			int row = y + depth;
			var chunk = ChunkOf(x, row);
			if (chunk == null) break;
			ushort below = MaterialAt(x, row);
			if (below == 0 || below == ice) continue;
			ushort reservoir = chunk.HostMat[CellChunk.BlockOf(x & CellChunk.Mask, row & CellChunk.Mask)];
			return below == reservoir && _r.ColdFreezesTo[below] == ice ? below : (ushort)0;
		}
		return 0;
	}

	private bool BarrelPhase(ushort first, ushort second) =>
		first == _w.Water && (second == _w.Steam || second == _r.Id("ice_static")) ||
		second == _w.Water && (first == _w.Steam || first == _r.Id("ice_static"));

	private bool BarrelPhasePair(int x,int y,int nx,int ny,CellChunk c,int i,CellChunk t,int ni,
		long first,long second,long third,ushort m,ushort n,int a,int b,ReactionDef def,bool solid,bool host)
	{
		if (third != 0 || def.BlobRadius1 != 0 || def.BlobRadius2 != 0 || def.Entity.Length != 0) return false;
		if (first != 0 && a > 0 && BarrelPhase(m,(ushort)a) && (b < 0 || b == n) && second == 0) {
			ApplyBarrelPhase(x,y,(ushort)a,c,i,first,false);
			return true;
		}
		if (second != 0 && b > 0 && BarrelPhase(n,(ushort)b) && (a < 0 || a == m) && first == 0 && !solid && !host) {
			ApplyBarrelPhase(nx,ny,(ushort)b,t,ni,second,false);
			return true;
		}
		return false;
	}

	private void ApplyBarrelPhase(int x,int y,ushort to,CellChunk c,int i,long generation,bool converter)
	{
		if ((!converter || !_fanning) && Waits(x,y,to)) {
			_c.Deferred.Add((WorldX(x),WorldY(y),to,true,CellOrigin.Flags,false,0,0,false,generation,CellCastOrigin.Current));
			return;
		}
		if (c.IsSolidAt(x & CellChunk.Mask,y & CellChunk.Mask) ||
			_w.RigidAt(c, x & CellChunk.Mask, y & CellChunk.Mask) != null || c.BarrelGeneration(i) != generation) return;
		Become(x,y,to);
		if (c.Mat[i] == to) c.SetBarrelWater(i,true);
	}

	private void ChangeBiomeTemperature(int x, int y, CellChunk c, int i, ushort from, ushort to)
	{
		if (from == to) return;
		if (c.HasNaturalBoxHeat(i)) {
			// This path would copy Burning and Heat onto an unverified new material.
			_w.NoteNaturalHeatBoundary();
			return;
		}
		long barrel = c.BarrelGeneration(i);
		if (barrel != 0 && !BarrelPhase(from,to)) {
			Interlocked.Increment(ref _w.UnsupportedBarrelReaction);
			return;
		}
		if (c.Mat[i] != from || !LiquidClass(from) || !_w.CanChangeDefinition(from, to, (c.Flags[i] & CellChunk.Burning) != 0)) {
			if (barrel == 0) ConvertCell(x, y, to);
			else ApplyBarrelPhase(x,y,to,c,i,barrel,true);
			return;
		}
		// liquid cell changes its definition and birth frame in place, keeping motion and rest. The preserved fields and
		// exact birth frame need no creation draw. Publish without adding a dirty simulation point.
		_w.ChangeDefinition(c, i, from, to);
		if (c.HasCastRows) c.NotifyCast(i);
		if (barrel != 0) c.SetBarrelWater(i,true);
		c.Stamp[i] = _stamp;
		c.MarkBlock(x & CellChunk.Mask, y & CellChunk.Mask, (int)_w.Frame, _w.Liquids != null);
	}

	private ushort CarrierWarmthTarget(int x, int y, ushort m)
	{
		// A native static liquid cell must pass both full-reaction gates before it can thaw.
		if (_m.Static[m] && (_r.NormalMax[m] == 0 || R101() >= 20 || R101() >= 50))
			return 0;
		// Reserve the normal reaction draw even though carriers only hand their temperature conversion to the host.
		Rand();
		TryBiomePhase(x, y, m, canFreeze: false, out ushort target);
		return target;
	}

	/// <summary>
	/// ReqReaction as Noita checks it: the cell's requirements as likely as the roll take part; each side (top, bottom,
	/// left, right) crosses off the first of them it meets, and a requirement that names another side stops the search
	/// for that one; with all met the cell stays, otherwise it becomes output 1 of the likeliest unmet one. Two
	/// requirements need two sides: a giant mushroom ([requires_air] at 10, its own at 1) with air on one side turns to
	/// soil on rolls under 100.
	/// </summary>
	private bool Requirement(int x, int y, int[] reqs, ushort m, int r, bool lifted)
	{
		Span<int> left = stackalloc int[reqs.Length];
		int n = 0;
		foreach (int ri in reqs)
			if (r <= _r.Reactions[ri].Prob)
				left[n++] = ri;
		if (n == 0)
			return false;
		for (int d = 0; d < 4 && n > 0; d++) {
			if (ChunkOf(x + OX[d], y + OY[d]) == null)
				continue;
			ushort there = MaterialAt(x + OX[d], y + OY[d]);
			for (int u = 0; u < n; u++) {
				CompiledReaction cr = _r.Reactions[left[u]];
				int side = SideIndex(cr.Def.Direction);
				if (side >= 0 && side != d)
					break;
				if (_r.MatchesReactionInput(cr.In2, there)) {
					left[u] = left[--n];
					break;
				}
			}
		}
		if (n == 0)
			return false;
		CompiledReaction best = _r.Reactions[left[0]];
		for (int u = 1; u < n; u++)
			if (_r.Reactions[left[u]].Prob > best.Prob)
				best = _r.Reactions[left[u]];
		bool fungal = _r.IsFungalSlot(m) || _r.IsShiftedOutput(best.Out1);
		int output = fungal ? _r.FungalReactionOutput(best.Out1, m) : best.Out1;
		if (output < 0 || output == m)
			return false;
		if (lifted)
			ApplyLifted((ushort)output);
		else if (fungal)
			ConvertCell(x, y, (ushort)output);
		else
			Become(x, y, (ushort)output);
		return true;
	}

	/// <summary>A reaction's direction as Noita numbers the sides (0 top, 1 bottom, 2 left, 3 right; −1 any).</summary>
	private static int SideIndex(string direction) => direction switch {
		"top" => 0,
		"bottom" => 1,
		"left" => 2,
		"right" => 3,
		_ => -1,
	};

	/// <summary>Is the side (dx, dy) of input 1 where a reaction with this direction wants input 2?</summary>
	private static bool SideMatches(string direction, int dx, int dy) => direction switch {
		"top" => dy < 0,
		"bottom" => dy > 0,
		"left" => dx < 0,
		"right" => dx > 0,
		_ => true,
	};

	/// <summary>
	/// One random side: the reaction of this cell (input 1) with what is there (input 2), one of several picked by the
	/// roll, happens when the roll is within its probability. <paramref name="self"/> is what the cell reacts as (fire,
	/// for a burning one), <paramref name="m"/> what it is.
	/// </summary>
	private void ReactPair(int x, int y, ushort self, ushort m, int[][] table, int r, CellChunk c, int i,
		bool asFire = false, bool hostOverrideOnly = false, bool lifted = false)
	{
		// A host-only chance may extend the native gate for the actual pair. Preview its side so unrelated neighbors
		// leave the worker at the native exit state.
		uint sideState = 0;
		int d;
		if (asFire)
			d = WorkerSide(x, y);
		else if (hostOverrideOnly) {
			sideState = _fanning ? _w.FactoryRandom : _rng;
			d = (NoitaRandom.EngineRoll15(ref sideState) & 3) ^ 2;
		}
		else
			d = (Rand() & 3) ^ 2;
		int nx = x + OX[d], ny = y + OY[d];
		CellChunk t = ChunkOf(nx, ny);
		if (t == null)
			return;
		int ni = Index(nx, ny);
		bool solid = SolidAt(t, nx, ny), host = false;
		ushort n;
		if (solid) {
			if (_w.HasRigidIndex) {
				ushort rm = t.RigidMaterialAt(nx & CellChunk.Mask, ny & CellChunk.Mask, ni);
				n = rm != 0 ? rm : t.SolidMatAt(ni);
			}
			else
				n = _w.RigidAt(t, nx & CellChunk.Mask, ny & CellChunk.Mask)?.Material ?? t.SolidMatAt(ni);
		}
		else
			n = t.Mat[ni];
		if (solid && n == 0)
			return;
		if (!solid && n == 0) {
			n = t.HostAt(nx & CellChunk.Mask, ny & CellChunk.Mask);
			host = n != 0;
		}
		if (asFire) {
			if (n == 0) return;
			r = Rand() % 1025;
		}
		int[] list = table[self * _m.Count + n];
		if (list == null)
			return;
		int reaction = list[r % list.Length] - 1;
		CompiledReaction cr = _r.Reactions[reaction];
		if (hostOverrideOnly) {
			if (!cr.HostOverride || r > cr.Prob) return;
			if (_fanning) _w.FactoryRandom = sideState;
			else _rng = sideState;
		}
		else if (asFire ? RandUpTo(_r.NormalMax[self]) >= cr.Prob : r > cr.Prob)
			return;
		ReactionDef def = cr.Def;
		using var operands = CellCastOrigin.EnterCell(CellCastSource.Join(CellCastOrigin.Current, t.CastAt(ni)));
		if (!asFire && !SideMatches(def.Direction, nx - x, ny - y))
			return;
		if (!asFire && def.ReqLifetime > 0) {
			int age = lifted ? (int)((uint)_w.Frame - _c.Lifted[^1].Born) : AgeOf(c, i);
			if (age < def.ReqLifetime) return;
		}
		bool leftFire = _r.HasTag(self, "[fire]"), rightFire = _r.HasTag(n, "[fire]");
		bool natural = leftFire && (lifted ? _c.Lifted[^1].NaturalBoxHeat : c.Mat[i] == m && c.HasNaturalBoxHeat(i)) ||
			!solid && !host && rightFire && t.HasNaturalBoxHeat(ni);
		int out1 = cr.Out1, out2 = cr.Out2;
		if (host && out2 >= 0 && out2 != n) {
			// The native fire + water rule keeps its fire operand. The host alone owns the water amount.
			if (!_w.DisplayOnly && n == _w.Water && out2 == _w.Steam && _r.HasTag(self, "[fire]") &&
				(out1 < 0 || out1 == self) && cr.In3 == NoitaMaterials.None &&
				def.BlobRadius1 == 0 && def.BlobRadius2 == 0 && def.Entity.Length == 0)
			{
				_w.Events.Enqueue(new CellEvent(CellEventKind.HostWaterEvaporate, WorldX(nx), WorldY(ny), n, B: out2)
					{ NaturalBoxHeat = natural });
				return;
			}
			// Lift the adjacent host liquid block so cross-tile reactions meet as real cells on the next step.
			if (!_w.DisplayOnly || _w.DisplayLiquid)
				t.RequestHostLift(nx & CellChunk.Mask, ny & CellChunk.Mask);
			return;
		}
		int cx3 = 0, cy3 = 0;
		ushort third = 0;
		bool hasThird = !asFire && cr.In3 != NoitaMaterials.None;
		if (hasThird) {
			int d3 = (Rand() & 3) ^ 2;
			if (d3 == d)
				d3 ^= 1;
			cx3 = x + OX[d3];
			cy3 = y + OY[d3];
			if (ChunkOf(cx3, cy3) == null) return;
			third = MaterialAt(cx3, cy3);
			if (!_r.MatchesReactionInput(cr.In3, third))
				return;
			if (_r.HasTag(third, "[fire]") && ChunkOf(cx3, cy3) is { } thirdChunk &&
				!SolidAt(thirdChunk, cx3, cy3) && thirdChunk.Mat[Index(cx3, cy3)] == third &&
				thirdChunk.HasNaturalBoxHeat(Index(cx3, cy3)))
				natural = true;
		}
		// a burning cell reacting as fire keeps its own material unless the reaction makes something other than fire
		if (self != m && (out1 < 0 || out1 == self))
			out1 = -1;
		if (def.DestroyLonely && out1 >= 0 && IsVacant(x - 1, y) && IsVacant(x + 1, y))
			out1 = 0;
		using var reactionSource = CellOrigin.Enter((byte)(CellOrigin.Flags | _w.FlagsAt(WorldX(nx), WorldY(ny)) |
			(cr.In3 != NoitaMaterials.None ? _w.FlagsAt(WorldX(cx3), WorldY(cy3)) : 0)));
		uint perkOrigin = 0, perkBorn = 0;
		byte sourceFlags = lifted ? _c.Lifted[^1].Flags : c.Flags[i];
		bool perkPowder = (sourceFlags & CellChunk.PerkPowder) != 0;
		if (perkPowder) {
			perkOrigin = lifted ? _c.Lifted[^1].Origin : c.Origin[i];
			perkBorn = lifted ? _c.Lifted[^1].Born : c.Born[i];
		}
		bool fungal = !cr.HostOverride && _r.HasFungalProfiles && (_r.IsFungalSlot(m) || _r.IsFungalSlot(n) || _r.IsFungalSlot(third) ||
			_r.IsShiftedOutput(out1) || _r.IsShiftedOutput(out2) || _r.IsShiftedOutput(cr.Out3) || def.BlobRadius1 > 0 || def.BlobRadius2 > 0);
		if (natural) {
			bool keepsFire = leftFire
				? (out1 < 0 || out1 == self) && FrostResult(n, out2)
				: rightFire && (out2 < 0 || out2 == n) && FrostResult(m, out1);
			bool allowed = leftFire != rightFire && keepsFire && cr.In3 == NoitaMaterials.None &&
				def.BlobRadius1 == 0 && def.BlobRadius2 == 0 && def.Entity.Length == 0 && !fungal &&
				(_w.RigidAt(t, nx & CellChunk.Mask, ny & CellChunk.Mask) == null) && (lifted || c.Mat[i] == m);
			if (!allowed) { _w.NoteNaturalHeatBoundary(); return; }
		}
		long barrelA = c.BarrelGeneration(i);
		long barrelB = solid || host ? 0 : t.BarrelGeneration(ni);
		long barrelC = hasThird ? _w.BarrelGenerationAt(WorldX(cx3), WorldY(cy3)) : 0;
		if (barrelA != 0 || barrelB != 0 || barrelC != 0) {
			if (!_w.DisplayOnly && barrelA != 0 && self == m && m == _w.Water && out1 == 0 && solid &&
				_w.RigidAt(t, nx & CellChunk.Mask, ny & CellChunk.Mask) == null && n == _r.Id("soil") && out2 == _r.Id("mud") &&
				cr.In3 == NoitaMaterials.None && def.BlobRadius1 == 0 && def.BlobRadius2 == 0 && def.Entity.Length == 0) {
				_c.QueueBarrelSoil(new(WorldX(x),WorldY(y),WorldX(nx),WorldY(ny),
					barrelA,t.SolidVersion,m,n,(ushort)out2,CellOrigin.Flags));
				return;
			}
			if (BarrelPhasePair(x,y,nx,ny,c,i,t,ni,barrelA,barrelB,barrelC,m,n,out1,out2,def,solid,host))
				return;
			Interlocked.Increment(ref _w.UnsupportedBarrelReaction);
			return;
		}
		using var thirdSource = CellCastOrigin.EnterCell(hasThird ? CellCastSource.Join(CellCastOrigin.Current,
			ChunkOf(cx3, cy3).CastAt(Index(cx3, cy3))) : CellCastOrigin.Current);
		if (hasThird && ChunkOf(cx3, cy3).HostAt(cx3 & CellChunk.Mask, cy3 & CellChunk.Mask) == 0)
			Apply(cx3, cy3, cr.Out3, 0, false, third, third, 0, fungal);
		int firstOperand = cr.In1 >= 0 ? cr.In1 : _r.EffectiveOf(self);
		ushort firstSlot = fungal ? m : self;
		bool queuesBlob1 = def.BlobRadius1 > 0 && WillQueueBlob(out1, def.BlobRestrict1, firstSlot, firstOperand, fungal);
		bool queuesBlob2 = (!host || !fungal) && def.BlobRadius2 > 0 && WillQueueBlob(out2, def.BlobRestrict2, n, cr.In2, fungal);
		// Only pair strictly restricted disjoint two-sided blobs that can meet a host liquid; unrestricted,
		// cross-writing, or pure Noita reactions keep Noita's native blob2-then-blob1 order so blob1 owns the center.
		bool involvesHostLiquid = _r.LiquidKind[firstSlot] != 0 || _r.LiquidKind[n] != 0 || fungal;
		bool canPair = involvesHostLiquid && queuesBlob1 && queuesBlob2 && def.BlobRestrict1 && def.BlobRestrict2 &&
			firstSlot != n && out1 != n && out2 != firstSlot;
		if (canPair) {
			// Pair both blobs (reactant 1 first) so host-liquid blocking on side 1 caps side 2 symmetrically.
			Apply(x, y, out1, def.BlobRadius1, def.BlobRestrict1, firstSlot, firstOperand, cr.Cosmetic, fungal,
				natural && rightFire ? m : (ushort)0, lifted, pairedNext: true);
			Apply(nx, ny, out2, def.BlobRadius2, def.BlobRestrict2, n, cr.In2, cr.Cosmetic, fungal,
				natural && leftFire ? n : (ushort)0);
		}
		else {
			// The neighbour's blob queues before the cell's own, as in Noita.
			if (!host || !fungal)
				Apply(nx, ny, out2, def.BlobRadius2, def.BlobRestrict2, n, cr.In2, cr.Cosmetic, fungal, natural && leftFire ? n : (ushort)0);
			Apply(x, y, out1, def.BlobRadius1, def.BlobRestrict1, firstSlot, firstOperand, cr.Cosmetic, fungal,
				natural && rightFire ? m : (ushort)0, lifted);
		}
		if (asFire) return;
		if (def.Explosion != null && Volatile.Read(ref _w.BurnExplosionQueued) == 0 && R01() < def.ExplosionChance &&
			Interlocked.CompareExchange(ref _w.BurnExplosionQueued, 1, 0) == 0) {
			float radius = def.ExplosionMin + R01() * (def.ExplosionMax - def.ExplosionMin);
			if (!_w.DisplayOnly)
				_w.QueueWorkerEvent(ref _c.WorkerExplosions, new CellEvent(CellEventKind.ReactionExplode, WorldX(x), WorldY(y), reaction,
					B: BitConverter.SingleToInt32Bits(radius)));
		}
		if (def.Entity.Length > 0)
			_w.QueueWorkerEvent(ref _c.WorkerSpawns, new CellEvent(CellEventKind.SpawnEntity, WorldX(x), WorldY(y), unchecked((int)perkOrigin), def.Entity,
				unchecked((int)perkBorn)) {
				SourceFlags = (byte)(CellOrigin.Flags & ~CellChunk.PerkPowder | (perkPowder ? CellChunk.PerkPowder : 0)),
			});
		if (def.AudioVolume1 > 0 && _w.TrackChemicalSound) {
			float weight = def.AudioVolume1;
			_c.ChemicalSound += new System.Numerics.Vector3(WorldX(x) * weight, WorldY(y) * weight, weight);
		}
	}

	/// <summary>Does a side of (ax, ay) other than (bx, by) hold a reaction's third input?</summary>
	private bool ThirdBeside(int input, int ax, int ay, int bx, int by)
	{
		for (int d = 0; d < 4; d++) {
			int x = ax + OX[d], y = ay + OY[d];
			if ((x != bx || y != by) && _r.Matches(input, MaterialAt(x, y)))
				return true;
		}
		return false;
	}

	/// <summary>Frames since the cell was made (a jittered liquid's can start below zero).</summary>
	private int AgeOf(CellChunk t, int i)
	{
		if (_w.RigidAt(t, i & CellChunk.Mask, i >> CellChunk.Bits) != null)
			return 0;
		ushort m = t.Mat[i];
		if (_m.Kind[m] == CellKind.Gas)
			return _m.Lifetime[m] > 0 ? _m.Lifetime[m] - t.Life[i] : t.Life[i];
		return (int)((uint)_w.Frame - t.Born[i]);
	}

	/// <summary>
	/// What is at a cell to chemistry: a tile's material, a cell, or where the host's liquid sits, its material (water
	/// under a pond counted as beside air, and froze at the bottom as Noita's water does only at a surface, 2026-10-17).
	/// </summary>
	private ushort MaterialAt(int x, int y)
	{
		CellChunk t = ChunkOf(x, y);
		if (t == null)
			return 0;
		int i = Index(x, y);
		if (SolidAt(t, x, y)) {
			if (_w.HasRigidIndex) {
				ushort rm = t.RigidMaterialAt(x & CellChunk.Mask, y & CellChunk.Mask, i);
				return rm != 0 ? rm : t.SolidMatAt(i);
			}
			return _w.RigidAt(t, x & CellChunk.Mask, y & CellChunk.Mask)?.Material ?? t.SolidMatAt(i);
		}
		return t.Mat[i] != 0 ? t.Mat[i] : t.HostAt(x & CellChunk.Mask, y & CellChunk.Mask);
	}

	/// <summary>
	/// Writes a reaction output at a cell. As in Noita, a cell keeps its kind in place at once; one that changes
	/// between liquid-class, gas, fire and rigid body, is made in an empty spot or is cleared waits until every chunk
	/// has had this frame's update (<see cref="CellChunk.Deferred"/>), so nothing else reacts with the new cell in the
	/// same frame. A reaction into air creates only if the destination is still empty when committed. A blob is queued
	/// for the end of the frame (<see cref="CellChunk.Blobs"/>), with the input that matched, the material a [tag]
	/// output stands for, unless it is restricted to an input it would not change.
	/// </summary>
	private bool FrostResult(ushort material, int output) =>
		output > 0 && (material == _r.Id("ice_static") && output == _w.Water ||
			material == _r.Id("snow_static") && (output == _w.Water || output == _w.Steam));

	private bool WillQueueBlob(int output, bool restrict, ushort slot, int operand, bool fungal)
	{
		ushort input = !fungal ? slot : operand >= 0 ? (ushort)operand : _r.EffectiveOf(slot);
		ushort o = output < 0 ? input : (ushort)output;
		return !restrict || o != input;
	}

	private void Apply(int x, int y, int output, int blob, bool restrict, ushort slot, int operand,
		ushort cosmetic, bool fungal, ushort naturalExpected = 0, bool lifted = false, bool pairedNext = false)
	{
		if (blob > 0) {
			ushort input = !fungal ? slot : operand >= 0 ? (ushort)operand : _r.EffectiveOf(slot);
			ushort o = output < 0 ? input : (ushort)output;
			if (!restrict || o != input)
				_c.Blobs.Add(new CellBlob(WorldX(x), WorldY(y), o, blob, restrict, input, cosmetic) { Fungal = fungal, PairedNext = pairedNext });
			return;
		}
		if (fungal)
			output = _r.FungalReactionOutput(output, slot);
		if (output < 0)
			return; // [tag] output: keep what matched
		ushort mat = (ushort)output;
		if (lifted) {
			ApplyLifted(mat);
			return;
		}
		if (slot == 0 && mat == 0)
			return;
		if (naturalExpected != 0 && MaterialAt(x, y) != naturalExpected)
			return;
		if (slot == 0 || Waits(x, y, mat))
			_c.Deferred.Add((WorldX(x), WorldY(y), mat, slot != 0, CellOrigin.Flags, false, naturalExpected, 0, false, 0, CellCastOrigin.Current));
		else
			Become(x, y, mat, naturalExpected);
	}

	private void ApplyLifted(ushort material)
	{
		LiftedCell cell = _c.Lifted[^1];
		if (cell.Mat == material) return;
		if (_w.CanChangeDefinition(cell.Mat, material, (cell.Flags & CellChunk.Burning) != 0))
			_c.Lifted[^1] = _w.ChangeLiftedLiquidDefinition(cell, material);
		else
			Make(cell.X - WorldX(0), cell.Y - WorldY(0), material, replaces: true);
	}

	/// <summary>
	/// A cell made the way Noita's burning makes its flames and smoke: in an update the worker queues it for the end
	/// of the frame, so the rest of the frame still sees the spot empty, and it is written then over what is there
	/// when it <paramref name="replaces"/> (smoke), else only into a spot still empty (flames). Fanned by a converter
	/// (on the world itself) it is made at once.
	/// </summary>
	private void Make(int x, int y, ushort mat, bool replaces, bool naturalHeat = false, bool terminalHeat = false)
	{
		if (_fanning) {
			Become(x, y, mat);
			if (terminalHeat && _m.Kind[mat] == CellKind.Fire) _w.MarkTerminalBoxHeat(WorldX(x), WorldY(y));
		}
		else
			_c.Deferred.Add((WorldX(x), WorldY(y), mat, replaces, CellOrigin.Flags, naturalHeat, 0, 0,
				terminalHeat && _m.Kind[mat] == CellKind.Fire, 0, CellCastOrigin.Current));
	}

	/// <summary>
	/// A cell's own conversion (Noita's cell): within its type at once, to another type queued as a replacing write
	/// for the end of the frame (at once when fanned by a converter, which works on the world itself).
	/// </summary>
	private void BurnToFlame(int x, int y, ushort material, CellChunk current, int index)
	{
		ushort product = _r.FlameMaterial[material];
		if (!current.HasNaturalBoxHeat(index)) {
			ConvertCell(x, y, product, current.HasTerminalBoxHeat(index));
			return;
		}
		if (product == 0 || _m.Kind[product] != CellKind.Fire) {
			_w.NoteNaturalHeatBoundary();
			return;
		}
		long id = _w.NextNaturalBurnout();
		if (current.StageNaturalBurnout(index, id))
			_c.Deferred.Add((WorldX(x), WorldY(y), product, true, CellOrigin.Flags, true, material, id, false, 0, CellCastOrigin.Current));
	}

	private void ConvertCell(int x, int y, ushort mat, bool terminalHeat = false)
	{
		if (!_fanning && Waits(x, y, mat))
			_c.Deferred.Add((WorldX(x), WorldY(y), mat, true, CellOrigin.Flags, false, 0, 0, terminalHeat, 0, CellCastOrigin.Current));
		else {
			Become(x, y, mat);
			if (terminalHeat && _m.Kind[mat] == CellKind.Fire) _w.MarkTerminalBoxHeat(WorldX(x), WorldY(y));
		}
	}
}
