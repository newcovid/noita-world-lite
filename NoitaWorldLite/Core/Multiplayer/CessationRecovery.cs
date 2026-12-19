using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NoitaWorld.Core.Multiplayer;

/// <summary>A client's saved receipt. The server's world balance, not this number, authorizes restoration.</summary>
public readonly record struct CessationRecovery(Guid Ticket, int Frames)
{
	public bool Present => Ticket != Guid.Empty && Frames > 0;
	public void Write(BinaryWriter writer)
	{
		if (Frames < 0 || (Ticket == Guid.Empty) != (Frames == 0)) throw new InvalidDataException("cessation recovery");
		writer.Write(Ticket.ToByteArray()); writer.Write(Frames);
	}
	public static CessationRecovery Read(BinaryReader reader)
	{
		var value = new CessationRecovery(Protocol.Guid(reader), reader.ReadInt32());
		if (value.Frames < 0 || (value.Ticket == Guid.Empty) != (value.Frames == 0)) throw new InvalidDataException("cessation recovery");
		return value;
	}
}

/// <summary>World-owned balances: issued only by gameplay, bounded by elapsed owner time, claimed by one live actor.</summary>
public sealed class CessationBalances
{
	public const int MaxGrants = 16384;
	private sealed record Grant(string Owner, int Frames);
	private readonly object _gate = new();
	private readonly Dictionary<Guid, Grant> _grants = new();
	private readonly HashSet<Guid> _claimed = new();
	public int Count { get { lock (_gate) return _grants.Count; } }
	public void Clear() { lock (_gate) { _grants.Clear(); _claimed.Clear(); } }
	public Guid Issue(string owner, int frames)
	{
		if (string.IsNullOrEmpty(owner) || Protocol.Utf8.GetByteCount(owner) > 256 || frames <= 0) return Guid.Empty;
		lock (_gate) {
			// As with existing character lore, the Terraria character name is the world-local owner identity.
			foreach (Guid old in _grants.Where(g => g.Value.Owner == owner).Select(g => g.Key).ToArray()) Revoke(old);
			if (_grants.Count >= MaxGrants) return Guid.Empty;
			Guid ticket = Guid.NewGuid();
			_grants.Add(ticket, new(owner, frames)); _claimed.Add(ticket);
			return ticket;
		}
	}
	public void Update(Guid ticket, int frames)
	{
		lock (_gate) {
			if (!_grants.TryGetValue(ticket, out Grant grant)) return;
			if (frames <= 0) { Revoke(ticket); return; }
			_grants[ticket] = grant with { Frames = Math.Min(grant.Frames, frames) };
		}
	}
	public void Release(Guid ticket, int frames) { lock (_gate) { Update(ticket, frames); _claimed.Remove(ticket); } }
	public void Revoke(Guid ticket) { lock (_gate) { _grants.Remove(ticket); _claimed.Remove(ticket); } }
	public int Claim(string owner, CessationRecovery request)
	{
		lock (_gate) {
			if (!request.Present || _claimed.Contains(request.Ticket) || !_grants.TryGetValue(request.Ticket, out Grant grant) || grant.Owner != owner)
				return 0;
			int frames = Math.Min(request.Frames, grant.Frames);
			_grants[request.Ticket] = grant with { Frames = frames }; _claimed.Add(request.Ticket);
			return frames;
		}
	}
	public byte[] Save()
	{
		lock (_gate) {
			using var memory = new MemoryStream(); using var writer = new BinaryWriter(memory);
			writer.Write((byte)1); writer.Write(_grants.Count);
			foreach (var (ticket, grant) in _grants) {
				writer.Write(ticket.ToByteArray()); Protocol.Text(writer, grant.Owner, 256); writer.Write(grant.Frames);
			}
			return memory.ToArray();
		}
	}
	public void Load(byte[] bytes)
	{
		using var reader = Protocol.Reader(bytes);
		if (reader.ReadByte() != 1) throw new InvalidDataException("cessation balances version");
		int count = reader.ReadInt32();
		if (count < 0 || count > MaxGrants) throw new InvalidDataException("cessation balances count");
		var loaded = new Dictionary<Guid, Grant>();
		for (int i = 0; i < count; i++) {
			Guid ticket = Protocol.Guid(reader); string owner = Protocol.Text(reader, 256); int frames = reader.ReadInt32();
			if (ticket == Guid.Empty || string.IsNullOrEmpty(owner) || frames <= 0 || !loaded.TryAdd(ticket, new(owner, frames)))
				throw new InvalidDataException("cessation balance");
		}
		Protocol.End(reader);
		lock (_gate) { Clear(); foreach (var (ticket, grant) in loaded) _grants.Add(ticket, grant); }
	}
}
