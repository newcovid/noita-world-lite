using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>The source matter a new body replaces must have reached the display before that body becomes visible.</summary>
public sealed class MatterClearance : IEquatable<MatterClearance>
{
	private readonly ChunkKey[] _chunks;
	public long Frame { get; }
	public IReadOnlyList<ChunkKey> Chunks { get; }
	public int Bytes => sizeof(ushort) + sizeof(long) + _chunks.Length * 2 * sizeof(ushort);

	public MatterClearance(long frame, IReadOnlyList<ChunkKey> chunks)
	{
		if (frame < 0 || chunks == null || chunks.Count is < 1 or > MatterCaptureAssembly.MaxMembers)
			throw new ArgumentException("matter clearance");
		_chunks = chunks.ToArray();
		if (_chunks.Distinct().Count() != _chunks.Length) throw new ArgumentException("matter clearance chunks");
		Frame = frame;
		Chunks = Array.AsReadOnly(_chunks);
	}

	public bool Equals(MatterClearance other) => other != null && Frame == other.Frame && _chunks.AsSpan().SequenceEqual(other._chunks);
	public override bool Equals(object obj) => obj is MatterClearance other && Equals(other);
	public override int GetHashCode() => HashCode.Combine(Frame, _chunks.Length);

	internal static void Write(BinaryWriter writer, MatterClearance clearance)
	{
		writer.Write((ushort)(clearance?._chunks.Length ?? 0));
		if (clearance == null) return;
		writer.Write(clearance.Frame);
		foreach (var key in clearance._chunks) key.Write(writer);
	}

	internal static MatterClearance Read(BinaryReader reader)
	{
		int count = reader.ReadUInt16();
		if (count == 0) return null;
		if (count > MatterCaptureAssembly.MaxMembers) throw new InvalidDataException("matter clearance count");
		long frame = reader.ReadInt64();
		var chunks = new ChunkKey[count];
		for (int i = 0; i < count; i++) chunks[i] = new(reader.ReadUInt16(), reader.ReadUInt16());
		try { return new(frame, chunks); }
		catch (ArgumentException error) { throw new InvalidDataException("matter clearance", error); }
	}
}
