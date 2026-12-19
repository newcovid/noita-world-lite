using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content;

/// <summary>Version header shared by the host-owned character, world and Noita item records.</summary>
internal static class SaveFormat
{
	public const int Version = 1;
	public const string VersionKey = "formatVersion";
	private const string DataKey = "noitaDataVersion";
	private static readonly ConcurrentDictionary<string, byte> UnknownSpells = new(StringComparer.Ordinal);

	public static void Write(TagCompound tag)
	{
		tag[VersionKey] = Version;
		tag[DataKey] = NoitaRuntime.DataVersion ?? "";
	}

	public static void Check(TagCompound tag)
	{
		int version = tag.GetInt(VersionKey);
		if (tag.Count != 0 && version != Version)
			throw new InvalidDataException($"Noita World Lite save format {version}; this build requires {Version}.");
	}

	public static void NoteUnknownSpell(string id)
	{
		if (NoitaRuntime.Catalog != null && !NoitaRuntime.Catalog.Contains(id) && UnknownSpells.TryAdd(id, 0))
			NoitaWorldMod.Instance.Logger.Warn($"Saved Noita spell '{id}' is unavailable. Its ID and remaining uses are retained.");
	}

	internal static TagCompound NoitaItemRecord(TagCompound tag)
	{
		while (tag.GetString("mod") == "ModLoader" && tag.GetString("name") == nameof(UnloadedItem))
			tag = tag.GetCompound("data");
		return tag.GetString("mod") == NoitaWorldMod.Instance.Name ? tag : null;
	}

	public static void Clear() => UnknownSpells.Clear();
}

public sealed class CharacterFormat : ModPlayer
{
	internal long SpellMoveNumber;

	public override void SaveData(TagCompound tag)
	{
		SaveFormat.Write(tag);
		tag["spellMoveNumber"] = SpellMoveNumber;
	}

	public override void LoadData(TagCompound tag)
	{
		SaveFormat.Check(tag);
		SpellMoveNumber = Math.Max(0, tag.GetLong("spellMoveNumber"));
	}

	internal static TagCompound Read(TagCompound playerTag) => playerTag.GetList<TagCompound>("modData")
		.FirstOrDefault(t => t.GetString("mod") == NoitaWorldMod.Instance.Name && t.GetString("name") == nameof(CharacterFormat))
		?.GetCompound("data") ?? new TagCompound();
}

public sealed class WorldFormat : ModSystem
{
	public override void SaveWorldHeader(TagCompound tag) => SaveFormat.Write(tag);
	public override void SaveWorldData(TagCompound tag) => SaveFormat.Write(tag);
	public override void LoadWorldData(TagCompound tag) => SaveFormat.Check(tag);
	public override void Unload() => SaveFormat.Clear();
}
