using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NoitaWorld.Core.Data;

/// <summary>
/// Reader for Noita's data.wak: a 16-byte header (0, fileCount, tableEnd, 0) followed by a table of
/// (uint offset, uint size, uint nameLength, utf8 name) entries; file contents are stored uncompressed.
/// </summary>
public sealed class WakArchive : IDisposable
{
	internal const uint MaxEntries = 250_000;
	internal const uint MaxNameBytes = 2048;

	private readonly FileStream _stream;
	private readonly object _lock = new();
	// Native XML references use mixed case (Lukki limbs, Kolmi limbs and boss eyes), while archive names are lower-case.
	// Match the game's resource lookup without rewriting the original names exposed through Names.
	private readonly Dictionary<string, (uint Offset, uint Size)> _entries = new(StringComparer.OrdinalIgnoreCase);

	public string Path { get; }
	public IReadOnlyCollection<string> Names => _entries.Keys;

	public WakArchive(string path)
	{
		Path = path;
		_stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
		try {
			long streamLength = _stream.Length;
			if (streamLength < 16)
				throw new EndOfStreamException("Truncated WAK header.");
			using var reader = new BinaryReader(_stream, Encoding.UTF8, leaveOpen: true);
			reader.ReadUInt32();
			uint count = reader.ReadUInt32();
			reader.ReadUInt32();
			reader.ReadUInt32();
			if (count > MaxEntries)
				throw new InvalidDataException("WAK entry count exceeds limit.");
			for (uint i = 0; i < count; i++) {
				uint offset = reader.ReadUInt32();
				uint size = reader.ReadUInt32();
				uint nameLength = reader.ReadUInt32();
				if (nameLength == 0 || nameLength > MaxNameBytes)
					throw new InvalidDataException("WAK entry name length is out of bounds.");
				byte[] nameBytes = reader.ReadBytes((int)nameLength);
				if (nameBytes.Length != (int)nameLength)
					throw new EndOfStreamException("Truncated WAK entry name.");
				if (offset > streamLength || size > streamLength - offset || (size > 0 && offset < 16))
					throw new InvalidDataException("WAK entry payload exceeds archive bounds.");
				string name = Encoding.UTF8.GetString(nameBytes);
				_entries[Normalize(name)] = (offset, size);
			}
		} catch {
			_stream.Dispose();
			throw;
		}
	}

	public static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

	public bool Contains(string path) => _entries.ContainsKey(Normalize(path));

	public byte[] Read(string path) => Read(path, int.MaxValue);

	internal byte[] Read(string path, int maxBytes)
	{
		if (!_entries.TryGetValue(Normalize(path), out var e))
			throw new FileNotFoundException("Not in data.wak: " + path);
		if (maxBytes < 0 || e.Size > (uint)maxBytes)
			throw new InvalidDataException("WAK entry exceeds byte limit");
		lock (_lock) {
			long streamLength = _stream.Length;
			if (e.Offset > streamLength || e.Size > streamLength - e.Offset)
				throw new InvalidDataException("WAK entry payload exceeds archive bounds.");
			var buffer = new byte[e.Size];
			if (e.Size > 0) {
				_stream.Position = e.Offset;
				_stream.ReadExactly(buffer);
			}
			return buffer;
		}
	}

	public void Dispose() => _stream.Dispose();
}
