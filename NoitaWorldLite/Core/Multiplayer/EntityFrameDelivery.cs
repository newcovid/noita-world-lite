using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>Frozen entity pages, including large visibility maps, advance only after each budgeted send succeeds.</summary>
public sealed class EntityFrameDelivery
{
	public const int MaxPageBytes = TransferPages.MaxBytes - 5;
	private EntityFrame _frame;
	private IReadOnlyList<byte[]> _logical;
	private TransferPages.Page[] _pages;
	private int _logicalIndex, _cursor;
	public bool Pending => _frame != null;
	public void Stage(EntityFrame frame, IReadOnlyList<byte[]> logicalPages)
	{
		if (Pending || frame == null || logicalPages == null || logicalPages.Count == 0 || logicalPages.Any(p => p == null || p.Length is < 1 or > MaxPageBytes))
			throw new InvalidDataException("pending entity frame");
		_frame = new EntityFrame { Tick = frame.Tick };
		_frame.Images.AddRange(frame.Images); _frame.Gone.AddRange(frame.Gone); _frame.Released.AddRange(frame.Released);
		_frame.ReleasedPaths.AddRange(frame.ReleasedPaths); _frame.PreparedImages.UnionWith(frame.PreparedImages); _frame.KeptEmitters.UnionWith(frame.KeptEmitters);
		foreach (var (id, look) in frame.Shown) _frame.Shown.Add((id, look with { Parts = look.Parts.ToArray(), Emitters = look.Emitters?.Select(e => e.Freeze()).ToArray() }));
		_logical = logicalPages.Select(p => p.ToArray()).ToArray(); _logicalIndex = _cursor = 0;
		_pages = null;
	}
	public bool TrySendNext(int peerAvailable, int serverAvailable, int reserve, int envelope,
		Func<TransferPages.Page, bool> send, out EntityFrame completed)
	{
		completed = null;
		if (!Pending) return false;
		PrepareNextPage();
		var page = _pages[_cursor];
		if (Math.Min(peerAvailable, serverAvailable) - reserve < page.Bytes + envelope || !send(page)) return false;
		if (++_cursor == _pages.Length) {
			_pages = null; _cursor = 0;
			if (++_logicalIndex == _logical.Count) { completed = _frame; Clear(); }
		}
		return true;
	}
	public void PrepareNextPage()
	{
		if (Pending) _pages ??= TransferPages.Split(Guid.NewGuid(), Pack(_logical[_logicalIndex]));
	}
	public void Clear() { _frame = null; _logical = null; _pages = null; _logicalIndex = _cursor = 0; }
	public static byte[] Pack(byte[] source)
	{
		if (source == null || source.Length is < 1 or > MaxPageBytes) throw new InvalidDataException("entity page size");
		using var compressed = new MemoryStream();
		using (var zip = new DeflateStream(compressed, CompressionLevel.Fastest, true)) zip.Write(source);
		bool useZip = compressed.Length < source.Length;
		using var output = new MemoryStream();
		using (var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, true)) { writer.Write((byte)(useZip ? 1 : 0)); writer.Write(source.Length); }
		if (useZip) compressed.WriteTo(output); else output.Write(source);
		return output.ToArray();
	}
	public static byte[] Unpack(byte[] bytes)
	{
		if (bytes == null || bytes.Length < 6 || bytes.Length > TransferPages.MaxBytes) throw new InvalidDataException("entity page bytes");
		using var input = new MemoryStream(bytes, false);
		using var reader = new BinaryReader(input);
		int mode = reader.ReadByte(), length = reader.ReadInt32();
		if (mode > 1 || length is < 1 or > MaxPageBytes || mode == 0 && length != input.Length - input.Position)
			throw new InvalidDataException("entity page header");
		byte[] result = new byte[length];
		try {
			if (mode == 0) input.ReadExactly(result);
			else { using var zip = new DeflateStream(input, CompressionMode.Decompress, true); zip.ReadExactly(result); if (zip.ReadByte() != -1) throw new InvalidDataException("entity page trailing data"); }
		}
		catch (Exception error) when (error is not InvalidDataException) { throw new InvalidDataException("entity page pixels", error); }
		return result;
	}
}
