using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.Net.Sockets;

namespace NoitaWorld.Content.Multiplayer;

public sealed partial class ReplicationTraffic
{
	private const int ControlReserve = 4096;
	private static readonly object SendGate = new();
	private static readonly Func<long> WireClock = Stopwatch.GetTimestamp;
	private static WireTrafficWindow _wire = new(ServerRate, Stopwatch.Frequency);
	private static readonly Dictionary<int, NetworkPeer> Closing = new();
	[ThreadStatic] private static int _groundDepth;
	internal static Action<long, int, PacketKind, int> PacketMeasured;

	internal readonly struct GroundScope : IDisposable
	{
		private readonly bool _active;
		internal GroundScope(bool active) { _active = active; if (active) _groundDepth++; }
		public void Dispose() { if (_active) _groundDepth--; }
	}
	internal static GroundScope NativeGround(bool active = true) => new(active);

	internal readonly record struct Packet(NetworkPeer Peer, PacketKind Kind, ModPacket Mod,
		ISocket Socket = null, byte[] Native = null, SocketSendCallback Callback = null, object State = null)
	{
		internal void Send()
		{
			if (Mod != null) {
				long length = Mod.BaseStream.Position;
				Mod.BaseStream.Position = NetworkSession.EnvelopeBytes + Protocol.SequenceOffset;
				uint next = Protocol.Next(Peer.Sent);
				Mod.Write(next);
				Mod.BaseStream.Position = length;
				Mod.Send(Peer.Guard.Sender);
				Peer.Sent = next;
				NetworkSession.WireBytes += length;
			} else {
				Socket.AsyncSend(Native, 0, Native.Length, Callback, State);
			}
		}
	}

	private static void Dispatch(Packet packet) => packet.Send();
	private static bool Urgent(PacketKind kind) => kind is PacketKind.Welcome or PacketKind.RunNotice or
		PacketKind.Damage or PacketKind.DpsCredit or PacketKind.ProbeReply or PacketKind.PortalFlash or PacketKind.OwnerMovementEpoch or PacketKind.HookPull or
		PacketKind.HostProjectileSync or
		PacketKind.SpellMoveResult or PacketKind.SpellMoveFinished or PacketKind.PerkUseResult or PacketKind.PerkUseFinished;

	internal static void Queue(NetworkPeer peer, PacketKind kind, ModPacket prepared)
	{
		lock (SendGate) Schedule(new(peer, kind, prepared), checked((int)prepared.BaseStream.Position));
	}

	private static void Schedule(Packet packet, int bytes)
	{
		var peer = packet.Peer;
		// Admission is charged on staging. Producers that already hold pages or baselines
		// therefore see pending bytes even while the rolling wire window is full.
		long now = Environment.TickCount64;
		peer.Budget.Charge(bytes, now);
		Server.Charge(bytes, now);
		peer.Outbound.Put(packet, bytes, WireClock(), Urgent(packet.Kind));
		Drain(peer);
	}

	private static void Drain(NetworkPeer peer)
	{
		while (peer.Outbound.Peek(out var item)) {
			int reserve = item.Urgent ? 0 : ControlReserve;
			if (!_wire.TrySend(peer.WireWindow, item.Bytes, reserve, 4 * reserve, WireClock,
				item.Value, Dispatch, out long stamp)) return;
			peer.Outbound.Sent(item);
			Sent(peer, item.Bytes, item.Value.Kind, stamp);
		}
	}

	internal static void FlushWire(NetworkPeer peer) { lock (SendGate) Drain(peer); }
	internal static void OutboundQueue(NetworkPeer peer, out int packets, out long bytes, out long oldestQpc)
	{
		lock (SendGate) { packets = peer.Outbound.Count; bytes = peer.Outbound.Bytes; oldestQpc = peer.Outbound.Oldest; }
	}

	internal static void RenewWire(NetworkPeer peer)
	{
		lock (SendGate) { peer.Outbound.Clear(); Closing[peer.Guard.Sender] = peer; }
	}
	internal static void FlushClosing()
	{
		lock (SendGate) {
			if (Closing.Count == 0) return;
			foreach (var (slot, peer) in Closing) {
				if (Netplay.Clients[slot].IsConnected() && !NetworkSession.Peers.ContainsKey(slot)) Drain(peer);
				if (peer.Outbound.Count == 0 || !Netplay.Clients[slot].IsConnected() || NetworkSession.Peers.ContainsKey(slot)) Closing.Remove(slot);
			}
		}
	}

	private static void ClearWire()
	{
		lock (SendGate) { Closing.Clear(); _wire = new(ServerRate, Stopwatch.Frequency); }
	}

	// tML serializes both directed and broadcast native tiles before these calls. Keep its
	// remote selection, serialization and transport callback, including Steam sockets.
	private static void PatchNativeWrites(ILContext il)
	{
		var replacement = il.Method.Module.ImportReference(typeof(ReplicationTraffic)
			.GetMethod(nameof(WriteNative), BindingFlags.NonPublic | BindingFlags.Static));
		int patched = 0;
		foreach (var op in il.Body.Instructions) {
			if (op.OpCode != OpCodes.Callvirt || op.Operand is not MethodReference call ||
				call.DeclaringType?.FullName != typeof(ISocket).FullName || call.Name != nameof(ISocket.AsyncSend) ||
				op.Previous?.Previous?.Previous?.Operand is not MethodReference callback ||
				callback.DeclaringType?.FullName != typeof(RemoteClient).FullName || callback.Name != nameof(RemoteClient.ServerWriteCallBack)) continue;
			op.OpCode = OpCodes.Call; op.Operand = replacement; patched++;
		}
		if (patched == 0) throw new InvalidOperationException("native server socket writes unavailable");
	}

	private static void WriteNative(ISocket socket, byte[] data, int offset, int length, SocketSendCallback callback, object state)
	{
		if (length >= 3 && data[offset + 2] is MessageID.TileManipulation or MessageID.TileSquare &&
			callback.Target is RemoteClient client && NetworkSession.Peers.TryGetValue(client.Id, out var peer)) {
			lock (SendGate) {
				// A later edit to the same wall must stay behind the staged frozen foreground.
				// Native player controls keep their host delivery path.
				if (_groundDepth != 0 || peer.Outbound.HasOrdered) {
					var frozen = data.AsSpan(offset, length).ToArray();
					Schedule(new(peer, 0, null, socket, frozen, callback, state), length);
					return;
				}
			}
		}
		socket.AsyncSend(data, offset, length, callback, state);
	}
}
