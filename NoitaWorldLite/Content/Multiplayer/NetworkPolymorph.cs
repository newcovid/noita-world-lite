using System.IO;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>A joining character uploads its pending save as soon as its authenticated stream exists.</summary>
internal static class NetworkPolymorph
{
	internal static void Upload()
	{
		PolymorphRecord saved = Main.LocalPlayer.GetModPlayer<PlayerShape>().Pending;
		CessationRecovery cessation = Main.LocalPlayer.GetModPlayer<PlayerCessation>().PrepareResumeUpload();
		if (saved == null && !cessation.Present) return;
		NetworkSession.Send(NetworkSession.Client, PacketKind.PolymorphResume, w => {
			w.Write(saved != null);
			saved?.Write(w);
			cessation.Write(w);
		});
	}

	internal static (PolymorphResumeResult Shape, bool Cessation) Receive(NetworkPeer peer, BinaryReader r)
	{
		if (peer.PolymorphLoaded) throw new InvalidDataException("repeated polymorph resume");
		peer.PolymorphLoaded = true;
		PlayerShape shape = Main.player[peer.Guard.Sender].GetModPlayer<PlayerShape>();
		PlayerCessation absence = Main.player[peer.Guard.Sender].GetModPlayer<PlayerCessation>();
		PolymorphRecord saved;
		CessationRecovery cessation;
		try {
			saved = r.ReadBoolean() ? PolymorphRecord.Read(r) : null;
			cessation = CessationRecovery.Read(r);
			Protocol.End(r);
		}
		catch (System.Exception e) when (e is InvalidDataException or EndOfStreamException or System.ArgumentException or System.OverflowException) {
			shape.CloseResumeEntry();
			absence.CloseResumeEntry();
			return (PolymorphResumeResult.Refused, false);
		}
		// Polymorph trusts the character save as Terraria trusts inventory; cessation additionally requires a
		// matching unclaimed world balance. Both allow one entry upload; death and a renewed handshake cannot reopen it.
		bool restored = absence.ReceiveResume(cessation, saved == null);
		return (shape.ReceiveResume(saved), restored);
	}

	internal static void SendResult(NetworkPeer peer, (PolymorphResumeResult Shape, bool Cessation) result) =>
		SendResult(peer, result.Shape, result.Cessation);
	private static void SendResult(NetworkPeer peer, PolymorphResumeResult result, bool? cessation = null) =>
		NetworkSession.Send(peer, PacketKind.PolymorphResumeResult, w => {
			w.Write((byte)result); w.Write(cessation.HasValue); if (cessation.HasValue) w.Write(cessation.Value);
		});

	internal static void Finish(Player player, PolymorphResumeResult result)
	{
		if (NetworkSession.Peers.TryGetValue(player.whoAmI, out NetworkPeer peer)) SendResult(peer, result);
	}

	internal static void Result(BinaryReader r)
	{
		var result = (PolymorphResumeResult)r.ReadByte();
		if (!System.Enum.IsDefined(result)) throw new InvalidDataException("polymorph resume result");
		byte hasCessation = r.ReadByte();
		if (hasCessation > 1) throw new InvalidDataException("cessation result flag");
		bool? cessation = null;
		if (hasCessation != 0) {
			byte acceptedFlag = r.ReadByte();
			if (acceptedFlag > 1) throw new InvalidDataException("cessation result");
			cessation = acceptedFlag != 0;
		}
		Protocol.End(r);
		Main.LocalPlayer.GetModPlayer<PlayerShape>().ResumeResult(result);
		if (cessation is { } accepted) Main.LocalPlayer.GetModPlayer<PlayerCessation>().ResumeResult(accepted);
	}
}
