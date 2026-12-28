using System;
using System.Collections.Generic;
using System.Threading;

namespace NoitaWorld.Core.Cells;

/// <summary>
/// 64×64 cells of the matter layer. One cell is one Noita pixel; WorldScale defines how many fill a host tile. Per
/// cell: material, lifetime, age, fire temperature, sideways speed, rest and fall counters, flags, the frame stamp
/// of the last move, and the external solid (a Terraria tile) occupying it with the material it stands for. The
/// meaning of each counter follows Noita's cell classes (motion).
/// </summary>
public sealed partial class CellChunk
{
	public const int Bits = 6, Size = 1 << Bits, Mask = Size - 1, Area = Size * Size;
	public const int TilesPerSide = Size / WorldScale.NoitaPixelsPerTile, TileCount = TilesPerSide * TilesPerSide;
	public const int TileSideBits = Bits - WorldScale.TileBits, TileSideMask = TilesPerSide - 1;
	public const int WorldSize = Size * WorldScale.WorldPixelsPerNoitaPixel;

	/// <summary>Flag bits.</summary>
	public const byte Burning = 1;
	/// <summary>Noita's cell: the sea's appearance marks it for update until shown at age 21 or placed again.</summary>
	public const byte SeaFlash = 2;
	/// <summary>The world's frame at the last step or creation, for age in a projection.</summary>
	private uint _frame;
	private long _frameStepGeneration;
	internal uint Frame {
		get => CastWorld is { } w && _frameStepGeneration != w.StepGeneration ? w.LastSteppedFrame : _frame;
		set {
			_frame = value;
			_frameStepGeneration = CastWorld?.StepGeneration ?? 0;
		}
	}
	internal int SlotOrder;
	internal bool ChunkRemoved;
	internal int InPendingSwap;
	internal int InFlashingList;
	private uint[] _flashStart;
	internal uint FlashStart(int i) => _flashStart?[i] ?? 0;
	internal void SetFlashStart(int i, uint frame)
	{
		// Opposite workers of one parity pass can enter different sides of the same empty neighbour.
		uint[] starts = Volatile.Read(ref _flashStart);
		if (starts == null) {
			var fresh = new uint[Area];
			starts = Interlocked.CompareExchange(ref _flashStart, fresh, null) ?? fresh;
		}
		starts[i] = frame;
		if (CastWorld != null && Interlocked.Exchange(ref InFlashingList, 1) == 0)
			CastWorld.EnqueueFlashingChunk(this);
	}
	/// <summary>Sea-flash age in a cell snapshot, split across the spare flag/rest bits.</summary>
	internal static int ProjectedFlashAge(byte flags, byte rest) => flags >> 5 | (rest >> 6) << 3;

	internal int FlashAge(int i) => Math.Clamp((int)(Frame - FlashStart(i)), 0, 21);
	internal bool HasFlashState => _flashStart != null;
	/// <summary>
	/// Stuck in place: static materials from the start, a sticky powder once it holds on under a ceiling or at a wall
	/// (its side in <see cref="Vx"/>: +1 a wall to the right, −1 to the left, 0 the ceiling).
	/// </summary>
	public const byte Stuck = 4;
	/// <summary>A static material's cell that came loose (a sticky one lost its hold) and moves as a powder or liquid.</summary>
	public const byte Loose = 8;
	/// <summary>
	/// A replicated projection's bit for ordinary liquids: the cell is resting, and the projection's fall
	/// byte carries how often the flow turned it since it last fell (<see cref="CellUpdater.WanderLimit"/>), so a client's
	/// display copy stops pushing it when the server does.
	/// </summary>
	public const byte Wandered = 16;
	/// <summary>A stopped powder or slime retains its previous speed until its next vertical fall.</summary>
	internal const byte FallPaused = Wandered;
	internal static bool FallStopped(byte fall, byte flags) => fall == 0 || (flags & FallPaused) != 0;
	/// <summary>
	/// The cell's blast HP is exhausted. It travels with the liquid through flight or stays in the source cell if it is
	/// outside the local material view. A later blast can then throw it with a zero-strength ray.
	/// </summary>
	public const byte Spent = 32;
	/// <summary>Enemy-created matter: retained by saves and reactions; official-world host policy decides terrain effects.</summary>
	public const byte EnemyMatter = 64;
	/// <summary>Short-lived native powder made by a player perk. The host resolves its spawn owner from the birth key.</summary>
	internal const byte PerkPowder = 128;

	public readonly int CX, CY;
	private volatile ushort[] _mat;
	public ushort[] Mat => _mat ?? EnsureCells();
	internal ushort[] RawMat => _mat;

	/// <summary>Reads an empty wall chunk without creating writable material arrays.</summary>
	internal ushort ReadMaterial(int i)
	{
		if (_mat is { } material) return material[i];
		if (_packedCells != null) return Mat[i];
		return _mat?[i] ?? 0;
	}
	/// <summary>
	/// A gas stores its remaining moves if finite, or moves completed if unlimited. A liquid's low byte counts turns
	/// since the last fall and its high byte holds the first-fall counter.
	/// </summary>
	private ushort[] _life;
	public ushort[] Life { get { if (_mat == null) EnsureCells(); return _life; } }
	internal byte LiquidTurns(int i) => (byte)Life[i];
	internal byte LiquidFallAge(int i) => (byte)(Life[i] >> 8);
	internal void SetLiquidMotion(int i, int turns, int fallAge) => Life[i] = (ushort)(turns | fallAge << 8);
	/// <summary>
	/// The frame the cell's age counts from (low 32 bits), as Noita's creation frame: it runs on while the cell sleeps, and
	/// a liquid with a lifetime has it jittered and disappears when its age reaches the material's lifetime.
	/// </summary>
	private uint[] _born;
	public uint[] Born { get { if (_mat == null) EnsureCells(); return _born; } }
	/// <summary>Fire temperature while burning (Noita keeps it in a signed byte: 150 reads as −106 and never spreads).</summary>
	private sbyte[] _heat;
	public sbyte[] Heat { get { if (_mat == null) EnsureCells(); return _heat; } }
	/// <summary>
	/// A liquid's or slime's sideways speed in cells per update. For gas and attachment, this stores a direction.
	/// </summary>
	private float[] _vx;
	public float[] Vx { get { if (_mat == null) EnsureCells(); return _vx; } }
	/// <summary>Consecutive resting updates in liquids, heat in gases, or the consumed ignition flag in fire.</summary>
	private byte[] _rest;
	public byte[] Rest { get { if (_mat == null) EnsureCells(); return _rest; } }
	/// <summary>
	/// Frames a powder or liquid has been falling (to 254). Its speed grows by a quarter of the material's gravity
	/// per frame. Powders and slime start at zero speed and may keep their last speed while stopped.
	/// Field-created fire uses this slot for 1 plus its palette age at birth, separate from its ten-frame highlight age.
	/// </summary>
	private byte[] _fall;
	public byte[] Fall { get { if (_mat == null) EnsureCells(); return _fall; } }
	// A live material change can leave a speed between the target material's fall-counter values.
	private uint[] _verticalSpeeds;
	internal uint[] VerticalSpeeds => _verticalSpeeds;
	internal uint VerticalSpeedBits(int i) => _verticalSpeeds?[i] ?? 0;
	internal static bool ValidExplicitVerticalSpeed(uint bits) => BitConverter.UInt32BitsToSingle(bits) is > 0 and < float.PositiveInfinity;
	internal float ExplicitVerticalSpeed(int i) => BitConverter.UInt32BitsToSingle(VerticalSpeedBits(i));
	internal void SetVerticalSpeed(int i, float speed) => SetVerticalSpeedBits(i, speed == 0 ? 0 : BitConverter.SingleToUInt32Bits(speed));
	internal void SetVerticalSpeedBits(int i, uint bits)
	{
		if (VerticalSpeedBits(i) == bits) return;
		var velocities = _verticalSpeeds ?? Interlocked.CompareExchange(ref _verticalSpeeds, new uint[Area], null) ?? _verticalSpeeds;
		velocities[i] = bits;
		ProjectionDirty = true;
	}
	/// <summary>
	/// Where the cell's colour comes from: the world position (x | y &lt;&lt; 16, each mod 65536) it was made at, carried as it
	/// moves. Noita colours a cell from its material's texture once, so falling sand carries its grains along.
	/// </summary>
	private uint[] _origin;
	public uint[] Origin { get { if (_mat == null) EnsureCells(); return _origin; } }
	/// <summary>Explicit creation colours from image/host transfers; 0 uses the material sample at Origin. Independent of stains.</summary>
	public uint[] Made;
	public TileFragmentLook[] Fragments { get; private set; }
	public TileFragmentLook FragmentAt(int i) => Fragments?[i] ?? default;
	public void SetFragment(int i, TileFragmentLook fragment)
	{
		if (FragmentAt(i) == fragment) return;
		if (fragment.IsPresent) (Fragments ??= new TileFragmentLook[Area])[i] = fragment;
		else if (Fragments != null) Fragments[i] = default;
		RenderDirty = ProjectionDirty = true;
	}
	public uint MadeAt(int i) => Made?[i] ?? 0;
	public void SetMade(int i, uint colour)
	{
		if (MadeAt(i) == colour) return;
		if (colour != 0) (Made ??= new uint[Area])[i] = colour;
		else if (Made != null) Made[i] = 0;
		RenderDirty = ProjectionDirty = true;
	}
	/// <summary>
	/// The colour a cell shows where a stain changed it (<see cref="CellStains"/>), 0 = the colour it was made with; it moves
	/// with the cell. For an external solid's cell the host keeps the stain (<see cref="CellEventKind.Stain"/>). Allocated
	/// at the chunk's first stain.
	/// </summary>
	public uint[] Stain;

	// Per-cell damage field. Untouched pixels share their material's starting HP.
	internal int[] Damage => _damage;
	private int[] _damage;
	internal Electricity.CellStamp[] Charge;
	internal Electricity.CellStamp ChargeAt(int i) => Charge?[i];
	internal void SetCharge(int i, Electricity.CellStamp value)
	{
		var old = ChargeAt(i);
		if (ReferenceEquals(old, value)) return;
		int x = (CX << Bits) + (i & Mask), y = (CY << Bits) + (i >> Bits);
		if (old != null && old.X == x && old.Y == y) old.Placed = false;
		if (value != null) {
			if (Charge == null) Interlocked.CompareExchange(ref Charge, new Electricity.CellStamp[Area], null);
			value.Place(x, y);
		}
		if (Charge != null) Charge[i] = value;
	}
	internal int DamageAt(int i) => _damage?[i] ?? 0;
	internal void SetDamage(int i, int value)
	{
		if (_damage == null && value == 0) return;
		var values = _damage ?? Interlocked.CompareExchange(ref _damage, new int[Area], null) ?? _damage;
		values[i] = value;
	}

	public uint StainAt(int i) => Stain?[i] ?? 0;

	/// <summary>The stain colour a cell shows, 0 for none or for a crumbled block's look (<see cref="CellSkin"/>).</summary>
	public uint ColourStainAt(int i) => StainAt(i) is var s and not 0 && !CellSkin.Is(s) ? s : 0;

	public void SetStain(int i, uint colour)
	{
		if (StainAt(i) == colour)
			return;
		if (colour != 0)
			(Stain ??= new uint[Area])[i] = colour;
		else if (Stain != null)
			Stain[i] = 0;
		RenderDirty = ProjectionDirty = true;
	}
	private byte[] _flags;
	public byte[] Flags { get { if (_mat == null) EnsureCells(); return _flags; } }
	private ushort[] _stamp;
	public ushort[] Stamp { get { if (_mat == null) EnsureCells(); return _stamp; } }
	/// <summary>Row y, bit x: an external solid (tile) occupies the cell.</summary>
	public readonly ulong[] Solid = new ulong[Size];
	/// <summary>Row y, bit x: temporary body-wall bits currently stamped into <see cref="Solid"/>; incremental host
	/// solid writes clear overwritten pixels here so unstamping preserves newly written tiles while still clearing
	/// unrelated temporary body walls in the same chunk.</summary>
	private ulong[] _tempSolid;
	/// <summary>Material an external solid stands for (rock_static for stone...), 0 = unknown/inert.</summary>
	private ushort[] _solidMat;
	public ushort[] SolidMat => _solidMat ??= RentUshortArea();
	internal ushort[] RawSolidMat => _solidMat;
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal ushort SolidMatAt(int i) => _solidMat != null ? _solidMat[i] : (ushort)0;
	internal void ClearSolidMat() { if (_solidMat != null) Array.Clear(_solidMat); }
	/// <summary>
	/// Transient per-step L1-resident spatial bitmasks and value-type material table of rigid-body cells in this chunk
	/// (bound during CellWorld.Step). Value-type ulong[64] + ushort[4096] avoid GC write barriers and eliminate
	/// global dictionary lookups on air, tile, and rigid-contact reaction checks.
	/// </summary>
	internal ulong[] RigidMask;
	internal ulong[] RigidActiveMask;
	internal ushort[] RigidMat;
	internal bool HasRigidBound;
	internal bool HasActiveRigid;

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void MarkRigid(int lx, int ly, ushort material, bool active)
	{
		ulong bit = 1UL << lx;
		(RigidMask ??= new ulong[Size])[ly] |= bit;
		(RigidMat ??= new ushort[Area])[ly << Bits | lx] = material;
		// Pre-allocate RigidActiveMask single-threaded during BindRigidIndex so parallel worker passes
		// never race on array allocation if fire/chemistry activates a shared neighbor chunk.
		ulong[] activeMask = RigidActiveMask ??= new ulong[Size];
		if (active) {
			activeMask[ly] |= bit;
			HasActiveRigid = true;
		}
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void MarkRigidActive(int lx, int ly)
	{
		ulong[] mask = RigidActiveMask ?? (Interlocked.CompareExchange(ref RigidActiveMask, new ulong[Size], null) ?? RigidActiveMask);
		Interlocked.Or(ref mask[ly], 1UL << lx);
		Volatile.Write(ref HasActiveRigid, true);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal void ClearRigidBit(int lx, int ly)
	{
		ulong clear = ~(1UL << lx);
		if (RigidMask != null) RigidMask[ly] &= clear;
		if (RigidActiveMask is { } mask) Interlocked.And(ref mask[ly], clear);
	}

	internal void ClearRigid()
	{
		if (RigidMask != null)
			Array.Clear(RigidMask, 0, Size);
		if (Volatile.Read(ref HasActiveRigid) && RigidActiveMask != null)
			Array.Clear(RigidActiveMask, 0, Size);
		HasRigidBound = false;
		Volatile.Write(ref HasActiveRigid, false);
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal bool HasRigidAt(int lx, int ly)
	{
		ulong[] mask = RigidMask;
		return mask != null && (mask[ly] >> lx & 1UL) != 0;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal ushort RigidMaterialAt(int lx, int ly, int i)
	{
		ulong[] mask = RigidMask;
		return mask != null && (mask[ly] >> lx & 1UL) != 0 ? RigidMat[i] : (ushort)0;
	}
	// A tile bit marks recorded carriers whose native material can thaw in a hot biome.
	private readonly ulong[] _thawableCarriers = new ulong[TileCount / 64];
	internal bool HasThawableCarriers => (_thawableCarriers[0] | _thawableCarriers[1] | _thawableCarriers[2] | _thawableCarriers[3]) != 0;
	internal bool IsThawableCarrier(int lx, int ly)
	{
		int tile = BlockOf(lx, ly);
		return (_thawableCarriers[tile >> 6] >> (tile & 63) & 1) != 0;
	}

	internal void SetThawableCarrier(int lx, int ly, bool thawable)
	{
		int tile = BlockOf(lx, ly);
		ulong bit = 1UL << (tile & 63);
		ref ulong word = ref _thawableCarriers[tile >> 6];
		word = thawable ? word | bit : word & ~bit;
	}

	/// <summary>Frame each block (one Terraria tile) last changed: resting blocks settle into tiles / liquids.</summary>
	public readonly int[] BlockChanged = new int[TileCount];

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public static int BlockOf(int lx, int ly) => (ly >> WorldScale.TileBits) << TileSideBits | lx >> WorldScale.TileBits;

	/// <summary>
	/// Per block: the liquid material of the host liquid (Terraria's) in its tile, 0 none, and the cells that liquid fills
	/// (<see cref="HostLiquid.Occupied"/>, bit ly × side + lx). Cells of that liquid don't move into those: the host's liquid
	/// is there (in a full tile they overfilled a flooded cave for good, 2026-10-16; in a part-filled one a cell that came
	/// out wandered back in and out again). Kept by the world wherever the host's liquid changes.
	/// </summary>
	public readonly ushort[] HostMat = new ushort[TileCount];
	public readonly ulong[] HostCells = new ulong[TileCount];

	/// <summary>Whether any tile of the chunk holds the host's liquid.</summary>
	public bool HasHostLiquid()
	{
		foreach (ushort m in HostMat)
			if (m != 0)
				return true;
		return false;
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	internal bool HasHostLiquidOnRow(int ly)
	{
		int rowBase = (ly >> WorldScale.TileBits) << TileSideBits;
		ulong mask = 0;
		for (int tx = 0; tx < TilesPerSide; tx++)
			mask |= HostCells[rowBase + tx];
		return mask != 0;
	}

	/// <summary>The material of the host's liquid at cell (lx, ly) of this chunk, 0 where it has none.</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public ushort HostAt(int lx, int ly)
	{
		int b = BlockOf(lx, ly);
		return (HostCells[b] >> ((ly & WorldScale.TileMask) << WorldScale.TileBits | lx & WorldScale.TileMask) & 1) != 0 ? HostMat[b] : (ushort)0;
	}

	/// <summary>Is cell (lx, ly) of this chunk where the host's liquid of material <paramref name="m"/> sits?</summary>
	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
	public bool HostHolds(int lx, int ly, ushort m)
	{
		int b = BlockOf(lx, ly);
		return HostMat[b] == m && (HostCells[b] >> ((ly & WorldScale.TileMask) << WorldScale.TileBits | lx & WorldScale.TileMask) & 1) != 0;
	}

	/// <summary>Bit per block changed since the last liquid exchange (only kept while a liquid host is attached).</summary>
	public readonly long[] ChangedMask = new long[(TileCount + 63) / 64];
	// Workers mark wet blocks above gas. The host consumes these after all workers finish.
	internal readonly long[] GasContactMask = new long[(TileCount + 63) / 64];
	// Workers mark wet blocks contacted by denser displacing cells or cross-tile reactions that consume host liquid.
	internal readonly long[] HostWakeMask = new long[(TileCount + 63) / 64];
	private int _hostChanges;
	private int _blockChangedQueued;
	internal bool HasHostChanges => Volatile.Read(ref _hostChanges) != 0;
	// Clear before visiting the words: exchange itself may make new changes, including in a word already visited.
	internal void BeginHostExchange() => Volatile.Write(ref _hostChanges, 0);
	internal void ClearBlockChangedQueued() => Volatile.Write(ref _blockChangedQueued, 0);

	internal void NotifyBlockChanged()
	{
		if (CastWorld is { DisplayOnly: false } world && Interlocked.Exchange(ref _blockChangedQueued, 1) == 0)
			world.EnqueueBlockChanged(this);
	}

	internal void MarkBlock(int lx, int ly, int frame, bool track)
	{
		int b = BlockOf(lx, ly);
		BlockChanged[b] = frame;
		NotifyBlockChanged();
		if (track)
			RequestHostExchange(b);
	}

	internal void RequestGasContact(int lx, int ly)
	{
		int b = BlockOf(lx, ly);
		Interlocked.Or(ref GasContactMask[b >> 6], 1L << (b & 63));
		RequestHostExchange(b);
	}

	internal void RequestHostLift(int lx, int ly)
	{
		int b = BlockOf(lx, ly);
		Interlocked.Or(ref HostWakeMask[b >> 6], 1L << (b & 63));
		RequestHostExchange(b);
	}

	internal void RequestHostExchange(int b)
	{
		if ((ChangedMask[b >> 6] >> (b & 63) & 1) == 0) {
			Interlocked.Or(ref ChangedMask[b >> 6], 1L << (b & 63));
			if (Interlocked.Exchange(ref _hostChanges, 1) == 0)
				CastWorld?.EnqueueHostChanged(this);
		}
	}

	/// <summary>Bumped whenever this chunk's solids change (host tiles refreshed, solid matter made or gone): rigid-body
	/// terrain is rebuilt when it differs.</summary>
	public int SolidVersion;

	/// <summary>Bumped only when <see cref="Solid"/> is cleared and rebuilt for the whole chunk: temporary body-wall
	/// stampers compare this version so incremental tile refreshes never skip unstamping unrelated bodies.</summary>
	public int SolidRebuildVersion;

	/// <summary>Non-empty cells (exact between steps).</summary>
	private long[] _naturalBoxHeat;
	private System.Collections.Concurrent.ConcurrentDictionary<int, long> _naturalBurnouts;

	internal bool StageNaturalBurnout(int i, long id)
	{
		var scheduled = Volatile.Read(ref _naturalBurnouts);
		if (scheduled == null) {
			var fresh = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
			scheduled = Interlocked.CompareExchange(ref _naturalBurnouts, fresh, null) ?? fresh;
		}
		return scheduled.TryAdd(i, id);
	}

	internal void InvalidateNaturalBurnout(int i) => Volatile.Read(ref _naturalBurnouts)?.TryRemove(i, out _);

	internal bool AcceptNaturalBurnout(int i, long id) =>
		Volatile.Read(ref _naturalBurnouts)?.TryRemove(new KeyValuePair<int, long>(i, id)) == true;
	internal bool HasAnyNaturalBoxHeat => _naturalBoxHeat != null;
	internal bool HasNaturalBoxHeat(int i) => Volatile.Read(ref _naturalBoxHeat) is { } words &&
		(Interlocked.Read(ref words[i >> 6]) & (1L << (i & 63))) != 0;

	internal void SetNaturalBoxHeat(int i, bool on)
	{
		if (!on) InvalidateNaturalBurnout(i);
		SetNaturalBoxHeatOnly(i, on);
	}

	internal void SetNaturalBoxHeatOnly(int i, bool on)
	{
		long[] words = Volatile.Read(ref _naturalBoxHeat);
		if (words == null) {
			if (!on) return;
			var fresh = new long[Area / 64];
			words = Interlocked.CompareExchange(ref _naturalBoxHeat, fresh, null) ?? fresh;
		}
		int word = i >> 6;
		long bit = 1L << (i & 63);
		if (on) {
			if ((Volatile.Read(ref words[word]) & bit) == 0)
				Interlocked.Or(ref words[word], bit);
		}
		else if ((Volatile.Read(ref words[word]) & bit) != 0) {
			Interlocked.And(ref words[word], ~bit);
		}
	}

	private long[] _terminalBoxHeat;

	internal bool HasTerminalBoxHeat(int index) => Volatile.Read(ref _terminalBoxHeat) is { } words &&
		(Interlocked.Read(ref words[index >> 6]) & (1L << (index & 63))) != 0;

	internal void EnsureTerminalBoxHeat()
	{
		if (Volatile.Read(ref _terminalBoxHeat) == null)
			Interlocked.CompareExchange(ref _terminalBoxHeat, new long[Area / 64], null);
	}

	internal void SetTerminalBoxHeat(int index, bool on)
	{
		if (on) EnsureTerminalBoxHeat();
		if (Volatile.Read(ref _terminalBoxHeat) is not { } words) return;
		int word = index >> 6;
		long bit = 1L << (index & 63);
		if (on) {
			if ((Volatile.Read(ref words[word]) & bit) == 0)
				Interlocked.Or(ref words[word], bit);
		}
		else if ((Volatile.Read(ref words[word]) & bit) != 0) {
			Interlocked.And(ref words[word], ~bit);
		}
	}

	public int Population;

	/// <summary>
	/// Cells this chunk's update makes for the end of the frame (world coordinates): reaction outputs and a burning
	/// cell's own conversion that change a cell's kind, fill an empty spot or clear one, and burning's flames and
	/// smoke. The world writes them after every chunk has had the frame's update, in chunk order: over what is there
	/// when the entry replaces, else only into a spot still empty (Noita's queued write).
	/// </summary>
	internal readonly List<(int x, int y, ushort m, bool replaces, byte source, bool naturalHeat, ushort naturalExpected,
		long burnout, bool terminalHeat, long barrel, CellCastSource cast)> Deferred = new();
	/// <summary>
	/// Reaction blobs of this chunk's update (world coordinates), written after its <see cref="Deferred"/> cells, as Noita
	/// drains a worker's queues (cells made, then blobs).
	/// </summary>
	internal readonly List<CellBlob> Blobs = new();
	internal List<CellEvent> WorkerExplosions;
	internal List<CellEvent> WorkerSpawns;
	internal List<(int X, int Y, ushort From, ushort To, byte Origin, CellCastSource Sources)> FireConversions;
	internal System.Numerics.Vector3 ChemicalSound;
	internal System.Numerics.Vector3 GrainSound;
	internal System.Numerics.Vector3 LiquidFlowSound, LiquidDropletSound;
	internal int LiquidFlowSoundMoves;
	internal System.Numerics.Vector3 WoodFireSound, GasFireSound;
	/// <summary>Cells this chunk's update lifted out of the grid (merged falls), placed again after the passes.</summary>
	internal readonly List<LiftedCell> Lifted = new();
	private readonly ulong[] _poolValid = new ulong[(TileCount + 63) / 64];
	private readonly ushort[] _poolMaterial = new ushort[TileCount];
	private readonly byte[] _poolCount = new byte[TileCount];
	internal sealed class PoolClock { internal long Epoch; }
	private readonly PoolClock _poolClock;
	private long _poolEpoch;
	private bool _hasPoolCache;
	internal void InvalidatePool(int block) => _poolValid[block >> 6] &= ~(1UL << (block & 63));
	internal void InvalidatePools()
	{
		if (!_hasPoolCache) return;
		Array.Clear(_poolValid);
		_hasPoolCache = false;
	}
	internal bool EnsurePoolSummary(int block, out ushort material, out int count)
	{
		if (_poolClock != null && _poolEpoch != _poolClock.Epoch) {
			InvalidatePools(); _poolEpoch = _poolClock.Epoch;
		}
		if ((_poolValid[block >> 6] & 1UL << (block & 63)) == 0) {
			int bx = (block & TileSideMask) * WorldScale.NoitaPixelsPerTile, by = (block >> TileSideBits) * WorldScale.NoitaPixelsPerTile, n = 0; ushort mat = 0;
			for (int y = by; y < by + WorldScale.NoitaPixelsPerTile && n != 255; y++) {
				if ((Solid[y] >> bx & WorldScale.TileRowMask) != 0) { n = 255; break; }
				if (Population == 0) continue;
				for (int x = bx; x < bx + WorldScale.NoitaPixelsPerTile; x++) {
					ushort m = ReadMaterial(y << Bits | x); if (m == 0) continue;
					if (n > 0 && mat != m) { n = 255; break; }
					mat = m; n++;
				}
			}
			_poolMaterial[block] = mat; _poolCount[block] = (byte)n; _poolValid[block >> 6] |= 1UL << (block & 63);
			_hasPoolCache = true;
		}
		material = _poolMaterial[block];
		count = _poolCount[block];
		return count != 255;
	}

	internal bool TryPeekPoolSummary(int block, out ushort material, out int count)
	{
		if ((_poolClock != null && _poolEpoch != _poolClock.Epoch) ||
			(_poolValid[block >> 6] & 1UL << (block & 63)) == 0) {
			material = 0;
			count = 0;
			return false;
		}
		material = _poolMaterial[block];
		count = _poolCount[block];
		return true;
	}

	internal bool BlockHoldsOnly(int block, ushort own, out int count) =>
		EnsurePoolSummary(block, out ushort mat, out count) && (count == 0 || mat == own);

	// dirty rectangles: Cur is processed this frame, Next collects changes for the next one (inclusive bounds)
	internal int CurMinX, CurMinY, CurMaxX = -1, CurMaxY = -1;
	/// <summary>This step updates the whole chunk as a full frame (Noita's forced update; <see cref="CellWorld.Cameras"/>).</summary>
	internal bool ForcedFull;
	/// <summary>
	/// The next step updates this chunk's dirty cells as a full frame: a cell was made or cleared in it or a cell from it
	/// (Noita's forced AABBs, <see cref="CellWorld.MarkForced"/>). <see cref="CurFull"/> is this step's.
	/// </summary>
	internal bool NextFull, CurFull;
	/// <summary>
	/// Updates since its last full frame (Noita's worker): each update adds one and above 10 it is a full frame and
	/// starts again; a forced area (<see cref="CurFull"/>) also starts it again. It starts at a phase of its own (<see
	/// cref="StartPhase"/>), and a display copy takes the server's with each snapshot (<see cref="CellRect.Count"/>).
	/// </summary>
	internal byte Updates;
	/// <summary>
	/// The step this chunk last ran in (its updater's stamp) and what that run scanned (inclusive) and whether as a full
	/// frame: which cells were updated this frame (<see cref="CellUpdater"/>'s merges ask).
	/// </summary>
	internal ushort RanStamp;
	internal int ScanX0, ScanY0, ScanX1 = -1, ScanY1 = -1;
	internal bool ScanFull;
	internal int NextMinX = Size, NextMinY = Size, NextMaxX = -1, NextMaxY = -1;
	internal int RehomeMinX, RehomeMinY, RehomeMaxX = -1, RehomeMaxY;
	internal long RehomeScanGen;
	internal int RehomeMinSolidY;
	internal bool RehomeHasHost, RehomeHasOptional;
	internal readonly object DirtyLock = new();

	/// <summary>Frames since anything changed (chunks idle long enough and empty are freed).</summary>
	public int IdleFrames;

	/// <summary>Set whenever cells change; the renderer clears it after re-uploading.</summary>
	public volatile bool RenderDirty = true;
	/// <summary>Independent publication candidate; consumed only after the host's complete simulation step.</summary>
	public volatile bool ProjectionDirty = true;
	/// <summary>The worker schedule or random state changed without a required pixel change.</summary>
	public volatile bool PhaseDirty;
	internal uint? WorkerSeed;

	public CellChunk(int cx, int cy) : this(cx, cy, null) { }
	internal CellChunk(int cx, int cy, PoolClock poolClock, bool deferCells = false)
	{
		if (!deferCells) AllocateCells();
		Array.Fill(BlockChanged, -1);
		_poolClock = poolClock;
		CX = cx;
		CY = cy;
		Updates = StartPhase(cx, cy);
	}

	/// <summary>
	/// A new chunk's count of updates: Noita draws it at random (rand % 11 when a worker is set up); a hash of the chunk
	/// gives every copy of the world the same one.
	/// </summary>
	public static byte StartPhase(int cx, int cy) => (byte)(CellWorld.Hash(cx, cy, 0x11) % CellUpdater.FullEvery);

	public bool IsSolidAt(int lx, int ly) => (Solid[ly] >> lx & 1UL) != 0;

	internal bool IsTempSolidAt(int lx, int ly) => _tempSolid != null && (_tempSolid[ly] >> lx & 1UL) != 0;

	internal void StampTempSolid(int lx, int ly)
	{
		ulong bit = 1UL << lx;
		Solid[ly] |= bit;
		(_tempSolid ??= new ulong[Size])[ly] |= bit;
	}

	internal void UnstampTempSolid(int ly, ulong bits)
	{
		if (_tempSolid == null)
			return;
		ulong active = _tempSolid[ly] & bits;
		if (active == 0)
			return;
		Solid[ly] &= ~active;
		_tempSolid[ly] &= ~active;
	}

	internal void ClearTempSolids()
	{
		if (_tempSolid != null)
			Array.Clear(_tempSolid);
	}

	internal void SetHostSolid(int lx, int ly, bool solid, ushort material = 0)
	{
		if (!solid && IsTempSolidAt(lx, ly))
			return;
		SetSolid(lx, ly, solid, material);
	}

	public void SetSolid(int lx, int ly, bool solid, ushort material = 0)
	{
		InvalidatePool(BlockOf(lx, ly));
		int i = ly << Bits | lx;
		ulong bit = 1UL << lx;
		if (_tempSolid != null)
			_tempSolid[ly] &= ~bit;
		if (solid) {
			Solid[ly] |= bit;
			if (material != 0)
				(_solidMat ??= RentUshortArea())[i] = material;
			else if (_solidMat != null)
				_solidMat[i] = 0;
		}
		else {
			Solid[ly] &= ~bit;
			if (_solidMat != null)
				_solidMat[i] = 0;
		}
	}

	internal void MarkNext(int minX, int minY, int maxX, int maxY)
	{
		minX = Math.Max(0, minX);
		minY = Math.Max(0, minY);
		maxX = Math.Min(Mask, maxX);
		maxY = Math.Min(Mask, maxY);
		if (minX > maxX || minY > maxY)
			return;
		// Workers only extend the rectangle. Swap and SetPending replace it between completed passes.
		if (minX < NextMinX || minY < NextMinY || maxX > NextMaxX || maxY > NextMaxY) {
			lock (DirtyLock) {
				NextMinX = Math.Min(NextMinX, minX);
				NextMinY = Math.Min(NextMinY, minY);
				NextMaxX = Math.Max(NextMaxX, maxX);
				NextMaxY = Math.Max(NextMaxY, maxY);
			}
		}
		if (CastWorld != null && Volatile.Read(ref InPendingSwap) == 0 && Interlocked.Exchange(ref InPendingSwap, 1) == 0)
			CastWorld.EnqueuePendingSwap(this);
		if (!RenderDirty) RenderDirty = true;
		if (!ProjectionDirty) ProjectionDirty = true;
		InvalidatePools();
	}

	internal void ClearCurrent()
	{
		CurMinX = CurMinY = Size;
		CurMaxX = CurMaxY = -1;
		CurFull = false;
	}

	/// <summary>Moves Next into Cur; returns false when nothing needs updating.</summary>
	internal bool Swap()
	{
		CurMinX = NextMinX;
		CurMinY = NextMinY;
		CurMaxX = NextMaxX;
		CurMaxY = NextMaxY;
		NextMinX = NextMinY = Size;
		NextMaxX = NextMaxY = -1;
		CurFull = NextFull;
		NextFull = false;
		return CurMaxX >= CurMinX && CurMaxY >= CurMinY;
	}

	/// <summary>Work waiting for the next step (cells that moved or were disturbed): the chunk is not at rest.</summary>
	public bool HasNext => NextMaxX >= NextMinX && NextMaxY >= NextMinY;

	/// <summary>The cells the next step updates (inclusive; empty when MaxX &lt; MinX), replicated with the chunk's cells.</summary>
	public CellRect Pending => HasNext
		? new((byte)NextMinX, (byte)NextMinY, (byte)NextMaxX, (byte)NextMaxY, NextFull, Updates, WorkerSeed)
		: CellRect.None with { Count = Updates, WorkerSeed = WorkerSeed };

	/// <summary>Replaces the next step's cells (a display copy taking the server's chunk between steps).</summary>
	internal void SetPending(CellRect r)
	{
		lock (DirtyLock) {
			if (r.IsEmpty) {
				NextMinX = NextMinY = Size;
				NextMaxX = NextMaxY = -1;
			}
			else {
				NextMinX = r.MinX;
				NextMinY = r.MinY;
				NextMaxX = Math.Min(Mask, (int)r.MaxX);
				NextMaxY = Math.Min(Mask, (int)r.MaxY);
			}
			NextFull = r.Full && !r.IsEmpty;
			Updates = r.Count;
			WorkerSeed = r.WorkerSeed;
		}
		if (!r.IsEmpty && CastWorld != null && Interlocked.Exchange(ref InPendingSwap, 1) == 0)
			CastWorld.EnqueuePendingSwap(this);
	}

	public void WakeAll() => MarkNext(0, 0, Mask, Mask);

	internal bool HasAnyOptionalArrays =>
		_verticalSpeeds != null || _damage != null || Charge != null || Made != null || Fragments != null ||
		Stain != null || _groundDecorations != null || _naturalBurnouts != null || _naturalBoxHeat != null ||
		_terminalBoxHeat != null || _barrelMask != null || _castRows != null;

	internal LiftedCell LiftAt(int i, int x, int y, CellCastSource currentCast) =>
		LiftAt(i, x, y, currentCast, HasAnyOptionalArrays);

	internal LiftedCell LiftAt(int i, int x, int y, CellCastSource currentCast, bool chunkHasOptional)
	{
		if (_mat == null) EnsureCells();
		if (!chunkHasOptional && currentCast == null) {
			return new LiftedCell(x, y, _mat[i], _life[i], _born[i], _heat[i], _vx[i], _rest[i], _fall[i], _origin[i], _flags[i]);
		}
		var charge = Charge != null ? Charge[i] : null;
		bool natHeat = _naturalBoxHeat != null && (_naturalBoxHeat[i >> 6] & (1L << (i & 63))) != 0;
		bool termHeat = _terminalBoxHeat != null && (_terminalBoxHeat[i >> 6] & (1L << (i & 63))) != 0;
		var cast = _castRows != null ? CellCastSource.Join(CastAt(i), currentCast) : currentCast;
		return new LiftedCell(x, y, _mat[i], _life[i], _born[i], _heat[i], _vx[i], _rest[i], _fall[i], _origin[i], _flags[i],
			Stain != null ? Stain[i] : 0u,
			Shocked: charge?.Frame ?? 0,
			Made: Made != null ? Made[i] : 0u,
			Fragment: Fragments != null ? Fragments[i] : default,
			NaturalBoxHeat: natHeat,
			TerminalBoxHeat: termHeat,
			BarrelWater: BarrelGeneration(i) != 0,
			Damage: _damage != null ? _damage[i] : 0,
			Charge: charge,
			GroundSprite: _groundDecorations != null ? GroundSprite(i) : null) {
			CastSource = cast,
			VerticalSpeedBits = _verticalSpeeds != null ? _verticalSpeeds[i] : 0u,
		};
	}

	internal void PutLifted(int i, in LiftedCell cell, ushort stamp, bool hasCastTracking, bool wakeLiquid, bool chunkHasOptional)
	{
		if (_mat == null) EnsureCells();
		ushort before = _mat[i];
		_mat[i] = cell.Mat;
		_life[i] = cell.Life;
		_born[i] = cell.Born;
		_heat[i] = cell.Heat;
		_vx[i] = cell.Vx;
		_rest[i] = wakeLiquid && cell.Rest > 45 ? (byte)45 : cell.Rest;
		_fall[i] = cell.Fall;
		_origin[i] = cell.Origin;
		// the cell grid's placement clears the cell's persistent dirty byte.
		_flags[i] = (byte)(cell.Flags & ~SeaFlash);
		_stamp[i] = stamp;

		if (!chunkHasOptional && !hasCastTracking && !cell.HasOptionalState)
			return;
		if (cell.HasOptionalState)
			RehomeHasOptional = true;

		if (_verticalSpeeds != null || cell.VerticalSpeedBits != 0)
			SetVerticalSpeedBits(i, cell.VerticalSpeedBits);
		if (_damage != null || cell.Damage != 0)
			SetDamage(i, cell.Damage);
		if (Charge != null || cell.Charge != null)
			SetCharge(i, cell.Charge);
		if (Made != null || cell.Made != 0)
			SetMade(i, cell.Made);
		if (Fragments != null || cell.Fragment.IsPresent)
			SetFragment(i, cell.Fragment);
		if (Stain != null || cell.Stain != 0)
			SetStain(i, cell.Stain);
		if (_groundDecorations != null || cell.GroundSprite != null)
			SetGroundSprite(i, cell.GroundSprite?.AtCellOrigin());
		if (_naturalBurnouts != null)
			InvalidateNaturalBurnout(i);
		if (_naturalBoxHeat != null || cell.NaturalBoxHeat)
			SetNaturalBoxHeatOnly(i, cell.NaturalBoxHeat);
		if (_terminalBoxHeat != null || cell.TerminalBoxHeat)
			SetTerminalBoxHeat(i, cell.TerminalBoxHeat);
		if (_barrelMask != null || cell.BarrelWater)
			SetBarrelWater(i, cell.BarrelWater);

		if (hasCastTracking || _castRows != null || cell.CastSource != null || cell.DirectWrite != null) {
			SetMaterialCast(i, cell.CastSource == null ? null : CellCastSource.Join(cell.CastSource, CastAt(i)), before, cell.Mat);
			NotifyCast(i, cell.DirectWrite, carried: true);
		}
	}
}

/// <summary>
/// An inclusive rectangle of a chunk's cells; <see cref="None"/> is empty. <see cref="Full"/>: the step that updates them
/// is a full frame (<see cref="CellChunk.NextFull"/>).
/// </summary>
public readonly record struct CellRect(byte MinX, byte MinY, byte MaxX, byte MaxY, bool Full = false, byte Count = 0, uint? WorkerSeed = null)
{
	public static readonly CellRect None = new(CellChunk.Size, CellChunk.Size, 0, 0);
	public static readonly CellRect All = new(0, 0, CellChunk.Mask, CellChunk.Mask);
	public bool IsEmpty => MaxX < MinX || MaxY < MinY;
	public bool Valid => Count < CellUpdater.FullEvery &&
		(IsEmpty ? this with { Count = 0, WorkerSeed = null } == None : MaxX <= CellChunk.Mask && MaxY <= CellChunk.Mask);
}

/// <summary>A cell out of the grid with all its state, at the spot it left (world coordinates).</summary>
/// <param name="Shocked">The frame a walker last electrified the cell, when it waits for a place (Noita's cell; 0 never).</param>
internal readonly record struct LiftedCell(int X, int Y, ushort Mat, ushort Life, uint Born, sbyte Heat, float Vx, byte Rest, byte Fall, uint Origin, byte Flags,
	uint Stain = 0, int Shocked = 0, uint Made = 0, TileFragmentLook Fragment = default, bool NaturalBoxHeat = false, bool TerminalBoxHeat = false, bool BarrelWater = false, bool CarriedLiquid = false, int Damage = 0, Electricity.CellStamp Charge = null, bool EmitterCell = false, long PlacementDeadline = long.MaxValue, CellGroundSprite GroundSprite = null)
{
	public static LiftedCell Of(CellChunk c, int i, int x, int y) => c.LiftAt(i, x, y, CellCastOrigin.Current);

	internal CellCastSource CastSource { get; init; }
	internal CastStamp DirectWrite { get; init; }
	internal uint VerticalSpeedBits { get; init; }
	internal bool HasOptionalState =>
		(Stain | Made | VerticalSpeedBits | (uint)Damage) != 0 ||
		Fragment.IsPresent || NaturalBoxHeat || TerminalBoxHeat || BarrelWater ||
		Charge != null || GroundSprite != null || CastSource != null || DirectWrite != null;

	/// <summary>Writes the cell at index i of chunk c (counts and marks are the caller's).</summary>
	public void Put(CellChunk c, int i, ushort stamp)
	{
		bool hasCast = c.CastWorld is { } w && (w.CastPageWrite != null || w.CastDirectPageWrite != null);
		c.PutLifted(i, in this, stamp, hasCast, wakeLiquid: false, chunkHasOptional: c.HasAnyOptionalArrays);
		c.InvalidatePool(CellChunk.BlockOf(i & CellChunk.Mask, i >> CellChunk.Bits));
	}
}
