using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Prepare one large immutable image at a time without blocking the ordinary entity delta channel.</summary>
public sealed class RuntimeImageDelivery
{
	private readonly Dictionary<string, int> _ready = new(StringComparer.Ordinal);
	private TransferPages.Page[] _pages;
	private string _path;
	private int _cursor, _cost;
	public bool Pending => _pages != null;
	public int PreparedCount => _ready.Count;
	public int PreparedBytes { get; private set; }
	public bool IsPrepared(string path) => _ready.ContainsKey(path);
	public bool Request(string path, byte[] pixels)
	{
		if (_ready.ContainsKey(path)) return true;
		if (Pending) return false;
		if (!RuntimeImages.Is(path)) throw new InvalidDataException("runtime image path");
		int cost = RuntimeImages.DecodedBytes(pixels);
		if (_ready.Count >= RuntimeImagePreparation.MaxImages || PreparedBytes + cost > RuntimeImagePreparation.MaxBytes) return false;
		using var bytes = new MemoryStream();
		using (var writer = new BinaryWriter(bytes, System.Text.Encoding.UTF8, true)) {
			Protocol.Text(writer, path, 32); writer.Write(pixels.Length); writer.Write(pixels);
		}
		_pages = TransferPages.Split(Guid.NewGuid(), bytes.ToArray());
		_path = path; _cost = cost; _cursor = 0;
		return false;
	}
	public bool TrySendNext(int peerAvailable, int serverAvailable, int reserve, int envelope, Func<TransferPages.Page, bool> send)
	{
		if (!Pending) return false;
		var page = _pages[_cursor];
		if (Math.Min(peerAvailable, serverAvailable) - reserve < page.Bytes + envelope || !send(page)) return false;
		if (++_cursor == _pages.Length) {
			_ready.Add(_path, _cost); PreparedBytes += _cost;
			_pages = null; _path = null; _cost = _cursor = 0;
		}
		return true;
	}
	public string[] Unused(ISet<string> wanted) => _ready.Keys.Where(path => !wanted.Contains(path)).ToArray();
	public void Consume(IEnumerable<string> paths)
	{
		foreach (string path in paths) if (_ready.Remove(path, out int cost)) PreparedBytes -= cost;
	}
	public void Clear() { _ready.Clear(); _pages = null; _path = null; _cost = _cursor = PreparedBytes = 0; }
}

/// <summary>Client preparation remains separate from live textures until a complete entity page refers to it.</summary>
public sealed class RuntimeImagePreparation
{
	public const int MaxImages = 128, MaxBytes = 64 * 1024 * 1024;
	private TransferPages _pages = new();
	private readonly Dictionary<string, RuntimePixels> _ready = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int> _costs = new(StringComparer.Ordinal);
	public IReadOnlyDictionary<string, RuntimePixels> Ready => _ready;
	public int Bytes { get; private set; }
	public bool Accept(TransferPages.Page page, long now)
	{
		byte[] complete = _pages.Accept(page, now);
		if (complete == null) return false;
		using var stream = new MemoryStream(complete, false);
		using var reader = new BinaryReader(stream);
		string path = Protocol.Text(reader, 32); int count = reader.ReadInt32();
		if (!RuntimeImages.Is(path) || _ready.ContainsKey(path) || count is < RuntimeImages.HeaderBytes or > RuntimeImages.MaxEncoded ||
			count != stream.Length - stream.Position) throw new InvalidDataException("prepared runtime image");
		byte[] encoded = reader.ReadBytes(count);
		int cost = RuntimeImages.DecodedBytes(encoded);
		if (_ready.Count >= MaxImages || Bytes + cost > MaxBytes) throw new InvalidDataException("runtime image preparation capacity");
		RuntimePixels pixels = RuntimeImages.Decode(encoded);
		_ready.Add(path, pixels); _costs.Add(path, cost); Bytes += cost;
		return true;
	}
	public void Consume(IEnumerable<string> paths)
	{
		foreach (string path in paths) if (_ready.Remove(path)) { Bytes -= _costs[path]; _costs.Remove(path); }
	}
	public void Clear() { _pages = new(); _ready.Clear(); _costs.Clear(); Bytes = 0; }
}
