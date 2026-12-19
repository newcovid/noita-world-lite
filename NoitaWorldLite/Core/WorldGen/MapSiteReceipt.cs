using System;
using System.IO;
using System.Security.Cryptography;

namespace NoitaWorld.Core.WorldGen;

/// <summary>Durable state owned by a generated site, independent of the host's terrain save.</summary>
internal sealed class MapSiteReceipt(string path, Guid siteId)
{
	internal enum Stage : byte { Dormant, Enabled, Offered }
	private const int Magic = 0x4E575352, Version = 1, MaxReward = 64 * 1024;

	internal Stage State { get; private set; }
	internal byte[] Reward { get; private set; }

	internal void Read()
	{
		if (!File.Exists(path))
			return;
		using var file = File.OpenRead(path);
		using var reader = new BinaryReader(file);
		if (reader.ReadInt32() != Magic || reader.ReadInt32() != Version ||
			new Guid(reader.ReadBytes(16)) != siteId)
			throw new InvalidDataException("Map site receipt header.");
		var state = (Stage)reader.ReadByte();
		int length = reader.ReadInt32();
		if (state is not (Stage.Enabled or Stage.Offered) || length < 0 || length > MaxReward ||
			(length == 0) != (state == Stage.Enabled) || file.Length - file.Position != 32L + length)
			throw new InvalidDataException("Map site receipt state.");
		byte[] checksum = reader.ReadBytes(32);
		byte[] reward = reader.ReadBytes(length);
		if (!CryptographicOperations.FixedTimeEquals(checksum, SHA256.HashData(reward)))
			throw new InvalidDataException("Map site receipt checksum.");
		State = state;
		Reward = reward;
	}

	internal bool Enable() => Commit(Stage.Dormant, Stage.Enabled, Array.Empty<byte>());
	internal bool Offer(byte[] reward)
	{
		if (reward is not { Length: > 0 and <= MaxReward })
			throw new InvalidDataException("Map site reward size.");
		return Commit(Stage.Enabled, Stage.Offered, (byte[])reward.Clone());
	}

	private bool Commit(Stage before, Stage after, byte[] reward)
	{
		if (State != before)
			return false;
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try {
			using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
				using var writer = new BinaryWriter(file);
				writer.Write(Magic);
				writer.Write(Version);
				writer.Write(siteId.ToByteArray());
				writer.Write((byte)after);
				writer.Write(reward.Length);
				writer.Write(SHA256.HashData(reward));
				writer.Write(reward);
				writer.Flush();
				file.Flush(flushToDisk: true);
			}
			File.Move(temp, path, overwrite: before != Stage.Dormant);
			State = after;
			Reward = reward;
			return true;
		}
		finally {
			if (File.Exists(temp))
				File.Delete(temp);
		}
	}
}
