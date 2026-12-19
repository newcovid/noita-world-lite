using System;
using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public readonly record struct LateSpriteEntityHit(int Entity, uint HitTick, SpriteHitColor Colour);

/// <summary>A short-lived hint for already owned resources. A complete view never waits for this message.</summary>
public sealed class LateSpriteHitBatch
{
	public const int MaxHits = 512, HeaderBytes = 50, HitBytes = 9;
	public LateSpriteStream Stream { get; }
	public uint CapturedTick { get; }
	public long SampledAt { get; }
	public IReadOnlyList<LateSpriteEntityHit> Hits { get; }
	public int Bytes => HeaderBytes + Hits.Count * HitBytes;

	public LateSpriteHitBatch(LateSpriteStream stream, uint capturedTick, long sampledAt, IEnumerable<LateSpriteEntityHit> hits)
	{
		stream.Validate();
		ArgumentNullException.ThrowIfNull(hits);
		if (sampledAt < 0) throw new InvalidDataException("late sprite hit time");
		var copy = new List<LateSpriteEntityHit>();
		var entities = new HashSet<int>();
		foreach (var hit in hits) {
			if (copy.Count == MaxHits || hit.Entity <= 0 || !entities.Add(hit.Entity) ||
				hit.Colour is not (SpriteHitColor.White or SpriteHitColor.Red) ||
				unchecked(capturedTick - hit.HitTick) >= EntitySpriteFlashBatch.Lifetime)
				throw new InvalidDataException("late sprite hit");
			copy.Add(hit);
		}
		Stream = stream; CapturedTick = capturedTick; SampledAt = sampledAt; Hits = copy.AsReadOnly();
	}

	public void Write(BinaryWriter writer)
	{
		LateSpriteSnapshot.WriteStream(writer, Stream);
		writer.Write(CapturedTick); writer.Write(SampledAt); writer.Write((ushort)Hits.Count);
		foreach (var hit in Hits) { writer.Write(hit.Entity); writer.Write(hit.HitTick); writer.Write((byte)hit.Colour); }
	}

	public static LateSpriteHitBatch Read(BinaryReader reader)
	{
		var stream = LateSpriteSnapshot.ReadStream(reader);
		uint tick = reader.ReadUInt32(); long sampledAt = reader.ReadInt64(); int count = reader.ReadUInt16();
		if (count > MaxHits) throw new InvalidDataException("late sprite hit count");
		var hits = new LateSpriteEntityHit[count];
		for (int i = 0; i < count; i++) hits[i] = new(reader.ReadInt32(), reader.ReadUInt32(), (SpriteHitColor)reader.ReadByte());
		return new(stream, tick, sampledAt, hits);
	}
}
