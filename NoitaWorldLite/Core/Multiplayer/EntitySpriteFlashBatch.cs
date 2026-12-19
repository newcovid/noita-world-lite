using System.Collections.Generic;
using System.IO;

namespace NoitaWorld.Core.Multiplayer;

public enum SpriteHitColor : byte { None, White, Red }

public readonly record struct EntitySpriteHit(int Entity, byte Age, SpriteHitColor Color);

/// <summary>Accepted hits to already projected enemies, independent of the pose update budget and the player damage stream.</summary>
public sealed class EntitySpriteFlashBatch(uint tick, long sentAt)
{
	public const int Lifetime = 3, MaxHits = 64;
	private const double FreshnessMilliseconds = 250;
	private const double MillisecondsPerUpdate = 1000.0 / 60;

	public uint Tick { get; } = tick;
	public long SentAt { get; } = sentAt;
	public readonly List<EntitySpriteHit> Hits = new();
	public int Bytes => sizeof(uint) + sizeof(long) + sizeof(byte) + Hits.Count * (sizeof(int) + 2);

	public void Write(BinaryWriter writer)
	{
		if (Hits.Count is < 1 or > MaxHits || SentAt < 0)
			throw new InvalidDataException("sprite flash batch");
		writer.Write(Tick);
		writer.Write(SentAt);
		writer.Write((byte)Hits.Count);
		foreach (EntitySpriteHit hit in Hits) {
			Validate(hit);
			writer.Write(hit.Entity);
			writer.Write(hit.Age);
			writer.Write((byte)hit.Color);
		}
	}

	public static EntitySpriteFlashBatch Read(BinaryReader reader)
	{
		var batch = new EntitySpriteFlashBatch(reader.ReadUInt32(), reader.ReadInt64());
		int count = reader.ReadByte();
		if (count is < 1 or > MaxHits || batch.SentAt < 0)
			throw new InvalidDataException("sprite flash batch");
		for (int i = 0; i < count; i++) {
			var hit = new EntitySpriteHit(reader.ReadInt32(), reader.ReadByte(), (SpriteHitColor)reader.ReadByte());
			batch.Validate(hit);
			batch.Hits.Add(hit);
		}
		return batch;
	}

	private void Validate(in EntitySpriteHit hit)
	{
		if (hit.Entity <= 0 || hit.Age >= Lifetime || hit.Age > Tick || hit.Color is not (SpriteHitColor.White or SpriteHitColor.Red))
			throw new InvalidDataException("sprite flash hit");
	}

	public static bool IsFreshOnArrival(int ownerAge, double transportMilliseconds) =>
		ownerAge is >= 0 and < Lifetime && double.IsFinite(transportMilliseconds) && transportMilliseconds >= 0 &&
		transportMilliseconds + ownerAge * MillisecondsPerUpdate < FreshnessMilliseconds;
}
