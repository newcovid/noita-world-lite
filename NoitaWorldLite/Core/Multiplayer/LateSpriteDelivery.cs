using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>One immutable page of a frozen snapshot. Buffers are copied in and exposed only as spans or fresh encodings.</summary>
public sealed class LateSpritePage
{
	public const int PayloadBytes = 24 * 1024;
	private const uint Signature = 0x33504C4E;
	public const int HeaderBytes = 4 + 36 + 4 + 4 + 8 + 4 + 2 + 2 + 32 + 2;
	private readonly byte[] _digest, _payload;
	public LateSpriteStream Stream { get; }
	public uint Revision { get; }
	public uint CapturedTick { get; }
	/// <summary>Server Environment.TickCount64 milliseconds at capture, not page-send or assembly time.</summary>
	public long SampledAt { get; }
	public int TotalBytes { get; }
	public int Index { get; }
	public int Count { get; }
	public ReadOnlySpan<byte> Digest => _digest;
	public ReadOnlySpan<byte> Payload => _payload;
	public int Bytes => HeaderBytes + _payload.Length;

	public LateSpritePage(LateSpriteStream stream, uint revision, uint capturedTick, long sampledAt,
		int totalBytes, int index, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> payload)
	{
		stream.Validate();
		if (revision == 0 || sampledAt < 0 || totalBytes is < 1 or > LateSpriteSnapshot.MaxBytes ||
			index < 0 || index >= (totalBytes + PayloadBytes - 1) / PayloadBytes || digest.Length != 32 ||
			payload.Length != Math.Min(PayloadBytes, totalBytes - index * PayloadBytes))
			throw new InvalidDataException("late sprite page bounds");
		Stream = stream; Revision = revision; CapturedTick = capturedTick; SampledAt = sampledAt;
		TotalBytes = totalBytes; Index = index; Count = (totalBytes + PayloadBytes - 1) / PayloadBytes;
		_digest = digest.ToArray(); _payload = payload.ToArray();
	}

	public byte[] Encode()
	{
		using var ms = new MemoryStream(Bytes);
		using var w = new BinaryWriter(ms);
		w.Write(Signature); LateSpriteSnapshot.WriteStream(w, Stream);
		w.Write(Revision); w.Write(CapturedTick); w.Write(SampledAt); w.Write(TotalBytes);
		w.Write((ushort)Index); w.Write((ushort)Count); w.Write(_digest);
		w.Write((ushort)_payload.Length); w.Write(_payload);
		return ms.ToArray();
	}

	public static LateSpritePage Decode(ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length < HeaderBytes || bytes.Length > HeaderBytes + PayloadBytes)
			throw new InvalidDataException("late sprite page bytes");
		using var ms = new MemoryStream(bytes.ToArray(), writable: false);
		using var r = new BinaryReader(ms);
		if (r.ReadUInt32() != Signature) throw new InvalidDataException("late sprite page signature");
		var stream = LateSpriteSnapshot.ReadStream(r);
		uint revision = r.ReadUInt32(), tick = r.ReadUInt32(); long at = r.ReadInt64();
		int length = r.ReadInt32(), index = r.ReadUInt16(), count = r.ReadUInt16();
		byte[] digest = Protocol.Bytes(r, 32), payload = Protocol.Bytes(r, r.ReadUInt16());
		var page = new LateSpritePage(stream, revision, tick, at, length, index, digest, payload);
		if (page.Count != count) throw new InvalidDataException("late sprite page count");
		Protocol.End(r);
		return page;
	}

	public static IReadOnlyList<LateSpritePage> Split(LateSpriteSnapshot snapshot)
	{
		if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
		byte[] bytes = snapshot.Encode(), digest = SHA256.HashData(bytes);
		var pages = new LateSpritePage[(bytes.Length + PayloadBytes - 1) / PayloadBytes];
		for (int i = 0; i < pages.Length; i++)
			pages[i] = new(snapshot.Stream, snapshot.Revision, snapshot.CapturedTick, snapshot.SampledAt,
				bytes.Length, i, digest, bytes.AsSpan(i * PayloadBytes, Math.Min(PayloadBytes, bytes.Length - i * PayloadBytes)));
		return Array.AsReadOnly(pages);
	}
}

/// <summary>At most one started group and one newer view. The caller charges actual wire traffic after sending.</summary>
public sealed class LateSpriteDelivery
{
	public const long MaxFlightMilliseconds = 30_000;
	private sealed class Pending(LateSpriteSnapshot snapshot)
	{
		internal readonly LateSpriteSnapshot Snapshot = snapshot;
		internal IReadOnlyList<LateSpritePage> Pages;
		internal int Cursor;
		internal long StartedAt;
	}
	private Pending _pending;
	private Pending _latest;
	private uint _highest;
	private long _now;
	private bool _sending;
	public LateSpriteStream Stream { get; private set; }
	public uint LastSentRevision { get; private set; }
	public int Cursor => _pending?.Cursor ?? 0;
	public uint PendingRevision => _pending?.Snapshot.Revision ?? 0;
	public uint LatestRevision => _latest?.Snapshot.Revision ?? 0;
	public bool HasPending => _pending != null;
	public long Deferred { get; private set; }
	public long Abandoned { get; private set; }

	public LateSpriteDelivery(LateSpriteStream stream) => Reset(stream);
	public void Reset(LateSpriteStream stream)
	{
		if (_sending) throw new InvalidOperationException("late sprite send callback");
		stream.Validate(); Stream = stream;
		_pending = null; _latest = null; _highest = LastSentRevision = 0;
		_now = Deferred = Abandoned = 0;
	}

	public void Stage(LateSpriteSnapshot snapshot)
	{
		if (_sending) throw new InvalidOperationException("late sprite send callback");
		if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
		if (snapshot.Stream != Stream || snapshot.Revision <= _highest)
			throw new InvalidDataException("late sprite delivery identity or revision");
		// The immutable snapshot is already validated. Coalesced views need no wire buffers until they can send.
		var next = new Pending(snapshot);
		_highest = snapshot.Revision;
		if (_pending == null || _pending.Cursor == 0) { _pending = next; _latest = null; }
		else _latest = next;
	}

	/// <summary>Return true only after send reports an actual successful send; budget failure or exceptions keep the cursor.</summary>
	public bool TrySendNext(long now, int peerAvailable, int serverAvailable, int reserveBytes,
		int envelopeBytes, Func<LateSpritePage, bool> send)
	{
		if (now < 0 || peerAvailable < 0 || serverAvailable < 0 || reserveBytes < 0 ||
			envelopeBytes is < 0 or > 64 || send == null) throw new ArgumentException("late sprite delivery arguments");
		if (_sending) throw new InvalidOperationException("late sprite send callback");
		_now = Math.Max(_now, now);
		if (_pending == null) return false;
		var current = _pending;
		int payload = Math.Min(LateSpritePage.PayloadBytes, current.Snapshot.Bytes - current.Cursor * LateSpritePage.PayloadBytes);
		long need = LateSpritePage.HeaderBytes + (long)payload + Protocol.Header + envelopeBytes + reserveBytes;
		if (need > Math.Min(peerAvailable, serverAvailable)) { Deferred++; return false; }
		current.Pages ??= LateSpritePage.Split(current.Snapshot);
		var page = current.Pages[current.Cursor];
		bool sent;
		_sending = true;
		try { sent = send(page); }
		finally { _sending = false; }
		if (!sent) return false;
		if (current.Cursor == 0) current.StartedAt = _now;
		current.Cursor++;
		if (current.Cursor == current.Pages.Count) {
			LastSentRevision = current.Snapshot.Revision;
			_pending = _latest;
			_latest = null;
		}
		return true;
	}

	/// <summary>Discard a stalled started group without marking it sent. A newer view restarts at page zero.</summary>
	public bool Expire(long now)
	{
		if (_sending) throw new InvalidOperationException("late sprite send callback");
		if (now < 0) throw new ArgumentOutOfRangeException(nameof(now));
		_now = Math.Max(_now, now);
		if (_pending == null || _pending.Cursor == 0 || _now - _pending.StartedAt < MaxFlightMilliseconds) return false;
		_pending = _latest;
		_latest = null; Abandoned++;
		return true;
	}
}

/// <summary>Only a complete validated snapshot escapes staging. A newer page zero may supersede an incomplete group.</summary>
public sealed class LateSpriteAssembly
{
	public const long MaxAssemblyMilliseconds = 30_000;
	private sealed class Pending(LateSpritePage first, long now)
	{
		internal readonly LateSpritePage First = first;
		internal readonly byte[] Bytes = new byte[first.TotalBytes];
		internal readonly bool[] Seen = new bool[first.Count];
		internal readonly long StartedAt = now;
		internal int Received;
	}
	private Pending _pending;
	private uint _highest;
	private long _now;
	public LateSpriteStream Stream { get; private set; }
	public LateSpriteSnapshot Committed { get; private set; }
	public uint PendingRevision => _pending?.First.Revision ?? 0;
	public int ReceivedPages => _pending?.Received ?? 0;
	public int PendingBytes => _pending?.Bytes.Length ?? 0;
	public long Expired { get; private set; }

	public LateSpriteAssembly(LateSpriteStream stream) => Reset(stream);
	public void Reset(LateSpriteStream stream)
	{
		stream.Validate(); Stream = stream; Committed = null;
		_pending = null; _highest = 0; _now = Expired = 0;
	}

	public bool Expire(long now)
	{
		if (now < 0) throw new ArgumentOutOfRangeException(nameof(now));
		_now = Math.Max(_now, now);
		if (_pending == null || _now - _pending.StartedAt < MaxAssemblyMilliseconds) return false;
		_pending = null; Expired++;
		return true;
	}

	public bool Accept(LateSpritePage page, long now)
	{
		if (page == null) throw new ArgumentNullException(nameof(page));
		if (page.Stream != Stream) throw new InvalidDataException("late sprite assembly stream");
		Expire(now);
		if (_pending == null || page.Revision != _pending.First.Revision) {
			if (page.Revision <= _highest) return false;
			if (page.Index != 0) throw new InvalidDataException("late sprite assembly needs page zero");
			_pending = new Pending(page, _now);
			_highest = page.Revision;
		}
		var pending = _pending; var first = pending.First;
		if (page.CapturedTick != first.CapturedTick || page.SampledAt != first.SampledAt ||
			page.TotalBytes != first.TotalBytes || page.Count != first.Count ||
			!CryptographicOperations.FixedTimeEquals(page.Digest, first.Digest))
			throw new InvalidDataException("late sprite conflicting page header");
		var target = pending.Bytes.AsSpan(page.Index * LateSpritePage.PayloadBytes, page.Payload.Length);
		if (pending.Seen[page.Index]) {
			if (!target.SequenceEqual(page.Payload)) throw new InvalidDataException("late sprite conflicting page");
			return false;
		}
		page.Payload.CopyTo(target);
		pending.Seen[page.Index] = true; pending.Received++;
		if (pending.Received != pending.Seen.Length) return false;
		try {
			if (!CryptographicOperations.FixedTimeEquals(first.Digest, SHA256.HashData(pending.Bytes)))
				throw new InvalidDataException("late sprite snapshot checksum");
			var snapshot = LateSpriteSnapshot.Decode(pending.Bytes);
			if (snapshot.Stream != Stream || snapshot.Revision != first.Revision ||
				snapshot.CapturedTick != first.CapturedTick || snapshot.SampledAt != first.SampledAt)
				throw new InvalidDataException("late sprite snapshot envelope mismatch");
			Committed = snapshot;
			return true;
		}
		finally { _pending = null; }
	}
}
