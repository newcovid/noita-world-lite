using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Terraria;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Read the actual slot from the native chest table with its tML ItemIO overlay.</summary>
internal static class PotionChestDisk
{
	private const int MaxNativeChests = 8000;

	internal sealed record Slot(short Stack, int Type, byte Prefix, TagCompound ItemData);
	internal sealed record Receipt(Guid World, int X, int Y, int Index, Slot Item, Guid Endpoint, string NativeHash, string SidecarHash);

	internal static Receipt Read(string path, Guid world, int x, int y, int slot)
	{
		using var native = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		using var sidecar = File.Open(Path.ChangeExtension(path, ".twld"), FileMode.Open, FileAccess.Read, FileShare.Read);
		if (NaturalPotionDiskReader.ReadNativeWorld(native, out var sections) != world)
			throw new InvalidDataException("The verified chest files belong to a different world.");
		Slot primary = ReadNative(native, sections[2], sections[3], x, y, slot);
		var root = NaturalPotionDiskReader.ReadCompleteSidecar(sidecar);
		var rows = root.GetList<TagCompound>("chests")
			.Where(row => row.GetInt("x") == x && row.GetInt("y") == y).Take(2).ToArray();
		if (rows.Length > 1)
			throw new InvalidDataException("The actual chest overlay is ambiguous.");
		if (rows.Length == 1) {
			var entries = rows[0].GetList<TagCompound>("items")
				.Where(row => row.GetShort("slot") == slot).Take(2).ToArray();
			if (entries.Length > 1)
				throw new InvalidDataException("The actual chest slot has more than one ItemIO overlay.");
			if (entries is [var item]) primary = primary with { ItemData = item };
		}

		native.Position = 0;
		sidecar.Position = 0;
		var generations = root.GetList<TagCompound>("modData").Where(row =>
			row.GetString("mod") == NaturalPotionPayload.ModName && row.GetString("name") == nameof(PotionStorageChest))
			.SelectMany(row => row.GetCompound("data").GetList<TagCompound>(PotionStorageChest.Generations))
			.Where(row => row.GetInt("x") == x && row.GetInt("y") == y).Take(2).ToArray();
		Guid endpoint = Guid.Empty;
		if (generations.Length > 1 || generations is [var mark] &&
			(!Guid.TryParseExact(mark.GetString("id"), "N", out endpoint) || endpoint == Guid.Empty))
			throw new InvalidDataException("The actual chest endpoint generation is ambiguous.");
		return new(world, x, y, slot, primary, endpoint,
			Convert.ToHexString(SHA256.HashData(native)), Convert.ToHexString(SHA256.HashData(sidecar)));
	}

	private static Slot ReadNative(Stream stream, int start, int end, int x, int y, int slot)
	{
		if ((uint)slot >= Chest.maxItems)
			throw new ArgumentOutOfRangeException(nameof(slot));
		stream.Position = start;
		using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), leaveOpen: true);
		int count = reader.ReadInt16();
		int capacity = reader.ReadInt16();
		if (count < 0 || count > MaxNativeChests || capacity != Chest.maxItems)
			throw new InvalidDataException("The actual installed native chest table has an invalid size.");

		Slot result = null;
		for (int chest = 0; chest < count; chest++) {
			int actualX = reader.ReadInt32(), actualY = reader.ReadInt32();
			bool target = actualX == x && actualY == y;
			if (target && result != null)
				throw new InvalidDataException("The native chest coordinates are duplicated.");
			reader.ReadString(); // Native chest name, including the default empty name.
			for (int index = 0; index < capacity; index++) {
				short stack = reader.ReadInt16();
				int type = stack != 0 ? reader.ReadInt32() : 0;
				byte prefix = stack != 0 ? reader.ReadByte() : (byte)0;
				if (target && index == slot)
					result = new(stack < 0 ? (short)1 : stack, type, prefix, null);
			}
			if (stream.Position > end)
				throw new InvalidDataException("A native chest extends beyond the verified section.");
		}
		if (stream.Position != end || result == null)
			throw new InvalidDataException("The native chest is missing or the chest section has extra bytes.");
		return result;
	}
}
