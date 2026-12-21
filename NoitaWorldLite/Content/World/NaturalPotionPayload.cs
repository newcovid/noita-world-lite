#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>The raw current item and physical inventory saved for one potion handoff.</summary>
internal static class NaturalPotionPayload
{
	internal const string ModName = ModIdentity.ModName;
	private const string ItemName = "Thing_pickup_potion";

	internal static string? Digest(IReadOnlyDictionary<string, float> contents)
	{
		using var bytes = new MemoryStream();
		using (var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true)) {
			writer.Write(NaturalCavePotions.Bottle);
			writer.Write(contents.Count);
			foreach (var (name, amount) in contents.OrderBy(entry => entry.Key, StringComparer.Ordinal)) {
				if (string.IsNullOrEmpty(name) || !float.IsFinite(amount) || amount <= 0)
					return null;
				writer.Write(name);
				writer.Write(amount);
			}
		}
		return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
	}

	internal static string ItemDigest(TagCompound item)
	{
		if (item.GetString("mod") != ModName || item.GetString("name") != ItemName ||
			(item.ContainsKey("stack") && item["stack"] is not 1) ||
			!item.TryGet("data", out TagCompound data) || !data.ContainsKey(SaveFormat.VersionKey) ||
			data[SaveFormat.VersionKey] is not int version || version != SaveFormat.Version)
			throw new InvalidDataException("The persisted potion item is not one current original bottle");
		var contents = new Dictionary<string, float>(StringComparer.Ordinal);
		if (!data.ContainsKey("contents"))
			return Digest(contents)!; // NoitaThing.SaveData omits the contents list for an empty bottle.
		if (!data.TryGet("contents", out List<TagCompound> rows))
			throw new InvalidDataException("The persisted potion item has an invalid contents list");
		foreach (var row in rows) {
			if (!row.ContainsKey("m") || row["m"] is not string { Length: > 0 } name ||
				!row.ContainsKey("n") || row["n"] is not float amount || !float.IsFinite(amount) || amount <= 0 ||
				!contents.TryAdd(name, amount))
				throw new InvalidDataException("The persisted potion item has invalid or duplicate material");
		}
		return Digest(contents)!;
	}

	internal static string BottleDigest(TagCompound bottle)
	{
		if (!bottle.TryGet("body", out TagCompound body) || body.Count == 0 ||
			!bottle.TryGet("prop", out TagCompound prop) || !prop.TryGet("amounts", out TagCompound amounts))
			throw new InvalidDataException("The persisted physical bottle is missing body or material amounts");
		var contents = new Dictionary<string, float>(StringComparer.Ordinal);
		foreach (var (name, raw) in amounts) {
			if (string.IsNullOrEmpty(name) || raw is not float amount || !float.IsFinite(amount) || amount < 0)
				throw new InvalidDataException("The persisted physical bottle has invalid material amounts");
			if (amount > 0)
				contents.Add(name, amount);
		}
		return Digest(contents)!;
	}
}
