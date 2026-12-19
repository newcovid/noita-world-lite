using System.IO;
using System.Collections.Generic;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Only a real registration collision needs an exception. Ordinary authored IDs cost no wire bytes.</summary>
internal static class CastHandleExceptions
{
	private static readonly Dictionary<CastEventKey,(CastEventKey Birth,int Actual)> Retained = new();
	internal static bool TryActual(CastEventKey registered,out int actual)
	{
		if (Retained.TryGetValue(registered,out var known)) { actual=known.Actual;return true; }
		actual=0;return false;
	}
	internal static void Reset() => Retained.Clear();
	internal static void Finish(uint through,IReadOnlySet<uint> open)
	{
		foreach (var item in Retained)
			if (item.Key.Cast.Input<=through && !open.Contains(item.Key.Cast.Input)) Retained.Remove(item.Key);
	}
	internal static void Publish(CastEventKey birth,CastEventKey registered,int actual,bool component)
	{
		foreach (var peer in NetworkSession.Peers.Values) {
			if (peer.Guard.World.Session!=birth.Cast.WorldSession || peer.Guard.ActorSession!=birth.Cast.ActorSession) continue;
			NetworkSession.Send(peer,Core.Multiplayer.PacketKind.CastHandleException,w=>{
				birth.Write(w); w.Write(registered.PathHigh); w.Write(registered.PathLow); w.Write(actual); w.Write(component);
			});
			break;
		}
	}
	internal static void Receive(NetworkPeer peer, BinaryReader reader, OwnerSpellWorld world)
	{
		var birth=CastEventKey.Read(reader);
		var registered=new CastEventKey(birth.Cast,reader.ReadUInt64(),reader.ReadUInt64());
		int actual=reader.ReadInt32(); bool component=reader.ReadBoolean();
		if (actual<=0 || peer.Guard.World.Session!=birth.Cast.WorldSession || peer.Guard.ActorSession!=birth.Cast.ActorSession)
			throw new InvalidDataException("cast registration correction");
		Core.Multiplayer.Protocol.End(reader);
		if (OwnerCastReconciliation.Closed(registered.Cast)) return;
		if (Retained.TryGetValue(registered,out var prior) && (prior.Birth!=birth || prior.Actual!=actual))
			throw new InvalidDataException("cast registration changed a committed handle");
		Retained[registered]=(birth,actual);
		world?.AcceptRegistrationException(birth,registered,actual);
		Diagnostics.RuntimeDiagnostics.Observer?.Event("cast_chain_handle_exception",new { birth, registered, actual, component });
	}
}
