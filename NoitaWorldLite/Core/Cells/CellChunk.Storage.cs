using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;

namespace NoitaWorld.Core.Cells;

public sealed partial class CellChunk
{
	private volatile byte[] _packedCells;
	private readonly object _storageGate = new();
	public bool IsCompacted => _packedCells != null;
	public int CompactedBytes => _packedCells?.Length ?? 0;
	public const int DenseCellBytes = Area * 22;

	/// <summary>Reads current materials between steps. A wall-only chunk with no cell storage reads as an empty span.</summary>
	internal ReadOnlySpan<ushort> ReadMaterials()
	{
		if (_mat is { } materials) return materials;
		return _packedCells != null ? Mat : _mat;
	}

	/// <summary>
	/// Keeps every cell field losslessly compressed until an array is next accessed. Only call between steps, before
	/// publishing a newly loaded chunk or after temporarily reading an already compacted chunk. Existing array users
	/// must have finished: a caller retaining an array cannot write through it while its chunk is compacted.
	/// Solid/host masks, dirty rectangles, population, phase, stains and appearance clocks remain available unchanged.
	/// </summary>
	[ThreadStatic] private static MemoryStream t_compactStream;

	public bool CompactCells()
	{
		lock (_storageGate) {
			if (_packedCells != null) return true;
			if (_mat == null) AllocateCells();
			var output = t_compactStream ??= new MemoryStream(16384);
			output.SetLength(0);
			using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) {
				Write(zip, _mat); Write(zip, _life); Write(zip, _born); Write(zip, _heat); Write(zip, _vx);
				Write(zip, _rest); Write(zip, _fall); Write(zip, _origin); Write(zip, _flags); Write(zip, _stamp);
			}
			if (output.Length >= DenseCellBytes) return false;
			byte[] packed = output.GetBuffer().AsSpan(0, (int)output.Length).ToArray();
			_packedCells = packed;
			ReturnCellArrays();
			return true;
		}
	}

	private static void Write<T>(Stream stream, T[] values) where T : unmanaged =>
		stream.Write(MemoryMarshal.AsBytes(values.AsSpan()));

	private static T[] Read<T>(Stream stream, T[] values) where T : unmanaged
	{
		stream.ReadExactly(MemoryMarshal.AsBytes(values.AsSpan()));
		return values;
	}

	private static T[] Read<T>(Stream stream) where T : unmanaged => Read(stream, new T[Area]);

	// Called between simulation steps. Packed cell bytes are immutable even after the live chunk wakes up.
	internal SaveSnapshot CaptureForSave()
	{
		lock (_storageGate) {
			if (_packedCells == null && _mat == null) EnsureCells();
			byte[] packed = _packedCells;
			return new(CX, CY, Frame, packed,
				packed == null ? _mat?.AsSpan().ToArray() : null,
				packed == null ? _life?.AsSpan().ToArray() : null,
				packed == null ? _flags?.AsSpan().ToArray() : null,
				packed == null ? _born?.AsSpan().ToArray() : null,
				_flashStart?.AsSpan().ToArray(), Stain?.AsSpan().ToArray(),
				packed == null ? _heat?.AsSpan().ToArray() : null,
				packed == null ? _vx?.AsSpan().ToArray() : null,
				packed == null ? _rest?.AsSpan().ToArray() : null,
				packed == null ? _fall?.AsSpan().ToArray() : null,
				Made?.AsSpan().ToArray(),
				packed == null ? _origin?.AsSpan().ToArray() : null,
				Fragments?.AsSpan().ToArray(), _naturalBoxHeat?.AsSpan().ToArray(), _terminalBoxHeat?.AsSpan().ToArray(), SnapshotBarrelWater(), _damage?.AsSpan().ToArray(),
				CaptureGroundSprites(), _verticalSpeeds?.AsSpan().ToArray());
		}
	}

	internal readonly record struct SaveSnapshot(int X, int Y, uint Frame, byte[] PackedCells,
		ushort[] Materials, ushort[] Life, byte[] Flags, uint[] Born, uint[] FlashStart, uint[] Stain,
	sbyte[] Heat, float[] Vx, byte[] Rest, byte[] Fall, uint[] Made, uint[] Origin, TileFragmentLook[] Fragments, long[] NaturalHeatWords, long[] TerminalHeatWords,
		int[] BarrelWater, int[] Damage, GroundSpriteSlot[] GroundSprites, uint[] VerticalSpeeds)
	{
		internal int FlashAge(int i) => Math.Clamp((int)(Frame - (FlashStart?[i] ?? 0)), 0, 21);

		internal (ushort[] Materials, ushort[] Life, byte[] Flags, uint[] Born, sbyte[] Heat, float[] Vx, byte[] RestCounts, byte[] Fall, uint[] Origin) ReadCells()
		{
			if (PackedCells == null)
				return (Materials, Life, Flags, Born, Heat, Vx, Rest, Fall, Origin);

			using var input = new MemoryStream(PackedCells, writable: false);
			using var zip = new DeflateStream(input, CompressionMode.Decompress);
			ushort[] materials = Read<ushort>(zip);
			ushort[] life = Read<ushort>(zip);
			uint[] born = Read<uint>(zip);
			sbyte[] heat = Read<sbyte>(zip);
			float[] vx = Read<float>(zip);
			byte[] rest = Read<byte>(zip), fall = Read<byte>(zip);
			uint[] origin = Read<uint>(zip);
			return (materials, life, Read<byte>(zip), born, heat, vx, rest, fall, origin);
		}
	}

	private static class CellArrayPool
	{
		private const int MaxSets = 256;
		private static int s_ushortCount, s_uintCount, s_sbyteCount, s_floatCount, s_byteCount;
		private static readonly ConcurrentBag<ushort[]> s_ushorts = new();
		private static readonly ConcurrentBag<uint[]> s_uints = new();
		private static readonly ConcurrentBag<sbyte[]> s_sbytes = new();
		private static readonly ConcurrentBag<float[]> s_floats = new();
		private static readonly ConcurrentBag<byte[]> s_bytes = new();

		public static ushort[] RentUshort()
		{
			if (s_ushorts.TryTake(out var arr)) { Interlocked.Decrement(ref s_ushortCount); return arr; }
			return new ushort[Area];
		}
		public static void ReturnUshort(ref ushort[] arr)
		{
			var a = arr;
			arr = null;
			if (a == null) return;
			if (Volatile.Read(ref s_ushortCount) >= MaxSets * 4) return;
			Array.Clear(a);
			Interlocked.Increment(ref s_ushortCount);
			s_ushorts.Add(a);
		}
		public static uint[] RentUint()
		{
			if (s_uints.TryTake(out var arr)) { Interlocked.Decrement(ref s_uintCount); return arr; }
			return new uint[Area];
		}
		public static void ReturnUint(ref uint[] arr)
		{
			var a = arr;
			arr = null;
			if (a == null) return;
			if (Volatile.Read(ref s_uintCount) >= MaxSets * 2) return;
			Array.Clear(a);
			Interlocked.Increment(ref s_uintCount);
			s_uints.Add(a);
		}
		public static sbyte[] RentSbyte()
		{
			if (s_sbytes.TryTake(out var arr)) { Interlocked.Decrement(ref s_sbyteCount); return arr; }
			return new sbyte[Area];
		}
		public static void ReturnSbyte(ref sbyte[] arr)
		{
			var a = arr;
			arr = null;
			if (a == null) return;
			if (Volatile.Read(ref s_sbyteCount) >= MaxSets) return;
			Array.Clear(a);
			Interlocked.Increment(ref s_sbyteCount);
			s_sbytes.Add(a);
		}
		public static float[] RentFloat()
		{
			if (s_floats.TryTake(out var arr)) { Interlocked.Decrement(ref s_floatCount); return arr; }
			return new float[Area];
		}
		public static void ReturnFloat(ref float[] arr)
		{
			var a = arr;
			arr = null;
			if (a == null) return;
			if (Volatile.Read(ref s_floatCount) >= MaxSets) return;
			Array.Clear(a);
			Interlocked.Increment(ref s_floatCount);
			s_floats.Add(a);
		}
		public static byte[] RentByte()
		{
			if (s_bytes.TryTake(out var arr)) { Interlocked.Decrement(ref s_byteCount); return arr; }
			return new byte[Area];
		}
		public static void ReturnByte(ref byte[] arr)
		{
			var a = arr;
			arr = null;
			if (a == null) return;
			if (Volatile.Read(ref s_byteCount) >= MaxSets * 3) return;
			Array.Clear(a);
			Interlocked.Increment(ref s_byteCount);
			s_bytes.Add(a);
		}
	}

	private static ushort[] RentUshortArea() => CellArrayPool.RentUshort();

	private void ReturnCellArrays()
	{
		ushort[] mat = _mat;
		_mat = null;
		CellArrayPool.ReturnUshort(ref mat);
		CellArrayPool.ReturnUshort(ref _life);
		CellArrayPool.ReturnUint(ref _born);
		CellArrayPool.ReturnSbyte(ref _heat);
		CellArrayPool.ReturnFloat(ref _vx);
		CellArrayPool.ReturnByte(ref _rest);
		CellArrayPool.ReturnByte(ref _fall);
		CellArrayPool.ReturnUint(ref _origin);
		CellArrayPool.ReturnByte(ref _flags);
		CellArrayPool.ReturnUshort(ref _stamp);
	}

	internal void RecycleBuffers()
	{
		lock (_storageGate) {
			_packedCells = null;
			ReturnCellArrays();
			CellArrayPool.ReturnUshort(ref _solidMat);
		}
	}

	private ushort[] AllocateCells()
	{
		_life = CellArrayPool.RentUshort(); _born = CellArrayPool.RentUint();
		_heat = CellArrayPool.RentSbyte(); _vx = CellArrayPool.RentFloat();
		_rest = CellArrayPool.RentByte(); _fall = CellArrayPool.RentByte();
		_origin = CellArrayPool.RentUint(); _flags = CellArrayPool.RentByte();
		_stamp = CellArrayPool.RentUshort();
		return _mat = CellArrayPool.RentUshort();
	}

	private ushort[] EnsureCells()
	{
		lock (_storageGate) {
			if (_mat is { } existing) return existing;
			if (_packedCells is not { } packed) return AllocateCells();
			using var input = new MemoryStream(packed, writable: false);
			using var zip = new DeflateStream(input, CompressionMode.Decompress);
			ushort[] materials = Read(zip, CellArrayPool.RentUshort());
			_life = Read(zip, CellArrayPool.RentUshort()); _born = Read(zip, CellArrayPool.RentUint());
			_heat = Read(zip, CellArrayPool.RentSbyte()); _vx = Read(zip, CellArrayPool.RentFloat());
			_rest = Read(zip, CellArrayPool.RentByte()); _fall = Read(zip, CellArrayPool.RentByte());
			_origin = Read(zip, CellArrayPool.RentUint()); _flags = Read(zip, CellArrayPool.RentByte());
			_stamp = Read(zip, CellArrayPool.RentUshort());
			// Publish the material array last so concurrent worker reads also see the other fields.
			_mat = materials;
			_packedCells = null;
			return materials;
		}
	}
}
