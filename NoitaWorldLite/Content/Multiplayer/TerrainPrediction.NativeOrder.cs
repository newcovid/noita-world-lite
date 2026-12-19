using System.Collections.Generic;
using System.Threading;
using Terraria;
using Terraria.ID;
using Terraria.Localization;

namespace NoitaWorld.Content.Multiplayer;

internal static partial class TerrainPrediction
{
	// WorldGen and other host hooks can relay a tile while a nested spell operation is still
	// mutating it. Put those native messages behind the authoritative receipts on the same TCP stream.
	private readonly record struct NativeGroundSend(On_NetMessage.orig_SendData Send, int Type, int Remote, int Ignore,
		NetworkText Text, int Number, float N2, float N3, float N4, int N5, int N6, int N7)
	{
		public void Dispatch()
		{
			using var scope = ReplicationTraffic.NativeGround();
			Send(Type, Remote, Ignore, Text, Number, N2, N3, N4, N5, N6, N7);
		}
	}

	internal static void OrderNativeGroundSend(On_NetMessage.orig_SendData orig, int type, int remote, int ignore,
		NetworkText text, int number, float n2, float n3, float n4, int n5, int n6, int n7)
	{
		using var capture = ReplicationTraffic.NativeGround(_formal != null && Main.netMode == NetmodeID.Server &&
			type is MessageID.TileManipulation or MessageID.TileSquare);
		if (Main.netMode == NetmodeID.Server && type is MessageID.TileManipulation or MessageID.TileSquare &&
			_formal is { } scope && (scope.Owner != null || scope.Aliases != null) &&
			(remote < 0 || remote == scope.Owner?.Guard.Sender || scope.Includes(NetworkSession.Peers.GetValueOrDefault(remote)))) {
			var outer = _formal.Outer ?? _formal;
			if (scope.Aliases == null && remote < 0 && ignore < 0) {
				// Ordinary observers can receive the stock relay immediately.
				orig(type, remote, scope.Owner.Guard.Sender, text, number, n2, n3, n4, n5, n6, n7);
				remote = scope.Owner.Guard.Sender;
			}
			(outer.Native ??= new()).Add(new(orig, type, remote, ignore, text, number, n2, n3, n4, n5, n6, n7));
			return;
		}
		orig(type, remote, ignore, text, number, n2, n3, n4, n5, n6, n7);
	}

	private static void DispatchGround(GroundEvent scope)
	{
		if (scope.Native == null) return;
		foreach (var send in scope.Native) send.Dispatch();
		scope.Native.Clear();
	}

	// Terraria normally drains the client byte stream on the game thread. Its server special flag
	// can instead select the TCP reader. In that mode keep one stock CheckBytes call queued while
	// a private cast is live, so a raw tile or projection commits after the receipt that precedes it.
	private static volatile bool _orderedNativeRead;
	private static int _readQueued;
	internal static void OrderGroundReads(bool active) => _orderedNativeRead = active;

	internal static void OrderNativeGroundRead(On_NetMessage.orig_CheckBytes orig, int bufferIndex)
	{
		if (bufferIndex != 256 || Main.netMode != NetmodeID.MultiplayerClient || Program.IsMainThread ||
			!_orderedNativeRead && Volatile.Read(ref _readQueued) == 0) { orig(bufferIndex); return; }
		if (Interlocked.Exchange(ref _readQueued, 1) != 0) return;
		var peer = NetworkSession.Client;
		Main.QueueMainThreadAction(() => {
			try {
				if (peer != null && ReferenceEquals(peer, NetworkSession.Client) && NetMessage.buffer[bufferIndex].checkBytes) orig(bufferIndex);
			}
			finally { Volatile.Write(ref _readQueued, 0); }
		});
	}
}
