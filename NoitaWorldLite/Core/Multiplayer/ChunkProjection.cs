using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct ChunkKey(ushort X, ushort Y)
{
	public void Write(BinaryWriter w) { w.Write(X); w.Write(Y); }
	public static ChunkKey Read(BinaryReader r, int width, int height)
	{
		var k = new ChunkKey(r.ReadUInt16(), r.ReadUInt16());
		if (k.X * CellChunk.TilesPerSide >= width || k.Y * CellChunk.TilesPerSide >= height) throw new InvalidDataException("chunk outside world");
		return k;
	}
}

public readonly record struct ChunkRect(ushort X0, ushort Y0, ushort X1, ushort Y1)
{
	public int Count => (X1 - X0 + 1) * (Y1 - Y0 + 1);
	public bool Contains(ChunkKey k) => k.X >= X0 && k.X <= X1 && k.Y >= Y0 && k.Y <= Y1;
	public bool Covers(ChunkRect other) => X0 <= other.X0 && Y0 <= other.Y0 && X1 >= other.X1 && Y1 >= other.Y1;
	public IEnumerable<ChunkKey> Keys()
	{
		for (int y = Y0; y <= Y1; y++) for (int x = X0; x <= X1; x++) yield return new((ushort)x, (ushort)y);
	}
	public void AddKeysTo(HashSet<ChunkKey> destination)
	{
		for (int y = Y0; y <= Y1; y++)
			for (int x = X0; x <= X1; x++)
				destination.Add(new((ushort)x, (ushort)y));
	}
	public void AddKeysTo(List<ChunkKey> destination)
	{
		for (int y = Y0; y <= Y1; y++)
			for (int x = X0; x <= X1; x++)
				destination.Add(new((ushort)x, (ushort)y));
	}
	public bool AllIn<TValue>(IReadOnlyDictionary<ChunkKey, TValue> map)
	{
		for (int y = Y0; y <= Y1; y++)
			for (int x = X0; x <= X1; x++)
				if (!map.ContainsKey(new((ushort)x, (ushort)y)))
					return false;
		return true;
	}
	public void Validate(int width, int height)
	{
		if (X1 < X0 || Y1 < Y0 || X1 * CellChunk.TilesPerSide >= width || Y1 * CellChunk.TilesPerSide >= height || Count > 1536)
			throw new InvalidDataException("interest bounds");
	}
}

/// <summary>
/// The renderer's inputs and what a client's display simulation needs to step the cells as the server does: material,
/// flags (burning, stuck, loose), fire temperature, fall and rest counters, sideways speed and the material phase; a resting liquid's fall byte
/// carries its turns (<see cref="CellChunk.Wandered"/>). Ordinary liquids also carry their first-fall age.
/// Powders and slime keep their vertical speed and use that flag for their paused fall.
/// Empty cells carry zeros. Cells left from a crumbled
/// Terraria block carry its look (<see cref="CellSkin"/>); recorded material colours and stains retain their RGBA.
/// Creation colours, stains/skins and attached sprites are sparse planes after the cells.
/// </summary>
public sealed class MatterProjection
{
	private readonly ushort[] _mat;
	private readonly byte[] _flags, _fall, _rest, _liquidFallAges;
	private static readonly byte[] ZeroLiquidFallAges = new byte[CellChunk.Area];
	private static readonly float[] ZeroVx = new float[CellChunk.Area];
	private readonly uint[] _cellPhase;
	private readonly sbyte[] _heat;
	private readonly float[] _vx;
	private readonly uint[] _stain, _made;
	private readonly TileFragmentLook[] _fragments;
	internal uint[] VerticalSpeedPlane { private get; init; }
	internal ReadOnlySpan<uint> VerticalSpeeds => VerticalSpeedPlane;
	internal GroundSpriteSlot[] GroundSpriteSlots { private get; init; }
	internal ReadOnlySpan<GroundSpriteSlot> GroundSprites => GroundSpriteSlots;
	private bool HasGroundSprites => !GroundSprites.IsEmpty;
	internal bool HasExtras => HasColours || HasGroundSprites || VerticalSpeedPlane != null;
	internal const int MaxExtras = MaxColourBytes + MaxStainBytes + GroundSpriteCodec.MaxBytes;
	/// <summary>The flags a projection carries.</summary>
	public const byte FlagMask = byte.MaxValue;
	private const byte StateFlags = CellChunk.Burning | CellChunk.SeaFlash | CellChunk.Stuck | CellChunk.Loose | CellChunk.Wandered;
	/// <summary>The transient sea age (saturated at 21) uses three unused flag bits and two unused rest bits.</summary>
	/// <summary>Bytes per cell and per full cell plane, including material phase and first-fall age.</summary>
	public const int CellBytes = 15, FullBytes = CellChunk.Area * CellBytes;
	public ReadOnlySpan<ushort> Mat => _mat;
	public ReadOnlySpan<byte> Flags => _flags;
	public ReadOnlySpan<sbyte> Heat => _heat;
	public ReadOnlySpan<byte> Fall => _fall;
	public ReadOnlySpan<float> Vx => _vx ?? ZeroVx;
	public ReadOnlySpan<byte> Rest => _rest;
	/// <summary>Fire appearance age plus one, finite gas moves, or birth frames for materials with age gates.</summary>
	public ReadOnlySpan<uint> CellPhase => _cellPhase;
	/// <summary>Completed falling updates since birth, or 255 after the first fall has ended.</summary>
	public ReadOnlySpan<byte> LiquidFallAges => _liquidFallAges ?? ZeroLiquidFallAges;
	internal byte LiquidFallAgeAt(int i) => _liquidFallAges?[i] ?? 0;
	internal byte[] CopyLiquidFallAges() => _liquidFallAges?.ToArray();
	/// <summary>Frame-driven fire animation in a live capture; decoded copies do not own the server capture cache.</summary>
	public bool AgingFire { get; private init; }
	/// <summary>Recorded RGBA colours, stains and crumbled block skins; empty when none are present.</summary>
	public ReadOnlySpan<uint> Stain => _stain;
	public uint StainAt(int i) => _stain?[i] ?? 0;
	public ReadOnlySpan<uint> Made => _made;
	public uint MadeAt(int i) => _made?[i] ?? 0;
	public bool HasMade => _made != null;
	public ReadOnlySpan<TileFragmentLook> Fragments => _fragments;
	public TileFragmentLook FragmentAt(int i) => _fragments?[i] ?? default;
	public bool HasColours => HasMade || HasStain || _fragments != null;
	public bool HasStain => _stain != null;
	/// <summary>Maximum bytes for the stain list: count, then an index and value for each occupied cell.</summary>
	public const int MaxStainBytes = 2 + CellChunk.Area * 6, MaxColourBytes = MaxStainBytes * 2 + 2 + CellChunk.Area * 10;
	public bool Empty { get; }
	private ulong? _hash;
	/// <summary>FNV-1a over <see cref="Encode"/>'s bytes, taken from the arrays without making them (a capture's main cost).</summary>
	public ulong Hash => _hash ??= ComputeHash();
	private ulong ComputeHash()
	{
		const ulong prime = NoitaHashing.Fnv64Prime;
		const ulong airCell = unchecked(prime * prime * prime * prime * prime * prime * prime * prime *
			prime * prime * prime * prime * prime * prime * prime);
		ulong h = unchecked((NoitaHashing.Fnv64OffsetBasis ^ (Empty ? 0UL : 1UL)) * prime);
		if (!Empty) {
			var vx = Vx;
			for (int i = 0; i < CellChunk.Area; i++) {
				ushort m = _mat[i];
				// Air is canonical: the entire serialized cell is zero.
				if (m == 0) { h = unchecked(h * airCell); continue; }
				h = unchecked((h ^ (byte)m) * prime); h = unchecked((h ^ (byte)(m >> 8)) * prime); h = unchecked((h ^ _flags[i]) * prime);
				h = unchecked((h ^ (byte)_heat[i]) * prime); h = unchecked((h ^ _fall[i]) * prime);
				Bytes(BitConverter.SingleToUInt32Bits(vx[i]), sizeof(float));
				h = unchecked((h ^ _rest[i]) * prime);
				h = unchecked((h ^ (byte)_cellPhase[i]) * prime); h = unchecked((h ^ (byte)(_cellPhase[i] >> 8)) * prime);
				h = unchecked((h ^ (byte)(_cellPhase[i] >> 16)) * prime); h = unchecked((h ^ (byte)(_cellPhase[i] >> 24)) * prime);
				h = unchecked((h ^ LiquidFallAgeAt(i)) * prime);
			}
		}
		if (!Empty && HasExtras) {
			Plane(VerticalSpeedPlane); Plane(_made); Plane(_stain);
			if (_fragments != null) {
				int count = _fragments.Count(f => f.IsPresent);
				Bytes((ushort)count, 2);
				for (int i = 0; i < _fragments.Length; i++)
					if (_fragments[i].IsPresent) { Bytes((ushort)i, 2); Bytes(_fragments[i].Packed, 8); }
			}
			else if (HasGroundSprites) Bytes(0, 2);
			if (HasGroundSprites) h = Protocol.Hash(GroundSpriteCodec.EncodeSlots(GroundSprites), h);
		}
		void Bytes(ulong v, int n) { for (int k = 0; k < n; k++) h = unchecked((h ^ (byte)(v >> 8 * k)) * prime); }
		void Plane(uint[] values) {
			int count = 0;
			if (values != null) for (int i = 0; i < CellChunk.Area; i++) if (values[i] != 0) count++;
			Bytes((uint)count, 2);
			if (values != null) for (int i = 0; i < CellChunk.Area; i++)
				if (values[i] != 0) { Bytes((uint)i, 2); Bytes(values[i], 4); }
		}
		return h;
	}
	public static readonly MatterProjection Air = new(new ushort[CellChunk.Area], new byte[CellChunk.Area], new sbyte[CellChunk.Area]);

	/// <summary>The cells; an empty <paramref name="fall"/>, <paramref name="vx"/>, <paramref name="rest"/> or <paramref name="stain"/> means zeros.</summary>
	public MatterProjection(ReadOnlySpan<ushort> mat, ReadOnlySpan<byte> flags, ReadOnlySpan<sbyte> heat, ReadOnlySpan<byte> fall = default,
		ReadOnlySpan<float> vx = default, ReadOnlySpan<byte> rest = default, ReadOnlySpan<uint> stain = default, ReadOnlySpan<uint> cellPhase = default,
		ReadOnlySpan<uint> made = default, ReadOnlySpan<TileFragmentLook> fragments = default, ReadOnlySpan<byte> liquidFallAges = default)
	{
		if (mat.Length != CellChunk.Area || flags.Length != CellChunk.Area || heat.Length != CellChunk.Area || fall.Length is not (0 or CellChunk.Area) || vx.Length is not (0 or CellChunk.Area)
			|| rest.Length is not (0 or CellChunk.Area) || stain.Length is not (0 or CellChunk.Area) || cellPhase.Length is not (0 or CellChunk.Area) || made.Length is not (0 or CellChunk.Area) ||
			fragments.Length is not (0 or CellChunk.Area) || liquidFallAges.Length is not (0 or CellChunk.Area))
			throw new ArgumentException("matter size");
		_stain = CopyColours(stain, mat);
		_made = CopyColours(made, mat);
		_mat = mat.ToArray(); _flags = flags.ToArray(); _heat = heat.ToArray();
		_fall = fall.IsEmpty ? new byte[CellChunk.Area] : fall.ToArray();
		_rest = rest.IsEmpty ? new byte[CellChunk.Area] : rest.ToArray();
		_cellPhase = cellPhase.IsEmpty ? new uint[CellChunk.Area] : cellPhase.ToArray();
		Empty = true;
		for (int i = 0; i < CellChunk.Area; i++) {
			if (_mat[i] == 0) { _flags[i] = 0; _heat[i] = 0; _fall[i] = 0; _rest[i] = 0; _cellPhase[i] = 0; if (_stain != null) _stain[i] = 0; if (_made != null) _made[i] = 0; }
			else {
				Empty = false; _flags[i] &= (_flags[i] & CellChunk.SeaFlash) != 0 ? FlagMask : StateFlags;
				if (!vx.IsEmpty && vx[i] != 0) {
					if (!float.IsFinite(vx[i])) throw new ArgumentException("matter horizontal velocity", nameof(vx));
					(_vx ??= new float[CellChunk.Area])[i] = vx[i];
				}
				if (!liquidFallAges.IsEmpty && liquidFallAges[i] != 0)
					(_liquidFallAges ??= new byte[CellChunk.Area])[i] = liquidFallAges[i];
				if (!fragments.IsEmpty && fragments[i].IsPresent)
					(_fragments ??= new TileFragmentLook[CellChunk.Area])[i] = fragments[i];
			}
		}
	}

	private static uint[] CopyColours(ReadOnlySpan<uint> values, ReadOnlySpan<ushort> materials)
	{
		for (int i = 0; i < values.Length; i++)
			if (values[i] != 0 && materials[i] != 0) return values.ToArray();
		return null;
	}

	/// <summary>An occupied cell's recorded colour or skin, 0 for none.</summary>
	private static uint StainOf(CellChunk c, int i) => c.Mat[i] != 0 ? c.StainAt(i) : 0;

	/// <summary>The same cells without recorded colours or skins.</summary>
	public MatterProjection WithoutStain() => HasStain ? new(_mat, _flags, _heat, _fall, _vx, _rest, cellPhase: _cellPhase, made: _made, fragments: _fragments, liquidFallAges: _liquidFallAges) {
		AgingFire = AgingFire, GroundSpriteSlots = GroundSpriteSlots, VerticalSpeedPlane = VerticalSpeedPlane,
	} : this;

	/// <summary>Creation colours followed by current stains/skins; each plane has its own count and occupied indices.</summary>
	public void WriteColours(BinaryWriter w)
	{
		WritePlane(w, _made); WritePlane(w, _stain);
		if (_fragments != null) {
			w.Write((ushort)_fragments.Count(f => f.IsPresent));
			for (int i = 0; i < _fragments.Length; i++)
				if (_fragments[i].IsPresent) { w.Write((ushort)i); w.Write(_fragments[i].Packed); }
		}
	}

	internal void WriteExtras(BinaryWriter w)
	{
		WritePlane(w, VerticalSpeedPlane);
		WriteColours(w);
		if (!HasGroundSprites) return;
		if (_fragments == null) w.Write((ushort)0);
		GroundSpriteCodec.WriteSlots(w, GroundSprites);
	}
	private static void WritePlane(BinaryWriter w, uint[] values)
	{
		int n = 0;
		if (values != null) for (int i = 0; i < CellChunk.Area; i++) if (values[i] != 0) n++;
		w.Write((ushort)n);
		if (values != null) for (int i = 0; i < CellChunk.Area; i++)
			if (values[i] is var colour and not 0) { w.Write((ushort)i); w.Write(colour); }
	}

	/// <summary>Reads nonzero stains on occupied cells in strictly increasing index order.</summary>
	public static uint[] ReadStains(BinaryReader r, ReadOnlySpan<ushort> mat) => ReadPlane(r, mat, "stain");

	internal static uint[] ReadVerticalSpeeds(BinaryReader r, ReadOnlySpan<ushort> mat)
	{
		var result = ReadPlane(r, mat, "vertical speed");
		if (result != null)
			foreach (uint bits in result)
				if (bits != 0 && !CellChunk.ValidExplicitVerticalSpeed(bits)) throw new InvalidDataException("matter vertical speed");
		return result;
	}

	private static uint[] ReadPlane(BinaryReader r, ReadOnlySpan<ushort> mat, string name)
	{
		int n = r.ReadUInt16(), previous = -1;
		if (n > CellChunk.Area) throw new InvalidDataException($"{name} count");
		if (n == 0) return null;
		var stain = new uint[CellChunk.Area];
		for (int k = 0; k < n; k++) {
			int i = r.ReadUInt16(); uint s = r.ReadUInt32();
			if (i <= previous || i >= CellChunk.Area || mat[i] == 0 || s == 0) throw new InvalidDataException($"{name} value");
			stain[i] = s; previous = i;
		}
		return stain;
	}
	internal static TileFragmentLook[] ReadFragments(BinaryReader r, ReadOnlySpan<ushort> mat)
	{
		if (r.BaseStream.Position == r.BaseStream.Length) return null;
		int count = r.ReadUInt16(), previous = -1;
		if (count > CellChunk.Area || count == 0 && r.BaseStream.Position == r.BaseStream.Length)
			throw new InvalidDataException("fragment count");
		if (count == 0) return null;
		var fragments = new TileFragmentLook[CellChunk.Area];
		for (int k = 0; k < count; k++) {
			int i = r.ReadUInt16();
			var fragment = new TileFragmentLook(r.ReadUInt64());
			if (i <= previous || i >= CellChunk.Area || mat[i] == 0 || !fragment.IsPresent || !fragment.IsValid)
				throw new InvalidDataException("fragment value");
			fragments[previous = i] = fragment;
		}
		return fragments;
	}

	/// <summary>Same cells, every field.</summary>
	public bool SameCells(MatterProjection other) => Mat.SequenceEqual(other.Mat) && Flags.SequenceEqual(other.Flags) &&
		Heat.SequenceEqual(other.Heat) && Fall.SequenceEqual(other.Fall) && Vx.SequenceEqual(other.Vx) && Rest.SequenceEqual(other.Rest) && CellPhase.SequenceEqual(other.CellPhase) && LiquidFallAges.SequenceEqual(other.LiquidFallAges) &&
		HasStain == other.HasStain && Stain.SequenceEqual(other.Stain) && HasMade == other.HasMade && Made.SequenceEqual(other.Made) &&
		Fragments.SequenceEqual(other.Fragments) && GroundSprites.SequenceEqual(other.GroundSprites) && VerticalSpeeds.SequenceEqual(other.VerticalSpeeds);

	/// <summary>Does the projection carry this cell's turns in its fall byte (a resting liquid that has turned)?</summary>
	private static bool Turns(CellChunk c, int i, CellMaterialTable materials)
	{
		ushort m = c.Mat[i];
		return materials.Kind[m] == CellKind.Liquid && !materials.Slime[m] && c.Fall[i] == 0 && c.LiquidTurns(i) > 0;
	}

	/// <summary>A cell's flags as a projection carries them.</summary>
	private static byte FlagsOf(CellChunk c, int i, CellMaterialTable materials) =>
		(byte)(c.Flags[i] & (CellChunk.Burning | CellChunk.SeaFlash | CellChunk.Stuck | CellChunk.Loose) |
			(materials.KeepsPausedFall(c.Mat[i]) ? c.Flags[i] & CellChunk.FallPaused : Turns(c, i, materials) ? CellChunk.Wandered : 0) |
			((c.Flags[i] & CellChunk.SeaFlash) != 0 ? (c.FlashAge(i) & 7) << 5 : 0));
	private static byte RestOf(CellChunk c, int i) =>
		(byte)(c.Rest[i] | ((c.Flags[i] & CellChunk.SeaFlash) != 0 ? (c.FlashAge(i) >> 3) << 6 : 0));

	/// <summary>A cell's fall byte as a projection carries it.</summary>
	private static byte FallOf(CellChunk c, int i, CellMaterialTable materials) =>
		Turns(c, i, materials) ? c.LiquidTurns(i) : c.Fall[i];

	/// <summary>A chunk's cells as a projection carries them, as one number.</summary>
	private static uint CellPhaseOf(CellChunk c, int i, CellMaterialTable materials) =>
		materials.Kind[c.Mat[i]] switch {
			CellKind.Fire => CellFireColors.Phase(c.Frame, c.Born[i]),
			CellKind.Gas when materials.Lifetime[c.Mat[i]] > 0 => c.Life[i],
			_ when materials.UsesBirthFrame[c.Mat[i]] => c.Born[i],
			_ => 0,
		};

	private static byte LiquidFallAgeOf(CellChunk c, int i, CellMaterialTable materials) =>
		materials.Kind[c.Mat[i]] == CellKind.Liquid && !materials.Slime[c.Mat[i]] ? c.LiquidFallAge(i) : (byte)0;

	public static ulong Digest(CellChunk c, CellMaterialTable materials) => Digest(c, materials, out _);

	public static ulong Digest(CellChunk c, CellMaterialTable materials, out bool agingFire)
	{
		agingFire = false;
		ulong h = NoitaHashing.Fnv64OffsetBasis;
		for (int i = 0; i < CellChunk.Area; i++) {
			ushort m = c.Mat[i];
			if (m == 0) {
				h = unchecked(h * NoitaHashing.Fnv64Prime);
				continue;
			}
			uint phase = CellPhaseOf(c, i, materials);
			agingFire |= materials.Kind[m] == CellKind.Fire && phase is > 0 and <= CellFireColors.LastAge;
			h = NoitaHashing.Fnv1a64Step(h, (ulong)m | (ulong)FlagsOf(c, i, materials) << 16 | (ulong)FallOf(c, i, materials) << 24 | (ulong)(byte)c.Heat[i] << 32
				| (ulong)RestOf(c, i) << 40 | (ulong)LiquidFallAgeOf(c, i, materials) << 48);
			float vx = c.Vx[i];
			h = NoitaHashing.Fnv1a64Step(h, (ulong)phase | (ulong)(vx == 0 ? 0U : BitConverter.SingleToUInt32Bits(vx)) << 32);
			if (c.MadeAt(i) is var made and not 0)
				h = NoitaHashing.Fnv1a64Step(h, (ulong)made << 32 | 1);
			if (StainOf(c, i) is var s and not 0)
				h = NoitaHashing.Fnv1a64Step(h, s);
			if (c.FragmentAt(i) is { IsPresent: true } fragment)
				h = NoitaHashing.Fnv1a64Step(h, fragment.Packed);
		}
		h = DigestVerticalSpeeds(c.VerticalSpeeds, h);
		var sprites = c.CaptureGroundSprites();
		return sprites == null ? h : Protocol.Hash(GroundSpriteCodec.EncodeSlots(sprites), h);
	}

	/// <summary>The same number for these cells (<see cref="Digest(CellChunk, CellMaterialTable)"/>; air carries nothing).</summary>
	public ulong Digest()
	{
		ulong h = NoitaHashing.Fnv64OffsetBasis;
		var vx = Vx;
		for (int i = 0; i < CellChunk.Area; i++) {
			h = NoitaHashing.Fnv1a64Step(h, (ulong)_mat[i] | (ulong)_flags[i] << 16 | (ulong)_fall[i] << 24 | (ulong)(byte)_heat[i] << 32
				| (ulong)_rest[i] << 40 | (ulong)LiquidFallAgeAt(i) << 48);
			if (_mat[i] != 0) h = NoitaHashing.Fnv1a64Step(h, (ulong)_cellPhase[i] | (ulong)BitConverter.SingleToUInt32Bits(vx[i]) << 32);
			if (MadeAt(i) is var made and not 0)
				h = NoitaHashing.Fnv1a64Step(h, (ulong)made << 32 | 1);
			if (StainAt(i) is var s and not 0)
				h = NoitaHashing.Fnv1a64Step(h, s);
			if (FragmentAt(i) is { IsPresent: true } fragment)
				h = NoitaHashing.Fnv1a64Step(h, fragment.Packed);
		}
		h = DigestVerticalSpeeds(VerticalSpeeds, h);
		return HasGroundSprites ? Protocol.Hash(GroundSpriteCodec.EncodeSlots(GroundSprites), h) : h;
	}

	private static ulong DigestVerticalSpeeds(ReadOnlySpan<uint> speeds, ulong hash)
	{
		for (int i = 0; i < speeds.Length; i++)
			if (speeds[i] is var bits and not 0)
				hash = NoitaHashing.Fnv1a64Step(hash, (ulong)i << 32 | bits);
		return hash;
	}

	public static MatterProjection Of(CellChunk c, CellMaterialTable materials) => new(c, materials);

	// Own the arrays produced here. The public constructor must copy caller-owned arrays;
	// a live capture can canonicalize directly into its final immutable storage.
	private MatterProjection(CellChunk c, CellMaterialTable materials)
	{
		GroundSpriteSlots = c.CaptureGroundSprites();
		if (c.VerticalSpeeds is { } speeds) VerticalSpeedPlane = CopyColours(speeds, c.Mat);
		_mat = new ushort[CellChunk.Area]; _flags = new byte[CellChunk.Area];
		_heat = new sbyte[CellChunk.Area]; _fall = new byte[CellChunk.Area];
		_rest = new byte[CellChunk.Area]; _cellPhase = new uint[CellChunk.Area];
		Empty = true;
		for (int i = 0; i < CellChunk.Area; i++)
			if (c.Mat[i] != 0) {
				Empty = false;
				_mat[i] = c.Mat[i]; _heat[i] = c.Heat[i];
				float vx = c.Vx[i];
				if (vx != 0) (_vx ??= new float[CellChunk.Area])[i] = vx;
				_flags[i] = FlagsOf(c, i, materials);
				_fall[i] = FallOf(c, i, materials);
				_rest[i] = RestOf(c, i);
				_cellPhase[i] = CellPhaseOf(c, i, materials);
				byte firstFall = LiquidFallAgeOf(c, i, materials);
				if (firstFall != 0)
					(_liquidFallAges ??= new byte[CellChunk.Area])[i] = firstFall;
				AgingFire |= materials.Kind[c.Mat[i]] == CellKind.Fire && _cellPhase[i] is > 0 and <= CellFireColors.LastAge;
				if (c.MadeAt(i) is var made and not 0)
					(_made ??= new uint[CellChunk.Area])[i] = made;
				if (StainOf(c, i) is var s and not 0)
					(_stain ??= new uint[CellChunk.Area])[i] = s;
				if (c.FragmentAt(i) is { IsPresent: true } fragment)
					(_fragments ??= new TileFragmentLook[CellChunk.Area])[i] = fragment;
			}
	}
	public byte[] Encode()
	{
		using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
		w.Write(!Empty);
		if (!Empty) {
			var vx = Vx;
			for (int i = 0; i < CellChunk.Area; i++) { w.Write(_mat[i]); w.Write(_flags[i]); w.Write(_heat[i]); w.Write(_fall[i]); w.Write(vx[i]); w.Write(_rest[i]); w.Write(_cellPhase[i]); w.Write(LiquidFallAgeAt(i)); }
			if (HasExtras) WriteExtras(w);
		}
		return ms.ToArray();
	}
	public static MatterProjection Decode(BinaryReader r, int materials)
	{
		byte full = r.ReadByte();
		if (full == 0) return Air;
		long left = r.BaseStream.Length - r.BaseStream.Position;
		if (full != 1 || left < FullBytes || left > FullBytes + MaxExtras) throw new InvalidDataException("matter length");
		var m = new ushort[CellChunk.Area]; var f = new byte[CellChunk.Area]; var heat = new sbyte[CellChunk.Area]; var fall = new byte[CellChunk.Area];
		float[] vx = null;
		var rest = new byte[CellChunk.Area]; var cellPhase = new uint[CellChunk.Area];
		byte[] liquidFallAges = null;
		for (int i = 0; i < CellChunk.Area; i++) {
			m[i] = r.ReadUInt16(); f[i] = r.ReadByte(); heat[i] = r.ReadSByte(); fall[i] = r.ReadByte();
			float drift = r.ReadSingle(); rest[i] = r.ReadByte(); cellPhase[i] = r.ReadUInt32();
			byte firstFall = r.ReadByte();
			if (!Valid(m[i], f[i], heat[i], fall[i], drift, rest[i], cellPhase[i], firstFall, materials)) throw new InvalidDataException("matter value");
			if (drift != 0) (vx ??= new float[CellChunk.Area])[i] = drift;
			if (firstFall != 0) (liquidFallAges ??= new byte[CellChunk.Area])[i] = firstFall;
		}
		uint[] made = null, stain = null, vertical = null;
		if (r.BaseStream.Position < r.BaseStream.Length) {
			vertical = ReadVerticalSpeeds(r, m); made = ReadStains(r, m); stain = ReadStains(r, m);
		}
		var fragments = ReadFragments(r, m);
		var sprites = GroundSpriteCodec.ReadSlots(r, m);
		if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("matter length");
		return new(m, f, heat, fall, vx, rest, stain, cellPhase, made, fragments, liquidFallAges) { GroundSpriteSlots = sprites, VerticalSpeedPlane = vertical };
	}

	/// <summary>One cell as the wire may carry it.</summary>
	internal static bool Valid(ushort mat, byte flags, sbyte heat, byte fall, float vx, byte rest, uint cellPhase, byte firstFall, int materials) =>
		mat < materials && float.IsFinite(vx) &&
		((flags & CellChunk.SeaFlash) != 0 ? (rest & 63) <= CellUpdater.RestCap && CellChunk.ProjectedFlashAge(flags, rest) <= 21 : (flags & ~StateFlags) == 0) &&
		(mat != 0 || flags == 0 && heat == 0 && fall == 0 && vx == 0 && rest == 0 && cellPhase == 0 && firstFall == 0);
}

public readonly record struct TileProjection(ushort Material, ulong Pixels, byte Biome, bool Bitten, ulong Bite,
	ushort Tile, ushort Wall, byte Shape, byte Liquid, byte LiquidKind, byte TilePaint, byte WallPaint, ulong Native = 0)
{
	public const int NativeWaterApertureShift = 42;
	public const ulong NativeWaterBankFrame = 1UL << 58;
	public const int NativeWaterFrameVariationShift = 59;
	public ushort NativeWaterAperture => (ushort)(Native >> NativeWaterApertureShift);
	public int NativeWaterFrameVariation => (int)(Native >> NativeWaterFrameVariationShift & 3);
	public bool SameGround(TileProjection other) => (this with { Liquid = other.Liquid, LiquidKind = other.LiquidKind }) == other;
}

/// <summary>A matter chunk's host tiles, including optional resolved RGBA. No pixel credit or simulation state.</summary>
public sealed class TerrainProjection
{
	private readonly TileProjection[] _tiles;
	private readonly Dictionary<int, uint[]> _visual;
	private readonly Dictionary<int, TileFragmentLook[]> _fragments;
	private ulong? _hash;
	public ulong Hash => _hash ??= ComputeHash();
	private ulong ComputeHash()
	{
		ulong hash = NoitaHashing.Fnv64OffsetBasis;
		static void Add(ref ulong h, ulong value, int bytes)
		{
			for (int b = 0; b < bytes; b++, value >>= 8)
				h = NoitaHashing.Fnv1a64Step(h, (byte)value);
		}
		for (int i = 0; i < _tiles.Length; i++) {
			var t = _tiles[i];
			Add(ref hash, t.Material, 2); Add(ref hash, t.Pixels, MaskBytes);
			Add(ref hash, t.Biome, 1); Add(ref hash, t.Bitten ? 1UL : 0, 1); Add(ref hash, t.Bite, MaskBytes);
			Add(ref hash, t.Tile, 2); Add(ref hash, t.Wall, 2); Add(ref hash, t.Shape, 1);
			Add(ref hash, t.Liquid, 1); Add(ref hash, t.LiquidKind, 1); Add(ref hash, t.TilePaint, 1);
			Add(ref hash, t.WallPaint, 1); Add(ref hash, t.Native, 8);
			bool visual = _visual.TryGetValue(i, out var rgba);
			bool fragments = _fragments.TryGetValue(i, out var looks);
			Add(ref hash, (visual ? 1UL : 0) | (fragments ? 2UL : 0), 1);
			if (visual) foreach (uint colour in rgba) Add(ref hash, colour, 4);
			if (fragments) foreach (var look in looks) Add(ref hash, look.Packed, 8);
		}
		return hash;
	}
	/// <summary>Bytes of a tile's per-pixel masks (ground pixels, bite): one bit per Noita pixel of the tile.</summary>
	internal const int MaskBytes = (WorldScale.TileArea + 7) / 8;
	/// <summary>Encoded bytes per tile without its resolved RGBA, and of the RGBA.</summary>
	internal const int TileBytes = 22 + 2 * MaskBytes, VisualBytes = WorldScale.TileArea * 4, FragmentBytes = WorldScale.TileArea * 8;
	/// <summary>The largest encoded terrain: every tile with both RGBA and source descriptors.</summary>
	public const int MaxBytes = CellChunk.TileCount * (TileBytes + VisualBytes + FragmentBytes);
	public int ByteSize => CellChunk.TileCount * TileBytes + _visual.Count * VisualBytes + _fragments.Count * FragmentBytes;
	public TileProjection this[int i] => _tiles[i];
	public ReadOnlySpan<uint> Visual(int i) => _visual.TryGetValue(i, out var v) ? v : ReadOnlySpan<uint>.Empty;
	public ReadOnlySpan<TileFragmentLook> Fragments(int i) => _fragments.GetValueOrDefault(i);
	internal int TileSize(int i) => TileBytes + (_visual.ContainsKey(i) ? VisualBytes : 0) + (_fragments.ContainsKey(i) ? FragmentBytes : 0);
	internal bool Equal(int i, TerrainProjection other, int j) => _tiles[i] == other[j] && Visual(i).SequenceEqual(other.Visual(j)) && Fragments(i).SequenceEqual(other.Fragments(j));
	public TerrainProjection(ReadOnlySpan<TileProjection> tiles, Dictionary<int, uint[]> visual, Dictionary<int, TileFragmentLook[]> fragments = null)
	{
		if (tiles.Length != CellChunk.TileCount || visual.Any(v => v.Key is < 0 or >= CellChunk.TileCount || v.Value.Length != WorldScale.TileArea)) throw new ArgumentException("terrain size");
		foreach (var t in tiles)
			if ((t.Pixels & ~WorldScale.FullTileMask) != 0 || (t.Bite & ~WorldScale.FullTileMask) != 0) throw new ArgumentException("terrain mask");
		_tiles = tiles.ToArray(); _visual = visual.ToDictionary(p => p.Key, p => (uint[])p.Value.Clone());
		if (fragments?.Any(v => v.Key is < 0 or >= CellChunk.TileCount || v.Value.Length != WorldScale.TileArea || v.Value.Any(f => !f.IsValid)) == true)
			throw new ArgumentException("terrain fragments");
		_fragments = fragments?.ToDictionary(p => p.Key, p => (TileFragmentLook[])p.Value.Clone()) ?? new();
	}
	public byte[] Encode()
	{
		using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
		for (int i = 0; i < CellChunk.TileCount; i++) WriteTile(w, i);
		return ms.ToArray();
	}
	internal void WriteTile(BinaryWriter w, int i)
	{
		var t = _tiles[i];
		w.Write(t.Material); WriteMask(w, t.Pixels); w.Write(t.Biome); w.Write(t.Bitten); WriteMask(w, t.Bite);
		w.Write(t.Tile); w.Write(t.Wall); w.Write(t.Shape); w.Write(t.Liquid); w.Write(t.LiquidKind);
		w.Write(t.TilePaint); w.Write(t.WallPaint); w.Write(t.Native);
		bool visual = _visual.TryGetValue(i, out var v), fragments = _fragments.TryGetValue(i, out var looks);
		w.Write((byte)((visual ? 1 : 0) | (fragments ? 2 : 0)));
		if (visual) foreach (uint rgba in v) w.Write(rgba);
		if (fragments) foreach (var look in looks) w.Write(look.Packed);
	}
	internal static (TileProjection Tile, uint[] Visual, TileFragmentLook[] Fragments) ReadTile(BinaryReader r, int materials, int biomes, int tiles, int walls)
	{
		ushort mat = r.ReadUInt16(); ulong px = ReadMask(r); byte biome = r.ReadByte(), bitten = r.ReadByte(); ulong bite = ReadMask(r);
		ushort tile = r.ReadUInt16(), wall = r.ReadUInt16(); byte shape = r.ReadByte(), liquid = r.ReadByte(), kind = r.ReadByte();
		byte paint = r.ReadByte(), wallPaint = r.ReadByte(); ulong native = r.ReadUInt64(); byte hasVisual = r.ReadByte();
		if (mat >= materials || biome >= biomes || bitten > 1 || hasVisual > 3 || tile != ushort.MaxValue && tile >= tiles ||
			wall >= walls || shape > 5 || kind > 3 || paint > 31 || wallPaint > 31 || bitten == 0 && bite != 0 ||
			(native >> TileProjection.NativeWaterFrameVariationShift) is var variation &&
				(variation > 2 || variation != 0 && (native & TileProjection.NativeWaterBankFrame) == 0) ||
			(native & TileProjection.NativeWaterBankFrame) != 0 && (tile == ushort.MaxValue || bitten != 0 ||
				(short)native < 0 || (short)(native >> 16) < 0 || (native & (1UL << 37)) != 0) ||
			(ushort)(native >> TileProjection.NativeWaterApertureShift) is var opening && opening != 0 &&
				(tile == ushort.MaxValue || bitten != 0 || opening == PixelMasks.Shape(shape) ||
					(opening & ~PixelMasks.Shape(shape)) != 0 || (native & (1UL << 37)) != 0) ||
			(px & ~WorldScale.FullTileMask) != 0 || (bite & ~WorldScale.FullTileMask) != 0)
			throw new InvalidDataException("terrain value");
		uint[] visual = null;
		if ((hasVisual & 1) != 0) { visual = new uint[WorldScale.TileArea]; for (int j = 0; j < WorldScale.TileArea; j++) visual[j] = r.ReadUInt32(); }
		TileFragmentLook[] fragments = null;
		if ((hasVisual & 2) != 0) {
			fragments = new TileFragmentLook[WorldScale.TileArea];
			for (int i = 0; i < fragments.Length; i++) {
				var fragment = new TileFragmentLook(r.ReadUInt64());
				if (!fragment.IsValid || fragment.IsPresent && fragment.TileType >= tiles) throw new InvalidDataException("terrain fragment");
				fragments[i] = fragment;
			}
		}
		return (new(mat, px, biome, bitten == 1, bite, tile, wall, shape, liquid, kind, paint, wallPaint, native), visual, fragments);
	}
	private static void WriteMask(BinaryWriter w, ulong mask)
	{
		for (int b = 0; b < MaskBytes; b++) w.Write((byte)(mask >> 8 * b));
	}
	private static ulong ReadMask(BinaryReader r)
	{
		ulong mask = 0;
		for (int b = 0; b < MaskBytes; b++) mask |= (ulong)r.ReadByte() << 8 * b;
		return mask;
	}
	public static TerrainProjection Decode(BinaryReader r, int materials, int biomes, int tiles, int walls)
	{
		var data = new TileProjection[CellChunk.TileCount]; var visual = new Dictionary<int, uint[]>();
		var fragments = new Dictionary<int, TileFragmentLook[]>();
		for (int i = 0; i < CellChunk.TileCount; i++) {
			var value = ReadTile(r, materials, biomes, tiles, walls); data[i] = value.Tile;
			if (value.Visual != null) visual[i] = value.Visual;
			if (value.Fragments != null) fragments[i] = value.Fragments;
		}
		return new(data, visual, fragments);
	}
}

public sealed class ChunkProjection(MatterProjection matter, TerrainProjection terrain, uint revision = 0, long capturedAt = 0, uint interactiveRevision = 0,
	long frame = 0, CellRect pending = default, uint groundRevision = 0)
{
	public MatterProjection Matter { get; } = matter;
	/// <summary>The server's matter frame the cells are from, and the cells its next step updates (a client's display copy steps from here).</summary>
	public long Frame { get; } = frame;
	public CellRect Pending { get; } = pending;
	/// <summary>Immutable frame membership; each observer retains its own unfinished delivery.</summary>
	public MatterCaptureGroup CaptureGroup { get; init; }
	public TerrainProjection Terrain { get; } = terrain;
	public uint Revision { get; } = revision;
	public long CapturedAt { get; } = capturedAt;
	/// <summary>Last matter or ground change; subsequent host liquid levels retain its priority until each peer applies it.</summary>
	public uint InteractiveRevision { get; } = interactiveRevision;
	/// <summary>Server scheduling stamp for a changed foreground tile, excluding liquid and visual-only updates.</summary>
	public uint GroundRevision { get; } = groundRevision;
	public bool NeedsGroundUpdate(ChunkProjection baseline) => baseline != null && GroundRevision > baseline.Revision;
	public bool NeedsInteractiveUpdate(ChunkProjection baseline) => baseline == null || InteractiveRevision > baseline.Revision;
	public int ByteSize => (Matter.Empty ? 0 : MatterProjection.FullBytes) + Terrain.ByteSize +
		Matter.GroundSprites.Length * GroundSpriteCodec.MaxSlotBytes + Matter.VerticalSpeeds.Length * sizeof(uint);
	private ulong? _hash;
	public ulong Hash => _hash ??= unchecked((Matter.Hash ^ Terrain.Hash) * NoitaHashing.Fnv64Prime);
}

/// <summary>A complete batch is validated before any renderer can see it. Re-entry always needs a full baseline.</summary>
public sealed class ReplicaWorld(int width, int height)
{
	private Dictionary<ChunkKey, ChunkProjection> _chunks = new();
	private readonly Dictionary<ChunkKey, MatterProjection> _matter = new();
	private readonly Dictionary<ChunkKey, TerrainProjection> _terrain = new();
	private uint _pending;
	private int _expectedMatter, _expectedTerrain;
	private ChunkRect _rect;
	private bool _partial;
	private readonly Dictionary<ChunkKey, (uint Revision, long At)> _versions = new();
	private readonly Dictionary<ChunkKey, (long Frame, CellRect Pending)> _phases = new();
	public bool NeedsRecovery { get; private set; }
	public IReadOnlyCollection<ChunkKey> Changed { get; private set; } = Array.Empty<ChunkKey>();
	public IReadOnlyCollection<ChunkKey> TerrainChanged { get; private set; } = Array.Empty<ChunkKey>();
	public IReadOnlyCollection<ChunkKey> Forgotten { get; private set; } = Array.Empty<ChunkKey>();
	public uint Revision { get; private set; }
	public ulong Hash { get; private set; }
	public IReadOnlyDictionary<ChunkKey, ChunkProjection> Chunks => _chunks;
	public ChunkProjection Get(ChunkKey k) => _chunks.GetValueOrDefault(k);
	public void InvalidateBaseline(ChunkKey key)
	{
		if (_chunks.TryGetValue(key, out var c)) _chunks[key] = new(c.Matter, c.Terrain, 0, c.CapturedAt);
	}
	public void DropBaseline() { _chunks.Clear(); Hash = Digest(_chunks); }
	public void Begin(uint revision, ChunkRect rect, int matter, int terrain, bool partial = false)
	{
		rect.Validate(width, height);
		if (_pending != 0 || revision != Protocol.Next(Revision) || matter < 0 || terrain < 0 || matter > rect.Count || terrain > rect.Count)
			throw new InvalidDataException("batch begin");
		_pending = revision; _rect = rect; _expectedMatter = matter; _expectedTerrain = terrain; _partial = partial; NeedsRecovery = false;
	}
	public bool Baseline(uint batch, ChunkKey key, uint baseline, uint revision, long at)
	{
		Check(batch, key);
		if (revision == 0 || baseline != 0 && revision <= baseline) throw new InvalidDataException("chunk revision");
		if (_versions.TryGetValue(key, out var version) && version != (revision, at)) throw new InvalidDataException("layer revision mismatch");
		_versions[key] = (revision, at);
		if (baseline != 0 && Get(key)?.Revision != baseline) NeedsRecovery = true;
		return !NeedsRecovery;
	}
	public void Abort(uint revision)
	{
		if (_pending != revision) throw new InvalidDataException("abort revision");
		Revision = revision; _pending = 0; _matter.Clear(); _terrain.Clear(); _versions.Clear(); _phases.Clear(); NeedsRecovery = false;
	}
	public void Matter(uint revision, ChunkKey key, MatterProjection value, long frame = 0, CellRect pending = default)
	{
		Check(revision, key);
		if (_matter.Count >= _expectedMatter || !_matter.TryAdd(key, value)) throw new InvalidDataException("duplicate matter");
		_phases[key] = (frame, pending);
	}
	public void Terrain(uint revision, ChunkKey key, TerrainProjection value)
	{
		Check(revision, key);
		if (_terrain.Count >= _expectedTerrain || !_terrain.TryAdd(key, value)) throw new InvalidDataException("duplicate terrain");
	}
	private void Check(uint revision, ChunkKey key)
	{
		if (_pending == 0 || _pending != revision || !_rect.Contains(key)) throw new InvalidDataException("batch identity");
	}
	public void Commit(uint revision, ulong hash)
	{
		if (_pending == 0 || revision != _pending || _matter.Count != _expectedMatter || _terrain.Count != _expectedTerrain)
			throw new InvalidDataException("incomplete batch");
		var next = new Dictionary<ChunkKey, ChunkProjection>();
		foreach (var key in _partial ? _chunks.Keys.Concat(_matter.Keys).Distinct().Where(_rect.Contains) : _rect.Keys()) {
			var m = _matter.GetValueOrDefault(key) ?? Get(key)?.Matter;
			var t = _terrain.GetValueOrDefault(key) ?? Get(key)?.Terrain;
			if (m == null || t == null) throw new InvalidDataException("missing baseline");
			var version = _versions.GetValueOrDefault(key, (Revision: Get(key)?.Revision ?? 0, At: Get(key)?.CapturedAt ?? 0));
			var old = Get(key);
			var phase = _phases.GetValueOrDefault(key, (Frame: old?.Frame ?? 0, Pending: old?.Pending ?? default));
			next[key] = old != null && ReferenceEquals(m, old.Matter) && ReferenceEquals(t, old.Terrain) &&
				version.Revision == old.Revision && phase == (old.Frame, old.Pending)
				? old : new(m, t, version.Revision, version.At, frame: phase.Frame, pending: phase.Pending);
		}
		if (Digest(next) != hash) throw new InvalidDataException("projection hash");
		Changed = _matter.Keys.Concat(_terrain.Keys).Distinct().ToArray(); Forgotten = _chunks.Keys.Where(k => !next.ContainsKey(k)).ToArray();
		TerrainChanged = _terrain.Where(p => Get(p.Key)?.Terrain != p.Value).Select(p => p.Key).ToArray();
		_chunks = next; Revision = revision; Hash = hash; _pending = 0; _matter.Clear(); _terrain.Clear(); _versions.Clear(); _phases.Clear();
	}
	[ThreadStatic] private static List<(ChunkKey Key, ulong Hash)> _digestScratch;
	private static readonly Comparison<(ChunkKey Key, ulong Hash)> DigestOrder = static (a, b) =>
	{
		int cmp = a.Key.Y.CompareTo(b.Key.Y);
		return cmp != 0 ? cmp : a.Key.X.CompareTo(b.Key.X);
	};
	public static ulong Digest(IReadOnlyDictionary<ChunkKey, ChunkProjection> chunks)
	{
		if (chunks.Count == 0)
			return Protocol.Hash(ReadOnlySpan<byte>.Empty);
		var list = _digestScratch ??= new List<(ChunkKey Key, ulong Hash)>(256);
		list.Clear();
		foreach (var p in chunks)
			list.Add((p.Key, p.Value.Hash));
		list.Sort(DigestOrder);
		ulong hash = NoitaHashing.Fnv64OffsetBasis;
		Span<byte> entry = stackalloc byte[12];
		for (int i = 0; i < list.Count; i++) {
			var (key, chunkHash) = list[i];
			BinaryPrimitives.WriteUInt16LittleEndian(entry, key.X);
			BinaryPrimitives.WriteUInt16LittleEndian(entry.Slice(2, 2), key.Y);
			BinaryPrimitives.WriteUInt64LittleEndian(entry.Slice(4, 8), chunkHash);
			hash = Protocol.Hash(entry, hash);
		}
		list.Clear();
		return hash;
	}
}
