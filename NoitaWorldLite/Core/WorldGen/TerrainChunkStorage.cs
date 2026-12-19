using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Lossless cold storage for placed terrain. Compact only at synchronous generation boundaries,
/// after every array user has finished; the next access restores all three arrays before returning one.</summary>
public class TerrainChunkStorage(int count) : TerrainVisualStorage
{
	private ushort[] _mat = new ushort[count];
	private ulong[] _px = new ulong[count];
	private byte[] _biome = new byte[count];
	private volatile byte[] _packed;
	private readonly object _gate = new();
	public ushort[] Mat { get { if (_packed != null) Restore(); return _mat; } }
	public ulong[] Px { get { if (_packed != null) Restore(); return _px; } }
	public byte[] Biome { get { if (_packed != null) Restore(); return _biome; } }
	public bool IsCompacted => _packed != null;
	public long StoredBytes => (_packed?.LongLength ?? count * 11L) + VisualStoredBytes;
	/// <summary>A saved cold chunk need not become permanently dense. Decoding a private view also avoids
	/// compacting a live chunk again from a save callback, where other array users may be active.</summary>
	public (ushort[] Mat, ulong[] Px, byte[] Biome, System.Collections.Generic.Dictionary<int, uint[]> Visual) ReadForSave()
	{
		lock (_gate) {
			var arrays = _packed is { } packed ? Decode(packed) : (_mat, _px, _biome);
			return (arrays.Item1, arrays.Item2, arrays.Item3, ReadVisualForSave());
		}
	}
	[ThreadStatic] private static MemoryStream t_compactStream;

	public bool Compact()
	{
		CompactVisual();
		lock (_gate) {
			if (_packed != null) return true;
			var output = t_compactStream ??= new MemoryStream(16384);
			output.SetLength(0);
			using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) {
				zip.Write(MemoryMarshal.AsBytes(_mat.AsSpan()));
				zip.Write(MemoryMarshal.AsBytes(_px.AsSpan()));
				zip.Write(_biome);
			}
			if (output.Length >= (long)count * 11) return false;
			byte[] packed = output.GetBuffer().AsSpan(0, (int)output.Length).ToArray();
			_mat = null; _px = null; _biome = null;
			_packed = packed;
			return true;
		}
	}
	private void Restore()
	{
		if (_packed == null) return;
		lock (_gate) {
			if (_packed is not { } packed) return;
			(_mat, _px, _biome) = Decode(packed);
			_packed = null;
		}
	}
	private (ushort[] Mat, ulong[] Px, byte[] Biome) Decode(byte[] packed)
	{
		using var input = new MemoryStream(packed, writable: false);
		using var zip = new DeflateStream(input, CompressionMode.Decompress);
		var mat = new ushort[count]; var px = new ulong[count]; var biome = new byte[count];
		zip.ReadExactly(MemoryMarshal.AsBytes(mat.AsSpan()));
		zip.ReadExactly(MemoryMarshal.AsBytes(px.AsSpan()));
		zip.ReadExactly(biome);
		return (mat, px, biome);
	}
}
