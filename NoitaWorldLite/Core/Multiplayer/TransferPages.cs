using System;
using System.IO;
using System.Security.Cryptography;
using NoitaWorld.Core.Entities;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>One bounded transfer per connection. Duplicate pages are identical or rejected; partial graphs never escape.</summary>
public sealed class TransferPages
{
	public const int PageBytes = 24 * 1024, HeaderBytes = 16 + 4 + 4 + 32 + 2, MaxBytes = EntityTransferSnapshot.MaxBytes + 512;
	public sealed record Page(Guid Message, int Length, int Index, byte[] Digest, byte[] Data)
	{
		public int Bytes => HeaderBytes + Data.Length;
		public void Write(BinaryWriter w) { Validate(); w.Write(Message.ToByteArray()); w.Write(Length); w.Write(Index); w.Write(Digest); w.Write((ushort)Data.Length); w.Write(Data); }
		public static Page Read(BinaryReader r)
		{
			var p = new Page(Protocol.Guid(r), r.ReadInt32(), r.ReadInt32(), Protocol.Bytes(r, 32), Protocol.Bytes(r, r.ReadUInt16()));
			p.Validate(); return p;
		}
		internal void Validate()
		{
			if (Message == Guid.Empty || Length is < 1 or > MaxBytes || Index < 0 || Index >= (Length + PageBytes - 1) / PageBytes || Digest.Length != 32 || Data.Length != Math.Min(PageBytes, Length - Index * PageBytes))
				throw new InvalidDataException("transfer page bounds");
		}
	}
	private Guid _message;
	private byte[] _bytes, _digest;
	private bool[] _seen;
	private int _received;
	public long LastAt { get; private set; }
	public static Page[] Split(Guid message, byte[] bytes)
	{
		if (bytes.Length is < 1 or > MaxBytes || message == Guid.Empty) throw new InvalidDataException("transfer payload bounds");
		var digest = SHA256.HashData(bytes); var pages = new Page[(bytes.Length + PageBytes - 1) / PageBytes];
		for (int i = 0; i < pages.Length; i++) pages[i] = new(message, bytes.Length, i, digest, bytes.AsSpan(i * PageBytes, Math.Min(PageBytes, bytes.Length - i * PageBytes)).ToArray());
		return pages;
	}
	public byte[] Accept(Page page, long now)
	{
		page.Validate();
		if (_bytes == null || now - LastAt > 30_000) {
			_message = page.Message; _bytes = new byte[page.Length]; _digest = page.Digest;
			_seen = new bool[(page.Length + PageBytes - 1) / PageBytes]; _received = 0;
		}
		if (_message != page.Message || _bytes.Length != page.Length || !_digest.AsSpan().SequenceEqual(page.Digest)) throw new InvalidDataException("interleaved transfer pages");
		LastAt = now;
		var target = _bytes.AsSpan(page.Index * PageBytes, page.Data.Length);
		if (_seen[page.Index]) { if (!target.SequenceEqual(page.Data)) throw new InvalidDataException("conflicting transfer page"); }
		else { page.Data.CopyTo(target); _seen[page.Index] = true; _received++; }
		if (_received != _seen.Length) return null;
		byte[] complete = _bytes, expectedDigest = _digest;
		_bytes = null; _digest = null; _seen = null; _received = 0; _message = Guid.Empty;
		if (!CryptographicOperations.FixedTimeEquals(expectedDigest, SHA256.HashData(complete))) throw new InvalidDataException("transfer payload checksum");
		return complete;
	}
}
