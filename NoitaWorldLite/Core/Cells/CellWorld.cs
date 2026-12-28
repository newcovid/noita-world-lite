using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Cells;

/// <summary>Fills a freshly allocated chunk's external-solid mask (Terraria tiles), once per allocation.</summary>
public interface ISolidProvider
{
	void FillSolids(CellChunk chunk);

	/// <summary>
	/// Which of tile (tx, ty)'s native cells are solid (bit ly × side + lx), without a chunk; null when the provider can't
	/// say (the world then fills the chunk).
	/// </summary>
	ulong? SolidCells(int tx, int ty) => null;

	/// <summary>The material tile (tx, ty)'s solid cells stand for (0 inert), asked with <see cref="SolidCells"/>.</summary>
	ushort SolidMaterial(int tx, int ty) => 0;

	/// <summary>Refreshes a single tile's solid mask and material in <paramref name="chunk"/>; false falls back to <see cref="FillSolids"/>.</summary>
	bool FillTileSolid(CellChunk chunk, int tx, int ty) => false;
}

public enum CellEventKind : byte
{
	/// <summary>A reaction asks for an entity (S = entity file) at the cell.</summary>
	SpawnEntity,
	/// <summary>A burning explosive material went off. A is its material ID and B is the single-precision radius as bits.</summary>
	Explode,
	/// <summary>A rigid pixel requests a complete, mass-scaled group (BodyExplosion).</summary>
	BodyExplode,
	/// <summary>A reaction changed an external solid (tile) cell into material A (0 = destroyed).</summary>
	SolidChanged,
	/// <summary>Biome warmth replaces a crystallized carrier pixel of material B with material A.</summary>
	CarrierThawed,
	/// <summary>A resting, nearly full block of a tile-bound material: place its Terraria tile at tile (X, Y) (A = material).</summary>
	Crystallize,
	/// <summary>A resting block of a liquid-bound material went back to Terraria: tile (X, Y), A = liquid kind, B = amount 0-255.</summary>
	SettleLiquid,
	/// <summary>A reaction blob changed the cell: a visual particle of material A (its cosmetic_particle) rises from it.</summary>
	Cosmetic,
	/// <summary>
	/// A liquid stained the external solid (tile) pixel (X, Y): A = its liquid_stains, B = the stain colour (packed); the
	/// host recolours its pixel by <see cref="CellStains.Next"/>.
	/// </summary>
	Stain,
	/// <summary>TryIgnite's deferred FIRE cosmetics at (X,Y), A = number of records.</summary>
	Fire,
	/// <summary>Fire spread successfully selected a host pixel. A = expected material, B = source heat.</summary>
	SolidIgnited,
	/// <summary>Fire reacting with a pixel of host-owned water. A = expected liquid, B = steam.</summary>
	HostWaterEvaporate,
	/// <summary>A chemical reaction's configured explosion. A indexes the reaction and B holds the radius bits.</summary>
	ReactionExplode,
}

public readonly record struct CellEvent(CellEventKind Kind, int X, int Y, int A, string S = null, int B = 0)
{
	public CellCastSource CastSource { get; init; } = CellCastOrigin.Current;
	public byte SourceFlags { get; init; } = CellOrigin.Flags;
	public BodyBurnExplosion? BodyExplosion { get; init; }
	internal bool NaturalBoxHeat { get; init; }
	internal bool TerminalBoxHeat { get; init; }
	internal ushort NaturalExpected { get; init; }
}

/// <summary>
/// A reaction's blob, written after the frame's update: <see cref="Out"/> round (X, Y) to <see cref="Radius"/>, only over
/// <see cref="In"/> when <see cref="Restrict"/>, with a <see cref="Cosmetic"/> particle at each cell it changes.
/// </summary>
internal readonly record struct CellBlob(int X, int Y, ushort Out, int Radius, bool Restrict, ushort In, ushort Cosmetic)
{
	public CellCastSource CastSource { get; init; } = CellCastOrigin.Current;
	public byte SourceFlags { get; init; } = CellOrigin.Flags;
	public bool Fungal { get; init; }
	public bool PairedNext { get; init; }
}

/// <summary>
/// The sparse matter layer: chunks of 64×64 cells, allocated where matter exists. Step() advances one frame as
/// Noita's update workers do: the chunks with changes from the last frame update in four checkerboard passes by the
/// parity of their chunk column and row, in an order shuffled each frame. Chunks of a pass are two apart both ways, and
/// a cell moves or reacts at most <see cref="CellUpdater.MaxReach"/> cells away, so a pass runs in parallel without
/// locks on cells. A falling cell that runs into a falling one a later pass has not moved yet merges: it leaves the
/// grid and is placed again above after the passes (<see cref="Rehome"/>). Each chunk draws from its own RNG seeded by
/// (frame, chunk), so a step is deterministic however the threads are scheduled.
/// With <see cref="Rules"/> (Noita's materials) cells also react and burn; melting and freezing are reactions.
/// </summary>
public sealed partial class CellWorld
{
	public CellMaterialTable M { get; private set; }
	public NoitaMaterials Rules { get; private set; }
	public ISolidProvider Solids;
	/// <summary>World size in cells (chunks outside are never created and count as walls). 0 = unbounded.</summary>
	private int _width, _height;
	public int Width { get => _width; set { if (_width == value) return; _width = value; RebuildChunkGrid(); } }
	public int Height { get => _height; set { if (_height == value) return; _height = value; RebuildChunkGrid(); } }
	public bool Parallel = true;
	internal bool IsDedicatedServer { get; set; }
	/// <summary>Test-only salt XORed into each worker's RNG seed; 0 keeps the ordinary stream. Set before stepping.</summary>
	internal uint WorkerRngSalt { get; set; }
	/// <summary>Test-only salt for allocation's rand % 11 and the global checkerboard shuffle, independent of workers.</summary>
	internal uint InitialPhaseRngSalt { get; set; }
	internal uint PassOrderRngSalt { get; set; }
	/// <summary>Test-only salt for the camera shuffle and random active-worker pick. Noita randomises these separately
	/// from the worker RNG; varying workers alone leaves a resting pool on the same forced-update schedule.</summary>
	internal uint ForcedUpdateRngSalt { get; set; }
	/// <summary>
	/// A display copy (a client's): cells a refreshed wall covers are dropped rather than moved out, since the server
	/// decides where they went (crystallized into the tile, pushed aside) and its snapshot brings them there.
	/// </summary>
	public bool DropInWalls;

	/// <summary>
	/// Which chunks (chunk coordinates) are simulated this frame; null = all. Like Noita, which updates only the world
	/// around the camera, the host keeps the rest still: their pending work waits until someone comes near.
	/// </summary>
	public Func<int, int, bool> Simulated;
	public bool IsSimulated(int cx, int cy) => Simulated == null || Simulated(cx, cy);
	internal IReadOnlyList<CellChunk> LastActiveChunkList => _active;

	/// <summary>
	/// Noita's biome modifiers for the cell rules at a cell (fire_extinguish_chance, reaction_freeze_chance,
	/// reaction_unfreeze_chance); null: none anywhere. Each chunk's update reads them once, at the middle of what it scans.
	/// </summary>
	public Func<int, int, CellModifiers> ModifiersAt;

	/// <summary>
	/// The colour a cell of a material was made with, from its colour origin (<see cref="CellChunk.Origin"/>): the host's
	/// texture sample; null: the material's plain colour. Stains start from it (<see cref="CellStains"/>). Read from the
	/// update's threads.
	/// </summary>
	public Func<ushort, uint, uint> MadeColour;

	internal uint MadeColourOf(ushort m, uint origin) => MadeColour?.Invoke(m, origin) ?? M.Color[m];
	public uint MadeColourAt(CellChunk chunk, int index) => chunk.MadeAt(index) is var colour and not 0 ? colour : MadeColourOf(chunk.Mat[index], chunk.Origin[index]);

	/// <summary>
	/// The host recolours the tile pixel (x, y) by a rule from its colour as made and as shown (an explosion's scorch);
	/// false when it has no such pixel. Called on the thread that runs the blast.
	/// </summary>
	public Func<int, int, Func<uint, uint, uint>, bool> RecolourSolid;

	/// <summary>
	/// The host's moving rigid bodies at an empty cell: whether a stainable body pixel is there, and recolouring it by a rule
	/// from its colour as made and as shown (a blast's scorch reaches body cells in Noita's grid). Called on the thread that
	/// runs the blast; null: no bodies.
	/// </summary>
	public Func<int, int, bool> BodyStainable;
	internal Func<int, int, int, int, bool> BodyStainableInBox { get; set; }
	public Func<int, int, Func<uint, uint, uint>, bool> RecolourBody;
	// A replayable host needs the sampled amount after the blast's per-pixel callback has returned.
	internal Action<int, int, float> ScorchBody = null;
	/// <summary>Temperature conversion of a host tile or body pixel at an empty matter cell, on the owner thread.</summary>
	public Func<int, int, int, uint, bool> ExternalTemperatureReact;
	/// <summary>Placed rigid pixels, fixed by the owner before Step; workers share their actual persistent fire state.</summary>
	public IReadOnlyDictionary<long, RigidCell> RigidCells;
	internal IReadOnlySet<(int, int)> RigidWorkerChunks;
	internal Action<int, int, ushort, bool> RigidVisited { get; set; }
	internal Action<int, int, RigidCell> RigidChanged { get; set; }
	internal Action BeforeRigidRead = null;
	private int _rigidCellsMutated;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void MarkRigidMutated() => Volatile.Write(ref _rigidCellsMutated, 1);

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal bool ConsumeRigidMutated() => Interlocked.Exchange(ref _rigidCellsMutated, 0) != 0;
	private bool _rigidIndexed;
	private readonly List<CellChunk> _rigidIndexedChunks = new();
	internal bool HasRigidIndex => _rigidIndexed;
	internal double LastRigidBindMs { get; private set; }
	internal double LastWorkersMs { get; private set; }
	internal double LastRehomeMs { get; private set; }

	internal RigidCell RigidAt(int x, int y)
	{
		BeforeRigidRead?.Invoke();
		if (_rigidIndexed) {
			CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			if (c == null || !c.HasRigidAt(x & CellChunk.Mask, y & CellChunk.Mask))
				return null;
		}
		return RigidCells != null && RigidCells.TryGetValue((long)x << 32 | (uint)y, out var cell) && !cell.Removed ? cell : null;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal RigidCell RigidAt(CellChunk c, int lx, int ly)
	{
		if (BeforeRigidRead != null) BeforeRigidRead();
		if (_rigidIndexed && !c.HasRigidAt(lx, ly))
			return null;
		return RigidCells != null && RigidCells.TryGetValue((long)((c.CX << CellChunk.Bits) + lx) << 32 | (uint)((c.CY << CellChunk.Bits) + ly), out var cell) && !cell.Removed ? cell : null;
	}

	private void BindRigidIndex()
	{
		BeforeRigidRead?.Invoke();
		_rigidIndexed = false;
		if (RigidCells is not { Count: > 0 } rigid)
			return;
		bool alwaysActive = RigidVisited != null;
		int[] fastMax = Rules?.FastMax;
		CellChunk lastChunk = null;
		bool lastChunkFull = false;
		int lastCX = int.MinValue, lastCY = int.MinValue;
		if (rigid is Dictionary<long, RigidCell> dict) {
			foreach (var pair in dict)
				BindOneRigid(pair.Key, pair.Value, alwaysActive, fastMax, ref lastChunk, ref lastChunkFull, ref lastCX, ref lastCY);
		}
		else {
			foreach (var pair in rigid)
				BindOneRigid(pair.Key, pair.Value, alwaysActive, fastMax, ref lastChunk, ref lastChunkFull, ref lastCX, ref lastCY);
		}
		_rigidIndexed = true;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private void BindOneRigid(long key, RigidCell cell, bool alwaysActive, int[] fastMax,
		ref CellChunk lastChunk, ref bool lastChunkFull, ref int lastCX, ref int lastCY)
	{
		if (cell == null || cell.Removed)
			return;
		int x = (int)(key >> 32), y = (int)key;
		int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
		if (cx != lastCX || cy != lastCY) {
			lastCX = cx;
			lastCY = cy;
			lastChunk = GetChunk(cx, cy);
			lastChunkFull = lastChunk != null && (lastChunk.ForcedFull || lastChunk.CurFull || lastChunk.Updates + 1 >= CellUpdater.FullEvery);
		}
		if (lastChunk == null)
			return;
		if (!lastChunk.HasRigidBound) {
			lastChunk.HasRigidBound = true;
			_rigidIndexedChunks.Add(lastChunk);
		}
		ushort mat = cell.Material;
		bool active = alwaysActive || cell.Fire.Burning ||
			(cell.Reactions && (lastChunkFull || fastMax == null || fastMax[mat] > 0));
		lastChunk.MarkRigid(x & CellChunk.Mask, y & CellChunk.Mask, mat, active);
	}

	private void ClearRigidIndex()
	{
		_rigidIndexed = false;
		for (int i = 0; i < _rigidIndexedChunks.Count; i++)
			_rigidIndexedChunks[i].ClearRigid();
		_rigidIndexedChunks.Clear();
	}

	/// <summary>same rigid type changes in place unless a burning pixel's target is not burnable.</summary>
	internal bool ChangeRigid(int x, int y, ushort material)
	{
		if (RigidAt(x, y) is not { } cell || cell.Material == material) return false;
		cell.Origin |= CellOrigin.Flags;
		if (material != 0 && M.Rigid[material] && (!cell.Fire.Burning || Rules.Burnable[material])) {
			cell.Material = material;
			cell.Colour = MadeColourOf(material, (uint)(ushort)x | (uint)(ushort)y << 16);
			cell.FireByDefault = Rules.OnFireByDefault[material];
			if (_rigidIndexed && GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { RigidMat: { } mats } chunk) {
				int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
				mats[ly << CellChunk.Bits | lx] = material;
				if (cell.Reactions && (Rules == null || Rules.FastMax[material] > 0))
					chunk.MarkRigidActive(lx, ly);
			}
		}
		else { cell.ConvertTo = material; cell.RemoveRequested = true; }
		MarkRigidMutated();
		RigidChanged?.Invoke(x, y, cell);
		return true;
	}

	/// <summary>
	/// The centres (cells) of the views the matter is watched through (each player's camera); null: none. Noita forces one
	/// update worker of its padded camera rectangle a frame, in a shuffled cycle, through a full frame over the whole
	/// worker (<see cref="ForceFullUpdates"/>).
	/// </summary>
	public Func<IReadOnlyList<(int X, int Y)>> Cameras;

	/// <summary>
	/// The chunk forced at random on a frame (<see cref="ForceFullUpdates"/>; Noita picks it among all its active
	/// workers). A server is told its pick here each frame ((-1, -1): none); a display copy, whose active chunks are only
	/// those it follows, asks here for the server's pick of a frame and picks among its own while that frame's word has
	/// not come (false).
	/// </summary>
	public Action<int, int> RandomForced;
	// The native nonempty active list consumes one draw from the engine's shared 15-bit stream.
	internal Func<int?> RollForcedWorker;
	/// <summary>Optional lifetime diagnostic, called on the updating worker: material, full frame, forced whole tile, forced area.
	/// Observers must be thread safe when Parallel is enabled.</summary>
	internal Action<ushort, bool, bool, bool> LiquidExpired;
	public ForcedPick RandomForcedOn;
	public delegate bool ForcedPick(long frame, out int cx, out int cy);

	/// <summary>Noita's VIRTUAL_RESOLUTION_X / _Y (magic_numbers.xml): the camera's view in Noita px.</summary>
	public const int ViewWidth = WorldScale.VirtualWidth, ViewHeight = WorldScale.VirtualHeight;

	/// <summary>
	/// Fallback local material-grid size in cells, centered on each camera when the host supplies no
	/// <see cref="CellParticles.LocalViews"/>. Bounded particles end when their steps leave the local grid.
	/// </summary>
	public (int Width, int Height) ParticleView = (ViewWidth, ViewHeight);

	public long Frame { get; private set; }
	internal uint LastSteppedFrame { get; private set; }
	internal long StepGeneration { get; private set; }

	/// <summary>
	/// A display copy of a server's matter (a multiplayer client): it steps the same rules to show motion between the
	/// server's snapshots and places no host tiles. Its events are the host's to discard. With a host liquid of its own
	/// (<see cref="IDisplayLiquidHost"/> as <see cref="Liquids"/>, <see cref="Tiles"/> null) it moves and hands over
	/// liquid as the server does: matter joining a pool, resting blocks handed over, pools flowing out.
	/// </summary>
	public bool DisplayOnly;
	internal bool TrackChemicalSound, TrackGrainSound, TrackFireSound, TrackLiquidFlowSound;
	private readonly List<MaterialSoundRegion> _chemicalSound = new();
	private readonly List<MaterialSoundRegion> _grainSound = new();
	private readonly List<MaterialSoundRegion> _liquidFlowSound = new(), _liquidDropletSound = new();
	private readonly List<MaterialSoundRegion> _woodFireSound = new(), _gasFireSound = new();
	internal IReadOnlyList<MaterialSoundRegion> ChemicalSound => _chemicalSound;
	internal IReadOnlyList<MaterialSoundRegion> GrainSound => _grainSound;
	internal IReadOnlyList<MaterialSoundRegion> LiquidFlowSound => _liquidFlowSound;
	internal IReadOnlyList<MaterialSoundRegion> LiquidDropletSound => _liquidDropletSound;
	internal IReadOnlyList<MaterialSoundRegion> WoodFireSound => _woodFireSound;
	internal IReadOnlyList<MaterialSoundRegion> GasFireSound => _gasFireSound;

	/// <summary>A display copy that keeps its own copy of the host's liquid (<see cref="DisplayOnly"/>).</summary>
	internal bool DisplayLiquid => DisplayOnly && Liquids is IDisplayLiquidHost && Tiles == null;

	/// <summary>Sets the frame the last step had (a display copy following a server's frame numbers).</summary>
	public void SetFrame(long frame) => Frame = frame;
	/// <summary>Optional per-material move counters for frame diagnostics; includes both sides of density swaps.</summary>
	public int[] MovedByMaterial;

	/// <summary>Chunks updated in the last step (diagnostics, perf tests).</summary>
	public int LastActiveChunks { get; private set; }

	/// <summary>The last step's parts (ms): the cells' updates, the exchange with the host's liquids, the settling pass, host liquid flowing out.</summary>
	public double LastCellsMs, LastExchangeMs, LastSettleMs, LastParticlesMs, LastFlowMs;

	private readonly System.Diagnostics.Stopwatch _clock = new();

	/// <summary>The chunks the last step updated (reports).</summary>
	public IReadOnlyList<CellChunk> Active => _active;

	/// <summary>Things the host must do after a step (spawn entities, explode, damage tiles).</summary>
	public readonly ConcurrentQueue<CellEvent> Events = new();

	internal readonly ushort Fire, Smoke, Water, Steam;

	private readonly Dictionary<CoordKey, CellChunk> _chunks = new();
	internal Dictionary<CoordKey, CellChunk>.ValueCollection ChunkValues => _chunks.Values;
	private CellChunk[] _chunkGrid;
	private int _chunkGridWidth, _chunkGridHeight;
	private int _nextChunkSlot;
	private readonly Stack<int> _freeChunkSlots = new();
	private readonly ConcurrentQueue<CellChunk> _incomingPendingSwap = new();
	private readonly List<CellChunk> _pendingSwapChunks = new();
	private readonly ConcurrentQueue<CellChunk> _incomingFlashingChunks = new();
	private readonly List<CellChunk> _flashingChunks = new();
	internal readonly ConcurrentQueue<CellChunk> IncomingHostChanged = new();
	private readonly ConcurrentQueue<CellChunk> _incomingBlockChanged = new();
	internal readonly List<CellChunk>[] SettleBuckets = MakeSettleBuckets();

	private static List<CellChunk>[] MakeSettleBuckets()
	{
		var buckets = new List<CellChunk>[SettleInterval];
		for (int i = 0; i < buckets.Length; i++)
			buckets[i] = new List<CellChunk>();
		return buckets;
	}

	internal void EnqueuePendingSwap(CellChunk c) => _incomingPendingSwap.Enqueue(c);
	internal void EnqueueFlashingChunk(CellChunk c) => _incomingFlashingChunks.Enqueue(c);
	internal void EnqueueHostChanged(CellChunk c) => IncomingHostChanged.Enqueue(c);
	internal void EnqueueBlockChanged(CellChunk c) => _incomingBlockChanged.Enqueue(c);

	internal void DrainBlockChangedChunks(List<CellChunk> destination)
	{
		while (_incomingBlockChanged.TryDequeue(out CellChunk chunk)) {
			chunk.ClearBlockChangedQueued();
			if (!chunk.ChunkRemoved)
				destination.Add(chunk);
		}
	}

	private void RebuildChunkGrid()
	{
		if (_width > 0 && _height > 0) {
			int gw = (_width + CellChunk.Mask) >> CellChunk.Bits;
			int gh = (_height + CellChunk.Mask) >> CellChunk.Bits;
			if (gw > 0 && gh > 0 && (long)gw * gh <= 262_144) {
				var grid = new CellChunk[gw * gh];
				foreach (CellChunk c in _chunks.Values)
					if ((uint)c.CX < (uint)gw && (uint)c.CY < (uint)gh)
						grid[c.CY * gw + c.CX] = c;
				_chunkGridWidth = gw;
				_chunkGridHeight = gh;
				_chunkGrid = grid;
				return;
			}
		}
		_chunkGrid = null;
		_chunkGridWidth = _chunkGridHeight = 0;
	}
	private readonly CellHostExchange _host;
	private readonly CellChunk.PoolClock _poolClock = new();
	internal CellHostExchange HostExchange => _host;
	private readonly ConcurrentQueue<(int X0, int Y0, int X1, int Y1)> _forcedPoints = new();
	private readonly List<CellChunk> _active = new();
	// A sparse world can retain the native phase of a synchronized, read-only empty worker. A
	// camera candidate outside its resident pages competes for the random pick without hydration.
	internal Func<CellChunk, bool> FollowEmptyWorker;
	internal Func<int, int, bool> RankRemoteCamera = null;
	internal Func<CellChunk, Exception, bool> MissingWorkerPage;
	internal Func<LiftedCell, Exception, bool> HandoffMissingLanding;
	private HashSet<CellChunk> _emptyWorkers;
	private HashSet<(int X, int Y)> _remoteCameras;
	// one step's chunks by pass (column parity | row parity << 1), and the passes' order this step
	private readonly List<CellChunk>[] _passes = { new(), new(), new(), new() };
	private readonly int[] _passOrder = { 0, 1, 2, 3 };
	private long _passFrame;
	private readonly NoitaSeedAllocator _workerSeeds;
	private readonly Stack<uint> _idleWorkerSeeds = new();
	private bool _workerSeedPoolIncomplete;
	internal Func<int, int, Exception> MissingWorkerSeed = null;
	private readonly List<WorkerSeedAssignment> _newWorkerSeeds = new();

	public readonly record struct WorkerSeedAssignment(int X, int Y, uint Seed);
	internal IReadOnlyList<WorkerSeedAssignment> NewWorkerSeeds => _newWorkerSeeds;
	internal IReadOnlyList<WorkerSeedAssignment> WorkerSeedsForNextStep;

	public CellWorld(CellMaterialTable materials, int width = 0, int height = 0)
		: this(materials, width, height, new NoitaSeedAllocator(1)) { }

	private CellWorld(CellMaterialTable materials, int width, int height, NoitaSeedAllocator workerSeeds)
	{
		_host = new CellHostExchange(this);
		_workerSeeds = workerSeeds;
		M = materials;
		Width = width;
		Height = height;
		Particles = new CellParticles(this);
	}

	/// <summary>Matter in flight; becomes cells where it lands (stepped at the start of <see cref="Step"/>).</summary>
	public CellParticles Particles { get; private set; }

	public CellWorld(NoitaMaterials rules, int width = 0, int height = 0) : this(rules, width, height, null) { }

	internal CellWorld(NoitaMaterials rules, int width, int height, NoitaSeedAllocator nativeSeeds)
		: this(rules.Table, width, height, nativeSeeds ?? new NoitaSeedAllocator(rules.WorldSeed ?? 1))
	{
		Rules = rules;
		if (nativeSeeds != null) {
			FactoryRandom = nativeSeeds.Take() ^ 12u; // main cell-world initialization.
			MaterialParticleRandom = NoitaSeedAllocator.MaterialParticleState(nativeSeeds.Take());
		}
		Fire = rules.Id("fire");
		Smoke = rules.Id("smoke");
		Water = rules.Id("water");
		Steam = rules.Id("steam");
		Electricity = new Electricity(this);
	}

	internal uint GetWorkerSeed(CellChunk chunk)
	{
		if (chunk.WorkerSeed is { } existing) return existing;
		if (!_idleWorkerSeeds.TryPop(out uint seed)) {
			if (_workerSeedPoolIncomplete)
				throw MissingWorkerSeed?.Invoke(chunk.CX, chunk.CY) ?? new System.IO.InvalidDataException("unavailable worker seed");
			seed = TakeWorkerSeed();
		}
		chunk.WorkerSeed = seed;
		_newWorkerSeeds.Add(new(chunk.CX, chunk.CY, seed));
		return seed;
	}

	// The native pass calls the world seed allocator, then XORs the value returned.
	private uint TakeWorkerSeed() => _workerSeeds.Take() ^ 12u;

	private void ObserveWorkerSeed(uint seed)
	{
		if (_idleWorkerSeeds.TryPeek(out uint expected)) {
			if (expected == seed) _idleWorkerSeeds.Pop();
		} else if (!_workerSeedPoolIncomplete && (_workerSeeds.State ^ 12u) == seed) TakeWorkerSeed();
	}

	internal readonly record struct WorkerSeedSave(uint Next, int[] Idle, int[] Assigned);

	internal WorkerSeedSave CaptureWorkerSeeds()
	{
		var assigned = new List<int>();
		foreach (CellChunk chunk in _chunks.Values) {
			if (chunk.WorkerSeed is not { } seed) continue;
			assigned.Add(chunk.CX);
			assigned.Add(chunk.CY);
			assigned.Add(unchecked((int)seed));
		}
		return new(_workerSeeds.State, _idleWorkerSeeds.Select(seed => unchecked((int)seed)).ToArray(), assigned.ToArray());
	}

	internal void RestoreWorkerSeeds(WorkerSeedSave saved) => RestoreWorkerSeeds(saved, out _);

	internal void RestoreWorkerSeeds(WorkerSeedSave saved, out int discarded)
	{
		discarded = 0;
		int[] idle = saved.Idle ?? Array.Empty<int>();
		int[] assigned = saved.Assigned ?? Array.Empty<int>();
		int remainder = assigned.Length % 3;
		if (remainder != 0) discarded++;
		int limit = assigned.Length - remainder;
		_idleWorkerSeeds.Clear();
		_workerSeedPoolIncomplete = false;
		for (int i = idle.Length - 1; i >= 0; i--)
			_idleWorkerSeeds.Push(unchecked((uint)idle[i]));
		for (int i = 0; i < limit; i += 3) {
			CellChunk chunk = GetOrCreateWallChunk(assigned[i], assigned[i + 1]);
			if (chunk == null || chunk.WorkerSeed.HasValue) {
				discarded++;
				continue;
			}
			chunk.WorkerSeed = unchecked((uint)assigned[i + 2]);
		}
		_workerSeeds.State = saved.Next;
	}

	/// <summary>Electricity walking the cells (Noita's ElectricityComponent walkers and their stamps); null without rules.</summary>
	public Electricity Electricity { get; }

	/// <summary>The last step's electricity (ms).</summary>
	public double LastElectricityMs;

	public IEnumerable<CellChunk> Chunks => _chunks.Values;
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal CellChunk ResidentChunk(int cx, int cy)
	{
		var grid = _chunkGrid;
		if (grid != null)
			return (uint)cx < (uint)_chunkGridWidth && (uint)cy < (uint)_chunkGridHeight
				? grid[cy * _chunkGridWidth + cx] : null;
		return _chunks.GetValueOrDefault(Key(cx, cy));
	}
	public int ChunkCount => _chunks.Count;

	private static CoordKey Key(int cx, int cy) => new(cx, cy);

	public bool InBounds(int x, int y) => (_width <= 0 || ((uint)x < (uint)_width)) && (_height <= 0 || ((uint)y < (uint)_height));

	private bool ChunkInBounds(int cx, int cy) =>
		(_width <= 0 || (cx >= 0 && cx << CellChunk.Bits < _width)) && (_height <= 0 || (cy >= 0 && cy << CellChunk.Bits < _height));

	// A sparse simulation can hydrate a page on first contact. A regular world owns its chunk dictionary directly.
	internal Action<int, int> LoadPage;
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public CellChunk GetChunk(int cx, int cy)
	{
		var grid = _chunkGrid;
		if (grid != null) {
			if ((uint)cx >= (uint)_chunkGridWidth || (uint)cy >= (uint)_chunkGridHeight)
				return null;
			int idx = cy * _chunkGridWidth + cx;
			CellChunk fast = grid[idx];
			if (fast != null || LoadPage == null)
				return fast;
			LoadPage(cx, cy);
			return grid[idx];
		}
		var k = Key(cx, cy);
		if (_chunks.TryGetValue(k, out var chunk)) return chunk;
		if (LoadPage == null || !ChunkInBounds(cx, cy)) return null;
		LoadPage(cx, cy);
		return _chunks.GetValueOrDefault(k);
	}

	private int _chunkVersionSeed;

	public CellChunk GetOrCreateChunk(int cx, int cy) => GetOrCreateChunk(cx, cy, deferCells: false);

	internal CellChunk GetOrCreateWallChunk(int cx, int cy) => GetOrCreateChunk(cx, cy, deferCells: true);

	private CellChunk GetOrCreateChunk(int cx, int cy, bool deferCells)
	{
		CellChunk c;
		var grid = _chunkGrid;
		if (grid != null) {
			if ((uint)cx >= (uint)_chunkGridWidth || (uint)cy >= (uint)_chunkGridHeight)
				return null;
			c = grid[cy * _chunkGridWidth + cx];
			if (c != null)
				return c;
			if (LoadPage != null) {
				LoadPage(cx, cy);
				c = grid[cy * _chunkGridWidth + cx];
				if (c != null) return c;
			}
		}
		else {
			var probe = Key(cx, cy);
			if (_chunks.TryGetValue(probe, out c))
				return c;
			if (!ChunkInBounds(cx, cy))
				return null;
			if (LoadPage != null) {
				LoadPage(cx, cy);
				if (_chunks.TryGetValue(probe, out c)) return c;
			}
		}
		var k = Key(cx, cy);
		// a fresh version, never equal to one a freed chunk here had (rigid-body terrain compares them)
		int initialVersion = ++_chunkVersionSeed << 16;
		c = new CellChunk(cx, cy, _poolClock, deferCells) {
			SolidVersion = initialVersion,
			SolidRebuildVersion = initialVersion,
			CastWorld = this,
			SlotOrder = _freeChunkSlots.TryPop(out int freedSlot) ? freedSlot : _nextChunkSlot++,
		};
		c.Frame = (uint)Frame;
		if (InitialPhaseRngSalt != 0)
			c.Updates = (byte)(Hash(cx, cy, 0x11 ^ (int)InitialPhaseRngSalt) % CellUpdater.FullEvery);
		Solids?.FillSolids(c);
		_chunks[k] = c;
		if (grid != null)
			grid[cy * _chunkGridWidth + cx] = c;
		SettleBuckets[(int)((uint)(cx * 11 + cy * 7) % SettleInterval)].Add(c);
		FillHost(c);
		return c;
	}

	/// <summary>
	/// A new chunk learns where the host's liquid sits in its tiles (<see cref="CellChunk.HostMat"/>): cells don't move
	/// into it and chemistry sees it from the first frame, not once something there changed.
	/// </summary>
	private void FillHost(CellChunk c)
	{
		if (Liquids == null || Rules == null)
			return;
		int tx0 = c.CX << CellChunk.Bits >> WorldScale.TileBits, ty0 = c.CY << CellChunk.Bits >> WorldScale.TileBits;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			int tx = tx0 + (b & CellChunk.TileSideMask), ty = ty0 + (b >> CellChunk.TileSideBits);
			byte kind = Liquids.LiquidAt(tx, ty, out byte amount);
			if (kind == 0 || amount == 0 || kind >= Rules.LiquidMaterial.Length || Rules.LiquidMaterial[kind] == 0)
				continue;
			c.HostMat[b] = Rules.LiquidMaterial[kind];
			c.HostCells[b] = HostLiquid.Occupied(TileSolids(tx, ty), amount);
		}
	}

	public ushort Get(int x, int y)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		return c == null ? (ushort)0 : c.ReadMaterial((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask));
	}

	/// <summary>Is cell (x, y) where the host's liquid of material <paramref name="m"/> sits (<see cref="CellChunk.HostHolds"/>)?</summary>
	public bool HostHolds(int x, int y, ushort m)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		return c != null && c.HostHolds(x & CellChunk.Mask, y & CellChunk.Mask, m);
	}

	/// <summary>
	/// What fills cell (x, y) as Noita would see it: a loose cell's material, else the material the host tile there stands
	/// for (0 for an inert tile), else the host liquid's material where that liquid sits; 0 for air. Where no chunk exists
	/// the host is asked, or the chunk is made when it can't say. Not thread safe: call between steps.
	/// </summary>
	public ushort MaterialAt(int x, int y) => MaterialAt(x, y, out _);

	/// <summary><see cref="MaterialAt(int, int)"/>; <paramref name="occupied"/> also holds for a tile inert to Noita (material 0).</summary>
	public ushort MaterialAt(int x, int y, out bool occupied)
	{
		occupied = false;
		if (!InBounds(x, y))
			return 0;
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null) {
			int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits, bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
			if (Solids?.SolidCells(tx, ty) is { } solid) {
				if ((solid >> bit & 1) != 0) {
					occupied = true;
					return Solids.SolidMaterial(tx, ty);
				}
				ushort lm = CurrentHostLiquidMaterial(tx, ty, bit, solid);
				occupied = lm != 0;
				return lm;
			}
			c = GetOrCreateChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
			if (c == null)
				return 0;
		}
		return MaterialIn(c, x & CellChunk.Mask, y & CellChunk.Mask, out occupied);
	}

	/// <summary>Samples between updates, using the host's current liquid level instead of the simulation step's cached occupancy.</summary>
	internal ushort MaterialAtWithLiveHost(int x, int y)
	{
		if (!InBounds(x, y)) return 0;
		ushort material = Get(x, y);
		if (material != 0) return material;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
		ulong solid = TileSolids(tx, ty);
		return (solid >> bit & 1) != 0 ? MaterialAt(x, y) : CurrentHostLiquidMaterial(tx, ty, bit, solid);
	}

	/// <summary>Reads a host-owned liquid cell at the current level, without sampling grid-owned matter or terrain.</summary>
	internal ushort LiveHostLiquidAt(int x, int y)
	{
		if (!InBounds(x, y)) return 0;
		int tx = x >> WorldScale.TileBits, ty = y >> WorldScale.TileBits;
		int bit = (y & WorldScale.TileMask) << WorldScale.TileBits | x & WorldScale.TileMask;
		return CurrentHostLiquidMaterial(tx, ty, bit, null);
	}

	private ushort CurrentHostLiquidMaterial(int tx, int ty, int bit, ulong? solid)
	{
		if (Liquids == null || Rules == null) return 0;
		byte kind = Liquids.LiquidAt(tx, ty, out byte amount);
		return kind == 0 || amount == 0 || kind >= Rules.LiquidMaterial.Length ||
			(HostLiquid.Occupied(solid ?? TileSolids(tx, ty), amount) >> bit & 1) == 0
			? (ushort)0 : Rules.LiquidMaterial[kind];
	}

	/// <summary><see cref="MaterialAt(int, int, out bool)"/> in a chunk at hand (local cell coordinates).</summary>
	public static ushort MaterialIn(CellChunk c, int lx, int ly, out bool occupied)
	{
		int i = ly << CellChunk.Bits | lx;
		ushort m = c.ReadMaterial(i);
		if (m == 0 && c.IsSolidAt(lx, ly)) {
			occupied = true;
			return c.SolidMatAt(i);
		}
		if (m == 0)
			m = c.HostAt(lx, ly);
		occupied = m != 0;
		return m;
	}

	public bool IsBurning(int x, int y)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		return c != null && (c.Flags[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)] & CellChunk.Burning) != 0;
	}

	// The native pass creates the DamageModel worker thread's Park–Miller generator with this seed.
	internal double DamageModelRandom = 39614099;

	internal int IgnitionWeight(int x, int y, ushort material, RigidCell rigid, out int heat)
	{
		bool always = Rules.AlwaysIgnitesDamageModel[material];
		if (rigid != null) {
			heat = rigid.Fire.Heat;
			return always ? 2 : rigid.Fire.Burning ? 1 : 0;
		}
		var chunk = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int i = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		if (chunk == null || chunk.ReadMaterial(i) == 0) {
			// The host's liquid or solid has no writable Noita cell at this position.
			heat = Rules.TemperatureOfFire[material];
			return always ? 2 : Rules.OnFireByDefault[material] ? 1 : 0;
		}
		heat = chunk.Heat[i];
		bool flame = M.Kind[material] == CellKind.Fire;
		if (flame && chunk.Rest[i] != 0) return 0;
		return always ? 2 : flame || (chunk.Flags[i] & CellChunk.Burning) != 0 ? 1 : 0;
	}

	/// <summary>The native pass queries fire state and clears a sampled fire cell's ignition flag.</summary>
	internal bool SampleBurningCell(int x, int y)
	{
		if (RigidAt(x, y) is { } rigid) return rigid.Fire.Burning;
		var c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int i = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		ushort m = c?.ReadMaterial(i) ?? 0;
		if (m == 0) return Rules != null && Rules.OnFireByDefault[MaterialAt(x, y)];
		if (M.Kind[m] != CellKind.Fire) return (c.Flags[i] & CellChunk.Burning) != 0;
		if (c.Rest[i] == 0) {
			c.Rest[i] = 1;
			c.ProjectionDirty = true;
		}
		return true;
	}

	/// <summary>Is the cell blocked by an external solid (tile)? Unallocated chunks ask nobody and say no.</summary>
	public bool IsExternalSolid(int x, int y)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		return c != null && c.IsSolidAt(x & CellChunk.Mask, y & CellChunk.Mask);
	}

	/// <summary>Commit an emitter cell and pay the shared draw for a successful burning birth.</summary>
	internal bool CreateFromEmitter(int x, int y, ushort material, bool magicCreation = false, bool noIgnition = false)
	{
		if (material == 0 || !Set(x, y, material)) return false;
		if (Rules?.OnFireByDefault[material] == true) RollBurningBirth?.Invoke();
		if (!magicCreation && !noIgnition) return true;

		var chunk = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int index = (y & CellChunk.Mask) * CellChunk.Size + (x & CellChunk.Mask);
		if (magicCreation) chunk.Stamp[index] = (ushort)(Frame % 65535 + 1);
		if (noIgnition && M.Kind[material] == CellKind.Fire) chunk.Rest[index] = 1;
		return true;
	}

	/// <summary>Places a material (0 clears). Not thread safe: call between steps.</summary>
	public bool Set(int x, int y, ushort mat, bool overwriteSolids = false) => Set(x, y, mat, overwriteSolids, true);

	/// <summary>
	/// <see cref="Set(int, int, ushort, bool)"/>; without <paramref name="marks"/> the write leaves no forced update
	/// (<see cref="MarkForced"/>): the exchange with the host's liquid, which Noita has no counterpart of.
	/// A host carrier replaced in place also omits the local wake, while publishing the new material as usual.
	/// </summary>
	internal bool Set(int x, int y, ushort mat, bool overwriteSolids, bool marks, bool wake = true, bool inPlace = false, bool allowTextureHoles = false)
		=> SetFromFactory(x, y, mat, ref FactoryRandom, overwriteSolids, marks, wake, inPlace, allowTextureHoles: allowTextureHoles);

	private bool SetFromFactory(int x, int y, ushort mat, ref uint state, bool overwriteSolids = false, bool marks = true,
		bool wake = true, bool inPlace = false, CellBirth? prepared = null, bool allowTextureHoles = false)
	{
		_host.MatterChangedAt(x);
		if (!InBounds(x, y))
			return false;
		CellChunk c = mat == 0 ? GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) : GetOrCreateChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		if (!overwriteSolids && c.IsSolidAt(lx, ly))
			return false;
		ushort old = c.ReadMaterial(i);
		// Cell placement marks a removal only when there was a cell to remove.
		if (old == 0 && mat == 0) return true;
		bool hole = !inPlace && !allowTextureHoles && mat != 0 && Rules != null && !Rules.TextureAllowsCreation(mat, x, y);
		if (hole) {
			if (old == 0)
				return false;
			mat = 0;
		}
		if (old == 0 && mat != 0)
			c.Population++;
		else if (old != 0 && mat == 0)
			c.Population--;
		if (inPlace) ChangeDefinition(c, i, old, mat);
		else InitCell(c, i, mat, prepared ?? RollCellBirth(mat, ref state));
		c.MarkBlock(lx, ly, (int)Frame, Liquids != null);
		c.NotifyCast(i);
		if (wake)
			WakeAround(x, y);
		if (!marks)
			return !hole;
		if (old != 0)
			MarkForced(x - 1, y - 2, x + 1, y + 1);
		else if (mat != 0 && !M.Rigid[mat])
			MarkForced(x - 1, y - 1, x + 1, y + 1);
		return !hole;
	}

	/// <summary>Installs a staged append-only profile table between steps, preserving all existing cell slots.</summary>
	internal void InstallFungalCellProfiles(NoitaMaterials materials)
	{
		if (Rules == null || !materials.ExtendsFungalProfiles(Rules))
			throw new ArgumentException("Fungal profile table does not extend this world's material table", nameof(materials));
		Rules = materials;
		M = materials.Table;
	}

	/// <summary>
	/// Refreshes an eligible loose cell against the current fungal profiles between simulation steps.
	/// The caller checks host ownership and terrain permissions before requesting the refresh.
	/// </summary>
	internal bool TryRefreshFungalCell(int x, int y)
	{
		if (DisplayOnly || Rules == null || !InBounds(x, y) || GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } chunk)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, index = ly << CellChunk.Bits | lx;
		ushort old = chunk.Mat[index];
		if (old == 0 || chunk.IsSolidAt(lx, ly) || chunk.HostAt(lx, ly) != 0 || M.Rigid[old] ||
			(chunk.Flags[index] & CellChunk.PerkPowder) != 0 || CellSkin.Is(chunk.StainAt(index))) return false;
		ushort current = Rules.FungalSlotOf(Rules.SourceOf(old));
		if (current == old || M.Rigid[current]) return false;
		// Noita rebuilds the cell at this coordinate even when both definitions have the same native cell class.
		return Set(x, y, current);
	}

	/// <summary>
	/// Noita's cell conversion (cell): within a cell type (liquid-class, gas, fire, rigid body) the cell changes in
	/// place, which marks nothing; another type, or a cell made or cleared, is a write on the world.
	/// </summary>
	internal bool Convert(int x, int y, ushort mat)
	{
		ushort old = Get(x, y);
		if (old == mat) return old != 0;
		bool inPlace = CanChangeDefinition(old, mat, IsBurning(x, y));
		return Set(x, y, mat, false, marks: !inPlace, inPlace: inPlace);
	}

	internal bool CanChangeDefinition(ushort from, ushort to, bool burning) =>
		from != 0 && to != 0 && SameType(from, to) &&
		(!(burning || M.Kind[from] == CellKind.Fire) || Rules?.Burnable[to] == true);

	// Liquid rebinds attachment, birth frame and both colours. Gas and fire only replace the definition pointer. All
	// three reset HP.
	internal void ChangeDefinition(CellChunk c, int i, ushort from, ushort to)
	{
		using var operands = CellCastOrigin.EnterCell(CellCastSource.Join(c.CastAt(i), CellCastOrigin.Current));
		byte flags = c.Flags[i];
		ushort life = c.Life[i];
		sbyte heat = c.Heat[i];
		float vx = c.Vx[i];
		byte rest = c.Rest[i], fall = c.Fall[i];
		if (M.Kind[from] is CellKind.Gas or CellKind.Fire) {
			c.SetDamage(i, 0);
			c.SetMade(i, MadeColourAt(c, i));
			c.Mat[i] = to;
			c.SetMaterialCast(i, CellCastOrigin.Current, from, to);
			c.ProjectionDirty = true;
			c.InvalidatePool(CellChunk.BlockOf(i & CellChunk.Mask, i >> CellChunk.Bits));
			c.Flags[i] = (byte)((flags | CellOrigin.Flags & CellChunk.EnemyMatter) & ~CellChunk.Spent);
			if (M.Kind[from] == CellKind.Gas) {
				int age = M.Lifetime[from] > 0 ? M.Lifetime[from] - life : life;
				c.Life[i] = (ushort)Math.Clamp(M.Lifetime[to] > 0 ? M.Lifetime[to] - age : age, 0, ushort.MaxValue);
			}
			return;
		}
		var charge = c.ChargeAt(i);
		var motion = LiquidDefinitionMotion(from, to, fall, c.VerticalSpeedBits(i));
		InitCell(c, i, to, new((uint)Frame, life, 0));
		c.SetCharge(i, charge);
		c.Flags[i] = LiquidDefinitionFlags(to, flags, motion.Fall);
		c.Born[i] = (uint)Frame;
		c.Life[i] = life;
		c.Heat[i] = heat;
		c.Vx[i] = vx;
		c.Rest[i] = rest;
		c.Fall[i] = motion.Fall;
		if (motion.SpeedBits != 0) c.SetVerticalSpeedBits(i, motion.SpeedBits);
	}

	// The native pass invokes the source cell's conversion even while it is waiting for a new grid slot.
	internal LiftedCell ChangeLiftedLiquidDefinition(LiftedCell cell, ushort to)
	{
		var motion = LiquidDefinitionMotion(cell.Mat, to, cell.Fall, cell.VerticalSpeedBits);
		if (cell.GroundSprite is { } sprite)
			RetireGroundSprite(new GroundSpriteAt(cell.X, cell.Y, sprite));
		bool carriedLiquid = cell.CarriedLiquid && LiquidContact.PlainLiquid(this, to);
		return cell with {
			Mat = to, Born = (uint)Frame, Fall = motion.Fall, VerticalSpeedBits = motion.SpeedBits,
			Flags = LiquidDefinitionFlags(to, cell.Flags, motion.Fall), Origin = (uint)(ushort)cell.X | (uint)(ushort)cell.Y << 16,
			Damage = 0, Made = 0, Stain = 0, Fragment = default, GroundSprite = null,
			CarriedLiquid = carriedLiquid,
			NaturalBoxHeat = false, TerminalBoxHeat = false,
			CastSource = CellCastSource.Join(cell.CastSource, CellCastOrigin.Current),
		};
	}

	private byte LiquidDefinitionFlags(ushort to, byte previous, byte fall)
	{
		int carried = CellChunk.Burning | (fall != 0 && M.KeepsPausedFall(to) ? CellChunk.FallPaused : 0);
		return (byte)(((previous | CellOrigin.Flags) & CellChunk.EnemyMatter) | (previous & carried));
	}

	private (byte Fall, uint SpeedBits) LiquidDefinitionMotion(ushort from, ushort to, byte fall, uint oldBits)
	{
		bool hasExact = CellChunk.ValidExplicitVerticalSpeed(oldBits);
		float speed = hasExact ? BitConverter.UInt32BitsToSingle(oldBits) : M.SpeedFromFall(from, fall);
		byte rebound = M.ReboundFall(from, to, fall, speed, hasExact);
		if (speed > 0 && rebound == 0) rebound = 1;
		uint bits = speed > 0 && speed != M.SpeedFromFall(to, rebound) ? BitConverter.SingleToUInt32Bits(speed) : 0;
		return (rebound, bits);
	}

	/// <summary>The native pass replaces the cell, then colours its shown face and starts its fresh-cell highlight.</summary>
	internal bool ConvertFieldCell(int x, int y, ushort mat)
	{
		if (GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } chunk)
			return false;
		int i = ((y & CellChunk.Mask) << CellChunk.Bits) | (x & CellChunk.Mask);
		uint source = chunk.ColourStainAt(i);
		if (source == 0) source = MadeColourAt(chunk, i);
		if (!Set(x, y, mat)) return false;
		CellKind kind = M.Kind[mat];
		if (kind == CellKind.Fire) {
			chunk.Fall[i] = (byte)(1 + CellFireColors.Age((uint)Frame, chunk.Born[i]));
		} else if (mat != 0 && (source >> 16 & 255) <= 102) {
			uint colour = MadeColourAt(chunk, i);
			uint shown = CellStains.Scale(colour, .75f);
			// The gas virtual exposes one colour; the liquid class keeps a separate clean base.
			if (kind == CellKind.Gas)
				chunk.SetMade(i, shown);
			else if (shown != colour)
				chunk.SetStain(i, shown);
		}
		return true;
	}

	/// <summary>Noita's cell types: liquid-class (liquids, powders, static ground), gas, fire, rigid body.</summary>
	internal bool SameType(ushort a, ushort b)
	{
		bool la = !M.Rigid[a] && M.Kind[a] is CellKind.Liquid or CellKind.Powder or CellKind.Solid;
		bool lb = !M.Rigid[b] && M.Kind[b] is CellKind.Liquid or CellKind.Powder or CellKind.Solid;
		return la ? lb : !lb && M.Kind[a] == M.Kind[b] && M.Rigid[a] == M.Rigid[b];
	}

	/// <summary>
	/// Noita's forced AABBs: its world marks each point of a fresh grid cell or image body, plus a removed cell and
	/// the cell above it (a replacing write removes first). The next frame's scheduler turns each mark, one cell
	/// around, into an update of every worker it touches as a full frame (MF-01). So the chunks this rectangle touches
	/// update their dirty cells, and the rectangle, as a full frame next step: a reaction that makes a cell keeps its
	/// own fast reactions back for a frame there.
	/// </summary>
	internal void MarkForced(int x0, int y0, int x1, int y1)
	{
		QueueForcedPoints(x0 + 1, y0 + 1, x1 - 1, y1 - 1);
		ApplyForcedArea(x0, y0, x1, y1);
	}

	internal void QueueForcedPoints(int x0, int y0, int x1, int y1) => _forcedPoints.Enqueue((x0, y0, x1, y1));

	private void ApplyForcedArea(int x0, int y0, int x1, int y1)
	{
		for (int cy = y0 >> CellChunk.Bits; cy <= y1 >> CellChunk.Bits; cy++) {
			for (int cx = x0 >> CellChunk.Bits; cx <= x1 >> CellChunk.Bits; cx++) {
				// A wake-up covers workers already present here. A speculative grid loads a
				// new page only when a physical operation actually needs to read or write it.
				CellChunk c = ResidentChunk(cx, cy);
				if (c == null)
					continue;
				int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
				c.NextFull = true;
				c.MarkNext(x0 - ox, y0 - oy, x1 - ox, y1 - oy);
			}
		}
	}

	private readonly Dictionary<CoordKey, (int X0, int Y0, int X1, int Y1)> _forcedBoxes = new();

	private void FlushForcedPoints()
	{
		if (_forcedPoints.IsEmpty)
			return;
		// the cell grid's tree unions points by 64-pixel tile. The scheduler expands each union, rather than each point,
		// before adding its forced AABB.
		_forcedBoxes.Clear();
		while (_forcedPoints.TryDequeue(out var r)) {
			for (int cy = r.Y0 >> 6; cy <= r.Y1 >> 6; cy++) for (int cx = r.X0 >> 6; cx <= r.X1 >> 6; cx++) {
				var s = (X0: Math.Max(r.X0, cx * 64), Y0: Math.Max(r.Y0, cy * 64),
					X1: Math.Min(r.X1, cx * 64 + 63), Y1: Math.Min(r.Y1, cy * 64 + 63));
				var key = Key(cx, cy);
				ref var b = ref CollectionsMarshal.GetValueRefOrAddDefault(_forcedBoxes, key, out bool exists);
				b = exists ? (Math.Min(b.X0, s.X0), Math.Min(b.Y0, s.Y0), Math.Max(b.X1, s.X1), Math.Max(b.Y1, s.Y1)) : s;
			}
		}
		foreach (var r in _forcedBoxes.Values) ApplyForcedArea(r.X0 - 1, r.Y0 - 1, r.X1 + 1, r.Y1 + 1);
		_forcedBoxes.Clear();
	}


	/// <summary>
	/// Sets a cell's material with fresh per-cell state: its lifetime with Noita's jitter (±30%, at least ±1), a gas's
	/// first sideways direction, burning at its own temperature if it starts on fire.
	/// </summary>
	internal void InitCell(CellChunk c, int i, ushort mat, CellBirth birth)
	{
		RetireGroundSprite(c, i);
		c.SetCharge(i, null);
		c.SetDamage(i, 0);
		c.SetNaturalBoxHeat(i, false);
		c.SetTerminalBoxHeat(i, false);
		c.SetBarrelWater(i,false);
		ushort old = c.Mat[i];
		var origin = CellCastOrigin.Current;
		// A foreign producer can fill a vacancy. Occupied operands or a vacancy read by a traced producer
		// contribute their history; a fresh, unrelated write takes its own identity.
		c.SetMaterialCast(i, origin != null ? CellCastSource.Join(origin, c.CastAt(i)) : mat == 0 && old != 0 ? c.CastAt(i) : null, old, mat);
		if ((old != 0 && M.Kind[old] == CellKind.Solid) || (mat != 0 && M.Kind[mat] == CellKind.Solid))
			System.Threading.Interlocked.Increment(ref c.SolidVersion);
		c.Mat[i] = mat;
		c.ProjectionDirty = true;
		c.InvalidatePool(CellChunk.BlockOf(i & CellChunk.Mask, i >> CellChunk.Bits));
		birth.Apply(c, i);
		c.Fall[i] = 0;
		c.SetVerticalSpeedBits(i, 0);
		c.Rest[i] = 0;
		c.Flags[i] = mat == 0 ? (byte)0 : (byte)((c.Flags[i] | CellOrigin.Flags) & CellChunk.EnemyMatter);
		c.Heat[i] = mat == 0 || Rules == null ? (sbyte)0 : Rules.TemperatureOfFire[mat];
		c.Origin[i] = (uint)(ushort)((c.CX << CellChunk.Bits) + (i & CellChunk.Mask)) | (uint)(ushort)((c.CY << CellChunk.Bits) + (i >> CellChunk.Bits)) << 16;
		c.SetMade(i, 0);
		c.SetFragment(i, default);
		c.SetStain(i, 0);
		if (Rules != null && mat != 0 && (M.Kind[mat] == CellKind.Fire || Rules.OnFireByDefault[mat]))
			c.Flags[i] |= CellChunk.Burning;
	}

	internal byte FlagsAt(int x, int y) =>
		RigidAt(x, y)?.Origin ?? GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)?.Flags[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)] ?? 0;

	internal (uint Origin, uint Born)? MarkPerkPowder(int x, int y)
	{
		if (GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } chunk)
			return null;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		if (chunk.Mat[i] == 0)
			return null;
		chunk.Flags[i] |= CellChunk.PerkPowder;
		return (chunk.Origin[i], chunk.Born[i]);
	}

	/// <summary>
	/// Sets a cell on fire if its material burns, at a fire's temperature (an ordinary fire's 100 unless given). Not thread
	/// safe: call between steps.
	/// </summary>
	public bool Ignite(int x, int y, int heat = 100)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || Rules == null)
			return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		ushort m = c.Mat[i];
		if (m == 0 && RigidAt(x, y) is { } rigid) {
			rigid.Fire.Ignite(heat);
			rigid.ConvertTo = Rules.OnFireConvertTo[rigid.Material];
			if (rigid.ConvertTo != 0) MarkRigidMutated();
			WakeAround(x, y);
			return true;
		}
		if (m == 0 || !Rules.Burnable[m] || (c.Flags[i] & CellChunk.Burning) != 0)
			return false;
		c.Flags[i] |= (byte)(CellChunk.Burning | CellOrigin.Flags);
		c.Heat[i] = (sbyte)Math.Clamp(heat, sbyte.MinValue, sbyte.MaxValue);
		WakeAround(x, y);
		return true;
	}

	/// <summary>
	/// MagicConvertMaterialComponent's fan_the_flames on the cell at (x, y): a burning cell runs its burning update up to
	/// <paramref name="times"/> times now; the gas its flames and smoke make starts hot. Between steps only. Returns whether
	/// the converter can continue its visit. Losing the burning cell or putting it out during fanning ends the visit.
	/// </summary>
	public bool FanFlames(int x, int y, int times)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || Rules == null || times <= 0)
			return c != null && c.Mat[(y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask)] != 0;
		if (RigidAt(x, y) is { } rigid)
			return new CellUpdater(this, c, (ushort)(Frame % 65535 + 1), fanning: true).FanRigid(x & CellChunk.Mask, y & CellChunk.Mask, rigid, times);
		return new CellUpdater(this, c, (ushort)(Frame % 65535 + 1), fanning: true).Fan(x & CellChunk.Mask, y & CellChunk.Mask, times);
	}

	/// <summary>
	/// Ignites the cell at (x, y) as Noita's TryIgnite: a burnable cell catches on (100 − autoignition_temperature) in 101
	/// (the roll from <paramref name="random"/>), at this fire's heat, becoming its on_fire_convert_to_material first.
	/// </summary>
	public bool TryIgnite(int x, int y, int heat, uint random)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || Rules == null)
			return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		ushort m = c.Mat[i];
		if (m == 0 && RigidAt(x, y) is { } rigid) {
			if (!rigid.Fire.TryIgnite(Rules.AutoignitionTemperature[rigid.Material], heat, random)) return false;
			rigid.ConvertTo = Rules.OnFireConvertTo[rigid.Material];
			if (rigid.ConvertTo != 0) MarkRigidMutated();
			// The native pass notes a fire event; only the unconditional Ignite path explicitly marks this cell dirty.
			EmitFire(x, y, 2);
			return true;
		}
		if (m == 0 || (random >> 16 & NoitaRandom.LcgMask) % 101 >= 100 - Rules.AutoignitionTemperature[m])
			return false;
		return ApplyCellIgnition(x, y, m, heat);
	}

	/// <summary>The main-thread cell ignition virtual used by material converters and conducting walkers.</summary>
	internal void ApplyGridIgnition(int x, int y, int heat)
	{
		if (Rules is not { } rules || GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is not { } chunk)
			return;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		ushort material = chunk.ReadMaterial(i);
		if (material == 0) {
			if (RigidAt(x, y) == null) return;
			FactoryDraw(ref FactoryRandom);
			TryIgnite(x, y, heat, FactoryRandom);
			return;
		}

		// The native pass consumes one cell grid roll even for a non-burnable or already burning cell.
		if (FactoryDraw(ref FactoryRandom) % 101 < 100 - rules.AutoignitionTemperature[material]) {
			chunk.Flags[i] |= (byte)(CellChunk.Burning | CellOrigin.Flags);
			chunk.Heat[i] = unchecked((sbyte)heat);
			chunk.RenderDirty = true;
			chunk.ProjectionDirty = true;
			ushort target = rules.OnFireConvertTo[material];
			if (target != 0 && target != material)
				QueueConnectedFireConversion?.Invoke(x, y, material, target, false);
			EmitFire(x, y, 2);
		}

		// gas cell converts at once; liquid cell requires burning and zero fire HP.
		if (M.Kind[material] == CellKind.Gas) {
			chunk.Fall[i] = 50;
			Convert(x, y, rules.FlameMaterial[material]);
		} else if (rules.LiquidCell[material] && rules.FireHp[material] == 0 &&
			(chunk.Flags[i] & CellChunk.Burning) != 0) {
			Convert(x, y, rules.FlameMaterial[material]);
		}
	}

	/// <summary>Commit an already selected ignition after the cell is owned by the grid.</summary>
	internal bool ApplyCellIgnition(int x, int y, ushort material, int heat)
	{
		if (!Rules.Burnable[material] || IsBurning(x, y))
			return false;
		EmitFire(x, y, 2);
		if (Rules.OnFireConvertTo[material] is var to and not 0) {
			Convert(x, y, to);
			if (!Rules.Burnable[to])
				return true;
		}
		return Ignite(x, y, heat);
	}

	internal void MarkTerminalBoxHeat(int x, int y)
	{
		if (GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } c)
			c.SetTerminalBoxHeat((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask), true);
	}

	internal bool ApplyNaturalBoxIgnition(int x, int y, ushort material, int heat)
	{
		if (Rules == null || Rules.OnFireConvertTo[material] != 0 && Rules.OnFireConvertTo[material] != material ||
			Get(x, y) != material || !ApplyCellIgnition(x, y, material, heat) || !IsBurning(x, y))
			return false;
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		c.SetNaturalBoxHeat((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask), true);
		return true;
	}

	/// <summary>Main-thread cell grid fire dispatch; workers enqueue CellEventKind.Fire instead.</summary>
	public Action<int, int, int> FireEmission;
	// Direct converter writes drain on the next owner update. Worker records drain with the grid step.
	internal Action<int, int, ushort, ushort, bool> QueueConnectedFireConversion;
	internal void EmitFire(int x, int y, int count, bool deferred = false)
	{
		if (!deferred && FireEmission is { } emit) emit(x, y, count);
		else Events.Enqueue(new(CellEventKind.Fire, x, y, count));
	}

	/// <summary>Explosion admission when a converter fans a cell directly on the main thread.</summary>
	public Action<int, int, ushort, float> DirectBurnExplosion;
	/// <summary>Owner-thread delivery at the producing worker's merge.</summary>
	internal Action<CellEvent> ApplyWorkerEvent;
	/// <summary>Shared engine draw made when a new cell is born already burning.</summary>
	internal Action RollBurningBirth;
	internal int WorkerEventsDelivered { get; private set; }

	internal void QueueWorkerEvent(ref List<CellEvent> pending, CellEvent request)
	{
		if (ApplyWorkerEvent == null) Events.Enqueue(request);
		else (pending ??= new()).Add(request);
	}

	private void DeliverWorkerEvents(List<CellEvent> pending)
	{
		if (pending == null) return;
		foreach (CellEvent request in pending) {
			using var origin = CellOrigin.Enter(request.SourceFlags);
			ApplyWorkerEvent(request);
			WorkerEventsDelivered++;
		}
		pending.Clear();
	}

	internal void EmitBurnExplosion(int x, int y, ushort material, float radius, CellChunk worker)
	{
		if (worker == null && DirectBurnExplosion is { } admit) {
			admit(x, y, material, radius);
			return;
		}
		var blast = new CellEvent(CellEventKind.Explode, x, y, material, B: BitConverter.SingleToInt32Bits(radius));
		if (worker == null) Events.Enqueue(blast);
		else {
			QueueWorkerEvent(ref worker.WorkerExplosions, blast);
			Interlocked.Increment(ref BurnExplosionQueued);
		}
	}

	/// <summary>
	/// MagicConvertMaterialComponent's temperature_reaction_temp t on the cell at (x, y): below 1 the cell freezes to its
	/// cold_freezes_to_material on a roll of 0..cold_freezes_chance_rev under −t, from 1 up it melts to its
	/// warmth_melts_to_material on a roll of 0..warmth_melts_chance_rev under t. The adapter receives its own sample.
	/// </summary>
	public bool TemperatureReact(int x, int y, int t, uint hostRandom)
	{
		ushort m = Get(x, y);
		if (m == 0) return ExternalTemperatureReact?.Invoke(x, y, t, hostRandom) == true;
		ushort target = RollTemperatureTarget(m, t);
		if (target == 0) return false;
		long tagged = BarrelGenerationAt(x,y);
		if (tagged != 0 && !IsBarrelPhase(m,target)) return false;
		if (!Convert(x,y,target)) return false;
		if (tagged != 0) {
			var chunk=GetChunk(x>>CellChunk.Bits,y>>CellChunk.Bits);
			chunk.SetBarrelWater((y&CellChunk.Mask)<<CellChunk.Bits | x&CellChunk.Mask,true);
		}
		return true;
	}

	// The native pass reads the world stream when the material has a target in this temperature direction.
	internal ushort RollTemperatureTarget(ushort material, int temperature)
	{
		ushort target = TemperatureProduct(material, temperature);
		return target != 0 && MatchesTemperatureRoll(material, temperature, FactoryDraw(ref FactoryRandom)) ? target : (ushort)0;
	}

	internal ushort TemperatureTarget(ushort material, int temperature, uint random)
	{
		ushort target = TemperatureProduct(material, temperature);
		int roll = (int)(random >> 16 & NoitaRandom.LcgMask);
		return target != 0 && MatchesTemperatureRoll(material, temperature, roll) ? target : (ushort)0;
	}

	private ushort TemperatureProduct(ushort material, int temperature)
	{
		if (material == 0 || Rules == null) return 0;
		return temperature < 1 ? Rules.ColdFreezesTo[material] : Rules.WarmthMeltsTo[material];
	}

	private bool MatchesTemperatureRoll(ushort material, int temperature, int roll)
	{
		int divisor = (temperature < 1 ? Rules.ColdFreezesChanceRev[material] : Rules.WarmthMeltsChanceRev[material]) + 1;
		return roll % divisor < Math.Abs((long)temperature);
	}

	/// <summary>Puts out the cell at (x, y) (MagicConvertMaterialComponent's extinguish_fire).</summary>
	public bool Extinguish(int x, int y)
	{
		if (RigidAt(x, y) is { } rigid) {
			bool burning = rigid.Fire.Burning;
			rigid.Fire.Extinguish();
			return burning;
		}
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		if ((c.Flags[i] & CellChunk.Burning) == 0)
			return false;
		// The native pass clears only the burning byte; it does not wake the cell or its neighbours.
		c.Flags[i] &= unchecked((byte)~CellChunk.Burning);
		c.MarkBlock(lx, ly, (int)Frame, Liquids != null);
		c.RenderDirty = true;
		c.ProjectionDirty = true;
		return true;
	}

	/// <summary>
	/// A converter's clean_stains and stain_frozen on the cell at (x, y) (MagicConvertMaterialComponent, in that
	/// order): any cell gets back its colour as made; a sand (powder or static ground, Noita) then moves towards its
	/// frosted look by <paramref name="near"/> (<see cref="CellStains.Frost"/>, the frost image's pixel from <paramref
	/// name="frostAt"/>) and is marked for update, as Noita marks it. False when there is no cell.
	/// </summary>
	public bool Restain(int x, int y, bool clean, Func<int, int, uint> frostAt, float near)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null || Rules == null)
			return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		ushort m = c.Mat[i];
		if (m == 0)
			return false;
		if (clean && c.ColourStainAt(i) != 0) {
			c.SetStain(i, 0);
			c.RenderDirty = true;
		}
		if (frostAt != null && Rules.Sand[m]) {
			uint made = MadeColourAt(c, i), shown = c.ColourStainAt(i) is var s and not 0 ? s : made;
			uint next = CellStains.Frost(shown, frostAt(x, y), near);
			c.SetStain(i, next == made ? 0 : next);
			c.RenderDirty = true;
			WakeAround(x, y, 0);
		}
		return true;
	}

	/// <summary>Marks the cells around (x, y) for update next frame (after the host changes solids, say).</summary>
	public void WakeAround(int x, int y, int radius = 1)
	{
		for (int cy = (y - radius) >> CellChunk.Bits; cy <= (y + radius) >> CellChunk.Bits; cy++) {
			for (int cx = (x - radius) >> CellChunk.Bits; cx <= (x + radius) >> CellChunk.Bits; cx++) {
				CellChunk c = GetChunk(cx, cy);
				if (c == null)
					continue;
				int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
				c.MarkNext(x - radius - ox, y - radius - oy, x + radius - ox, y + radius - oy);
			}
		}
	}

	/// <summary>
	/// Every chunk's walls again (the host's tile materials changed). Over a copy of the chunks: matter a new wall covers
	/// moves out, maybe into a chunk made for it, and making one while going over the chunks threw (2026-10-18).
	/// </summary>
	public void RefreshAllSolids()
	{
		Span<ulong> prevSolid = stackalloc ulong[CellChunk.Size];
		foreach (CellChunk c in new List<CellChunk>(_chunks.Values)) {
			bool compact = c.IsCompacted;
			c.Solid.CopyTo(prevSolid);
			Array.Clear(c.Solid);
			c.ClearTempSolids();
			c.ClearSolidMat();
			Solids?.FillSolids(c);
			bool solidsChanged = false;
			for (int row = 0; row < CellChunk.Size; row++) {
				if (prevSolid[row] != c.Solid[row]) {
					solidsChanged = true;
					break;
				}
			}
			bool evicted = Evict(c);
			c.SolidVersion++;
			c.SolidRebuildVersion++;
			c.InvalidatePools();
			if ((solidsChanged || evicted) && c.Population > 0)
				c.NextFull = true;
			c.WakeAll();
			if (solidsChanged && prevSolid[0] != c.Solid[0] && GetChunk(c.CX, c.CY - 1) is { Population: > 0 } above) {
				above.NextFull = true;
				above.WakeAll();
			}
			if (compact) c.CompactCells();
		}
	}

	/// <summary>Re-reads external solids. An in-place phase change refreshes collision without waking the whole chunk.</summary>
	public void RefreshSolids(int x0, int y0, int x1, int y1, bool wake = true)
	{
		int cx0 = x0 >> CellChunk.Bits, cx1 = x1 >> CellChunk.Bits;
		int cy0 = y0 >> CellChunk.Bits, cy1 = y1 >> CellChunk.Bits;
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++) {
				CellChunk c = GetChunk(cx, cy);
				if (c == null)
					continue;
				Array.Clear(c.Solid);
				c.ClearTempSolids();
				c.ClearSolidMat();
				Solids?.FillSolids(c);
				Evict(c);
				c.SolidVersion++;
				c.SolidRebuildVersion++;
				c.InvalidatePools();
				if (wake) {
					if (c.Population > 0)
						c.NextFull = true;
					c.WakeAll();
				}
			}
		}
		if (!wake)
			return;
		// Wake populated border-adjacent chunks (1-cell margin) so sleeping powder directly above or beside a changed
		// tile on a chunk edge wakes immediately even when the caller refreshed only the tile's own bounds.
		int wcx0 = (x0 - 1) >> CellChunk.Bits, wcx1 = (x1 + 1) >> CellChunk.Bits;
		int wcy0 = (y0 - 1) >> CellChunk.Bits, wcy1 = (y1 + 1) >> CellChunk.Bits;
		for (int cy = wcy0; cy <= wcy1; cy++) {
			for (int cx = wcx0; cx <= wcx1; cx++) {
				if (cx >= cx0 && cx <= cx1 && cy >= cy0 && cy <= cy1)
					continue;
				if (GetChunk(cx, cy) is { Population: > 0 } nb) {
					nb.NextFull = true;
					nb.WakeAll();
				}
			}
		}
	}

	/// <summary>
	/// Incrementally refreshes a single tile's solid mask and material inside its chunk without rescanning all 4,096
	/// pixels or forcing <see cref="CellChunk.NextFull"/> / <see cref="CellChunk.WakeAll"/> across surrounding chunks.
	/// </summary>
	public bool RefreshTileSolids(int tx, int ty, bool wake = true, bool forceWake = false)
	{
		int x0 = tx << WorldScale.TileBits, y0 = ty << WorldScale.TileBits;
		int x1 = x0 + WorldScale.TileMask, y1 = y0 + WorldScale.TileMask;
		CellChunk c = GetChunk(x0 >> CellChunk.Bits, y0 >> CellChunk.Bits);
		bool changed = false;
		if (c != null) {
			int lx0 = x0 & CellChunk.Mask, ly0 = y0 & CellChunk.Mask;
			ulong prevSolid = 0;
			Span<ushort> prevMat = stackalloc ushort[WorldScale.TileArea];
			for (int b = 0; b < WorldScale.TileArea; b++) {
				int lx = lx0 + (b & WorldScale.TileMask), ly = ly0 + (b >> WorldScale.TileBits);
				if (c.IsSolidAt(lx, ly) && !c.IsTempSolidAt(lx, ly)) {
					prevSolid |= 1UL << b;
					prevMat[b] = c.SolidMatAt(ly << CellChunk.Bits | lx);
				}
			}
			bool incremental = Solids != null && Solids.FillTileSolid(c, tx, ty);
			if (!incremental && Solids?.SolidCells(tx, ty) is { } mask) {
				ushort mat = Solids.SolidMaterial(tx, ty);
				for (int b = 0; b < WorldScale.TileArea; b++)
					c.SetHostSolid(lx0 + (b & WorldScale.TileMask), ly0 + (b >> WorldScale.TileBits), (mask >> b & 1) != 0, mat);
				incremental = true;
			}
			if (!incremental) {
				RefreshSolids(x0, y0, x1, y1, wake);
				return true;
			}
			ulong nextSolid = 0;
			for (int b = 0; b < WorldScale.TileArea; b++) {
				int lx = lx0 + (b & WorldScale.TileMask), ly = ly0 + (b >> WorldScale.TileBits);
				bool solid = c.IsSolidAt(lx, ly) && !c.IsTempSolidAt(lx, ly);
				if (solid)
					nextSolid |= 1UL << b;
				ushort curMat = solid ? c.SolidMatAt(ly << CellChunk.Bits | lx) : (ushort)0;
				if (curMat != prevMat[b])
					changed = true;
			}
			if (nextSolid != prevSolid)
				changed = true;
			bool evicted = nextSolid != 0 && EvictTile(c, lx0, ly0);
			if (changed || evicted) {
				c.SolidVersion++;
				changed = true;
			}
		}
		if (wake && (changed || forceWake))
			WakeLocalAroundSolids(x0 - 1, y0 - 1, x1 + 1, y1 + 1);
		return changed;
	}

	private bool EvictTile(CellChunk c, int lx0, int ly0)
	{
		if (c.Population <= 0 || _noEvict)
			return false;
		bool movedAny = false;
		for (int dy = 0; dy < WorldScale.NoitaPixelsPerTile; dy++) {
			int ly = ly0 + dy;
			if (c.Solid[ly] == 0)
				continue;
			for (int dx = 0; dx < WorldScale.NoitaPixelsPerTile; dx++) {
				int lx = lx0 + dx;
				if (!c.IsSolidAt(lx, ly) || c.IsTempSolidAt(lx, ly))
					continue;
				int i = ly << CellChunk.Bits | lx;
				ushort m = c.ReadMaterial(i);
				if (m == 0)
					continue;
				movedAny = true;
				if (DropInWalls) {
					ClearCell(c, i);
					continue;
				}
				int x = (c.CX << CellChunk.Bits) + lx, y = (c.CY << CellChunk.Bits) + ly;
				if (Rules?.LiquidKind[m] > 0 || c.HasNaturalBoxHeat(i) || c.HasTerminalBoxHeat(i) ||
					c.ChargeAt(i) != null || c.GroundSprite(i) != null) {
					Displace(x, y);
					continue;
				}
				using var origin = CellOrigin.Enter(c.Flags[i]);
				using var cast = CellCastOrigin.EnterCell(c.CastAt(i));
				if (!LiftForDisplacement(c, lx, ly, i, x, y, out LiftedCell lifted))
					continue;
				if (lifted.BarrelWater) {
					Drop(x, y, lifted.Mat, false, barrelWater: true);
					continue;
				}
				if (!PlaceNear(in lifted))
					Particles.Add(x + 0.5f, y - 16.5f, 0, -0.5f, lifted.Mat);
			}
		}
		return movedAny;
	}

	private void WakeLocalAroundSolids(int minX, int minY, int maxX, int maxY)
	{
		int cx0 = minX >> CellChunk.Bits, cx1 = maxX >> CellChunk.Bits;
		int cy0 = minY >> CellChunk.Bits, cy1 = maxY >> CellChunk.Bits;
		for (int cy = cy0; cy <= cy1; cy++) {
			for (int cx = cx0; cx <= cx1; cx++) {
				CellChunk t = GetChunk(cx, cy);
				if (t == null || t.Population <= 0)
					continue;
				int ox = cx << CellChunk.Bits, oy = cy << CellChunk.Bits;
				int lx0 = Math.Max(0, minX - ox), ly0 = Math.Max(0, minY - oy);
				int lx1 = Math.Min(CellChunk.Mask, maxX - ox), ly1 = Math.Min(CellChunk.Mask, maxY - oy);
				if (lx0 > lx1 || ly0 > ly1)
					continue;
				for (int ly = ly0; ly <= ly1; ly++) {
					int row = ly << CellChunk.Bits;
					for (int lx = lx0; lx <= lx1; lx++) {
						int idx = row | lx;
						ushort m = t.ReadMaterial(idx);
						if (m == 0)
							continue;
						CellKind kind = M.Kind[m];
						if ((kind == CellKind.Powder || kind == CellKind.Liquid) && t.Rest[idx] > 45)
							t.Rest[idx] = Rules != null && Rules.LiquidKind[m] != 0 ? (byte)0 : (byte)45;
					}
				}
				t.MarkNext(lx0, ly0, lx1, ly1);
			}
		}
	}

	internal enum MatterRayKind : byte { SolidMaterial, Projectile, ProjectileEndpoint }
	internal readonly record struct MatterRayRead(int X, int Y, MatterRayKind Kind, bool Blocked, CellCastSource Source);

	/// <summary>
	/// First cell of blocking matter (solid or powder: projectiles stop on ice, sand, obsidian; liquids and gases don't
	/// stop them) along a segment in cell units, as the fraction t ∈ [0, 1] of the way, or -1. Starting inside matter
	/// counts once out of it (lets things escape).
	/// </summary>
	public float RayCells(float x0, float y0, float x1, float y1, bool nativeProjectileSteps = false, Action<CellCastSource> read = null) =>
		RayCellsObserved(x0, y0, x1, y1, nativeProjectileSteps, read == null ? null : ObserveSources(read));

	private static Action<MatterRayRead> ObserveSources(Action<CellCastSource> read) => contact => read(contact.Source);
	internal float RayCellsObserved(float x0, float y0, float x1, float y1, bool nativeProjectileSteps, Action<MatterRayRead> read)
	{
		float dx = x1 - x0, dy = y1 - y0;
		if (nativeProjectileSteps) {
			if (!ProjectileRayCells(x0, y0, x1, y1, out float x, out float y, out _, out _, read)) return -1;
			float lengthSquared = dx * dx + dy * dy;
			return lengthSquared > 0 ? Math.Clamp(((x - x0) * dx + (y - y0) * dy) / lengthSquared, 0, 1) : 0;
		}
		int steps = (int)MathF.Ceiling(MathF.Max(MathF.Abs(dx), MathF.Abs(dy)));
		if (steps == 0)
			return -1;
		bool inside = Blocks((int)MathF.Floor(x0), (int)MathF.Floor(y0), read);
		int lastX = int.MinValue, lastY = int.MinValue;
		for (int k = 1; k <= steps; k++) {
			float t = k / (float)steps;
			int x = (int)MathF.Floor(x0 + dx * t), y = (int)MathF.Floor(y0 + dy * t);
			if (x == lastX && y == lastY)
				continue;
			lastX = x;
			lastY = y;
			bool b = Blocks(x, y, read);
			if (inside) {
				inside = b;
				continue;
			}
			if (b)
				return (k - 1) / (float)steps;
		}
		return -1;
	}

	internal bool HasSolidOrLiquidInCellBounds(int minX, int minY, int maxX, int maxY)
	{
		if (minX > maxX || minY > maxY)
			return false;
		if (_chunks.Count == 0 && LoadPage == null)
			return false;
		int cx0 = minX >> CellChunk.Bits, cx1 = maxX >> CellChunk.Bits;
		int cy0 = minY >> CellChunk.Bits, cy1 = maxY >> CellChunk.Bits;
		for (int cy = cy0; cy <= cy1; cy++) {
			int ly0 = cy == cy0 ? (minY & CellChunk.Mask) : 0;
			int ly1 = cy == cy1 ? (maxY & CellChunk.Mask) : CellChunk.Mask;
			int height = ly1 - ly0 + 1;
			for (int cx = cx0; cx <= cx1; cx++) {
				CellChunk c = ResidentChunk(cx, cy);
				if (c == null) {
					if (LoadPage != null) return true;
					continue;
				}
				int lx0 = cx == cx0 ? (minX & CellChunk.Mask) : 0;
				int lx1 = cx == cx1 ? (maxX & CellChunk.Mask) : CellChunk.Mask;
				int width = lx1 - lx0 + 1;
				ulong rowMask = width == CellChunk.Size ? ulong.MaxValue : ((1UL << width) - 1UL) << lx0;
				ulong[] solid = c.Solid;
				for (int ly = ly0; ly <= ly1; ly++) {
					if ((solid[ly] & rowMask) != 0)
						return true;
				}
				if (c.HasRigidBound) {
					ulong[] rigid = c.RigidMask;
					if (rigid == null)
						return true;
					for (int ly = ly0; ly <= ly1; ly++) {
						if ((rigid[ly] & rowMask) != 0)
							return true;
					}
				}
				if (width * height <= 256) {
					if (c.Population > 0) {
						for (int ly = ly0; ly <= ly1; ly++) {
							for (int lx = lx0; lx <= lx1; lx++) {
								MaterialIn(c, lx, ly, out bool occupied);
								if (occupied)
									return true;
							}
						}
					}
					else {
						int tx0 = lx0 >> WorldScale.TileBits, tx1 = lx1 >> WorldScale.TileBits;
						int ty0 = ly0 >> WorldScale.TileBits, ty1 = ly1 >> WorldScale.TileBits;
						ushort[] hostMat = c.HostMat;
						ulong[] hostCells = c.HostCells;
						for (int ty = ty0; ty <= ty1; ty++) {
							int rowBase = ty << CellChunk.TileSideBits;
							for (int tx = tx0; tx <= tx1; tx++) {
								int b = rowBase | tx;
								if (hostMat[b] != 0 && hostCells[b] != 0) {
									int clx0 = Math.Max(lx0, tx << WorldScale.TileBits);
									int clx1 = Math.Min(lx1, (tx << WorldScale.TileBits) | WorldScale.TileMask);
									int cly0 = Math.Max(ly0, ty << WorldScale.TileBits);
									int cly1 = Math.Min(ly1, (ty << WorldScale.TileBits) | WorldScale.TileMask);
									for (int ly = cly0; ly <= cly1; ly++)
										for (int lx = clx0; lx <= clx1; lx++)
											if (c.HostAt(lx, ly) != 0)
												return true;
								}
							}
						}
					}
				}
				else if (c.Population > 0 || c.HasHostLiquid()) {
					return true;
				}
			}
		}
		return false;
	}

	/// <summary>Passive projectile ray, with the last open point and first blocking cell for a hit.</summary>
	internal bool ProjectileRayCells(float x0, float y0, float x1, float y1, out float hitX, out float hitY, out int cellX, out int cellY,
		Action<MatterRayRead> read = null, float openLimitSquared = float.PositiveInfinity)
	{
		if (read == null && LoadPage == null && float.IsFinite(x0) && float.IsFinite(y0) && float.IsFinite(x1) && float.IsFinite(y1) &&
			MathF.Abs(x0) < 1e8f && MathF.Abs(y0) < 1e8f && MathF.Abs(x1) < 1e8f && MathF.Abs(y1) < 1e8f) {
			if (openLimitSquared <= 0f) {
				hitX = x1;
				hitY = y1;
				cellX = (int)x1;
				cellY = (int)y1;
				return false;
			}
			double ddx = (double)x1 - x0, ddy = (double)y1 - y0, len2 = ddx * ddx + ddy * ddy;
			float limit = (float)Math.Min(Math.Floor(len2 + .5d), 1024d * 1024d);
			int cx0, cy0, cx1, cy1;
			if (limit < 1f) {
				cx0 = cx1 = (int)x1 >> CellChunk.Bits;
				cy0 = cy1 = (int)y1 >> CellChunk.Bits;
			}
			else {
				cx0 = ((int)MathF.Floor(MathF.Min(x0, x1)) - 1) >> CellChunk.Bits;
				cx1 = ((int)MathF.Ceiling(MathF.Max(x0, x1)) + 1) >> CellChunk.Bits;
				cy0 = ((int)MathF.Floor(MathF.Min(y0, y1)) - 1) >> CellChunk.Bits;
				cy1 = ((int)MathF.Ceiling(MathF.Max(y0, y1)) + 1) >> CellChunk.Bits;
			}
			if (cx1 - cx0 <= 3 && cy1 - cy0 <= 3) {
				bool anyPopulated = false;
				for (int cy = cy0; cy <= cy1 && !anyPopulated; cy++) {
					for (int cx = cx0; cx <= cx1; cx++) {
						CellChunk c = ResidentChunk(cx, cy);
						if (c != null && c.Population > 0) {
							anyPopulated = true;
							break;
						}
					}
				}
				if (!anyPopulated) {
					hitX = limit < 1f ? x0 : x1;
					hitY = limit < 1f ? y0 : y1;
					cellX = (int)x1;
					cellY = (int)y1;
					return false;
				}
			}
		}
		return CellRay.Walk(x0, y0, x1, y1, (world: this, read),
			static (query, x, y, endpointOnly) => !query.world.BlocksProjectile(x, y, endpointOnly, query.read),
			out hitX, out hitY, out cellX, out cellY, openLimitSquared);
	}

	internal bool BlocksProjectile(int x, int y, bool endpointOnly, Action<MatterRayRead> read = null)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		var kind = endpointOnly ? MatterRayKind.ProjectileEndpoint : MatterRayKind.Projectile;
		ushort m = c.Population > 0 ? c.ReadMaterial(i) : (ushort)0;
		bool blocked = MayBlockRay(m, kind) && (Rules == null || Rules.IsBox2D[m] || AttachedOrResting(c, i, m));
		if (read != null && c.CastAt(i) is { } source) read(new(x, y, kind, blocked, source));
		return blocked;
	}

	internal bool MayBlockRay(ushort material, MatterRayKind kind)
	{
		if (material == 0) return false;
		if (kind == MatterRayKind.SolidMaterial || Rules == null) return M.Kind[material] is CellKind.Solid or CellKind.Powder;
		// Actual rigid body fixtures are checked by the host ray.
		return Rules.IsBox2D[material] ? kind != MatterRayKind.ProjectileEndpoint : Rules.ProjectileSandPlatform[material];
	}

	private bool AttachedOrResting(CellChunk c, int i, ushort material) =>
		AttachedOrResting(material, c.Flags[i], c.Fall[i], c.Rest[i], c.Born[i] == (uint)Frame);

	// The native pass creates the resting state (3), or attaches liquid_static to its current cell. A moving sand,
	// including the snow from an iceball, does not present a platform.
	internal bool AttachedOrResting(ushort material, byte flags, byte fall, byte rest, bool bornNow = false) =>
		(flags & CellChunk.Stuck) != 0 || M.Static[material] && (flags & CellChunk.Loose) == 0 ||
		CellChunk.FallStopped(fall, flags) && (rest > 0 || bornNow);

	/// <summary>Is the cell blocking matter (solid or powder)? Host solids are the host's to check.</summary>
	public bool BlocksAt(int x, int y) => Blocks(x, y);

	private bool Blocks(int x, int y, Action<MatterRayRead> read = null)
	{
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return false;
		int i = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
		var kind = MatterRayKind.SolidMaterial;
		bool blocked = c.Population > 0 && MayBlockRay(c.Mat[i], kind);
		if (read != null && c.CastAt(i) is { } source) read(new(x, y, kind, blocked, source));
		return blocked;
	}

	// Host exchange has the same lifetime as this grid; these keep its public host/diagnostic entry points.
	public int PoolWork => _host.PoolWork;
	public int SurfaceWork => _host.SurfaceWork;
	public int EdgeCount => _host.EdgeCount;
	public int SheetsStoppedAtShapedTiles { get => _host.SheetsStoppedAtShapedTiles; set => _host.SheetsStoppedAtShapedTiles = value; }
	public void HostChanged(int tx, int ty) => _host.HostChanged(tx, ty);
	public bool SyncHostLiquid(int tx, int ty) => _host.RefreshHost(tx, ty);

	/// <summary>Coalesces repeated <see cref="TakeHostCell"/> debits on the same host tile into one host liquid write on dispose.</summary>
	public HostLiquidBatchScope BatchHostLiquid()
	{
		_host.BeginHostLiquidBatch();
		return new HostLiquidBatchScope(_host);
	}

	public readonly struct HostLiquidBatchScope : IDisposable
	{
		private readonly CellHostExchange _host;
		internal HostLiquidBatchScope(CellHostExchange host) => _host = host;
		public void Dispose() => _host?.EndHostLiquidBatch();
	}
	public bool TakeHostCell(int x, int y) => _host.TakeHostCell(x, y);
	internal int ConvertHostLiquidRegion(IEnumerable<(int X, int Y)> request, ushort[] map) =>
		_host.ConvertRegion(request, map);
	internal bool TryConvertHostLiquidPixel(int x, int y, ushort expected, ushort product, Func<int, int, bool> permitOutlet = null) =>
		_host.TryConvertPixel(x, y, expected, product, permitOutlet);
	public void Disturb(int tx, int ty) => _host.Disturb(tx, ty);
	public int ScanForEdges(int tx0, int ty0, int tx1, int ty1, Action<int, int> prepareWaterBank = null) =>
		_host.ScanForEdges(tx0, ty0, tx1, ty1, prepareWaterBank);
	public FlowEdgeRead ReadFlowEdge(int tx, int ty) => _host.ReadFlowEdge(tx, ty);
	public string EdgeState(int tx, int ty) => _host.EdgeState(tx, ty);
	public static void LayerShares(ReadOnlySpan<int> have, Span<int> want, int total, bool onLiquid, int left = 0, int ty = 0) =>
		CellHostExchange.LayerShares(have, want, total, onLiquid, left, ty);
	private ulong TileSolids(int tx, int ty) => _host.TileSolids(tx, ty);
	private void SetHostLiquid(int tx, int ty, byte kind, byte amount) => _host.SetHostLiquid(tx, ty, kind, amount);

	/// <summary>The host's tiles, or null when running alone (tests): crystallization then becomes events.</summary>
	public ITileHost Tiles { get; set; }

	/// <summary>The host's liquids (Terraria's), or null when running alone (tests): resting liquid then becomes events.</summary>
	public ILiquidHost Liquids { get; set; }

	/// <summary>
	/// Matter caught inside a solid that just appeared (a placed tile, Terraria sand landing) moves to the nearest free
	/// cell: straight up first (it is pushed out of the top), else around. Matter and tiles never overlap.
	/// </summary>
	private bool _noEvict;

	/// <summary>The host may synchronously refresh solids while placing a tile; its source cells stay until commit.</summary>
	internal bool CrystallizeHostTile(int tx, int ty, ushort material)
	{
		_noEvict = true;
		try { return Tiles.Crystallize(tx, ty, material); }
		finally { _noEvict = false; }
	}

	private bool Evict(CellChunk c)
	{
		if (c.Population <= 0 || _noEvict)
			return false;
		bool movedAny = false;
		if (DropInWalls) {
			for (int i = 0; i < CellChunk.Area; i++)
				if (c.Mat[i] != 0 && c.IsSolidAt(i & CellChunk.Mask, i >> CellChunk.Bits)) {
					ClearCell(c, i);
					movedAny = true;
				}
			return movedAny;
		}
		for (int ly = 0; ly < CellChunk.Size; ly++) {
			if (c.Solid[ly] == 0)
				continue;
			for (int lx = 0; lx < CellChunk.Size; lx++) {
				int i = ly << CellChunk.Bits | lx;
				ushort m = c.Mat[i];
				if (m == 0 || !c.IsSolidAt(lx, ly))
					continue;
				movedAny = true;
				int x = (c.CX << CellChunk.Bits) + lx, y = (c.CY << CellChunk.Bits) + ly;
				if (Rules?.LiquidKind[m] > 0 || c.HasNaturalBoxHeat(i) || c.HasTerminalBoxHeat(i) ||
					c.ChargeAt(i) != null || c.GroundSprite(i) != null) {
					Displace(x, y);
					continue;
				}
				using var origin = CellOrigin.Enter(c.Flags[i]);
				using var cast = CellCastOrigin.EnterCell(c.CastAt(i));
				if (!LiftForDisplacement(c, lx, ly, i, x, y, out LiftedCell lifted))
					continue;
				if (lifted.BarrelWater) {
					Drop(x, y, lifted.Mat, false, barrelWater: true);
					continue;
				}
				if (!PlaceNear(in lifted))
					Particles.Add(x + 0.5f, y - 16.5f, 0, -0.5f, lifted.Mat); // deep inside: try from above
			}
		}
		return movedAny;
	}

	private bool PlaceNear(in LiftedCell lifted)
	{
		int x = lifted.X, y = lifted.Y;
		for (int up = 1; up <= 24; up++)
			if (TryPlaceEvicted(x, y - up, in lifted))
				return true;
		for (int r = 1; r <= 8; r++)
			for (int dy = -r; dy <= r; dy++)
				for (int dx = -r; dx <= r; dx++)
					if ((Math.Abs(dx) == r || Math.Abs(dy) == r) && TryPlaceEvicted(x + dx, y + dy, in lifted))
						return true;
		return false;
	}

	private bool TryPlaceEvicted(int tx, int ty, in LiftedCell lifted)
	{
		if (!InBounds(tx, ty) || IsExternalSolid(tx, ty) || Get(tx, ty) != 0 || HostLiquidAt(tx, ty))
			return false;
		if (!Set(tx, ty, lifted.Mat, overwriteSolids: false, marks: false, wake: true, inPlace: false, allowTextureHoles: true))
			return false;
		if (GetChunk(tx >> CellChunk.Bits, ty >> CellChunk.Bits) is { } dst) {
			int di = (ty & CellChunk.Mask) << CellChunk.Bits | (tx & CellChunk.Mask);
			const byte preservedFlags = CellChunk.Loose | CellChunk.Burning | CellChunk.Spent | CellChunk.EnemyMatter | CellChunk.PerkPowder;
			dst.Flags[di] = (byte)(lifted.Flags & preservedFlags);
			dst.Origin[di] = lifted.Origin;
			dst.Born[di] = lifted.Born;
			dst.Life[di] = lifted.Life;
			dst.Heat[di] = lifted.Heat;
			dst.Rest[di] = 0;
			dst.Fall[di] = 0;
			dst.Vx[di] = 0;
			dst.SetVerticalSpeedBits(di, 0);
			dst.SetDamage(di, lifted.Damage);
			dst.SetMade(di, lifted.Made);
			dst.SetFragment(di, lifted.Fragment);
			dst.SetStain(di, lifted.Stain);
			dst.RenderDirty = true;
			dst.ProjectionDirty = true;
		}
		return true;
	}

	/// <summary>
	/// Matter or an external solid at (x, y), creating the chunk if needed so its solids are known (things flying into
	/// untouched space must still hit the tiles there). Only call between steps (particles, hosts).
	/// </summary>
	public bool Occupied(int x, int y)
	{
		CellChunk c = GetOrCreateChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask;
		return c.IsSolidAt(lx, ly) || c.Mat[ly << CellChunk.Bits | lx] != 0;
	}

	/// <summary>
	/// A display copy takes a server's chunk between steps: the cells, their flags (burning, stuck, loose), fire
	/// temperatures, fall and rest counters, a resting liquid's turns and sideways speeds of the projection, and the cells
	/// its next step updates. Where the
	/// copy already holds the same material the cell keeps its colour origin and unprojected age (the copy's own prediction
	/// of the same cell), so an exact prediction changes nothing visible. Returns how many cells differed in material or
	/// burning. Fire appearance age, finite gas remaining moves and ordinary liquid first-fall age are authoritative
	/// even when the material matches. Only fire appearance advances by elapsed capture frames.
	/// Authoritative recorded colours, stains and block skins replace the display copy's stain slots.
	/// </summary>
	public int ApplySnapshot(int cx, int cy, ReadOnlySpan<ushort> mat, ReadOnlySpan<byte> flags, ReadOnlySpan<sbyte> heat, ReadOnlySpan<byte> fall,
		ReadOnlySpan<float> vx, ReadOnlySpan<byte> rest, CellRect pending, long? capturedFrame = null, ReadOnlySpan<uint> stain = default,
		ReadOnlySpan<uint> cellPhase = default, ReadOnlySpan<uint> made = default, ReadOnlySpan<TileFragmentLook> fragments = default,
		ReadOnlySpan<byte> liquidFallAges = default, ReadOnlySpan<uint> verticalSpeeds = default) =>
		ApplySnapshot(cx, cy, mat, flags, heat, fall, vx, rest, pending, capturedFrame, stain, cellPhase, made, fragments, liquidFallAges, verticalSpeeds, null);

	// Resolve addresses and combine their bits once for a correction, before visiting its material chunks.
	[ThreadStatic] private static List<CellCastSource> t_snapshotSelection;

	internal CellCastSource SnapshotSelection(IReadOnlySet<CastEventKey> keys)
	{
		if (_castDomain is not { } domain || keys.Count == 0) return null;
		var list = t_snapshotSelection ??= new(32);
		list.Clear();
		domain.FindMatching(keys, list);
		if (list.Count == 0) return null;
		var joined = CellCastSource.JoinBlock(CollectionsMarshal.AsSpan(list));
		list.Clear();
		return joined;
	}

	internal int RestoreSnapshot(int cx, int cy, ReadOnlySpan<ushort> mat, ReadOnlySpan<byte> flags, ReadOnlySpan<sbyte> heat,
		ReadOnlySpan<byte> fall, ReadOnlySpan<float> vx, ReadOnlySpan<byte> rest, CellRect pending, CellCastSource selected,
		long? capturedFrame = null, ReadOnlySpan<uint> stain = default, ReadOnlySpan<uint> cellPhase = default,
		ReadOnlySpan<uint> made = default, ReadOnlySpan<TileFragmentLook> fragments = default, CellCastSource.InputRemoval removal = null,
		ReadOnlySpan<GroundSpriteSlot> sprites = default, ReadOnlySpan<byte> liquidFallAges = default, ReadOnlySpan<uint> verticalSpeeds = default) =>
		selected == null ? 0 : ApplySnapshot(cx, cy, mat, flags, heat, fall, vx, rest, pending, capturedFrame, stain, cellPhase,
			made, fragments, liquidFallAges, verticalSpeeds, selected, removal, sprites);

	private int ApplySnapshot(int cx, int cy, ReadOnlySpan<ushort> mat, ReadOnlySpan<byte> flags, ReadOnlySpan<sbyte> heat,
		ReadOnlySpan<byte> fall, ReadOnlySpan<float> vx, ReadOnlySpan<byte> rest, CellRect pending, long? capturedFrame,
		ReadOnlySpan<uint> stain, ReadOnlySpan<uint> cellPhase, ReadOnlySpan<uint> made, ReadOnlySpan<TileFragmentLook> fragments,
		ReadOnlySpan<byte> liquidFallAges, ReadOnlySpan<uint> verticalSpeeds, CellCastSource selected, CellCastSource.InputRemoval removal = null,
		ReadOnlySpan<GroundSpriteSlot> sprites = default)
	{
		if (mat.Length != CellChunk.Area || flags.Length != CellChunk.Area || heat.Length != CellChunk.Area || fall.Length != CellChunk.Area
			|| vx.Length != CellChunk.Area || rest.Length != CellChunk.Area || stain.Length is not (0 or CellChunk.Area) || cellPhase.Length is not (0 or CellChunk.Area) ||
			made.Length is not (0 or CellChunk.Area) || fragments.Length is not (0 or CellChunk.Area) || liquidFallAges.Length is not (0 or CellChunk.Area) ||
			verticalSpeeds.Length is not (0 or CellChunk.Area))
			throw new ArgumentException("chunk size");
		// A snapshot supersedes pending local writes; commit their queued marks before replacing this chunk's state.
		FlushForcedPoints();
		CellChunk c = GetChunk(cx, cy);
		if (c == null && selected != null) return 0;
		if (c == null && mat.IndexOfAnyExcept((ushort)0) < 0) {
			if (!pending.IsEmpty || pending.WorkerSeed.HasValue || pending.Count != CellChunk.StartPhase(cx, cy) ||
				InitialPhaseRngSalt != 0)
				GetOrCreateWallChunk(cx, cy)?.SetPending(pending);
			return 0;
		}
		c ??= GetOrCreateChunk(cx, cy);
		if (c == null) return 0;
		int differ = 0, population = 0;
		if (selected == null) c.ResetCastSources();
		int lateAge = (int)Math.Clamp(Frame - (capturedFrame ?? Frame), 0, 21);
		int lateFireAge = (int)Math.Clamp(Frame - (capturedFrame ?? Frame), 0, CellFireColors.LastAge);
		c.Frame = (uint)Frame;
		bool solidsChanged = false;
		bool restoreSprites = selected != null && (c.HasGroundSprites || !sprites.IsEmpty);
		int spriteIndex = 0;
		for (int i = 0; i < CellChunk.Area; i++) {
			ushort m = mat[i], old = c.Mat[i];
			if (selected != null) {
				var source = c.CastAt(i);
				if (source?.OverlapsLocal(selected) != true) {
					if (old != 0) population++;
					continue;
				}
				c.SetCast(i, removal?.Apply(source));
				if (restoreSprites) {
					while (spriteIndex < sprites.Length && sprites[spriteIndex].Index < i) spriteIndex++;
					c.SetGroundSprite(i, spriteIndex < sprites.Length && sprites[spriteIndex].Index == i ? sprites[spriteIndex].Appearance : null);
				}
				c.MarkBlock(i & CellChunk.Mask, i >> CellChunk.Bits, (int)Frame, Liquids != null);
			}
			bool burning = (flags[i] & CellChunk.Burning) != 0;
			if (m != old || burning != ((c.Flags[i] & CellChunk.Burning) != 0))
				differ++;
			if (m != old) c.SetCharge(i, null);
			if (m != old && (old != 0 && M.Kind[old] == CellKind.Solid || m != 0 && M.Kind[m] == CellKind.Solid))
				solidsChanged = true;
			c.Stamp[i] = 0;
			if (m == 0) {
				c.Mat[i] = 0;
				c.Life[i] = 0;
				c.Fall[i] = c.Rest[i] = c.Flags[i] = 0;
				c.SetVerticalSpeedBits(i, 0);
				c.Heat[i] = 0;
				c.Vx[i] = 0;
				c.SetMade(i, 0);
				c.SetFragment(i, default);
				c.SetStain(i, 0);
				continue;
			}
			population++;
			if (m != old) {
				int x = (cx << CellChunk.Bits) + (i & CellChunk.Mask), y = (cy << CellChunk.Bits) + (i >> CellChunk.Bits);
				c.Mat[i] = m;
				uint h = Hash(x, y, (int)Frame);
				RollCellBirth(m, ref h).Apply(c, i);
				c.Origin[i] = (uint)(ushort)x | (uint)(ushort)y << 16;
				c.SetMade(i, 0);
				c.SetStain(i, 0);
			}
			bool keepsPausedFall = M.KeepsPausedFall(m);
			bool turns = !keepsPausedFall && (flags[i] & CellChunk.Wandered) != 0;
			byte appliedFall = turns ? (byte)0 : fall[i];
			c.Flags[i] = (byte)(flags[i] & (CellChunk.Burning | CellChunk.SeaFlash | CellChunk.Stuck | CellChunk.Loose |
				(keepsPausedFall && appliedFall != 0 ? CellChunk.FallPaused : 0)));
			c.Heat[i] = heat[i];
			if (M.Kind[m] == CellKind.Fire && !cellPhase.IsEmpty)
				c.Born[i] = unchecked((uint)Frame - (uint)Math.Min(CellFireColors.LastAge, Math.Max(0, (int)Math.Min((uint)CellFireColors.LastAge + 1, cellPhase[i]) - 1) + lateFireAge));
			if (M.Kind[m] == CellKind.Gas && M.Lifetime[m] > 0 && !cellPhase.IsEmpty)
				c.Life[i] = (ushort)Math.Min(ushort.MaxValue, cellPhase[i]); // Counts actual moves, never elapsed capture frames.
			if (M.UsesBirthFrame[m] && !cellPhase.IsEmpty) c.Born[i] = cellPhase[i];
			c.Fall[i] = appliedFall;
			if (c.VerticalSpeeds != null || !verticalSpeeds.IsEmpty) {
				uint bits = appliedFall != 0 && !verticalSpeeds.IsEmpty && CellChunk.ValidExplicitVerticalSpeed(verticalSpeeds[i]) ? verticalSpeeds[i] : 0;
				c.SetVerticalSpeedBits(i, bits);
			}
			c.Vx[i] = vx[i];
			c.Rest[i] = (flags[i] & CellChunk.SeaFlash) != 0 ? (byte)(rest[i] & 63) : rest[i];
			if ((c.Flags[i] & CellChunk.SeaFlash) != 0)
				c.SetFlashStart(i, (uint)Frame - (uint)Math.Min(21, CellChunk.ProjectedFlashAge(flags[i], rest[i]) + lateAge));
			if (M.Kind[m] == CellKind.Liquid)
				c.SetLiquidMotion(i, turns ? fall[i] : 0, !M.Slime[m] && !liquidFallAges.IsEmpty ? liquidFallAges[i] : c.LiquidFallAge(i));
			c.SetMade(i, made.IsEmpty ? 0 : made[i]);
			c.SetFragment(i, fragments.IsEmpty ? default : fragments[i]);
			c.SetStain(i, stain.IsEmpty ? 0 : stain[i]);
		}
		c.Population = population;
		if (solidsChanged)
			System.Threading.Interlocked.Increment(ref c.SolidVersion);
		if (selected == null) c.SetPending(pending);
		c.InvalidatePools();
		c.RenderDirty = true;
		c.ProjectionDirty = true;
		if (c.HasFlashState && Cameras?.Invoke() is { Count: > 0 } views) FinishSeaFlashes(c, views);
		return differ;
	}

	/// <summary>
	/// A reaction blob, as Noita writes one after the frame. Restricted: the cell must still be the input, which takes
	/// the output; then about 2πr rays from the cell's corner, a unit step at a time for r steps, change each cell of
	/// the input they reach, pass cells already the output and stop at anything else, so the blob fills the input that
	/// hangs together round the cell. Unrestricted: every cell within the radius (dx² + dy² &lt; r²) takes the output,
	/// air too. The host's liquid stops a ray and keeps its place (Terraria compat: it stays the host's); a Terraria
	/// tile's pixel that the output reaches changes through the host.
	/// </summary>
	/// <summary>
	/// Executes a paired reaction's two blobs symmetrically: if the first reactant's blob is blocked by host-owned
	/// liquid (or already spent), the partner blob is proportionally capped instead of carving freely through solid tiles.
	/// </summary>
	private void WriteBlobPair(CellBlob first, CellBlob second)
	{
		if (second.Restrict && IsHostLiquidAt(second.X, second.Y)) {
			BlobsAtHostLiquid++;
			return;
		}
		int written = WriteBlob(first, int.MaxValue, out bool hitHost);
		if (written == 0)
			return;
		int cap = hitHost ? ScalePairedBlobCap(written, first.Radius, second.Radius) : int.MaxValue;
		WriteBlob(second, cap, out _);
	}

	private static int ScalePairedBlobCap(int written, int firstRadius, int secondRadius)
	{
		if (written <= 0)
			return 0;
		if (secondRadius <= firstRadius || firstRadius <= 0)
			return written;
		return Math.Max(1, (int)Math.Ceiling((double)written * secondRadius * secondRadius / (firstRadius * firstRadius)));
	}

	private bool IsHostLiquidAt(int x, int y)
	{
		if (!InBounds(x, y))
			return false;
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		return !c.IsSolidAt(lx, ly) && c.ReadMaterial(i) == 0 && c.HostAt(lx, ly) != 0;
	}

	private int WriteBlob(CellBlob b, int maxChanges = int.MaxValue) => WriteBlob(b, maxChanges, out _);

	private int WriteBlob(CellBlob b, int maxChanges, out bool hitHost)
	{
		hitHost = false;
		int written = 0;
		if (maxChanges <= 0)
			return 0;
		using var cast = CellCastOrigin.EnterCell(ActiveSources(b.CastSource));
		using var source = CellOrigin.Enter(b.SourceFlags);
		int r = b.Radius;
		if (!b.Restrict) {
			for (int dy = -r; dy <= r && written < maxChanges; dy++)
				for (int dx = -r; dx <= r && written < maxChanges; dx++)
					if (dx * dx + dy * dy < r * r && BlobPut(b.X + dx, b.Y + dy, b.Out, false, b.Fungal, ref hitHost)) {
						BlobParticle(b, b.X + dx, b.Y + dy);
						written++;
					}
			return written;
		}
		if (b.In == 0 || BlobOperand(b.X, b.Y, b.Fungal, ref hitHost) != b.In)
			return 0;
		if (BlobPut(b.X, b.Y, b.Out, true, b.Fungal, ref hitHost))
			written++;
		if (r == 0 || written >= maxChanges)
			return written;
		int rays = (int)(r * 6.2831855f + 0.5f);
		float turn = 6.2831855f / rays;
		if (maxChanges == int.MaxValue) {
			float angle = 0;
			for (int k = 0; k < rays; k++) {
				float cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
				angle += turn;
				float fx = b.X, fy = b.Y;
				for (int step = 0; step < r; step++) {
					fx += cos;
					fy += sin;
					int x = (int)fx, y = (int)fy;
					int m = BlobOperand(x, y, b.Fungal, ref hitHost);
					if (m == b.In) {
						if (BlobPut(x, y, b.Out, true, b.Fungal, ref hitHost)) {
							BlobParticle(b, x, y);
							written++;
						}
					}
					else if (m != b.Out)
						break;
				}
			}
			return written;
		}
		Span<float> fxArr = rays <= 64 ? stackalloc float[rays] : new float[rays];
		Span<float> fyArr = rays <= 64 ? stackalloc float[rays] : new float[rays];
		Span<float> cosArr = rays <= 64 ? stackalloc float[rays] : new float[rays];
		Span<float> sinArr = rays <= 64 ? stackalloc float[rays] : new float[rays];
		Span<bool> stopped = rays <= 64 ? stackalloc bool[rays] : new bool[rays];
		float a = 0;
		for (int k = 0; k < rays; k++) {
			cosArr[k] = (float)Math.Cos(a);
			sinArr[k] = (float)Math.Sin(a);
			fxArr[k] = b.X;
			fyArr[k] = b.Y;
			a += turn;
		}
		for (int step = 0; step < r && written < maxChanges; step++) {
			for (int k = 0; k < rays && written < maxChanges; k++) {
				if (stopped[k])
					continue;
				fxArr[k] += cosArr[k];
				fyArr[k] += sinArr[k];
				int x = (int)fxArr[k], y = (int)fyArr[k];
				int m = BlobOperand(x, y, b.Fungal, ref hitHost);
				if (m == b.In) {
					if (BlobPut(x, y, b.Out, true, b.Fungal, ref hitHost)) {
						BlobParticle(b, x, y);
						written++;
					}
				}
				else if (m != b.Out) {
					stopped[k] = true;
				}
			}
		}
		return written;
	}

	private int BlobOperand(int x, int y, bool fungal, ref bool hitHost)
	{
		int slot = BlobMaterial(x, y, ref hitHost);
		return fungal && slot >= 0 ? Rules.EffectiveOf((ushort)slot) : slot;
	}

	/// <summary>Blob cells left alone because the host's liquid sits there (counted for a one-time note).</summary>
	public int BlobsAtHostLiquid;

	/// <summary>What a blob sees at a cell: a tile's material, a cell's, or −1 where the host's liquid sits.</summary>
	private int BlobMaterial(int x, int y, ref bool hitHost)
	{
		if (!InBounds(x, y))
			return -1;
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c == null)
			return 0;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		if (c.IsSolidAt(lx, ly))
			return RigidAt(x, y)?.Material ?? c.SolidMatAt(i);
		ushort mat = c.ReadMaterial(i);
		if (mat != 0)
			return mat;
		if (c.HostAt(lx, ly) == 0)
			return 0;
		BlobsAtHostLiquid++;
		hitHost = true;
		return -1;
	}

	/// <summary>
	/// A blob's output at a cell: a cell changes now, a tile's pixel through the host. False where nothing changed. A
	/// restricted blob converts the cells it takes (<see cref="Convert"/>); an unrestricted one writes over them.
	/// </summary>
	private bool BlobPut(int x, int y, ushort mat, bool converts, bool fungal, ref bool hitHost)
	{
		int cur = BlobMaterial(x, y, ref hitHost);
		if (cur < 0) return false;
		if (fungal) {
			int output = converts ? Rules.FungalReactionOutput(mat, (ushort)cur) : Rules.FungalSlotOf(mat);
			if (output < 0) return false;
			mat = (ushort)output;
		}
		if ((!fungal || converts) && cur == mat)
			return false;
		if (RigidAt(x, y) != null) {
			bool changed = ChangeRigid(x, y, mat);
			if (changed) WakeAround(x, y);
			return changed;
		}
		CellChunk c = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
		if (c != null && c.IsSolidAt(x & CellChunk.Mask, y & CellChunk.Mask)) {
			Events.Enqueue(new CellEvent(CellEventKind.SolidChanged, x, y, mat));
			return true;
		}
		return converts ? Convert(x, y, mat) : Set(x, y, mat);
	}

	private void BlobParticle(CellBlob b, int x, int y)
	{
		if (b.Cosmetic != 0)
			Events.Enqueue(new CellEvent(CellEventKind.Cosmetic, x, y, b.Fungal ? Rules.FungalSlotOf(b.Cosmetic) : b.Cosmetic));
	}

	/// <summary>Drops a chunk a display copy no longer follows.</summary>
	public void Forget(int cx, int cy)
	{
		if (_chunks.Remove(Key(cx, cy), out var chunk)) {
			chunk.ChunkRemoved = true;
			_freeChunkSlots.Push(chunk.SlotOrder);
			if (_chunkGrid != null && (uint)cx < (uint)_chunkGridWidth && (uint)cy < (uint)_chunkGridHeight)
				_chunkGrid[cy * _chunkGridWidth + cx] = null;
			chunk.ResetCastSources();
			chunk.RecycleBuffers();
		}
	}

	private void ReleaseChunk(CoordKey key)
	{
		if (_chunks.Remove(key, out CellChunk chunk)) {
			chunk.ChunkRemoved = true;
			_freeChunkSlots.Push(chunk.SlotOrder);
			if (_chunkGrid != null && (uint)key.X < (uint)_chunkGridWidth && (uint)key.Y < (uint)_chunkGridHeight)
				_chunkGrid[key.Y * _chunkGridWidth + key.X] = null;
			if (chunk.WorkerSeed is { } seed)
				_idleWorkerSeeds.Push(seed);
			chunk.RecycleBuffers();
		}
	}

	internal static void ClearCell(CellChunk c, int i)
	{
		if (CellCastOrigin.Current is { } origin)
			c.SetMaterialCast(i, CellCastSource.Join(c.CastAt(i), origin), c.Mat[i], 0);
		else if (c.CastWorld?.CooperativeGasTransport == true && c.CastAt(i) is { } source)
			c.SetMaterialCast(i, source, c.Mat[i], 0);
		c.TakeGroundSprite(i);
		c.SetCharge(i, null);
		c.SetDamage(i, 0);
		c.SetNaturalBoxHeat(i, false);
		c.SetTerminalBoxHeat(i, false);
		c.SetBarrelWater(i,false);
		c.Mat[i] = 0;
		c.SetMade(i, 0);
		c.SetFragment(i, default);
		c.SetStain(i, 0);
		c.Life[i] = 0;
		c.Fall[i] = c.Rest[i] = c.Flags[i] = 0;
		c.SetVerticalSpeedBits(i, 0);
		c.Heat[i] = 0;
		c.Vx[i] = 0;
		c.Population--;
		c.RenderDirty = true;
		c.ProjectionDirty = true;
		int lx = i & CellChunk.Mask, ly = i >> CellChunk.Bits;
		if (c.CastWorld is { } cw)
			c.MarkBlock(lx, ly, (int)cw.Frame, track: false);
		c.InvalidatePool(CellChunk.BlockOf(lx, ly));
		c.NotifyCast(i);
	}
	public const int PoolFrameWork = 8000, PoolFullMemory = 65536;
	public const int SurfaceFrameWork = 32000;

	/// <summary>How deep under its surface a host pool takes in its own liquid's cells (tiles); how many tiles of it are
	/// searched for room when there is no open surface above; how long (frames) before the tiles of a full one are
	/// searched again.</summary>
	public const int PoolReach = 400, PoolSearch = 4000, PoolRetry = 120;

	/// <summary>How often resting blocks are checked, and how long (frames) a block must rest before it settles.</summary>
	public const int SettleInterval = 30, RestFrames = 60;
	internal const int EmptyCleanupPeriod = 60;
	/// <summary>Cells of tile-bound matter a full block needs to crystallize into a tile.</summary>
	public const int CrystallizeCells = WorldScale.TileArea;

	/// <summary>Frames an edge is checked after liquid last came out of it; edges checked a frame at most.</summary>
	public const int EdgeLinger = 30, FlowFrameWork = 4000;

	/// <summary>Most tiles a layer of liquid levelled as one (<see cref="LevelLayer"/>) spans, wall to wall: a sea's.</summary>
	public const int LayerReach = 1024;

	/// <summary>Tiles a pool's surface is followed along to its highest part, each way.</summary>
	public const int SurfaceSteps = 48;

	/// <summary>The host's liquid that fills a row of a tile's cells.</summary>
	public const int RowAmount = WorldScale.NoitaPixelsPerTile * WorldScale.LiquidPerPixel;

	public sealed record FlowEdgeRead(int TileX, int TileY, byte Kind, byte Amount, bool Listed, bool Simulated,
		string EmissionGate, int FreeExits, int FallingExits, int SurfaceWork, int SurfaceLimit);

	internal static uint Hash(int a, int b, int c)
	{
		uint h = (uint)a * 0x9E3779B1u ^ (uint)b * 0x85EBCA77u ^ (uint)c * 0xC2B2AE3Du;
		h ^= h >> 15;
		h *= 0x2C1B3C6Du;
		h ^= h >> 12;
		return h;
	}

	// cells waiting for a place (Noita's cell grid) and how many of them a step tries again
	private readonly List<LiftedCell> _homeless = new();
	private List<LiftedCell> _displaced = new(), _placing = new();
	private int _homelessTries;

	/// <summary>Cells still waiting for a place (tests).</summary>
	public int Homeless => _homeless.Count;

	/// <summary>Falling cells merged so far (tests).</summary>
	public long Merged;

	/// <summary>Lone static pixels that disappeared so far (nothing on any side; tests).</summary>
	public long LonePixelsGone;

	/// <summary>Waiting cells deleted so far: electrified ones and those over <see cref="MaxHomeless"/> (tests).</summary>
	public long HomelessDeleted;

	/// <summary>Noita deletes the waiting cells past this many.</summary>
	public const int MaxHomeless = 100000;

	/// <summary>
	/// Takes the cell at (x, y) out of the grid with all its state, to go back above where it was when this step's
	/// cells are placed again (<see cref="Rehome"/>): Noita's cell grid for a liquid-class cell a rigid body's pixel
	/// replaces while the body isn't falling faster than 25 px/s. Nothing marks the spot. Whether a cell was there.
	/// Not thread safe: call between steps.
	/// </summary>
	public bool Displace(int x, int y)
	{
		if (!LiftForDisplacement(x, y, out var source))
			return false;
		_displaced.Add(source);
		return true;
	}

	internal bool Displace(CellChunk c, int lx, int ly, int i, int x, int y)
	{
		if (!LiftForDisplacement(c, lx, ly, i, x, y, out var source))
			return false;
		_displaced.Add(source);
		return true;
	}

	/// <summary>
	/// Constructs a displaced <see cref="LiftedCell"/> directly for a freshly extracted host liquid cell without
	/// writing it into the grid only to immediately lift and erase it again. Preserves exact birth rolls, origin,
	/// and cell flags.
	/// </summary>
	internal LiftedCell CreateDisplacedHostCell(int x, int y, ushort mat)
	{
		var birth = RollCellBirth(mat, ref FactoryRandom);
		byte flags = CellOrigin.Flags;
		sbyte heat = Rules?.TemperatureOfFire[mat] ?? 0;
		if (Rules != null && (M.Kind[mat] == CellKind.Fire || Rules.OnFireByDefault[mat]))
			flags |= CellChunk.Burning;
		return new LiftedCell(x, y, mat, birth.Life, birth.Born, heat, birth.Direction, 0, 0,
			(uint)(ushort)x | (uint)(ushort)y << 16, flags) {
			CastSource = CellCastOrigin.Current,
			DirectWrite = CastDirectPageWrite != null ? CellCastOrigin.CarryWrite() : null,
		};
	}

	/// <summary>Directly queues a freshly extracted host liquid cell for rehoming without a Set+Lift round-trip.</summary>
	public void DisplaceHostLiquid(int x, int y, ushort mat)
	{
		if (mat == 0)
			return;
		_displaced.Add(CreateDisplacedHostCell(x, y, mat));
	}

	internal bool LiftForDisplacement(int x, int y, out LiftedCell source)
	{
		source = default;
		CellChunk c = InBounds(x, y) ? GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) : null;
		if (c == null)
			return false;
		int lx = x & CellChunk.Mask, ly = y & CellChunk.Mask, i = ly << CellChunk.Bits | lx;
		return LiftForDisplacement(c, lx, ly, i, x, y, out source);
	}

	internal bool LiftForDisplacement(CellChunk c, int lx, int ly, int i, int x, int y, out LiftedCell source)
	{
		source = default;
		if (c.Mat[i] == 0)
			return false;
		source = LiftedCell.Of(c, i, x, y);
		c.TakeGroundSprite(i);
		c.SetCharge(i, null);
		c.SetDamage(i, 0);
		c.SetNaturalBoxHeat(i, false);
		c.SetTerminalBoxHeat(i, false);
		c.SetBarrelWater(i,false);
		c.Mat[i] = 0;
		c.Life[i] = c.Rest[i] = c.Fall[i] = c.Flags[i] = 0;
		c.SetVerticalSpeedBits(i, 0);
		c.Heat[i] = 0;
		c.Vx[i] = 0;
		c.Born[i] = 0;
		c.SetMade(i, 0);
		c.SetFragment(i, default);
		c.SetStain(i, 0);
		c.Population--;
		c.RenderDirty = true;
		c.ProjectionDirty = true;
		c.MarkBlock(lx, ly, (int)Frame, Liquids != null);
		c.InvalidatePool(CellChunk.BlockOf(lx, ly));
		if (CastDirectPageWrite != null && CellCastOrigin.DirectWrite.HasValue) c.NotifyCast(i);
		return true;
	}

	/// <summary>
	/// A grid particle's cell going back into the grid where the particle ended (the native pass sets the cell to the
	/// particle's position, moves it onto the cells placed again after the passes): placed with this step's lifted
	/// cells (<see cref="Rehome"/>), up its column as <see cref="Place"/> does, else waiting with them. A new cell of
	/// the material (its lifetime, burning when the material burns by default); <paramref name="spent"/>: a cell a
	/// blast threw (<see cref="CellChunk.Spent"/>).
	/// </summary>
	internal void Drop(int x, int y, ushort m, bool spent, byte sourceFlags = 0, TileFragmentLook fragment = default,
		bool barrelWater = false, uint made = 0, int damage = 0, uint stain = 0, CellBirth? birth = null, long placementDeadline = long.MaxValue)
	{
		if (m == 0)
			return;
		var initial = birth ?? RollCellBirth(m, ref FactoryRandom);
		byte flags = (byte)((spent ? CellChunk.Spent : 0) | sourceFlags | CellOrigin.Flags);
		sbyte heat = Rules?.TemperatureOfFire[m] ?? 0;
		if (Rules != null && (M.Kind[m] == CellKind.Fire || Rules.OnFireByDefault[m]))
			flags |= CellChunk.Burning;
		var cell = new LiftedCell(x, y, m, initial.Life, initial.Born, heat, initial.Direction, 0, 0,
			(uint)(ushort)x | (uint)(ushort)y << 16, flags, Made: made, Fragment: fragment, BarrelWater: barrelWater, Stain: stain, Damage: damage, EmitterCell: birth.HasValue, PlacementDeadline: placementDeadline) {
			CastSource = CellCastOrigin.Current, DirectWrite = CastDirectPageWrite != null ? CellCastOrigin.CarryWrite() : null
		};
		if (placementDeadline is long.MinValue or long.MaxValue) _displaced.Add(cell);
		else {
			// This cell had already entered the original waiting list before saving.
			_homeless.Add(cell);
			_homelessTries = 500;
		}
	}

	/// <summary>
	/// Fast path for an emitter particle landing at birth when the particle pool is saturated and no cast tracking
	/// context is active. Produces the exact same <see cref="LiftedCell"/> as <see cref="Drop"/> with precomputed material flags.
	/// </summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void DropEmitterDirect(int x, int y, ushort m, sbyte heat, byte flags, CellBirth birth, uint made, long placementDeadline)
	{
		_displaced.Add(new LiftedCell(x, y, m, birth.Life, birth.Born, heat, birth.Direction, 0, 0,
			(uint)(ushort)x | (uint)(ushort)y << 16, flags, Made: made, EmitterCell: true, PlacementDeadline: placementDeadline));
	}

	internal void EnsureDisplacedCapacity(int extra)
	{
		if (extra > 0)
			_displaced.EnsureCapacity(_displaced.Count + extra);
	}

	internal Span<LiftedCell> ReserveDisplacedSpan(int extra)
	{
		int start = _displaced.Count;
		CollectionsMarshal.SetCount(_displaced, start + extra);
		return CollectionsMarshal.AsSpan(_displaced).Slice(start, extra);
	}

	/// <summary>Cells of <paramref name="m"/> waiting for a place (lifted, displaced or dropped by particles; tests).</summary>
	public int WaitingOf(ushort m)
	{
		int n = 0;
		foreach (LiftedCell c in _homeless)
			if (c.Mat == m)
				n++;
		foreach (LiftedCell c in _displaced)
			if (c.Mat == m)
				n++;
		return n;
	}

	/// <summary>
	/// Noita's cell grid after the passes: the cells its workers lifted out of the grid this frame (a falling cell
	/// that ran into a falling one not yet updated) go back above where they were. First a share of the cells still
	/// waiting from earlier frames is tried, from a random one on: as many as the budget, which is 500 after any cell
	/// found a place or waited anew, at most 300 while new cells come, and halves down to 20 while none does; then
	/// this frame's cells, in the order the chunks lifted them, those with no place joining the waiting ones. A cell a
	/// placed one pushed out of its spot is placed in the next step. A waiting cell a walker electrified before this
	/// frame is deleted when its turn comes (Noita: its frame in (0, now) clear; a placed cell's is −1), and the
	/// waiting cells past <see cref="MaxHomeless"/> go. The electrified frame is stored on the lifted pixel.
	/// </summary>
	private readonly List<CellChunk> _rehomeForcedChunks = new();
	private float[] _placeDensity;

	private float[] EnsurePlaceDensity()
	{
		var m = M;
		float[] dens = m.Density;
		bool[] rigids = m.Rigid;
		int len = dens.Length;
		float[] pd = _placeDensity;
		if (pd == null || pd.Length < len)
			_placeDensity = pd = new float[len];
		pd[0] = float.NegativeInfinity;
		for (int k = 1; k < len; k++)
			pd[k] = rigids[k] ? float.NaN : dens[k];
		return pd;
	}

	private struct RehomeCache
	{
		internal float[] PlaceDensities;
		internal float[] Densities;
		internal bool[] Rigids;
		internal CellKind[] Kinds;
		internal bool[] LiquidCell;
		internal byte[] LiquidKind;
		internal CellChunk[] ChunkGrid;
		internal long StepGen;
		internal int GridW, GridH, WorldW, WorldH, FrameInt;
		internal ushort Stamp;
		internal bool FastChunkGrid, TrackLiquids, HasCastTracking;
		internal CellCastSource CurrentCast;

		// Cached chunk across rows and consecutive Place calls
		internal CellChunk Chunk;
		internal int CX, CY;
		internal ulong[] Solid;
		internal ushort[] SolidMat;
		internal ushort[] Mat;
		internal ulong[] HostCells;
		internal ushort[] HostMat;
		internal int MinSolidY;
		internal bool HasHost;
	}

	private void Rehome(ref uint engineRandom, bool useSharedRandom, uint? authoritativeFresh)
	{
		LastFreshPlacementRandom = null;
		(_placing, _displaced) = (_displaced, _placing);
		var fresh = _placing;
		// The native scheduler drains workers in its active-list order, before queued writes. Parity passes determine
		// which worker runs first, but do not regroup the queue handed to cell grid.
		int totalLifted = 0;
		for (int k = 0; k < _active.Count; k++)
			totalLifted += _active[k].Lifted.Count;
		if (totalLifted > 0) {
			fresh.EnsureCapacity(fresh.Count + totalLifted);
			for (int k = 0; k < _active.Count; k++) {
				var lifted = _active[k].Lifted;
				if (lifted.Count == 0)
					continue;
				fresh.AddRange(lifted);
				Merged += lifted.Count;
				lifted.Clear();
			}
		}
		if (fresh.Count == 0 && _homeless.Count == 0)
			return;

		var cache = new RehomeCache {
			PlaceDensities = EnsurePlaceDensity(),
			Densities = M.Density,
			Rigids = M.Rigid,
			Kinds = M.Kind,
			LiquidCell = Rules?.LiquidCell,
			LiquidKind = Rules?.LiquidKind,
			ChunkGrid = _chunkGrid,
			StepGen = StepGeneration,
			GridW = _chunkGridWidth,
			GridH = _chunkGridHeight,
			WorldW = _width,
			WorldH = _height,
			FrameInt = (int)Frame,
			Stamp = (ushort)(Frame % 65535 + 1),
			FastChunkGrid = _chunkGrid != null && LoadPage == null && HandoffMissingLanding == null,
			TrackLiquids = Liquids != null,
			HasCastTracking = CastPageWrite != null || CastDirectPageWrite != null,
			CurrentCast = CellCastOrigin.Current,
			CX = int.MinValue,
			CY = int.MinValue,
		};

		uint localRandom = 0;
		ref uint rng = ref (useSharedRandom ? ref engineRandom : ref localRandom);
		try {
			if (_homeless.Count > 0) {
				if (!useSharedRandom) rng = Hash((int)Frame, 5, 0x40e1);
				int i = PlacementRoll(ref rng, _homeless.Count);
				if (fresh.Count > 0 && _homelessTries > 300)
					_homelessTries = 300;
				if (_homeless.Count < _homelessTries)
					_homelessTries = _homeless.Count;
				bool any = false;
				for (int tries = 0; tries < _homelessTries && _homeless.Count > 0; tries++) {
					if (i >= _homeless.Count)
						i = 0;
					var waiting = _homeless[i];
					if (waiting.PlacementDeadline < Frame || (waiting.Flags & CellChunk.SeaFlash) == 0 && waiting.Shocked > 0 && waiting.Shocked < Frame) {
						if (waiting.GroundSprite is { } sprite) RetireGroundSprite(new(waiting.X, waiting.Y, sprite));
						_homeless[i] = _homeless[^1];
						_homeless.RemoveAt(_homeless.Count - 1);
						HomelessDeleted++;
					}
					else if (Place(in waiting, _homeless, ref rng, ref cache, out var deferred)) {
						any = true;
						_homeless[i] = _homeless[^1];
						_homeless.RemoveAt(_homeless.Count - 1);
					}
					else if (deferred.Kind != 0 && _host.TryAbsorbSameKindHostCells(deferred.Tx, deferred.Ty, deferred.Kind, 1) > 0) {
						any = true;
						_homeless[i] = _homeless[^1];
						_homeless.RemoveAt(_homeless.Count - 1);
					}
					else
						i++;
				}
				if (any)
					_homelessTries = 500;
				else if (_homelessTries > 20)
					_homelessTries /= 2;
				if (_homeless.Count > MaxHomeless) {
					for (int removed = MaxHomeless; removed < _homeless.Count; removed++) {
						var cell = _homeless[removed];
						if (cell.GroundSprite is { } sprite) RetireGroundSprite(new(cell.X, cell.Y, sprite));
					}
					HomelessDeleted += _homeless.Count - MaxHomeless;
					_homeless.RemoveRange(MaxHomeless, _homeless.Count - MaxHomeless);
				}
			}
			if (fresh.Count == 0)
				return;
			// The native pass uses the same engine state after the waiting tries. Adopt an observed boundary here, after any
			// entries already waiting in this world have run.
			if (authoritativeFresh is uint reported) rng = reported;
			if (useSharedRandom) LastFreshPlacementRandom = rng;
			else rng = Hash((int)Frame, 6, 0x40e1);
			var freshSpan = CollectionsMarshal.AsSpan(fresh);
			for (int k = 0; k < freshSpan.Length; k++) {
				ref readonly LiftedCell cell = ref freshSpan[k];
				// a display copy keeps no waiting cells: the server places its own when it can and its snapshot brings them
				if (!Place(in cell, _displaced, ref rng, ref cache, out var deferred)) {
					if (deferred.Kind != 0) {
						QueueDeferredSameKindHost(deferred, in cell);
					}
					else if (!DisplayOnly) {
						// The native pass starts the thrown emitter cell's 60-frame grace period at handoff.
						_homeless.Add(cell.PlacementDeadline == long.MinValue ? cell with { PlacementDeadline = Frame + WorldScale.TicksPerSecond } : cell);
						_homelessTries = 500;
					}
				}
			}
			fresh.Clear();
			FlushDeferredSameKindHost();
		}
		finally {
			ClearDeferredSameKindHost();
			FlushRehomeForcedChunks();
		}
	}

	private readonly record struct DeferredHostKey(int Tx, int Ty, byte Kind);
	private readonly List<(DeferredHostKey Key, LiftedCell Cell)> _rehomeDeferredHost = new();
	private readonly List<DeferredHostKey> _rehomeDeferredHostKeys = new();
	private readonly Dictionary<DeferredHostKey, int> _rehomeDeferredHostCounts = new();

	private void QueueDeferredSameKindHost(DeferredHostKey key, in LiftedCell cell)
	{
		_rehomeDeferredHost.Add((key, cell));
		ref int count = ref CollectionsMarshal.GetValueRefOrAddDefault(_rehomeDeferredHostCounts, key, out bool exists);
		if (!exists)
			_rehomeDeferredHostKeys.Add(key);
		count++;
	}

	private void FlushDeferredSameKindHost()
	{
		if (_rehomeDeferredHost.Count == 0)
			return;
		bool anyUnabsorbed = false;
		for (int i = 0; i < _rehomeDeferredHostKeys.Count; i++) {
			DeferredHostKey key = _rehomeDeferredHostKeys[i];
			int count = _rehomeDeferredHostCounts[key];
			int absorbed = _host.TryAbsorbSameKindHostCells(key.Tx, key.Ty, key.Kind, count);
			_rehomeDeferredHostCounts[key] = absorbed;
			if (absorbed < count)
				anyUnabsorbed = true;
		}
		if (anyUnabsorbed && !DisplayOnly) {
			for (int i = 0; i < _rehomeDeferredHost.Count; i++) {
				var (key, cell) = _rehomeDeferredHost[i];
				ref int absorbed = ref CollectionsMarshal.GetValueRefOrNullRef(_rehomeDeferredHostCounts, key);
				if (!Unsafe.IsNullRef(ref absorbed) && absorbed > 0) {
					absorbed--;
					continue;
				}
				_homeless.Add(cell.PlacementDeadline == long.MinValue ? cell with { PlacementDeadline = Frame + WorldScale.TicksPerSecond } : cell);
				_homelessTries = 500;
			}
		}
		ClearDeferredSameKindHost();
	}

	private void ClearDeferredSameKindHost()
	{
		_rehomeDeferredHost.Clear();
		_rehomeDeferredHostKeys.Clear();
		_rehomeDeferredHostCounts.Clear();
	}

	private void FlushRehomeForcedChunks()
	{
		int count = _rehomeForcedChunks.Count;
		if (count == 0)
			return;
		for (int i = 0; i < count; i++) {
			CellChunk c = _rehomeForcedChunks[i];
			int ox = c.CX << CellChunk.Bits, oy = c.CY << CellChunk.Bits;
			int x0 = ox + c.RehomeMinX, y0 = oy + c.RehomeMinY;
			int x1 = ox + c.RehomeMaxX, y1 = oy + c.RehomeMaxY;
			c.RehomeMaxX = -1;
			MarkForced(x0 - 1, y0 - 1, x1 + 1, y1 + 1);
		}
		_rehomeForcedChunks.Clear();
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	private static int PlacementRoll(ref uint rng, int count) => (int)((uint)NoitaRandom.EngineRoll15(ref rng) % (uint)count);

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void ScanChunkRehomeFlags(CellChunk c, long stepGen)
	{
		ulong[] s = c.Solid;
		int minSolidY = CellChunk.Size;
		for (int row = 0; row < CellChunk.Size; row++) {
			if (s[row] != 0) {
				minSolidY = row;
				break;
			}
		}
		c.RehomeMinSolidY = minSolidY;

		ulong[] hc = c.HostCells;
		ulong anyH = 0;
		for (int k = 0; k < CellChunk.TileCount; k += 4)
			anyH |= hc[k] | hc[k + 1] | hc[k + 2] | hc[k + 3];
		c.RehomeHasHost = anyH != 0;
		c.RehomeHasOptional = c.HasAnyOptionalArrays;
		c.RehomeScanGen = stepGen;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private bool ResolveRehomeChunkSlow(in LiftedCell cell, int cx, int cy, ref RehomeCache cache, out bool handedOff)
	{
		handedOff = false;
		CellChunk c;
		if (HandoffMissingLanding != null) {
			try { c = GetOrCreateChunk(cx, cy); }
			catch (Exception error) when (HandoffMissingLanding(cell, error)) {
				// Authority takes this landing. Finish the queue so entries already placed do not run again.
				cache.Chunk = null;
				cache.CX = int.MinValue;
				cache.CY = int.MinValue;
				handedOff = true;
				return false;
			}
		}
		else {
			c = GetOrCreateChunk(cx, cy);
		}
		BindRehomeChunk(c, cx, cy, ref cache);
		return true;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void BindRehomeChunk(CellChunk c, int cx, int cy, ref RehomeCache cache)
	{
		cache.Chunk = c;
		cache.CX = cx;
		cache.CY = cy;
		if (c != null) {
			if (c.RehomeScanGen != cache.StepGen)
				ScanChunkRehomeFlags(c, cache.StepGen);
			cache.MinSolidY = c.RehomeMinSolidY;
			cache.HasHost = c.RehomeHasHost;
			cache.Solid = c.Solid;
			cache.SolidMat = c.RawSolidMat;
			cache.Mat = c.RawMat ?? (c.IsCompacted ? c.Mat : null);
			cache.HostCells = c.HostCells;
			cache.HostMat = c.HostMat;
		}
		else {
			cache.MinSolidY = CellChunk.Size;
			cache.HasHost = false;
			cache.Solid = null;
			cache.SolidMat = null;
			cache.Mat = null;
			cache.HostCells = null;
			cache.HostMat = null;
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private void CommitRehomePlacement(CellChunk c, in LiftedCell cell, int lx, int ly, int i, int x, int y,
		ushort displacedMat, List<LiftedCell> pushed, ref RehomeCache cache)
	{
		bool hasOpt = c.RehomeHasOptional;
		if (displacedMat != 0) {
			pushed.Add(c.LiftAt(i, x, y, cache.CurrentCast, hasOpt));
			if (cache.Kinds[displacedMat] == CellKind.Solid)
				Interlocked.Increment(ref c.SolidVersion);
		}
		else {
			c.Population++;
		}
		ushort mat = cell.Mat;
		bool wakeLiquid = cache.LiquidCell != null
			? cache.LiquidCell[mat]
			: (!cache.Rigids[mat] && cache.Kinds[mat] is CellKind.Liquid or CellKind.Powder or CellKind.Solid);
		c.PutLifted(i, in cell, cache.Stamp, cache.HasCastTracking, wakeLiquid, hasOpt);
		if (cache.Mat == null)
			cache.Mat = c.RawMat;
		if (cell.Charge == null && cell.Shocked > 0 && Electricity != null) {
			Electricity.Inject(x, y, cell.Shocked);
			c.RehomeHasOptional = true;
		}
		int b = CellChunk.BlockOf(lx, ly);
		c.InvalidatePool(b);
		c.BlockChanged[b] = cache.FrameInt;
		if (cache.TrackLiquids)
			c.RequestHostExchange(b);
		if (c.RehomeMaxX < 0) {
			c.RehomeMinX = c.RehomeMaxX = lx;
			c.RehomeMinY = c.RehomeMaxY = ly;
			c.ProjectionDirty = c.RenderDirty = true;
			c.NotifyBlockChanged();
			_rehomeForcedChunks.Add(c);
		}
		else {
			if (lx < c.RehomeMinX) c.RehomeMinX = lx;
			else if (lx > c.RehomeMaxX) c.RehomeMaxX = lx;
			if (ly < c.RehomeMinY) c.RehomeMinY = ly;
			else if (ly > c.RehomeMaxY) c.RehomeMaxY = ly;
		}
	}

	/// <summary>
	/// a lifted cell takes the first spot up its column, up to 128 above where it was, that is empty or holds a cell
	/// lighter than it (that one is lifted in turn, into <paramref name="pushed"/>); more than five up, each row it
	/// can't take steps it a column aside on 20 in 101 (either way alike). A cell_type solid cell stops the search: a
	/// rigid body's cell, or a tile's pixel of such a material; so does a wall with no Noita material (a body's pixel
	/// stamped for the step, a building's or the holy mountain's tile). A birth inside non-rigid static ground may
	/// surface from that ground. Loose grains searching from open space stay on their side of a host ceiling. The spot
	/// is marked as any made cell (<see cref="MarkForced"/>).
	/// </summary>
	private bool Place(in LiftedCell cell, List<LiftedCell> pushed, ref uint rng, ref RehomeCache cache,
		out DeferredHostKey deferredSameKind)
	{
		deferredSameKind = default;
		ushort cellMat = cell.Mat;
		float[] placeDensities = cache.PlaceDensities;
		bool[] rigids = cache.Rigids;
		float own = cache.Densities[cellMat];
		int x = cell.X;
		int startY = cell.Y;
		int minY = startY - 128;
		int rngStartY = startY - 5;
		CellKind cellKind = cache.Kinds[cellMat];
		bool looseStopsAtTile = cellMat != 0 && (cellKind == CellKind.Powder || cellKind == CellKind.Solid) &&
			!(cache.LiquidKind != null && cache.LiquidKind[cellMat] > 0);
		bool canPassMappedGround = true;
		bool seenSameKindHost = false;
		int sameHostX = 0, sameHostY = 0;

		int worldW = cache.WorldW, worldH = cache.WorldH;
		CellChunk[] chunkGrid = cache.ChunkGrid;
		int gridW = cache.GridW, gridH = cache.GridH;
		bool fastChunkGrid = cache.FastChunkGrid;

		ref float placeDensRef = ref MemoryMarshal.GetArrayDataReference(placeDensities);
		ref bool rigidsRef = ref MemoryMarshal.GetArrayDataReference(rigids);

		for (int y = startY; y >= minY; y--) {
			if ((worldW > 0 && (uint)x >= (uint)worldW) || (worldH > 0 && (uint)y >= (uint)worldH))
				continue;

			int cx = x >> CellChunk.Bits, cy = y >> CellChunk.Bits;
			if (cx != cache.CX || cy != cache.CY) {
				if (fastChunkGrid && (uint)cx < (uint)gridW && (uint)cy < (uint)gridH) {
					CellChunk next = chunkGrid[cy * gridW + cx];
					if (next != null) {
						BindRehomeChunk(next, cx, cy, ref cache);
					}
					else if (!ResolveRehomeChunkSlow(in cell, cx, cy, ref cache, out bool handedOff)) {
						return handedOff;
					}
				}
				else if (!ResolveRehomeChunkSlow(in cell, cx, cy, ref cache, out bool handedOff)) {
					return handedOff;
				}
			}
			CellChunk c = cache.Chunk;
			if (c == null)
				continue;

			int chunkStopY = Math.Max(minY, cy << CellChunk.Bits);
			int maxLocalX = worldW > 0 ? Math.Min(CellChunk.Mask, worldW - 1 - (cx << CellChunk.Bits)) : CellChunk.Mask;
			int lx = x & CellChunk.Mask;
			int ly = y & CellChunk.Mask;
			int i = (ly << CellChunk.Bits) | lx;
			ushort[] mat = cache.Mat;
			bool hasCells = mat != null && c.Population > 0;

			bool openAirHere = ly < cache.MinSolidY;

			// Instant O(1) placement into completely empty open-air area of chunk (no solids at or above ly, no cells, no host liquid)
			if (openAirHere && !hasCells && !cache.HasHost) {
				CommitRehomePlacement(c, in cell, lx, ly, i, x, y, 0, pushed, ref cache);
				return true;
			}

			// Ultra-fast open-air populated chunk path: single fused placeDensity[] check, ZERO solid-tile loads, ZERO bounds checks!
			if (openAirHere && hasCells) {
				if (looseStopsAtTile)
					canPassMappedGround = false;
				ref ushort matRef = ref MemoryMarshal.GetArrayDataReference(mat);
				bool hasHost = cache.HasHost;

				// Phase 1: y >= rngStartY (at most 6 rows, x never moves, rng never advances)
				if (y >= rngStartY) {
					int phase1Stop = Math.Max(chunkStopY, rngStartY);
					while (true) {
						ushort t = Unsafe.Add(ref matRef, i);
						if (!(Unsafe.Add(ref placeDensRef, t) >= own)) {
							if (t == 0) {
								int curLy = i >> CellChunk.Bits;
								if (!hasHost || !TryGetHostMaterial(cache.HostCells, cache.HostMat, lx, curLy, out ushort hm)) {
									CommitRehomePlacement(c, in cell, lx, curLy, i, x, y, 0, pushed, ref cache);
									return true;
								}
								if (TryResolveHostPlacement(c, in cell, lx, curLy, i, x, y, hm, own, pushed, ref cache, out bool sameKind))
									return true;
								if (sameKind) { seenSameKindHost = true; sameHostX = x; sameHostY = y; }
							}
							else if (Unsafe.Add(ref rigidsRef, t)) {
								deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
								return false;
							}
							else {
								CommitRehomePlacement(c, in cell, lx, i >> CellChunk.Bits, i, x, y, t, pushed, ref cache);
								return true;
							}
						}
						if (y <= phase1Stop)
							break;
						y--;
						i -= CellChunk.Size;
					}
					if (y <= chunkStopY)
						continue;
					y--;
					i -= CellChunk.Size;
				}

				// Phase 2: y < rngStartY (always advances RNG on blocked row)
				while (true) {
					ushort t = Unsafe.Add(ref matRef, i);
					if (!(Unsafe.Add(ref placeDensRef, t) >= own)) {
						if (t == 0) {
							int curLy = i >> CellChunk.Bits;
							if (!hasHost || !TryGetHostMaterial(cache.HostCells, cache.HostMat, lx, curLy, out ushort hm)) {
								CommitRehomePlacement(c, in cell, lx, curLy, i, x, y, 0, pushed, ref cache);
								return true;
							}
							if (TryResolveHostPlacement(c, in cell, lx, curLy, i, x, y, hm, own, pushed, ref cache, out bool sameKind))
								return true;
							if (sameKind) { seenSameKindHost = true; sameHostX = x; sameHostY = y; }
						}
						else if (Unsafe.Add(ref rigidsRef, t)) {
							deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
							return false;
						}
						else {
							CommitRehomePlacement(c, in cell, lx, i >> CellChunk.Bits, i, x, y, t, pushed, ref cache);
							return true;
						}
					}

					rng = unchecked(rng * NoitaRandom.EngineMultiplier + NoitaRandom.EngineIncrement);
					uint r1 = (rng >> 16) & 0x7fffu;
					if (r1 - ((r1 * 5191u) >> 19) * 101u < 20u) {
						rng = unchecked(rng * NoitaRandom.EngineMultiplier + NoitaRandom.EngineIncrement);
						uint r2 = (rng >> 16) & 0x7fffu;
						uint rem2 = r2 - ((r2 * 5191u) >> 19) * 101u;
						int dx = ((int)((rem2 - 50u) >> 31) << 1) - 1;
						x += dx;
						lx += dx;
						if ((uint)lx > (uint)maxLocalX)
							break;
						i += dx;
					}

					if (y <= chunkStopY)
						break;
					y--;
					i -= CellChunk.Size;
				}
				continue;
			}

			// General chunk path (ly >= MinSolidY or empty chunk with host liquid).
			// Stop as soon as y reaches MinSolidY so the outer loop transitions immediately to the zero-solid open-air path!
			ulong[] solid = cache.Solid;
			ushort[] solidMat = cache.SolidMat;
			ulong[] hostCells = cache.HostCells;
			ushort[] hostMat = cache.HostMat;
			bool hasHostGen = cache.HasHost;
			ulong lxBit = 1UL << lx;
			int genStopY = hasCells && ly >= cache.MinSolidY && cache.MinSolidY > 0
				? Math.Max(chunkStopY, (cy << CellChunk.Bits) + cache.MinSolidY)
				: chunkStopY;
			ref ulong solidRef = ref MemoryMarshal.GetArrayDataReference(solid);
			ref ushort genMatRef = ref (hasCells ? ref MemoryMarshal.GetArrayDataReference(mat) : ref Unsafe.NullRef<ushort>());

			while (true) {
				bool tile = (Unsafe.Add(ref solidRef, ly) & lxBit) != 0;
				if (!tile) {
					if (looseStopsAtTile)
						canPassMappedGround = false;
				}
				else {
					if (!canPassMappedGround || solidMat == null) {
						deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
						return false;
					}
					ushort sm = solidMat[i];
					if (sm == 0 || Unsafe.Add(ref rigidsRef, sm)) {
						deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
						return false;
					}
				}

				ushort t = hasCells ? Unsafe.Add(ref genMatRef, i) : (ushort)0;
				if (!(Unsafe.Add(ref placeDensRef, t) >= own)) {
					if (t == 0) {
						if (!tile) {
							if (!hasHostGen || !TryGetHostMaterialWithSolids(c, hostCells, hostMat, solid, lx, ly, out ushort hm)) {
								CommitRehomePlacement(c, in cell, lx, ly, i, x, y, 0, pushed, ref cache);
								return true;
							}
							if (TryResolveHostPlacement(c, in cell, lx, ly, i, x, y, hm, own, pushed, ref cache, out bool sameKind))
								return true;
							if (sameKind) { seenSameKindHost = true; sameHostX = x; sameHostY = y; }
						}
					}
					else if (Unsafe.Add(ref rigidsRef, t)) {
						deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
						return false;
					}
					else if (!tile) {
						CommitRehomePlacement(c, in cell, lx, ly, i, x, y, t, pushed, ref cache);
						return true;
					}
				}

				if (y < rngStartY) {
					rng = unchecked(rng * NoitaRandom.EngineMultiplier + NoitaRandom.EngineIncrement);
					uint r1 = (rng >> 16) & 0x7fffu;
					if (r1 - ((r1 * 5191u) >> 19) * 101u < 20u) {
						rng = unchecked(rng * NoitaRandom.EngineMultiplier + NoitaRandom.EngineIncrement);
						uint r2 = (rng >> 16) & 0x7fffu;
						uint rem2 = r2 - ((r2 * 5191u) >> 19) * 101u;
						int dx = ((int)((rem2 - 50u) >> 31) << 1) - 1;
						x += dx;
						lx += dx;
						if ((uint)lx > (uint)maxLocalX)
							break;
						i += dx;
						lxBit = 1UL << lx;
					}
				}

				if (y <= genStopY)
					break;
				y--;
				ly--;
				i -= CellChunk.Size;
			}
		}
		deferredSameKind = MakeDeferredSameKindHost(in cell, seenSameKindHost, sameHostX, sameHostY, ref cache);
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static bool TryGetHostMaterial(ulong[] hostCells, ushort[] hostMat, int lx, int ly, out ushort mat)
	{
		int b = ((ly >> WorldScale.TileBits) << CellChunk.TileSideBits) | (lx >> WorldScale.TileBits);
		ulong hc = hostCells[b];
		if (hc != 0 && ((hc >> (((ly & WorldScale.TileMask) << WorldScale.TileBits) | (lx & WorldScale.TileMask))) & 1UL) != 0) {
			mat = hostMat[b];
			return mat != 0;
		}
		mat = 0;
		return false;
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private bool TryGetHostMaterialWithSolids(CellChunk c, ulong[] hostCells, ushort[] hostMat, ulong[] solid, int lx, int ly, out ushort mat)
	{
		int b = ((ly >> WorldScale.TileBits) << CellChunk.TileSideBits) | (lx >> WorldScale.TileBits);
		ulong hc = hostCells[b];
		if (hc != 0) {
			int bx = lx & ~WorldScale.TileMask, by = ly & ~WorldScale.TileMask;
			ulong blockSolid = ((solid[by] >> bx) & WorldScale.TileRowMask)
				| (((solid[by + 1] >> bx) & WorldScale.TileRowMask) << 4)
				| (((solid[by + 2] >> bx) & WorldScale.TileRowMask) << 8)
				| (((solid[by + 3] >> bx) & WorldScale.TileRowMask) << 12);
			if ((hc & blockSolid) != 0) {
				_host.RefreshHost((c.CX << CellChunk.TileSideBits) + (lx >> WorldScale.TileBits),
					(c.CY << CellChunk.TileSideBits) + (ly >> WorldScale.TileBits));
				hc = hostCells[b];
			}
			if (hc != 0 && ((hc >> (((ly & WorldScale.TileMask) << WorldScale.TileBits) | (lx & WorldScale.TileMask))) & 1UL) != 0) {
				mat = hostMat[b];
				return mat != 0;
			}
		}
		mat = 0;
		return false;
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private bool TryResolveHostPlacement(CellChunk c, in LiftedCell cell, int lx, int ly, int i, int x, int y,
		ushort hostMat, float ownDensity, List<LiftedCell> pushed, ref RehomeCache cache, out bool sameKindHost)
	{
		sameKindHost = false;
		if (cache.LiquidKind != null) {
			byte ck = cache.LiquidKind[cell.Mat];
			if (ck != 0 && ck == cache.LiquidKind[hostMat]) {
				sameKindHost = true;
				return false;
			}
		}
		bool heavierThanHost = ownDensity > cache.Densities[hostMat];
		using var cast = cache.HasCastTracking && cell.CastSource != null ? CellCastOrigin.EnterCell(cell.CastSource) : default;
		var outcome = _host.TryPlaceInHostLiquid(x, y, cell.Mat, heavierThanHost, out ushort displacedHostMat, out sameKindHost);
		switch (outcome) {
			case CellHostExchange.HostPlaceOutcome.Absorbed:
				return true;
			case CellHostExchange.HostPlaceOutcome.Clear:
				CommitRehomePlacement(c, in cell, lx, ly, i, x, y, 0, pushed, ref cache);
				_host.RefreshHost(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
				return true;
			case CellHostExchange.HostPlaceOutcome.Displaced:
				CommitRehomePlacement(c, in cell, lx, ly, i, x, y, 0, pushed, ref cache);
				_host.RefreshHost(x >> WorldScale.TileBits, y >> WorldScale.TileBits);
				if (displacedHostMat != 0)
					pushed.Add(CreateDisplacedHostCell(x, y, displacedHostMat));
				return true;
			default:
				return false;
		}
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private DeferredHostKey MakeDeferredSameKindHost(in LiftedCell cell, bool seenSameKindHost, int hostX, int hostY, ref RehomeCache cache)
	{
		if (!seenSameKindHost || cache.LiquidKind == null || cache.HasCastTracking || cell.CastSource != null ||
			cell.DirectWrite != null || cell.BarrelWater || cell.GroundSprite != null ||
			(cell.Flags & (CellChunk.Burning | CellChunk.EnemyMatter)) != 0)
			return default;
		byte kind = cache.LiquidKind[cell.Mat];
		return kind != 0 ? new DeferredHostKey(hostX >> WorldScale.TileBits, hostY >> WorldScale.TileBits, kind) : default;
	}

	private static readonly ParallelOptions SmallPass = new() { MaxDegreeOfParallelism = 4 };
	private const int SerialDisplayChunks = 8;
	private const int SerialDisplayScanArea = 2 * CellChunk.Area;
	private CellCastSource.SweepUnions _serialCastUnions;

	private void RunWorker(CellChunk c, ushort stamp, CellCastSource.SweepUnions sweepUnions)
	{
		// A preceding parity pass can move a cast-owned cell here. Sparse passes run serially, so
		// each worker can load the pages it actually reads and defer its own incomplete work.
		bool empty = _emptyWorkers?.Contains(c) == true && c.Population == 0;
		try { new CellUpdater(this, c, stamp, empty: empty, sweepUnions: sweepUnions).Run(empty); }
		catch (Exception error) when (!empty && MissingWorkerPage?.Invoke(c, error) == true) { }
	}

	private static bool SmallPassScan(List<CellChunk> pass, int maxArea)
	{
		int area = 0;
		for (int i = 0; i < pass.Count; i++) {
			var chunk = pass[i];
			area += (chunk.CurMaxX - chunk.CurMinX + 1) * (chunk.CurMaxY - chunk.CurMinY + 1);
			if (area > maxArea) return false;
		}
		return true;
	}

	private List<CellChunk> _currentPass;
	private ushort _currentPassStamp;
	private Action<int> _runPassWorker;
	[ThreadStatic] private static CellCastSource.SweepUnions t_parallelSweepUnions;
	private void RunPassIndex(int k)
	{
		var unions = _castDomain != null ? (t_parallelSweepUnions ??= new()) : null;
		try {
			new CellUpdater(this, _currentPass[k], _currentPassStamp, sweepUnions: unions).Run();
		}
		finally {
			unions?.Clear();
		}
	}

	/// <summary>Runs independent chunks after the sparse host has resolved its pages on the game thread.</summary>
	private void RunPass(List<CellChunk> pass, ushort stamp, CellCastSource.SweepUnions sweepUnions)
	{
		if (LoadPage != null || pass.Count <= 1 ||
			(DisplayOnly ? SmallPassScan(pass, SerialDisplayScanArea) : pass.Count <= 2 && SmallPassScan(pass, CellChunk.Area / 2))) {
			for (int i = 0; i < pass.Count; i++) RunWorker(pass[i], stamp, sweepUnions);
			return;
		}
		_currentPass = pass;
		_currentPassStamp = stamp;
		Action<int> update = _runPassWorker ??= RunPassIndex;
		try {
			if (pass.Count <= 32)
				System.Threading.Tasks.Parallel.For(0, pass.Count, SmallPass, update);
			else
				System.Threading.Tasks.Parallel.For(0, pass.Count, update);
		}
		finally {
			_currentPass = null;
		}
	}

	/// <summary>Shared worker explosion count. Loose burn rolls use the count before the worker records its blast.</summary>
	internal int BurnExplosionQueued;
	private long _naturalBurnoutId;
	private long _naturalHeatBoundaries;
	internal long NextNaturalBurnout() => System.Threading.Interlocked.Increment(ref _naturalBurnoutId);
	internal void NoteNaturalHeatBoundary() => System.Threading.Interlocked.Increment(ref _naturalHeatBoundaries);
	internal long NaturalHeatBoundaries => System.Threading.Interlocked.Read(ref _naturalHeatBoundaries);

	/// <summary>
	/// Noita's forced updates (the scheduler's two picks a frame): for each camera, one chunk of its view (the view cut
	/// down to whole chunks less one, widened by two), in an order shuffled again each round, and one chunk of the active
	/// ones at random, update this frame over all their cells as a full frame. Settled matter in view so still freezes,
	/// melts and reacts now and then. The picks come from the frame, the active chunks and the cameras alone, so a display copy
	/// makes them too.
	/// </summary>
	private sealed class CameraCycle
	{
		internal int[] Order = Array.Empty<int>();
		internal long Round = long.MinValue;
		internal uint Salt;
	}
	private readonly Dictionary<int, CameraCycle> _cameraCycles = new();

	// The native pass fills the camera offsets only when their count changes; at the end of each cycle it shuffles
	// that same array. Replaying missed rounds also gives a display copy the server's permutation after a jump.
	internal int[] CameraOrder(int camera, int count, long round)
	{
		if (!_cameraCycles.TryGetValue(camera, out var cycle))
			_cameraCycles[camera] = cycle = new CameraCycle();
		if (cycle.Order.Length != count || cycle.Round > round || cycle.Round < 0 || cycle.Salt != ForcedUpdateRngSalt) {
			cycle.Order = new int[count];
			for (int i = 0; i < count; i++) cycle.Order[i] = i;
			cycle.Round = round < 0 ? round - 1 : -1;
			cycle.Salt = ForcedUpdateRngSalt;
		}
		while (cycle.Round < round) {
			uint seed = Hash((int)++cycle.Round, camera, 0x7a11) ^ ForcedUpdateRngSalt;
			ShuffleUpdateOrder(cycle.Order, ref seed);
		}
		return cycle.Order;
	}

	/// <summary>
	/// Active update areas of the rest of a running world that this one stands for a corner of (tests): they share the
	/// random forced pick, which in Noita falls on one of all its active workers (about 43 a frame in the measuring scenes,
	/// 2026-10-24).
	/// </summary>
	public int ActiveElsewhere;
	private readonly List<(int X, int Y)> _forcedUpdateCandidates = new();

	/// <summary>
	/// A forced update of a chunk that holds the host's liquid, which is not moved (see <see cref="ForceFullUpdates"/>):
	/// only the freeze rule of a freezing biome reaches the liquid. Each of its cells with no liquid above it freezes as a
	/// resting Noita cell would, R / (cold_freezes_chance_rev + 1) when the random side Noita looks at is that open top;
	/// a cell's worth of the tile's liquid then becomes a cell of the frozen material where it was, so a pool freezes from
	/// its surface down.
	/// </summary>
	private void FreezeHostLiquid(CellChunk c)
	{
		if (DisplayOnly || Liquids == null || Rules == null || ModifiersAt == null)
			return;
		int cx0 = c.CX << CellChunk.Bits, cy0 = c.CY << CellChunk.Bits;
		CellModifiers mods = ModifiersAt(cx0 + CellChunk.Size / 2, cy0 + CellChunk.Size / 2);
		if (mods.Freeze == 0)
			return;
		const int side = WorldScale.NoitaPixelsPerTile;
		for (int b = 0; b < CellChunk.TileCount; b++) {
			ushort lm = c.HostMat[b];
			ushort frozen = lm != 0 ? Rules.ColdFreezesTo[lm] : (ushort)0;
			if (frozen == 0)
				continue;
			int bx = (b & CellChunk.TileSideMask) << WorldScale.TileBits, by = (b >> CellChunk.TileSideBits) << WorldScale.TileBits;
			int tx = cx0 + bx >> WorldScale.TileBits, ty = cy0 + by >> WorldScale.TileBits;
			ulong cells = c.HostCells[b];
			for (int bit = 0; bit < side * side && cells != 0; bit++) {
				if ((cells >> bit & 1) == 0)
					continue;
				int x = cx0 + bx + (bit & side - 1), y = cy0 + by + bit / side;
				ushort above = MaterialAt(x, y - 1, out bool filled);
				if (filled && (above != 0 && M.Kind[above] == CellKind.Liquid || HostLiquidAt(x, y - 1)))
					continue;
				uint r = Hash(x * 31 + (int)Frame, y, 0xf2ee);
				// one of the four sides at random must be the open top; then the biome's chance out of the material's
				if ((r & 3) != 0 || (r >> 2) % (uint)(Rules.ColdFreezesChanceRev[lm] + 1) >= mods.Freeze)
					continue;
				// a whole cell's worth of the tile becomes the ice cell, in a spot no cell holds (conserved either way)
				byte kind = Liquids.LiquidAt(tx, ty, out byte amount);
				if (kind == 0 || amount < WorldScale.LiquidPerPixel)
					break;
				if (Get(x, y) != 0)
					continue;
				Liquids.SetLiquid(tx, ty, kind, (byte)(amount - WorldScale.LiquidPerPixel));
				HostChanged(tx, ty);
				Set(x, y, frozen, false, false);
				HostFrozen++;
				cells = c.HostCells[b];
			}
		}
	}

	/// <summary>Cells of the host's liquid frozen by <see cref="FreezeHostLiquid"/> so far (tests).</summary>
	public long HostFrozen;


	private bool HostLiquidAt(int x, int y) =>
		GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } c && c.HostAt(x & CellChunk.Mask, y & CellChunk.Mask) != 0;

	/// <summary>The padded camera grid. Noita truncates the view origin to an integer, then the native pass truncates
	/// it toward zero to a multiple of 64 before subtracting one tile. Floor differs in negative space.</summary>
	internal static (int X, int Y, int Width, int Height) CameraUpdateBounds(int cx, int cy) =>
		((int)(cx - ViewWidth / 2.0) / CellChunk.Size - 1, (int)(cy - ViewHeight / 2.0) / CellChunk.Size - 1,
		(ViewWidth + CellChunk.Size - 1) / CellChunk.Size + 2, (ViewHeight + CellChunk.Size - 1) / CellChunk.Size + 2);

	private void ForceFullUpdates()
	{
		void Force(CellChunk c)
		{
			if (c == null || c.ForcedFull) return;
			if (Simulated != null && !Simulated(c.CX, c.CY)) {
				if (FollowEmptyWorker?.Invoke(c) != true) return;
				(_emptyWorkers ??= new()).Add(c);
			}
			if (c.HasHostLiquid()) {
				FreezeHostLiquid(c);
				// A meltwater pool in the same chunk cannot stop updates of the remaining frozen terrain.
				if (!c.HasThawableCarriers || ModifiersAt?.Invoke(c.CX * CellChunk.Size + CellChunk.Size / 2,
					c.CY * CellChunk.Size + CellChunk.Size / 2).Unfreeze is not > 0)
					return;
			}
			if (!(c.CurMaxX >= c.CurMinX && c.CurMaxY >= c.CurMinY))
				_active.Add(c);
			c.ForcedFull = true;
			(c.CurMinX, c.CurMinY, c.CurMaxX, c.CurMaxY) = (0, 0, CellChunk.Mask, CellChunk.Mask);
		}

		if (Cameras?.Invoke() is { } cams) {
			for (int k = 0; k < cams.Count; k++) {
				var (cx, cy) = cams[k];
				var step = CameraStep.At(cx, cy, Frame);
				var (px, py) = step.Page(CameraOrder(k, step.Count, step.Round)[step.Slot]);
				// Loaded native chunks have workers even for empty tiles. That camera pick joins the active list
				// and participates in the random pick; sparse storage must not silently omit it.
				if (Simulated == null || Simulated(px, py)) Force(GetOrCreateWallChunk(px, py));
				else if (FollowEmptyWorker != null) {
					var resident = ResidentChunk(px, py);
					if (resident != null && FollowEmptyWorker(resident)) Force(resident);
					else if (RankRemoteCamera?.Invoke(px, py) == true) (_remoteCameras ??= new()).Add((px, py));
				}
			}
		}
		// Noita adds the camera pick before choosing a random worker from the active list.
		if (RandomForcedOn != null && RandomForcedOn(Frame, out int fx, out int fy)) {
			if (fx >= 0)
				Force(FollowEmptyWorker == null || Simulated == null || Simulated(fx, fy) ? GetChunk(fx, fy) : ResidentChunk(fx, fy));
			return;
		}

		// The native pass sorts the active list by descending world Y before the draw. Host liquid workers can share a
		// coordinate with a grid worker. Keep one entry per page.
		var candidates = _forcedUpdateCandidates;
		candidates.Clear();
		candidates.AddRange(_host.FlowWorkers);
		foreach (CellChunk c in _active) {
			var page = (c.CX, c.CY);
			if (!_host.FlowWorkers.Contains(page)) candidates.Add(page);
		}
		if (_remoteCameras != null)
			foreach (var page in _remoteCameras)
				if (!candidates.Contains(page)) candidates.Add(page);
		int activeCount = candidates.Count + ActiveElsewhere;
		(int X, int Y) chosen = (-1, -1);
		if (activeCount > 0) {
			uint seed = Hash((int)Frame, activeCount, 0x5eed ^ (int)ForcedUpdateRngSalt);
			int index = (RollForcedWorker?.Invoke() ?? FactoryDraw(ref seed)) % activeCount;
			if (index < candidates.Count) {
				var (cx, cy) = CellWorkerOrder.At(CollectionsMarshal.AsSpan(candidates), index);
				// A host liquid worker can be active without a resident grid page.
				if (_remoteCameras?.Contains((cx, cy)) == true) chosen = (cx, cy);
				else if (GetChunk(cx, cy) is { } random) {
					Force(random);
					chosen = (cx, cy);
				}
			}
		}
		RandomForced?.Invoke(chosen.X, chosen.Y);
	}

	/// <summary>The native pass permutes the existing camera or parity vector from its second entry onward. It rejects
	/// the incomplete range at the top of each bounded draw from the 15-bit engine LCG stream.</summary>
	internal static void ShuffleUpdateOrder(int[] order, ref uint seed)
	{
		for (int i = 1; i < order.Length; i++) {
			int j = ShuffleIndex(i + 1, ref seed);
			(order[i], order[j]) = (order[j], order[i]);
		}
	}

	private static int ShuffleIndex(int count, ref uint seed)
	{
		ulong sample, range;
		do {
			sample = 0;
			range = 1;
			do {
				sample = (sample << 15) | (uint)FactoryDraw(ref seed);
				range <<= 15;
			} while (range < (uint)count);
		} while (sample >= range - range % (uint)count);
		return (int)(sample % (uint)count);
	}

	private void ShufflePasses(long frame)
	{
		uint seed = Hash((int)frame, 4, 0x9a55 ^ (int)PassOrderRngSalt);
		ShuffleUpdateOrder(_passOrder, ref seed);
	}

	/// <summary>Shared engine state just before this step's fresh lifted cells were placed.</summary>
	internal uint? LastFreshPlacementRandom { get; private set; }

	public void Step(bool finishAppearance = true)
	{
		uint unusedEngineRandom = 0;
		StepCore(ref unusedEngineRandom, useSharedRandom: false, finishAppearance, authoritativeFresh: null);
	}

	/// <summary>Steps the grid, using the live engine state for placement after the workers have finished.</summary>
	internal void StepWithPlacementRandom(ref uint engineRandom, bool finishAppearance = true, uint? authoritativeFresh = null) =>
		StepCore(ref engineRandom, useSharedRandom: true, finishAppearance, authoritativeFresh);

	private void StepCore(ref uint engineRandom, bool useSharedRandom, bool finishAppearance, uint? authoritativeFresh)
	{
		CancelGroundVegetation();
		Frame++;
		LastSteppedFrame = (uint)Frame;
		StepGeneration++;
		CleanRetiredSources();
		_newWorkerSeeds.Clear();
		BurnExplosionQueued = 0;
		WorkerEventsDelivered = 0;
		_host.BeginStep();
		if (MovedByMaterial != null) Array.Clear(MovedByMaterial);
		_clock.Restart();
		Particles?.Step();
		LastParticlesMs = _clock.Elapsed.TotalMilliseconds;
		// host liquid flows out before the cells move, so what came out moves this frame
		_clock.Restart();
		_host.Flow();
		LastFlowMs = _clock.Elapsed.TotalMilliseconds;
		ushort stamp = (ushort)(Frame % 65535 + 1);
		FlushForcedPoints();
		for (int i = 0; i < _active.Count; i++)
			_active[i].ClearCurrent();
		_active.Clear();
		_emptyWorkers?.Clear();
		_remoteCameras?.Clear();
		while (_incomingPendingSwap.TryDequeue(out CellChunk incoming)) {
			if (!incoming.ChunkRemoved)
				_pendingSwapChunks.Add(incoming);
		}
		if (_pendingSwapChunks.Count > 0) {
			if (_pendingSwapChunks.Count > 1)
				_pendingSwapChunks.Sort(static (a, b) => a.SlotOrder.CompareTo(b.SlotOrder));
			int keepSwap = 0;
			for (int i = 0; i < _pendingSwapChunks.Count; i++) {
				CellChunk c = _pendingSwapChunks[i];
				if (c.ChunkRemoved) {
					Volatile.Write(ref c.InPendingSwap, 0);
					continue;
				}
				if (Simulated == null || Simulated(c.CX, c.CY)) {
					Volatile.Write(ref c.InPendingSwap, 0);
					if (c.Swap()) _active.Add(c);
				}
				else if (c.HasNext && FollowEmptyWorker?.Invoke(c) == true) {
					Volatile.Write(ref c.InPendingSwap, 0);
					if (c.Swap()) {
						_active.Add(c);
						(_emptyWorkers ??= new()).Add(c);
					}
				}
				else if (c.HasNext) {
					_pendingSwapChunks[keepSwap++] = c;
				}
				else {
					c.NextFull = false;
					Volatile.Write(ref c.InPendingSwap, 0);
				}
			}
			if (keepSwap < _pendingSwapChunks.Count)
				_pendingSwapChunks.RemoveRange(keepSwap, _pendingSwapChunks.Count - keepSwap);
		}
		ForceFullUpdates();
		// Ordinary parallel passes keep the dictionary read-only. A sparse client resolves
		// neighbours on its serial simulation thread when a physical operation uses them.
		if (LoadPage == null) {
			foreach (CellChunk c in _active) {
				if (_emptyWorkers?.Contains(c) == true) continue;
				for (int dy = -1; dy <= 1; dy++)
					for (int dx = -1; dx <= 1; dx++)
						if (dx != 0 || dy != 0)
							GetOrCreateWallChunk(c.CX + dx, c.CY + dy);
			}
		}
		LastActiveChunks = _active.Count;
		_clock.Restart();
		// The display can follow a subset of the pool, so use authority's seed for new assignments.
		// Sparse LoadPage worlds must not hydrate uncontacted frontier pages just to stash a seed.
		if (WorkerSeedsForNextStep is { } assigned) {
			foreach (var (x, y, seed) in assigned) {
				ObserveWorkerSeed(seed);
				if (ResidentChunk(x, y) is { } chunk)
					chunk.WorkerSeed = seed;
			}
			WorkerSeedsForNextStep = null;
		}
		_active.Sort(static (a, b) => a.CY != b.CY ? b.CY.CompareTo(a.CY) : a.CX.CompareTo(b.CX));
		foreach (List<CellChunk> pass in _passes)
			pass.Clear();
		foreach (CellChunk c in _active) {
			c.WorkerExplosions?.Clear();
			c.WorkerSpawns?.Clear();
			if (WorkerRngSalt == 0) GetWorkerSeed(c);
			_passes[(c.CX & 1) | (c.CY & 1) << 1].Add(c);
		}
		// Noita keeps and shuffles the previous order (the parity-pass vector). A display copy replays missed shuffles
		// after SetFrame; a rewind starts its history over.
		if (_passFrame <= 0 || _passFrame >= Frame) {
			_passFrame = 0;
			for (int k = 0; k < 4; k++)
				_passOrder[k] = k;
		}
		while (_passFrame < Frame - 1)
			ShufflePasses(++_passFrame);
		ShufflePasses(Frame);
		_passFrame = Frame;
		// A small replicated view can take two catch-up steps in one game update. Keep
		// these passes on the caller so short scans do not wait for thread-pool workers.
		bool runParallel = Parallel && (!DisplayOnly || _active.Count > SerialDisplayChunks);
		var sweepUnions = _castDomain != null ? _serialCastUnions ??= new() : null;
		long tBind0 = System.Diagnostics.Stopwatch.GetTimestamp();
		BindRigidIndex();
		long tWork0 = System.Diagnostics.Stopwatch.GetTimestamp();
		_deferGroundSpriteRetirements = true;
		try {
			foreach (int p in _passOrder) {
				List<CellChunk> pass = _passes[p];
				if (runParallel && pass.Count > 1)
					RunPass(pass, stamp, sweepUnions);
				else
					foreach (CellChunk c in pass)
						RunWorker(c, stamp, sweepUnions);
			}
		}
		finally {
			long tClear0 = System.Diagnostics.Stopwatch.GetTimestamp();
			ClearRigidIndex();
			LastWorkersMs = System.Diagnostics.Stopwatch.GetElapsedTime(tWork0, tClear0).TotalMilliseconds;
			LastRigidBindMs = (System.Diagnostics.Stopwatch.GetElapsedTime(tBind0, tWork0) +
				System.Diagnostics.Stopwatch.GetElapsedTime(tClear0)).TotalMilliseconds;
			_deferGroundSpriteRetirements = false;
			sweepUnions?.Clear();
		}
		PublishGroundSpriteRetirements();
		// reaction outputs that change a cell's kind land now, then the chunk's blobs, in chunk order (the same on every
		// copy of the world)
		_chemicalSound.Clear();
		_grainSound.Clear();
		_liquidFlowSound.Clear();
		_liquidDropletSound.Clear();
		_woodFireSound.Clear();
		_gasFireSound.Clear();
		foreach (CellChunk c in _active) {
			foreach (var (x, y, m, replaces, flags, naturalHeat, naturalExpected, burnout, terminalHeat, barrel, origin) in c.Deferred) {
				using var source = CellOrigin.Enter(flags);
				using var cast = CellCastOrigin.EnterCell(ActiveSources(origin));
				if (barrel != 0) {
					if (BarrelGenerationAt(x,y) == barrel && Set(x,y,m))
						GetChunk(x>>CellChunk.Bits,y>>CellChunk.Bits)
							.SetBarrelWater((y & CellChunk.Mask)<<CellChunk.Bits | x & CellChunk.Mask,true);
					continue;
				}
				if (burnout != 0) {
					var oldChunk = GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits);
					int at = (y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask);
					if (oldChunk == null || !oldChunk.AcceptNaturalBurnout(at, burnout) ||
						oldChunk.Mat[at] != naturalExpected || !oldChunk.HasNaturalBoxHeat(at) ||
						(oldChunk.Flags[at] & CellChunk.Burning) == 0)
						continue;
				}
				if (naturalExpected != 0 && Get(x, y) != naturalExpected) continue;
				if (replaces || GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits) is { } t && MaterialIn(t, x & CellChunk.Mask, y & CellChunk.Mask, out bool occupied) == 0 && !occupied) {
					bool landed = Set(x, y, m);
					// The native pass commits the cell before the worker's blast, and the native pass advances the engine stream.
					if (landed && Rules?.OnFireByDefault[m] == true) RollBurningBirth?.Invoke();
					if (landed && terminalHeat && M.Kind[m] == CellKind.Fire) MarkTerminalBoxHeat(x, y);
					if (landed && naturalHeat && M.Kind[m] == CellKind.Fire) {
						GetChunk(x >> CellChunk.Bits, y >> CellChunk.Bits)
							.SetNaturalBoxHeat((y & CellChunk.Mask) << CellChunk.Bits | (x & CellChunk.Mask), true);
					}
				}
			}
			c.Deferred.Clear();
			CollectBarrelSoil(c);
			for (int bi = 0; bi < c.Blobs.Count; bi++) {
				CellBlob b = c.Blobs[bi];
				if (b.PairedNext && bi + 1 < c.Blobs.Count)
					WriteBlobPair(b, c.Blobs[++bi]);
				else
					WriteBlob(b);
			}
			c.Blobs.Clear();
			CommitGroundVegetation(c, ref engineRandom);
			// The native pass submits this worker's blasts while the later workers' writes are still pending.
			DeliverWorkerEvents(c.WorkerExplosions);
			if (c.FireConversions is { Count: > 0 } conversions) {
				foreach (var (x, y, from, to, flags, causes) in conversions) {
					using var source = CellOrigin.Enter(flags);
					using var cast = CellCastOrigin.EnterCell(ActiveSources(causes));
					QueueConnectedFireConversion?.Invoke(x, y, from, to, true);
				}
				conversions.Clear();
			}
			// The native pass consumes entity requests at the end of this worker's writes and effects.
			DeliverWorkerEvents(c.WorkerSpawns);
			if (c.ChemicalSound.Z > 0) {
				_chemicalSound.Add(new(c.CX, c.CY, c.ChemicalSound));
				c.ChemicalSound = default;
			}
			if (c.GrainSound.Z > 0) {
				_grainSound.Add(new(c.CX, c.CY, c.GrainSound));
				c.GrainSound = default;
			}
			// The native liquid-flow lane requires at least ten qualifying moves from the same worker.
			if (c.LiquidFlowSoundMoves != 0) {
				if (c.LiquidFlowSoundMoves >= 10)
					_liquidFlowSound.Add(new(c.CX, c.CY, c.LiquidFlowSound));
				c.LiquidFlowSound = default;
				c.LiquidFlowSoundMoves = 0;
			}
			if (c.LiquidDropletSound.Z > 0) {
				_liquidDropletSound.Add(new(c.CX, c.CY, c.LiquidDropletSound));
				c.LiquidDropletSound = default;
			}
			if (c.WoodFireSound.Z > 0) {
				_woodFireSound.Add(new(c.CX, c.CY, c.WoodFireSound));
				c.WoodFireSound = default;
			}
			if (c.GasFireSound.Z > 0) {
				_gasFireSound.Add(new(c.CX, c.CY, c.GasFireSound));
				c.GasFireSound = default;
			}
		}
		_queuedVegetation = false;
		long tRehome0 = System.Diagnostics.Stopwatch.GetTimestamp();
		Rehome(ref engineRandom, useSharedRandom, authoritativeFresh);
		LastRehomeMs = System.Diagnostics.Stopwatch.GetElapsedTime(tRehome0).TotalMilliseconds;
		WakeGroundSpriteBirths();
		FlushForcedPoints();
		LastCellsMs = _clock.Elapsed.TotalMilliseconds;
		_clock.Restart();
		// Invalidate every chunk at the same phase without touching dormant chunks' cache arrays. A query
		// checks this shared clock before reading its cache; the clock holds no reference to the world.
		_poolClock.Epoch++;
		if (Rules != null && Liquids != null)
			_host.ExchangeChanged();
		LastExchangeMs = _clock.Elapsed.TotalMilliseconds;
		_clock.Restart();
		LastSettleMs = 0;
		if (Rules != null && (!DisplayOnly || DisplayLiquid)) {
			_host.SettlePass();
			LastSettleMs = _clock.Elapsed.TotalMilliseconds;
		}
		Electricity?.PublishMovement();
		// free chunks that stayed empty and quiet
		if (Frame % EmptyCleanupPeriod == 0) {
			List<CoordKey> dead = null;
			foreach (var (k, c) in _chunks) {
				if (c.Population <= 0 && !c.HasNext && !c.HasCastRows && !SupportsAdjacentMatter(c) && ++c.IdleFrames > 2)
					(dead ??= new()).Add(k);
				else if (c.Population > 0 || c.HasNext)
					c.IdleFrames = 0;
			}
			if (dead != null)
				foreach (CoordKey k in dead)
					ReleaseChunk(k);
		}
		// electricity walks the cells as they are after this frame's moves
		_clock.Restart();
		if (Electricity != null && (Electricity.Count > 0 || Electricity.RegionCount > 0))
			Electricity.Step();
		LastElectricityMs = _clock.Elapsed.TotalMilliseconds;
		if (finishAppearance) FinishAppearance();
	}

	private bool SupportsAdjacentMatter(CellChunk c) => c.HasHostLiquid() && (
		(GetChunk(c.CX, c.CY - 1)?.Population ?? 0) > 0 ||
		(GetChunk(c.CX, c.CY + 1)?.Population ?? 0) > 0 ||
		(GetChunk(c.CX - 1, c.CY)?.Population ?? 0) > 0 ||
		(GetChunk(c.CX + 1, c.CY)?.Population ?? 0) > 0);

	/// <summary>Noita's cell drawing clears at age 21 only in the view it draws.</summary>
	internal void FinishAppearance()
	{
		while (_incomingFlashingChunks.TryDequeue(out CellChunk incoming)) {
			if (!incoming.ChunkRemoved)
				_flashingChunks.Add(incoming);
		}
		if (_flashingChunks.Count == 0 || Cameras?.Invoke() is not { } views || views.Count == 0)
			return;
		int keep = 0;
		for (int i = 0; i < _flashingChunks.Count; i++) {
			CellChunk c = _flashingChunks[i];
			if (c.ChunkRemoved) {
				Volatile.Write(ref c.InFlashingList, 0);
				continue;
			}
			if (FinishSeaFlashes(c, views))
				_flashingChunks[keep++] = c;
			else
				Volatile.Write(ref c.InFlashingList, 0);
		}
		if (keep < _flashingChunks.Count)
			_flashingChunks.RemoveRange(keep, _flashingChunks.Count - keep);
	}

	private static bool FinishSeaFlashes(CellChunk c, IReadOnlyList<(int X, int Y)> views)
	{
		if (!c.HasFlashState || c.Population <= 0) return false;
		bool visible = false;
		foreach (var v in views)
			if (c.CX * 64 < v.X + ViewWidth / 2 + 1 && c.CX * 64 + 64 > v.X - ViewWidth / 2 &&
				c.CY * 64 < v.Y + ViewHeight / 2 + 1 && c.CY * 64 + 64 > v.Y - ViewHeight / 2) { visible = true; break; }
		if (!visible) return true;
		bool anyRemaining = false;
		byte[] flags = c.Flags;
		for (int i = 0; i < CellChunk.Area; i++) {
			if ((flags[i] & CellChunk.SeaFlash) == 0)
				continue;
			if (c.FlashAge(i) < 21) {
				anyRemaining = true;
				continue;
			}
			int x = c.CX * 64 + (i & 63), y = c.CY * 64 + (i >> 6);
			bool cleared = false;
			foreach (var v in views)
				if (x >= v.X - ViewWidth / 2 && x < v.X + ViewWidth / 2 + 1 && y >= v.Y - ViewHeight / 2 && y < v.Y + ViewHeight / 2) {
					flags[i] &= unchecked((byte)~CellChunk.SeaFlash);
					c.RenderDirty = c.ProjectionDirty = true;
					cleared = true;
					break;
				}
			if (!cleared)
				anyRemaining = true;
		}
		return anyRemaining;
	}
}

/// <summary>A biome modifier's chances for the cell rules (each out of 100, or out of a material's chance_rev + 1).</summary>
public readonly record struct CellModifiers(byte Extinguish, byte Freeze, byte Unfreeze)
{
	public bool Any => Extinguish != 0 || Freeze != 0 || Unfreeze != 0;
}
