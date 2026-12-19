using NoitaWorld.Core;
using System;
using System.Collections.Generic;
using System.IO;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

// Receipts describe the value actually read by formal Lua, including an external mod's changes.
// Checkpoints and mutations supply values for later casts; readers only pay for properties they used.
internal static class CastScriptDelivery
{
	private const byte Batch = 0, Page = 1, Resample = 2;
	private const int QueueLimit = 256 * 1024;
	private sealed class Delivery(NetworkPeer peer)
	{
		internal readonly NetworkPeer Peer = peer;
		internal readonly Queue<(byte Kind, byte[] Bytes)> Pending = new();
		internal int Bytes;
		internal bool Omitted, Told;
		internal void Overflow() { Pending.Clear(); Bytes = 0; Omitted = true; }
	}
	private static readonly Dictionary<uint, Delivery> Owners = new();
	private static long _sequence;
	private static TransferPages _received = new();

	internal static void WriteBaseline(NetworkPeer peer, SpellWorld world, BinaryWriter writer)
	{
		uint actor = peer.Guard.ActorSession;
		if (!Owners.TryGetValue(actor, out var state) || state.Peer != peer) Owners[actor] = state = new(peer);
		if (state.Omitted) { SendReset(state); state.Omitted = state.Told = false; }
		writer.Write(_sequence);
		var stream = writer.BaseStream;
		long header = stream.Position;
		writer.Write(0); writer.Write(true);
		int count = 0;
		bool complete = true;
		foreach (var (address, value) in world.CaptureScriptValues()) {
			long start = stream.Position;
			try {
				address.Write(writer); EntityTransferCodec.Value(writer, value);
				if (stream.Position - header <= EntityTransferSnapshot.MaxBytes / 2) { count++; continue; }
			}
			catch (InvalidDataException) { }
			stream.Position = start; stream.SetLength(start); complete = false;
		}
		long end = stream.Position;
		stream.Position = header; writer.Write(count); writer.Write(complete); stream.Position = end;
	}
	internal static void ReadBaseline(OwnerSpellWorld world, BinaryReader reader)
	{
		long order = reader.ReadInt64();
		if (order < 0) throw new InvalidDataException("cast Lua baseline sequence");
		int count = EntityTransferCodec.Count(reader, EntityTransferSnapshot.MaxBytes / 5);
		bool complete = reader.ReadBoolean();
		var values = new Dictionary<CastScriptAddress,object>();
		for (int i = 0; i < count; i++) {
			var address = CastScriptAddress.Read(reader);
			if (!values.TryAdd(address, EntityTransferCodec.Value(reader))) throw new InvalidDataException("duplicate cast Lua field");
		}
		world.ScriptState.Sample(order, values, complete);
	}
	internal static void Record(CastScriptAddress address, object value, bool write, CastEventKey? key)
	{
		if (Owners.Count == 0) return;
		Delivery owner = null;
		if (key is { } k) Owners.TryGetValue(k.Cast.ActorSession, out owner);
		if (!write && owner == null) return;
		var fact = new CastScriptFact(++_sequence, key, write, address, value);
		if (owner != null) QueueFact(owner, fact);
		if (write) foreach (var state in Owners.Values) if (state != owner) QueueFact(state, fact with { Event = null });
	}
	private static void QueueFact(Delivery state, CastScriptFact fact)
	{
		if (state.Omitted) return;
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		try { fact.Encode(writer); }
		catch (InvalidDataException) { state.Overflow(); return; }
		if (bytes.Length > QueueLimit - state.Bytes) { state.Overflow(); return; }
		byte[] payload = bytes.ToArray();
		if (payload.Length <= Protocol.MaxBody - 3) {
			state.Pending.Enqueue((Batch, payload)); state.Bytes += payload.Length;
		} else foreach (var page in TransferPages.Split(Guid.NewGuid(), payload)) {
			using var buffer = new MemoryStream(page.Bytes);
			using var part = new BinaryWriter(buffer);
			page.Write(part);
			var data = buffer.ToArray();
			state.Pending.Enqueue((Page, data)); state.Bytes += data.Length;
		}
	}
	private static void SendReset(Delivery state)
	{
		if (state.Told) return;
		NetworkSession.Send(state.Peer, PacketKind.CastScriptState, w => w.Write(Resample));
		state.Told = true;
	}
	internal static bool Flush(NetworkPeer peer)
	{
		if (!Owners.TryGetValue(peer.Guard.ActorSession, out var state) || state.Peer != peer) return true;
		if (state.Omitted) { SendReset(state); return true; }
		if (state.Pending.Count == 0) return true;
		long now = Environment.TickCount64;
		int budget = Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now));
		const int overhead = Protocol.Header + 5;
		var first = state.Pending.Peek();
		if (budget < first.Bytes.Length + overhead + 3) return false;
		if (first.Kind == Page) {
			state.Pending.Dequeue(); state.Bytes -= first.Bytes.Length;
			NetworkSession.Send(peer, PacketKind.CastScriptState, w => { w.Write(Page); w.Write(first.Bytes); });
		} else {
			int available = Math.Min(Protocol.MaxBody, Math.Max(ReplicationTraffic.PlayerRate / 60, first.Bytes.Length + 3));
			available = Math.Min(available, budget - overhead) - 3;
			int count = 0;
			foreach (var row in state.Pending) {
				if (row.Kind != Batch || row.Bytes.Length > available) break;
				available -= row.Bytes.Length; count++;
			}
			NetworkSession.Send(peer, PacketKind.CastScriptState, w => {
				w.Write(Batch); w.Write(checked((ushort)count));
				for (int i = 0; i < count; i++) { var row = state.Pending.Dequeue(); state.Bytes -= row.Bytes.Length; w.Write(row.Bytes); }
			});
		}
		return state.Pending.Count == 0;
	}
	internal static void Receive(NetworkPeer peer, BinaryReader reader, OwnerSpellWorld world)
	{
		switch (reader.ReadByte()) {
			case Resample:
				_received = new();
				if (world != null) {
					var affected = new HashSet<CastEventKey>();
					world.ScriptState.Invalidate(affected);
					foreach (var key in affected) OwnerCastReconciliation.RequestCorrection(key);
					if (Main.LocalPlayer.HeldItem.ModItem is NoitaWand wand) CastPredictionBridge.RequestCheckpoint(wand.NetworkId);
				}
				break;
			case Page:
				if (_received.Accept(TransferPages.Page.Read(reader), Environment.TickCount64) is { } payload) {
					using var part = Protocol.Reader(payload);
					Apply(CastScriptFact.Decode(part)); Protocol.End(part);
				}
				break;
			case Batch:
				int count = reader.ReadUInt16();
				if (count == 0) throw new InvalidDataException("empty cast Lua batch");
				for (int i = 0; i < count; i++) Apply(CastScriptFact.Decode(reader));
				break;
			default: throw new InvalidDataException("cast Lua message");
		}
		Protocol.End(reader);
		OwnerCastReconciliation.FlushLocal();
		void Apply(CastScriptFact fact) {
			if (fact.Event is { } key && (key.Cast.ActorSession != peer.Guard.ActorSession || key.Cast.WorldSession != peer.Guard.World.Session))
				throw new InvalidDataException("cast Lua observation owner");
			if (fact.Address.Kind == CastScriptKind.RandomCursor) {
				if (fact.Event is not { } observed || fact.Write || fact.Value is not double cursor || !double.IsFinite(cursor) ||
					new CastEventKey(observed.Cast,fact.Address.CallbackHigh,fact.Address.CallbackLow).Child((uint)CastEventSite.LuaRandom,fact.Address.Draw,0)!=observed)
					throw new InvalidDataException("invalid cast Lua cursor observation");
				if (world?.ReceivedKnownLuaDraw(fact)==true) return;
			}
			if (world?.ScriptState.Receive(fact, fact.Event is { } k && world.MayHit(k) && !OwnerCastReconciliation.Abandoned(k)) is { } changed)
				OwnerCastReconciliation.RequestCorrection(changed);
		}
	}
	internal static void Disconnected(NetworkPeer peer)
	{
		if (Owners.TryGetValue(peer.Guard.ActorSession, out var state) && state.Peer == peer) Owners.Remove(peer.Guard.ActorSession);
	}
	internal static void Clear() { Owners.Clear(); _sequence = 0; _received = new(); }
}
