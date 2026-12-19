using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NoitaWorld.Core.Audio;

/// <summary>Looks up authored events without starting the local playback process.</summary>
internal sealed class InstalledAudioEvents
{
	private const int IndexMask = 0x00ffffff;
	private readonly Dictionary<string, Guid> _events = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<Guid, (string Bank, bool LimitsVoices)> _banks = new();

	internal InstalledAudioEvents(string directory)
	{
		using (var strings = Open(Path.Combine(directory, "Master Bank.strings.bank"))) {
			long project = ReadProject(strings);
			var (start, end) = Find(strings, project, "STDT"u8);
			strings.BaseStream.Position = start;
			ReadNames(strings.ReadBytes(checked((int)(end - start))));
		}
		foreach (string file in Directory.EnumerateFiles(directory, "*.bank")) {
			using var bank = Open(file);
			long project = ReadProject(bank);
			var (start, end) = Find(bank, project, "LIST"u8, "EVTS"u8);
			bank.BaseStream.Position = start;
			string name = "data/audio/Desktop/" + Path.GetFileName(file);
			while (bank.BaseStream.Position < end) {
				var (eventStart, eventEnd) = Find(bank, end, "LIST"u8, "EVNT"u8);
				if (eventStart == eventEnd) break;
				bank.BaseStream.Position = eventStart;
				var (fields, fieldsEnd) = Find(bank, eventEnd, "EVTB"u8);
				if (fieldsEnd - fields >= 16) {
					bank.BaseStream.Position = fields;
					var id = new Guid(bank.ReadBytes(16));
					var properties = bank.ReadBytes(checked((int)(fieldsEnd - fields - 16)));
					_banks.TryAdd(id, (name, HasVoiceLimit(properties)));
				}
				bank.BaseStream.Position = eventEnd + (eventEnd & 1);
			}
		}
	}

	internal bool TryResolve(string eventPath, out string bank)
	{
		bank = null;
		if (!_events.TryGetValue(eventPath, out Guid id)) return false;
		bank = _banks.GetValueOrDefault(id).Bank;
		return true;
	}

	internal bool TryGetVoice(string path, out Guid id, out bool limitsVoices)
	{
		limitsVoices = false;
		if (!_events.TryGetValue(path, out id) || !_banks.TryGetValue(id, out var data)) return false;
		limitsVoices = data.LimitsVoices;
		return true;
	}

	private static bool HasVoiceLimit(ReadOnlySpan<byte> fields)
	{
		ReadOnlySpan<byte> name = "stealing_policy_custom"u8;
		int start = fields.IndexOf(name);
		if (start < 6 || start + name.Length + 4 > fields.Length) return false;
		var property = fields[(start - 6)..];
		float limit = BinaryPrimitives.ReadSingleLittleEndian(property[(6 + name.Length)..]);
		// A float user property stores its type, payload size, and length-prefixed name before the value.
		return BinaryPrimitives.ReadUInt16LittleEndian(property) == 2 &&
			BinaryPrimitives.ReadUInt16LittleEndian(property[2..]) == name.Length + 6 &&
			BinaryPrimitives.ReadUInt16LittleEndian(property[4..]) == name.Length &&
			float.IsFinite(limit) && limit > 0;
	}

	private void ReadNames(ReadOnlySpan<byte> data)
	{
		// STDT version 1 stores a radix tree, an indexed GUID array and the UTF-8 suffix pool.
		if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 1)
			throw new InvalidDataException("Unsupported FMOD Studio string table.");
		int cursor = 4;
		ReadOnlySpan<byte> nodes = ReadArray(data, ref cursor, 8);
		ReadOnlySpan<byte> guids = ReadArray(data, ref cursor, 16);
		if (nodes.IsEmpty || data.Length - cursor < 2)
			throw new InvalidDataException("Incomplete FMOD Studio string table.");
		int size = BinaryPrimitives.ReadUInt16LittleEndian(data[cursor..]);
		if (size > data.Length - cursor - 2)
			throw new InvalidDataException("Truncated FMOD Studio string pool.");
		var visited = new bool[nodes.Length / 8];
		Visit(0, "", nodes, guids, data.Slice(cursor + 2, size), visited);
	}

	private static ReadOnlySpan<byte> ReadArray(ReadOnlySpan<byte> data, ref int cursor, int stride)
	{
		if (data.Length - cursor < 4 || BinaryPrimitives.ReadUInt16LittleEndian(data[(cursor + 2)..]) != stride)
			throw new InvalidDataException("Invalid FMOD Studio string table array.");
		int encodedCount = BinaryPrimitives.ReadUInt16LittleEndian(data[cursor..]);
		if ((encodedCount & 1) == 0)
			throw new InvalidDataException("Invalid FMOD Studio string table array.");
		int length = (encodedCount >> 1) * stride;
		cursor += 4;
		if (length > data.Length - cursor)
			throw new InvalidDataException("Truncated FMOD Studio string table array.");
		var array = data.Slice(cursor, length);
		cursor += length;
		return array;
	}

	private void Visit(int index, string prefix, ReadOnlySpan<byte> nodes, ReadOnlySpan<byte> guids,
		ReadOnlySpan<byte> strings, bool[] visited)
	{
		if ((uint)index >= visited.Length || visited[index])
			throw new InvalidDataException("Invalid FMOD Studio string node.");
		visited[index] = true;
		var node = nodes.Slice(index * 8, 8);
		int offset = BinaryPrimitives.ReadInt32LittleEndian(node) & IndexMask;
		int children = node[7];
		if (offset == IndexMask && index != 0 && children != 0)
			throw new InvalidDataException("Invalid FMOD Studio empty string branch.");
		if (offset != IndexMask) {
			int length = offset < strings.Length ? strings[offset..].IndexOf((byte)0) : -1;
			if (length <= 0)
				throw new InvalidDataException("Invalid FMOD Studio string suffix.");
			prefix += Encoding.UTF8.GetString(strings.Slice(offset, length));
		}
		const string eventPrefix = "event:/";
		if (!prefix.StartsWith(eventPrefix, StringComparison.OrdinalIgnoreCase) &&
			!eventPrefix.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			return;
		if (prefix.Length > 384)
			throw new InvalidDataException("FMOD Studio event path is too long.");
		int indexOrGuid = BinaryPrimitives.ReadInt32LittleEndian(node[4..]) & IndexMask;
		if (children == 0) {
			if (indexOrGuid >= guids.Length / 16)
				throw new InvalidDataException("Invalid FMOD Studio event GUID index.");
			if (!_events.TryAdd(prefix, new Guid(guids.Slice(indexOrGuid * 16, 16))))
				throw new InvalidDataException("Duplicate FMOD Studio event path.");
		}
		else
			for (int i = 0; i < children; i++)
				Visit(indexOrGuid + i, prefix, nodes, guids, strings, visited);
	}

	private static BinaryReader Open(string file) => new(File.OpenRead(file));

	private static long ReadProject(BinaryReader reader)
	{
		if (reader.ReadUInt32() != FourCC("RIFF"u8))
			throw new InvalidDataException("Invalid FMOD Studio bank header.");
		long end = reader.ReadUInt32() + 8L;
		if (end > reader.BaseStream.Length || reader.ReadUInt32() != FourCC("FEV "u8))
			throw new InvalidDataException("Incomplete FMOD Studio bank.");
		var (start, project) = Find(reader, end, "LIST"u8, "PROJ"u8);
		reader.BaseStream.Position = start;
		return project;
	}

	private static (long Start, long End) Find(BinaryReader reader, long limit, ReadOnlySpan<byte> tag, ReadOnlySpan<byte> list = default)
	{
		uint id = FourCC(tag);
		var stream = reader.BaseStream;
		while (limit - stream.Position >= 8) {
			uint type = reader.ReadUInt32();
			uint size = reader.ReadUInt32();
			long end = stream.Position + size;
			if (end > limit)
				throw new InvalidDataException("Truncated FMOD Studio bank chunk.");
			if (type == id && (list.IsEmpty || size >= 4 && reader.ReadUInt32() == FourCC(list)))
				return (stream.Position, end);
			stream.Position = end + (size & 1);
		}
		return (limit, limit);
	}

	private static uint FourCC(ReadOnlySpan<byte> name) => BinaryPrimitives.ReadUInt32LittleEndian(name);
}
