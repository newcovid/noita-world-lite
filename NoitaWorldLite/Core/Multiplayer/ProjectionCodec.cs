using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using NoitaWorld.Core.Cells;

namespace NoitaWorld.Core.Multiplayer;

public enum MatterCodec : byte { Empty, Same, Sparse, Bitmap, Full, Rle }

/// <summary>Independent bounded blocks; compression never carries a dictionary across chunks or streams.</summary>
public sealed record EncodedProjection(MatterCodec Codec, ushort Changed, int RawLength, bool Compressed, uint Checksum, byte[] Data)
{
	/// <summary>The largest raw block: a full matter chunk or the largest terrain.</summary>
	public const int Header = 18, MaxMatter = MatterProjection.FullBytes + MatterProjection.MaxExtras,
		MaxRaw = TerrainProjection.MaxBytes > MaxMatter ? TerrainProjection.MaxBytes : MaxMatter;
	private const int CompressionThreshold = 1024;
	[ThreadStatic] private static MemoryStream _scratchStream;
	private static MemoryStream ScratchStream()
	{
		var stream = _scratchStream ??= new MemoryStream(4096);
		stream.SetLength(0);
		return stream;
	}
	public int WireLength => Header + Data.Length;
	public void Write(BinaryWriter w)
	{
		w.Write((byte)Codec); w.Write(Compressed); w.Write(Changed); w.Write(RawLength);
		w.Write(Data.Length); w.Write(Checksum); w.Write((ushort)0); w.Write(Data);
	}
	public static EncodedProjection Pack(MatterCodec codec, int changed, byte[] raw)
	{
		if (raw.Length > MaxRaw) throw new InvalidDataException("projection raw limit");
		byte[] wire = raw;
		if (raw.Length >= CompressionThreshold) {
			var output = ScratchStream();
			using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, true)) deflate.Write(raw);
			if (output.Length < raw.Length) wire = output.ToArray();
		}
		return new(codec, checked((ushort)changed), raw.Length, wire != raw, Crc(raw), wire);
	}
	public static EncodedProjection Read(BinaryReader r)
	{
		if (r.BaseStream.Length - r.BaseStream.Position < Header) throw new InvalidDataException("projection encoding header");
		var codec = (MatterCodec)r.ReadByte(); byte compressed = r.ReadByte(); ushort changed = r.ReadUInt16();
		int raw = r.ReadInt32(), wire = r.ReadInt32(); uint crc = r.ReadUInt32(); int reserved = r.ReadUInt16();
		if (!Enum.IsDefined(codec) || compressed > 1 || changed > CellChunk.Area || raw < 0 || raw > MaxRaw || wire < 0 || wire > MaxRaw || reserved != 0 ||
			(compressed == 0 ? raw != wire : wire >= raw || raw < CompressionThreshold)) throw new InvalidDataException("projection encoding header");
		if (wire > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("projection encoding length");
		return new(codec, changed, raw, compressed != 0, crc, r.ReadBytes(wire));
	}
	public byte[] Inflate()
	{
		byte[] raw = Data;
		if (Compressed) {
			raw = new byte[RawLength];
			using var input = new MemoryStream(Data, false);
			using var deflate = new DeflateStream(input, CompressionMode.Decompress);
			int n = 0, read;
			while (n < raw.Length && (read = deflate.Read(raw, n, raw.Length - n)) > 0) n += read;
			if (n != raw.Length || deflate.ReadByte() != -1) throw new InvalidDataException("projection inflate limit");
		}
		if (raw.Length != RawLength || Crc(raw) != Checksum) throw new InvalidDataException("projection checksum");
		return raw;
	}
	private static readonly uint[] CrcTable = MakeCrcTable();
	private static uint[] MakeCrcTable()
	{
		var table = new uint[8 * 256];
		for (uint i = 0; i < 256; i++) {
			uint x = i;
			for (int j = 0; j < 8; j++) x = (x >> 1) ^ ((x & 1) == 0 ? 0 : 0xEDB88320);
			table[i] = x;
		}
		for (int k = 1; k < 8; k++) {
			int prev = (k - 1) * 256, cur = k * 256;
			for (int i = 0; i < 256; i++) {
				uint x = table[prev + i];
				table[cur + i] = (x >> 8) ^ table[x & 0xFF];
			}
		}
		return table;
	}
	public static uint Crc(ReadOnlySpan<byte> data)
	{
		uint crc = uint.MaxValue;
		int i = 0;
		for (; i + 8 <= data.Length; i += 8) {
			uint c = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
			uint h = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
			crc = CrcTable[7 * 256 + (byte)c]
				^ CrcTable[6 * 256 + (byte)(c >> 8)]
				^ CrcTable[5 * 256 + (byte)(c >> 16)]
				^ CrcTable[4 * 256 + (c >> 24)]
				^ CrcTable[3 * 256 + (byte)h]
				^ CrcTable[2 * 256 + (byte)(h >> 8)]
				^ CrcTable[1 * 256 + (byte)(h >> 16)]
				^ CrcTable[(h >> 24)];
		}
		for (; i < data.Length; i++)
			crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
		return ~crc;
	}
}

public static class ProjectionCodec
{
	internal static readonly EncodedProjection Unchanged = EncodedProjection.Pack(MatterCodec.Same, 0, Array.Empty<byte>());
	[ThreadStatic] private static MemoryStream _codecStream;
	private static MemoryStream CodecStream()
	{
		var stream = _codecStream ??= new MemoryStream(4096);
		stream.SetLength(0);
		return stream;
	}

	private static bool Equal(MatterProjection a, MatterProjection b, int i) =>
		a.Mat[i] == b.Mat[i] && a.Flags[i] == b.Flags[i] && a.Heat[i] == b.Heat[i] && a.Fall[i] == b.Fall[i] && a.Vx[i] == b.Vx[i] && a.Rest[i] == b.Rest[i] &&
		a.MadeAt(i) == b.MadeAt(i) && a.StainAt(i) == b.StainAt(i) && a.CellPhase[i] == b.CellPhase[i] && a.LiquidFallAgeAt(i) == b.LiquidFallAgeAt(i) && a.FragmentAt(i) == b.FragmentAt(i);
	private static bool Equal(MatterProjection a, int i, int j) =>
		a.Mat[i] == a.Mat[j] && a.Flags[i] == a.Flags[j] && a.Heat[i] == a.Heat[j] && a.Fall[i] == a.Fall[j] && a.Vx[i] == a.Vx[j] && a.Rest[i] == a.Rest[j] &&
		a.MadeAt(i) == a.MadeAt(j) && a.StainAt(i) == a.StainAt(j) && a.CellPhase[i] == a.CellPhase[j] && a.LiquidFallAgeAt(i) == a.LiquidFallAgeAt(j) && a.FragmentAt(i) == a.FragmentAt(j);
	private static void Cell(Span<byte> raw, MatterProjection p, int i)
	{
		BinaryPrimitives.WriteUInt16LittleEndian(raw, p.Mat[i]);
		raw[2] = p.Flags[i]; raw[3] = (byte)p.Heat[i]; raw[4] = p.Fall[i];
		BinaryPrimitives.WriteSingleLittleEndian(raw[5..], p.Vx[i]);
		raw[9] = p.Rest[i];
		BinaryPrimitives.WriteUInt32LittleEndian(raw[10..], p.CellPhase[i]);
		raw[14] = p.LiquidFallAgeAt(i);
	}
	/// <summary>A cell, and a cell with its index or run length in front.</summary>
	private const int CellBytes = MatterProjection.CellBytes, Indexed = 2 + CellBytes, BitmapBytes = CellChunk.Area / 8;

	/// <summary>
	/// The complete cells and recorded colours, against <paramref name="baseline"/> when given.
	/// The host prepares an oversized encoding separately before publishing its reference in a batch.
	/// </summary>
	public static EncodedProjection Matter(MatterProjection value, MatterProjection baseline = null)
	{
		return MatterWithColours(value, baseline);
	}

	private static EncodedProjection MatterWithColours(MatterProjection value, MatterProjection baseline)
	{
		if (ReferenceEquals(value, baseline)) return Unchanged;
		if (value.Empty && baseline == null) return EncodedProjection.Pack(MatterCodec.Empty, CellChunk.Area, Array.Empty<byte>());
		int changed = 0, runs = 1;
		Span<ushort> indices = stackalloc ushort[CellChunk.Area], starts = stackalloc ushort[CellChunk.Area];
		starts[0] = 0;
		for (int i = 0; i < CellChunk.Area; i++) {
			if (baseline == null || !Equal(value, baseline, i)) indices[changed++] = (ushort)i;
			if (i > 0 && !Equal(value, i, i - 1)) starts[runs++] = (ushort)i;
		}
		if (value.Empty) return EncodedProjection.Pack(MatterCodec.Empty, changed, Array.Empty<byte>());
		if (baseline != null && changed == 0 && value.GroundSprites.SequenceEqual(baseline.GroundSprites) &&
			value.VerticalSpeeds.SequenceEqual(baseline.VerticalSpeeds)) return Unchanged;
		var codec = MatterCodec.Full; int length = MatterProjection.FullBytes;
		if (Indexed * runs < length) { length = Indexed * runs; codec = MatterCodec.Rle; }
		if (baseline != null && BitmapBytes + CellBytes * changed < length) { length = BitmapBytes + CellBytes * changed; codec = MatterCodec.Bitmap; }
		if (baseline != null && Indexed * changed < length) { length = Indexed * changed; codec = MatterCodec.Sparse; }
		// The sizing pass also records deltas/runs. Emit the existing wire layout directly
		// instead of rescanning comparisons and growing a stream for each cell field.
		byte[] raw = new byte[length]; int offset = 0;
		if (codec == MatterCodec.Bitmap) {
			for (int n = 0; n < changed; n++) { int i = indices[n]; raw[i >> 3] |= (byte)(1 << (i & 7)); }
			offset = BitmapBytes;
		}
		if (codec == MatterCodec.Rle) {
			for (int n = 0; n < runs; n++) {
				int i = starts[n], end = n + 1 == runs ? CellChunk.Area : starts[n + 1];
				BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset), (ushort)(end - i - 1)); offset += 2;
				Cell(raw.AsSpan(offset), value, i); offset += CellBytes;
			}
		}
		else for (int n = 0; n < (codec == MatterCodec.Full ? CellChunk.Area : changed); n++) {
			int i = codec == MatterCodec.Full ? n : indices[n];
			if (codec == MatterCodec.Sparse) { BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(offset), (ushort)i); offset += 2; }
			Cell(raw.AsSpan(offset), value, i); offset += CellBytes;
		}
		if (value.HasExtras || baseline?.HasExtras == true) {
			var stream = CodecStream();
			stream.Write(raw);
			using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
				value.WriteExtras(writer);
			raw = stream.ToArray();
		}
		return EncodedProjection.Pack(codec, changed, raw);
	}

	public static MatterProjection Apply(EncodedProjection encoded, MatterProjection baseline, int materials)
	{
		byte[] raw = encoded.Inflate(); var codec = encoded.Codec; int count = encoded.Changed;
		if (codec is MatterCodec.Empty or MatterCodec.Same) {
			if (raw.Length != 0 || codec == MatterCodec.Same && (baseline == null || count != 0)) throw new InvalidDataException("empty projection");
			return codec == MatterCodec.Empty ? MatterProjection.Air : baseline;
		}
		if (codec is MatterCodec.Sparse or MatterCodec.Bitmap && baseline == null) throw new InvalidDataException("missing delta baseline");
		int cells = codec switch { MatterCodec.Sparse => count * Indexed, MatterCodec.Bitmap => BitmapBytes + count * CellBytes, MatterCodec.Full => MatterProjection.FullBytes, _ => -1 };
		if (cells >= 0 && (raw.Length < cells || raw.Length > cells + MatterProjection.MaxExtras) || codec == MatterCodec.Rle && raw.Length < Indexed)
			throw new InvalidDataException("matter codec length");
		var mat = baseline?.Mat.ToArray() ?? new ushort[CellChunk.Area]; var flags = baseline?.Flags.ToArray() ?? new byte[CellChunk.Area];
		var heat = baseline?.Heat.ToArray() ?? new sbyte[CellChunk.Area]; var fall = baseline?.Fall.ToArray() ?? new byte[CellChunk.Area];
		float[] vx = baseline?.Vx.ToArray(); var rest = baseline?.Rest.ToArray() ?? new byte[CellChunk.Area];
		var cellPhase = baseline?.CellPhase.ToArray() ?? new uint[CellChunk.Area];
		byte[] liquidFallAges = baseline?.CopyLiquidFallAges();
		using var r = Protocol.Reader(raw); int applied = 0, previous = -1;
		byte[] bitmap = codec == MatterCodec.Bitmap ? r.ReadBytes(BitmapBytes) : null;
		int expected = codec is MatterCodec.Full or MatterCodec.Rle ? CellChunk.Area : count;
		while (applied < expected && r.BaseStream.Position < raw.Length) {
			int index = applied, run = 1;
			if (codec == MatterCodec.Sparse) {
				index = r.ReadUInt16(); if (index <= previous || index >= CellChunk.Area) throw new InvalidDataException("sparse index"); previous = index;
			}
			else if (codec == MatterCodec.Bitmap) {
				index = previous + 1; while (index < CellChunk.Area && (bitmap[index >> 3] & 1 << (index & 7)) == 0) index++;
				if (index == CellChunk.Area) throw new InvalidDataException("bitmap count"); previous = index;
			}
			else if (codec == MatterCodec.Rle) run = r.ReadUInt16() + 1;
			if (index + run > CellChunk.Area) throw new InvalidDataException("matter run limit");
			ushort m = r.ReadUInt16(); byte f = r.ReadByte(); sbyte h = r.ReadSByte(); byte v = r.ReadByte();
			float s = r.ReadSingle(); byte z = r.ReadByte(); uint phase = r.ReadUInt32();
			byte firstFall = r.ReadByte();
			if (!MatterProjection.Valid(m, f, h, v, s, z, phase, firstFall, materials)) throw new InvalidDataException("matter value");
			for (int j = index; j < index + run; j++) { mat[j] = m; flags[j] = f; heat[j] = h; fall[j] = v; rest[j] = z; cellPhase[j] = phase; }
			if (s != 0) vx ??= new float[CellChunk.Area];
			if (vx != null) vx.AsSpan(index, run).Fill(s);
			if (firstFall != 0) liquidFallAges ??= new byte[CellChunk.Area];
			if (liquidFallAges != null) liquidFallAges.AsSpan(index, run).Fill(firstFall);
			applied += run;
		}
		if (applied != expected) throw new InvalidDataException("matter count");
		uint[] made = null, stain = null, vertical = null;
		if (r.BaseStream.Position < raw.Length) {
			vertical = MatterProjection.ReadVerticalSpeeds(r, mat); made = MatterProjection.ReadStains(r, mat); stain = MatterProjection.ReadStains(r, mat);
		}
		var fragments = MatterProjection.ReadFragments(r, mat);
		var sprites = GroundSpriteCodec.ReadSlots(r, mat);
		if (r.BaseStream.Position != raw.Length) throw new InvalidDataException("matter codec length");
		if (bitmap != null) {
			int bits = 0; foreach (byte b in bitmap) bits += System.Numerics.BitOperations.PopCount((uint)b);
			if (bits != count) throw new InvalidDataException("bitmap population");
		}
		return new(mat, flags, heat, fall, vx, rest, stain, cellPhase, made, fragments, liquidFallAges) { GroundSpriteSlots = sprites, VerticalSpeedPlane = vertical };
	}

	/// <summary>A terrain delta's changed-tile bitmap; a sparse index is one byte, so a chunk has at most 256 tiles.</summary>
	private const int TerrainBitmapBytes = CellChunk.TileCount / 8;

	public static EncodedProjection Terrain(TerrainProjection value, TerrainProjection baseline = null)
	{
		if (ReferenceEquals(value, baseline)) return Unchanged;
		int changed = 0, delta = 0, rle = 0; Span<byte> bitmap = stackalloc byte[TerrainBitmapBytes];
		for (int i = 0; i < CellChunk.TileCount; i++) {
			if (baseline == null || !value.Equal(i, baseline, i)) { changed++; delta += value.TileSize(i); bitmap[i >> 3] |= (byte)(1 << (i & 7)); }
			if (i == 0 || !value.Equal(i, value, i - 1)) rle += 1 + value.TileSize(i);
		}
		if (changed == 0) return Unchanged;
		int length = value.ByteSize; var codec = MatterCodec.Full;
		if (rle < length) { length = rle; codec = MatterCodec.Rle; }
		if (baseline != null && delta + TerrainBitmapBytes < length) { length = delta + TerrainBitmapBytes; codec = MatterCodec.Bitmap; }
		if (baseline != null && delta + changed < length) codec = MatterCodec.Sparse;
		var ms = CodecStream();
		using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) {
			if (codec == MatterCodec.Bitmap) w.Write(bitmap);
			for (int i = 0; i < CellChunk.TileCount; i++) {
				if (codec == MatterCodec.Rle) {
					int end = i + 1; while (end < CellChunk.TileCount && end - i <= byte.MaxValue && value.Equal(i, value, end)) end++;
					w.Write((byte)(end - i - 1)); value.WriteTile(w, i); i = end - 1;
				}
				else if (codec == MatterCodec.Full || (bitmap[i >> 3] >> (i & 7) & 1) != 0) {
					if (codec == MatterCodec.Sparse) w.Write((byte)i);
					value.WriteTile(w, i);
				}
			}
		}
		// a full encoding carries every tile, however few changed: 255 changed tiles without visuals encode shortest in full
		return EncodedProjection.Pack(codec, codec == MatterCodec.Full ? CellChunk.TileCount : changed, ms.ToArray());
	}
	public static TerrainProjection ApplyTerrain(EncodedProjection encoded, TerrainProjection baseline, int materials, int biomes, int tiles, int walls)
	{
		byte[] raw = encoded.Inflate();
		if (encoded.Codec == MatterCodec.Same && raw.Length == 0 && encoded.Changed == 0 && baseline != null) return baseline;
		var codec = encoded.Codec; int count = encoded.Changed;
		if (codec is not (MatterCodec.Sparse or MatterCodec.Bitmap or MatterCodec.Full or MatterCodec.Rle) || count < 1 || count > CellChunk.TileCount ||
			raw.Length > TerrainProjection.MaxBytes || codec is MatterCodec.Sparse or MatterCodec.Bitmap && baseline == null) throw new InvalidDataException("terrain codec");
		using var r = Protocol.Reader(raw);
		if (codec == MatterCodec.Full) {
			if (count != CellChunk.TileCount) throw new InvalidDataException("terrain full count");
			var value = TerrainProjection.Decode(r, materials, biomes, tiles, walls); Protocol.End(r); return value;
		}
		var data = new TileProjection[CellChunk.TileCount]; var visual = new Dictionary<int, uint[]>();
		var fragments = new Dictionary<int, TileFragmentLook[]>();
		if (baseline != null) for (int i = 0; i < CellChunk.TileCount; i++) {
			data[i] = baseline[i];
			if (!baseline.Visual(i).IsEmpty) visual[i] = baseline.Visual(i).ToArray();
			if (!baseline.Fragments(i).IsEmpty) fragments[i] = baseline.Fragments(i).ToArray();
		}
		byte[] bitmap = codec == MatterCodec.Bitmap ? r.ReadBytes(TerrainBitmapBytes) : null;
		if (bitmap != null) {
			int bits = 0; foreach (byte b in bitmap) bits += System.Numerics.BitOperations.PopCount((uint)b);
			if (bitmap.Length != TerrainBitmapBytes || bits != count) throw new InvalidDataException("terrain bitmap count");
		}
		int applied = 0, previous = -1;
		while (r.BaseStream.Position < raw.Length) {
			int index = applied, run = 1;
			if (codec == MatterCodec.Sparse) {
				index = r.ReadByte(); if (index <= previous || index >= CellChunk.TileCount) throw new InvalidDataException("terrain sparse index"); previous = index;
			}
			else if (codec == MatterCodec.Bitmap) {
				index = previous + 1; while (index < CellChunk.TileCount && (bitmap[index >> 3] >> (index & 7) & 1) == 0) index++;
				if (index == CellChunk.TileCount) throw new InvalidDataException("terrain bitmap population"); previous = index;
			}
			else run = r.ReadByte() + 1;
			if (index + run > CellChunk.TileCount) throw new InvalidDataException("terrain run limit");
			var value = TerrainProjection.ReadTile(r, materials, biomes, tiles, walls);
			for (int i = index; i < index + run; i++) {
				data[i] = value.Tile;
				if (value.Visual != null) visual[i] = value.Visual; else visual.Remove(i);
				if (value.Fragments != null) fragments[i] = value.Fragments; else fragments.Remove(i);
			}
			applied += run;
		}
		if (applied != (codec == MatterCodec.Rle ? CellChunk.TileCount : count)) throw new InvalidDataException("terrain count");
		return new(data, visual, fragments);
	}
}
