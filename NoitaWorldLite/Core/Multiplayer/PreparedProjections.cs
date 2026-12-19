using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>An immutable captured chunk against the peer's particular acknowledged baseline.</summary>
public readonly record struct ProjectionKey(ChunkKey Chunk, uint Revision, uint Baseline, bool Terrain = false);

/// <summary>Large matter and terrain encodings are prepared without occupying the live projection batch.</summary>
public sealed class ProjectionPreparation
{
	public const int MetadataBytes = 61;
	private readonly Dictionary<ProjectionKey, (Guid Id, EncodedProjection Value)> _ready = new();
	private TransferPages.Page[] _pages;
	private ProjectionKey _key;
	private EncodedProjection _value;
	private int _cursor;
	public bool Pending => _pages != null;
	public bool PendingBaseline => Pending && _key.Baseline == 0;
	public int PreparedCount => _ready.Count;
	public int PreparedBytes { get; private set; }
	public static bool Required(EncodedProjection value) => MetadataBytes + 1 + value.WireLength > Protocol.MaxBody;
	public Guid Id(ProjectionKey key) => _ready[key].Id;
	public bool Request(ProjectionKey key, EncodedProjection value)
	{
		if (_ready.TryGetValue(key, out var previous)) {
			if (previous.Value.Codec != value.Codec || previous.Value.Changed != value.Changed || previous.Value.RawLength != value.RawLength || previous.Value.Compressed != value.Compressed ||
				previous.Value.Checksum != value.Checksum || !previous.Value.Data.AsSpan().SequenceEqual(value.Data))
				throw new InvalidDataException("prepared projection changed");
			return true;
		}
		if (Pending) return false;
		if (key.Revision == 0 || !Required(value)) throw new InvalidDataException("projection preparation identity");
		if (_ready.Count >= PreparedProjections.MaxEntries || PreparedBytes + value.WireLength > PreparedProjections.MaxBytes) return false;
		using var output = new MemoryStream();
		using (var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, true)) value.Write(writer);
		if (output.Length > PreparedProjections.MaxPayload) throw new InvalidDataException("projection preparation size");
		_pages = TransferPages.Split(Guid.NewGuid(), output.ToArray()); _cursor = 0; _key = key; _value = value;
		return false;
	}
	public bool TrySendNext(int peerAvailable, int serverAvailable, int reserve, int envelope, Func<TransferPages.Page, bool> send)
	{
		if (!Pending) return false;
		var page = _pages[_cursor];
		if (Math.Min(peerAvailable, serverAvailable) - reserve < page.Bytes + envelope || !send(page)) return false;
		if (++_cursor == _pages.Length) {
			_ready.Add(_key, (page.Message, _value)); PreparedBytes += _value.WireLength;
			_pages = null; _value = null; _key = default; _cursor = 0;
		}
		return true;
	}
	public ProjectionKey[] Unused(ISet<ProjectionKey> wanted) => _ready.Keys.Where(key => !wanted.Contains(key)).ToArray();
	public void Consume(IEnumerable<ProjectionKey> keys)
	{
		foreach (var key in keys) if (_ready.Remove(key, out var entry)) PreparedBytes -= entry.Value.WireLength;
	}
	public void Clear() { _ready.Clear(); _pages = null; _value = null; _key = default; _cursor = PreparedBytes = 0; }
}

/// <summary>Only a complete, checksum-validated encoding can later be consumed by a normal projection batch.</summary>
public sealed class PreparedProjections
{
	public const int MaxEntries = 64, MaxBytes = 4 * 1024 * 1024;
	public const int MaxPayload = EncodedProjection.Header + EncodedProjection.MaxRaw;
	private TransferPages _pages = new();
	private readonly Dictionary<Guid, EncodedProjection> _ready = new();
	public int Count => _ready.Count;
	public int Bytes { get; private set; }
	public bool TryGet(Guid id, out EncodedProjection value) => _ready.TryGetValue(id, out value);
	public bool Accept(TransferPages.Page page, long now)
	{
		if (page.Length is < 1 or > MaxPayload) throw new InvalidDataException("prepared projection size");
		byte[] bytes = _pages.Accept(page, now);
		if (bytes == null) return false;
		if (_ready.ContainsKey(page.Message) || _ready.Count >= MaxEntries || Bytes + bytes.Length > MaxBytes)
			throw new InvalidDataException("prepared projection capacity");
		using var input = new MemoryStream(bytes, false); using var reader = new BinaryReader(input);
		EncodedProjection value = EncodedProjection.Read(reader); Protocol.End(reader);
		if (!ProjectionPreparation.Required(value)) throw new InvalidDataException("projection preparation not needed");
		_ = value.Inflate();
		_ready.Add(page.Message, value); Bytes += value.WireLength;
		return true;
	}
	public void Consume(IEnumerable<Guid> ids)
	{
		foreach (var id in ids) if (_ready.Remove(id, out var value)) Bytes -= value.WireLength;
	}
	public void Clear() { _pages = new(); _ready.Clear(); Bytes = 0; }
}
