using System;
using System.IO;
using System.IO.Compression;

namespace NoitaWorld.Core.Multiplayer;
/// <summary>A reliable, actor-scoped rigid checkpoint. A delta is relative to the last explicitly applied
/// revision. The page checksum covers the entire envelope before a private solver is constructed.</summary>
public sealed record CastIslandFrame(uint Revision, uint Basis, long Frame, uint Tick, uint Inputs, ChunkRect View, byte[] Raw)
{
	public const int MaxRaw = TransferPages.MaxBytes - 16 * 1024;
	internal sealed class CapacityExceeded : IOException { }
	internal sealed class CaptureBuffer : MemoryStream
	{
		private void Check(int bytes) { if (Position + bytes > MaxRaw) throw new CapacityExceeded(); }
		public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
		public override void Write(ReadOnlySpan<byte> value) { Check(value.Length); base.Write(value); }
		public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
	}
	public byte[] Encode(byte[] previous)
	{
		if (Revision == 0 || Basis >= Revision || Frame < 0 || Raw == null || Raw.Length > MaxRaw || (Basis == 0) != (previous == null))
			throw new InvalidDataException("rigid checkpoint envelope");
		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream);
		w.Write(Revision);
		w.Write(Basis);
		w.Write(Frame);
		w.Write(Tick);
		w.Write(Inputs);
		w.Write(View.X0);
		w.Write(View.Y0);
		w.Write(View.X1);
		w.Write(View.Y1);
		w.Write(Raw.Length);
		using (var zip = new DeflateStream(stream, CompressionLevel.Fastest, leaveOpen: true))
		{
			if (previous == null)
				zip.Write(Raw);
			else
			{
				Span<byte> block = stackalloc byte[4096];
				for (int i = 0; i < Raw.Length; i += block.Length)
				{
					int len = Math.Min(block.Length, Raw.Length - i);
					for (int k = 0; k < len; k++)
						block[k] = (byte)(Raw[i + k] ^ (i + k < previous.Length ? previous[i + k] : 0));
					zip.Write(block[..len]);
				}
			}
		}

		if (stream.Length > TransferPages.MaxBytes)
			throw new InvalidDataException("rigid checkpoint wire limit");
		return stream.ToArray();
	}

	public static CastIslandFrame Decode(byte[] wire, CastIslandFrame current)
	{
		using var stream = new MemoryStream(wire, writable: false);
		using var r = new BinaryReader(stream);
		uint revision = r.ReadUInt32(), basis = r.ReadUInt32();
		long frame = r.ReadInt64();
		uint tick = r.ReadUInt32(), inputs = r.ReadUInt32();
		var rect = new ChunkRect(r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16(), r.ReadUInt16());
		int len = r.ReadInt32();
		if (revision == 0 || revision <= (current?.Revision ?? 0))
			return null;
		if (basis >= revision || frame < 0 || rect.X0 > rect.X1 || rect.Y0 > rect.Y1 || len < 0 || len > MaxRaw || basis != 0 && basis != current?.Revision)
			throw new InvalidDataException("rigid checkpoint baseline");
		byte[] raw = new byte[len];
		using var zip = new DeflateStream(stream, CompressionMode.Decompress);
		zip.ReadExactly(raw);
		if (zip.ReadByte() >= 0)
			throw new InvalidDataException("rigid checkpoint has trailing bytes");
		if (basis != 0)
			for (int i = 0; i < Math.Min(raw.Length, current.Raw.Length); i++)
				raw[i] ^= current.Raw[i];
		return new(revision, basis, frame, tick, inputs, rect, raw);
	}
}
