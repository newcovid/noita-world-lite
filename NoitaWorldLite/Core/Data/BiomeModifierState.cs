using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Core.Multiplayer;

namespace NoitaWorld.Core.Data;

/// <summary>The ordinary world's frozen modifier selection and resolved parameters.</summary>
internal sealed class BiomeModifierState
{
	private const byte Format = 1, Policy = 1;
	internal const int MaxBytes = 16 * 1024;
	internal uint Seed { get; }
	internal string DataVersion { get; }
	internal string ScriptHash { get; }
	internal IReadOnlyDictionary<string, string> Selected { get; }
	internal BiomeAtmosphereProfile Profile { get; }

	// Policy 1 uses native new-game inputs: death count 0, no permanent quest flags, normal mode.
	internal BiomeModifierState(uint seed, string dataVersion, string scriptHash,
		IReadOnlyDictionary<string, string> selected, BiomeAtmosphereProfile profile)
	{
		if (dataVersion == null || !dataVersion.StartsWith("sha256:", StringComparison.Ordinal) ||
			!Hash(dataVersion[7..]) || !Hash(scriptHash) || selected == null || profile == null)
			throw new InvalidDataException("Invalid biome modifier source.");
		var choices = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var (zone, id) in selected) {
			if (BiomeAtmosphereProfile.ZoneBit(zone) == 0) continue;
			if (string.IsNullOrEmpty(id) || id.Length > 64 || id.Any(c => c is not (>= 'A' and <= 'Z' or >= '0' and <= '9' or '_')))
				throw new InvalidDataException("Invalid selected biome modifier.");
			choices.Add(zone, id);
		}
		Seed = seed;
		DataVersion = dataVersion;
		ScriptHash = scriptHash;
		Selected = new ReadOnlyDictionary<string, string>(choices);
		Profile = profile;
	}

	internal static BiomeModifierState Resolve(NoitaVfs vfs, uint seed, string dataVersion)
	{
		if (vfs == null || !vfs.Exists(BiomeAppearance.Script))
			throw new InvalidDataException("Noita biome modifier data is unavailable.");
		var values = BiomeAppearance.Load(vfs, seed, gameplay: true, out var selected);
		return new(seed, dataVersion, Convert.ToHexString(SHA256.HashData(vfs.ReadBytes(BiomeAppearance.Script))),
			selected, BiomeAtmosphereProfile.Capture(values));
	}

	internal byte[] Encode()
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Protocol.Utf8, true);
		writer.Write(Format);
		writer.Write(Policy);
		writer.Write(Seed);
		Protocol.Text(writer, DataVersion, 71);
		Protocol.Text(writer, ScriptHash, 64);
		writer.Write((byte)Selected.Count);
		foreach (var (zone, id) in Selected.OrderBy(p => BiomeAtmosphereProfile.ZoneBit(p.Key))) {
			writer.Write((ushort)BiomeAtmosphereProfile.ZoneBit(zone));
			Protocol.Text(writer, id, 64);
		}
		// The current save format embeds the profile in wire field order.
		Profile.Write(writer);
		if (stream.Length > MaxBytes) throw new InvalidDataException("Biome modifier save is too large.");
		return stream.ToArray();
	}

	internal static BiomeModifierState Decode(byte[] bytes)
	{
		if (bytes == null || bytes.Length > MaxBytes) throw new InvalidDataException("Biome modifier save length.");
		using var reader = Protocol.Reader(bytes);
		if (reader.ReadByte() != Format || reader.ReadByte() != Policy)
			throw new InvalidDataException("Unsupported biome modifier save version.");
		uint seed = reader.ReadUInt32();
		string dataVersion = Protocol.Text(reader, 71), scriptHash = Protocol.Text(reader, 64);
		int count = reader.ReadByte();
		if (count > 9) throw new InvalidDataException("Biome modifier selection count.");
		var choices = new Dictionary<string, string>(StringComparer.Ordinal);
		for (int i = 0; i < count; i++) {
			int bit = reader.ReadUInt16();
			if (bit == 0 || (bit & (bit - 1)) != 0 || (bit & ~BiomeAtmosphereProfile.KnownMask) != 0)
				throw new InvalidDataException("Biome modifier selection region.");
			int slot = 1;
			for (int n = bit; n > 1; n >>= 1) slot++;
			if (!choices.TryAdd(BiomeAtmosphereProfile.ZoneName((BiomeRegion)slot), Protocol.Text(reader, 64)))
				throw new InvalidDataException("Duplicate biome modifier selection.");
		}
		return new(seed, dataVersion, scriptHash, choices, BiomeAtmosphereProfile.Read(reader));
	}

	private static bool Hash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
