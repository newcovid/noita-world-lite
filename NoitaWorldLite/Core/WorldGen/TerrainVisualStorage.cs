using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Exact placed scene colours, independent from terrain arrays: biome/material scans must not
/// restore thousands of colour arrays they do not read. Compact only at a synchronous generation/load boundary.</summary>
public class TerrainVisualStorage
{
	private Dictionary<int, uint[]> _visual;
	private volatile byte[] _packedVisual;
	private readonly object _visualGate = new();
	public Dictionary<int, uint[]> Visual {
		get { if (_packedVisual != null) RestoreVisual(); return _visual; }
		set { lock (_visualGate) { _visual = value; _packedVisual = null; } }
	}
	public bool IsVisualCompacted => _packedVisual != null;
	/// <summary>Encoded payload bytes; dictionary/array object headers are not included.</summary>
	public long VisualStoredBytes {
		get {
			if (_packedVisual is { } packed) return packed.LongLength;
			if (_visual == null) return 0;
			long size = 4 + _visual.Count * 8L;
			foreach (var colors in _visual.Values) size += (colors?.LongLength ?? 0) * 4;
			return size;
		}
	}
	internal void CompactVisual()
	{
		lock (_visualGate) {
			if (_packedVisual != null || _visual is not { Count: > 0 }) return;
			using var output = new MemoryStream();
			using (var zip = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
			using (var writer = new BinaryWriter(zip)) {
				writer.Write(_visual.Count);
				foreach (var (key, colors) in _visual) {
					writer.Write(key); writer.Write(colors?.Length ?? -1);
					if (colors != null) zip.Write(MemoryMarshal.AsBytes(colors.AsSpan()));
				}
			}
			if (output.Length >= VisualStoredBytes) return;
			byte[] packed = output.ToArray();
			_visual = null; _packedVisual = packed;
		}
	}
	internal Dictionary<int, uint[]> ReadVisualForSave()
	{
		lock (_visualGate) return _packedVisual is { } packed ? DecodeVisual(packed) : _visual;
	}
	private void RestoreVisual()
	{
		lock (_visualGate) {
			if (_packedVisual is not { } packed) return;
			_visual = DecodeVisual(packed); _packedVisual = null;
		}
	}
	private static Dictionary<int, uint[]> DecodeVisual(byte[] packed)
	{
		using var input = new MemoryStream(packed, writable: false);
		using var zip = new DeflateStream(input, CompressionMode.Decompress);
		using var reader = new BinaryReader(zip);
		int count = reader.ReadInt32(); var visual = new Dictionary<int, uint[]>(count);
		for (int i = 0; i < count; i++) {
			int key = reader.ReadInt32(), length = reader.ReadInt32();
			uint[] colors = length < 0 ? null : new uint[length];
			if (colors != null) zip.ReadExactly(MemoryMarshal.AsBytes(colors.AsSpan()));
			visual.Add(key, colors);
		}
		return visual;
	}
}
