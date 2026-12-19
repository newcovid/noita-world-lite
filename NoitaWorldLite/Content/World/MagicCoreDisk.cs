using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NoitaWorld.Content.Multiplayer;
using Terraria.DataStructures;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.World;

/// <summary>Read the current native world and the exact tML tile overlay and Unit from its sidecar.</summary>
internal static class MagicCoreDisk
{
	internal readonly record struct Frame(string Mod, string Tile, short X, short Y);
	internal sealed record Receipt(Guid Generation, Frame[] Frames, string Items, string Native, string Sidecar);

	internal static Receipt Read(string path, Guid world, Point16 point)
	{
		using var native = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		using var sidecar = File.Open(Path.ChangeExtension(path, ".twld"), FileMode.Open, FileAccess.Read, FileShare.Read);
		if (NaturalPotionDiskReader.ReadNativeWorld(native, out var sections) != world)
			throw new InvalidDataException("The Core receipt belongs to a different native world.");
		using var reader = new BinaryReader(native, System.Text.Encoding.UTF8, leaveOpen: true);
		native.Position = sections[0];
		reader.ReadString(); // world name
		reader.ReadString(); // seed
		reader.ReadUInt64(); // generator
		reader.ReadBytes(16); // world identity
		reader.ReadInt32(); // local world number
		native.Position += sizeof(int) * 4; // boundaries
		int height = reader.ReadInt32(), width = reader.ReadInt32();
		if (point.X < 0 || point.Y < 0 || point.X + 1 >= width || point.Y + 1 >= height ||
			width is <= 0 or > short.MaxValue || height is <= 0 or > short.MaxValue)
			throw new InvalidDataException("The Core footprint is outside the verified native world.");
		if (!IsEmptyNativeFootprint(reader, sections[0], sections[1], sections[2], width, height, point))
			throw new InvalidDataException("The native Core footprint contains a vanilla tile beneath its mod overlay.");

		var root = NaturalPotionDiskReader.ReadCompleteSidecar(sidecar);
		var unit = root.GetList<TagCompound>("tileEntities").Where(row => row.GetString("mod") == "MagicStorage" &&
			row.GetString("name") == "TEStorageUnit" && row.GetShort("X") == point.X && row.GetShort("Y") == point.Y)
			.Take(2).ToArray();
		if (unit is not [var exact])
			throw new InvalidDataException("The native Magic Storage Unit is missing or duplicated.");
		var records = root.GetList<TagCompound>("modData").Where(row => row.GetString("mod") == NaturalPotionPayload.ModName &&
			row.GetString("name") == "MagicStorageCoreInsertion").Take(2).ToArray();
		if (records is not [var record])
			throw new InvalidDataException("The saved Unit generation record is missing or duplicated.");
		var generations = record.GetCompound("data").GetList<TagCompound>("units").Where(row =>
			row.GetShort("x") == point.X && row.GetShort("y") == point.Y).Take(2).ToArray();
		if (generations is not [var mark] || !Guid.TryParseExact(mark.GetString("id"), "N", out var generation) || generation == Guid.Empty)
			throw new InvalidDataException("The saved Core insertion Unit has no exact generation.");

		var frames = ReadOverlay(root.GetCompound("tiles"), width, height, point);
		native.Position = sidecar.Position = 0;
		return new(generation, frames, ItemsDigest(exact.GetCompound("data").GetList<TagCompound>("Items")),
			Convert.ToHexString(SHA256.HashData(native)), Convert.ToHexString(SHA256.HashData(sidecar)));
	}

	internal static string ItemsDigest(IEnumerable<TagCompound> items) =>
		PotionStorageLedger.Digest(new TagCompound { ["items"] = items.ToList() });

	private static Frame[] ReadOverlay(TagCompound tag, int width, int height, Point16 point)
	{
		if (!tag.ContainsKey("wallData"))
			throw new InvalidDataException("The Core footprint requires the installed tML tile overlay format.");
		using var stream = new MemoryStream(tag.GetByteArray("tileData"), writable: false);
		using var reader = new BinaryReader(stream);
		var mapping = tag.GetList<TagCompound>("tileMap").ToDictionary(row => row.Get<ushort>("value"));
		var frames = new Frame[4];
		int count = 0;
		for (int x = 0; x < width; x++) {
			for (int y = 0; y < height; y++) {
				ushort type = reader.ReadUInt16();
				bool target = x >= point.X && x <= point.X + 1 && y >= point.Y && y <= point.Y + 1;
				if (type == 0) continue;
				if (!mapping.TryGetValue(type, out var row))
					throw new InvalidDataException("The tML overlay tile has no saved type mapping.");
				reader.ReadByte(); // paint
				bool framed = row.GetBool("framed");
				short fx = framed ? reader.ReadInt16() : (short)-1;
				short fy = framed ? reader.ReadInt16() : (short)-1;
				if (!target) continue;
				if (!framed || row.GetString("mod") != "MagicStorage" || row.GetString("name") != "StorageUnit")
					throw new InvalidDataException("The tML overlay has another block in the reserved Unit footprint.");
				frames[(x - point.X) + (y - point.Y) * 2] = new("MagicStorage", "StorageUnit", fx, fy);
				count++;
			}
		}
		if (count != 4 || stream.Position != stream.Length)
			throw new InvalidDataException("The exact four Core frames are missing or the actual TileIO layout disagrees.");
		return frames;
	}

	private static bool IsEmptyNativeFootprint(BinaryReader reader, int header, int start, int end,
		int width, int height, Point16 point)
	{
		Stream stream = reader.BaseStream;
		stream.Position = 24 + sizeof(short) + 11 * sizeof(int);
		int tileTypes = reader.ReadUInt16();
		byte[] framed = reader.ReadBytes((tileTypes + 7) / 8);
		if (stream.Position != header)
			throw new InvalidDataException("The native frame table ends outside its verified header.");
		stream.Position = start;
		for (int x = 0; x < width; x++) {
			for (int y = 0; y < height; y++) {
				byte first = reader.ReadByte();
				byte second = (first & 1) != 0 ? reader.ReadByte() : (byte)0;
				byte third = (second & 1) != 0 ? reader.ReadByte() : (byte)0;
				if ((third & 1) != 0) reader.ReadByte();
				bool active = (first & 2) != 0;
				if (active) {
					int type = (first & 32) != 0 ? reader.ReadUInt16() : reader.ReadByte();
					if (type >= tileTypes) throw new InvalidDataException("Invalid native tile type.");
					if ((framed[type / 8] & (1 << (type % 8))) != 0) stream.Position += 4;
					if ((third & 8) != 0) reader.ReadByte();
				}
				if ((first & 4) != 0) {
					reader.ReadByte();
					if ((third & 16) != 0) reader.ReadByte();
				}
				if ((first & 24) != 0) reader.ReadByte();
				if ((third & 64) != 0) reader.ReadByte();
				int repeat = (first >> 6) switch { 0 => 0, 1 => reader.ReadByte(), _ => reader.ReadInt16() };
				if (repeat < 0 || y + repeat >= height || stream.Position > end)
					throw new InvalidDataException("Invalid native tile run.");
				if (active && x >= point.X && x <= point.X + 1 && y <= point.Y + 1 && y + repeat >= point.Y)
					return false;
				y += repeat;
			}
		}
		if (stream.Position != end) throw new InvalidDataException("The native tile runs do not end at the next section.");
		return true;
	}
}
