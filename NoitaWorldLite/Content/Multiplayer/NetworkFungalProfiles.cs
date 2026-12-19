using System;
using System.IO;
using System.Threading;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Material projection waits for acknowledgement. Live visual frames can follow an ordered append.</summary>
internal static class NetworkFungalProfiles
{
	internal static NoitaMaterials ClientRules => NetworkSession.Client is { } peer ? Volatile.Read(ref peer.FungalRules) : null;
	internal static byte ClientRevision => NetworkSession.Client?.FungalApplied?.Stamp.Revision ?? 0;
	internal static bool ServerReady(NetworkPeer peer) => Volatile.Read(ref peer.FungalWelcomeSent) &&
		ReferenceEquals(FungalShiftRuntime.Journal, peer.FungalApplied);

	internal static bool SentLiveCutover(NetworkPeer peer) => peer.FungalSentFrame >= 0 &&
		ReferenceEquals(FungalShiftRuntime.Journal, peer.FungalSent);

	internal static bool Publish(NetworkPeer peer)
	{
		if (!Volatile.Read(ref peer.FungalWelcomeSent)) return false;
		var journal = FungalShiftRuntime.Journal;
		if (ReferenceEquals(journal, peer.FungalApplied)) return true;
		if (journal == null || !ReferenceEquals(peer.FungalSent, peer.FungalApplied)) return false;
		var (afterFrame, next) = peer.Projection.BaselineStarted
			? FungalShiftRuntime.NextCutover(peer.FungalApplied?.Stamp.Revision ?? 0) : (-1L, journal);
		if (next == null) throw new InvalidOperationException("missing fungal cutover for live peer");
		peer.FungalSent = next;
		peer.FungalSentFrame = afterFrame;
		NetworkSession.Send(peer, PacketKind.FungalProfiles, writer => {
			writer.Write(afterFrame);
			next.Write(writer);
		});
		return false;
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var baseline = MatterSystem.BaseRules ?? throw new InvalidDataException("fungal profile baseline");
		long afterFrame = reader.ReadInt64();
		if (afterFrame < -1) throw new InvalidDataException("fungal profile frame");
		var journal = FungalProfileJournal.Read(reader, baseline.NativeCount);
		var previous = Volatile.Read(ref peer.FungalReceived);
		if (!journal.Extends(previous) || Interlocked.CompareExchange(ref peer.FungalReceived, journal, previous) != previous)
			throw new InvalidDataException("fungal profile history changed");
		NetworkSession.QueueClientAction(peer, () => {
			if (peer.FungalAppliedFrame >= 0 && afterFrame <= peer.FungalAppliedFrame)
				throw new InvalidDataException("fungal profile frame regressed");
			NoitaMaterials rules = journal.Compile(MatterSystem.BaseRules);
			bool late = ClientMatter.InstallFungalRules(rules, afterFrame);
			Volatile.Write(ref peer.FungalRules, rules);
			peer.FungalApplied = journal;
			peer.FungalAppliedFrame = afterFrame;
			RuntimeDiagnostics.Observer?.Event("fungal_profiles_installed", new { revision = journal.Stamp.Revision, stream = peer.Guard.Stream, afterFrame, late, seed = rules.WorldSeed });
			NetworkSession.Send(peer, PacketKind.FungalProfilesApplied, writer => {
				journal.Stamp.Write(writer);
				writer.Write(late);
			});
		});
	}

	internal static void Acknowledge(NetworkPeer peer, BinaryReader reader)
	{
		FungalProfileStamp stamp = FungalProfileStamp.Read(reader);
		bool late = reader.ReadBoolean();
		Protocol.End(reader);
		NetworkSession.QueuePeerAction(peer, () => {
			if (peer.FungalApplied?.Stamp == stamp) return;
			if (peer.FungalSent is not { } sent || sent.Stamp != stamp || late && peer.FungalSentFrame < 0)
				throw new InvalidDataException("unexpected fungal profile acknowledgement");
			peer.FungalApplied = sent;
			peer.FungalAppliedFrame = peer.FungalSentFrame;
			if (late) WorldReplication.RefreshAfterFungal(peer, peer.FungalSentFrame);
			RuntimeDiagnostics.Observer?.Event("fungal_profiles_acknowledged", new { revision = sent.Stamp.Revision, stream = peer.Guard.Stream,
				player = peer.Guard.Sender, afterFrame = peer.FungalSentFrame, late });
		});
	}

	internal static void SendIcon(NetworkPeer peer)
	{
		if (!peer.Guard.Ready || peer.PerkCharacter == Guid.Empty || peer.FungalIconSent) return;
		var icon = FungalShiftRuntime.IconFor(peer.PerkCharacter);
		if (string.IsNullOrEmpty(icon.Texture)) return;
		peer.FungalIconSent = true;
		NetworkSession.Send(peer, PacketKind.FungalIcon, writer => {
			Protocol.Text(writer, icon.Name, 128);
			Protocol.Text(writer, icon.Description, 128);
			Protocol.Text(writer, icon.Texture, 128);
		});
	}

	internal static void RecordCue(Player player, FungalShiftCue cue)
	{
		if (NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) && peer.PerkCharacter == cue.Character &&
			cue.Banner.Texture == FungalShiftCue.BannerTexture)
			peer.PendingFungalCue = cue;
	}

	internal static void SendCue(NetworkPeer peer)
	{
		if (peer.PendingFungalCue is not { } cue || (peer.FungalApplied?.Stamp.Revision ?? 0) < cue.Revision) return;
		if (peer.PerkCharacter != cue.Character || MatterSystem.World is not { } world || world.Frame - cue.Frame > FungalShiftCue.Lifetime) {
			peer.PendingFungalCue = null;
			return;
		}
		if (peer.FungalRefreshFrame < cue.Frame) WorldReplication.RefreshAfterFungal(peer, cue.Frame);
		peer.PendingFungalCue = null;
		NetworkSession.Send(peer, PacketKind.FungalCue, cue.Write);
	}

	internal static void ReceiveCue(NetworkPeer peer, BinaryReader reader)
	{
		FungalShiftCue cue = FungalShiftCue.Read(reader);
		NetworkSession.QueueClientAction(peer, () => {
			if (peer.FungalApplied?.Stamp.Revision != cue.Revision || peer.FungalAppliedFrame != cue.Frame ||
				NetworkPerkActions.CharacterId(Main.LocalPlayer) != cue.Character ||
				(peer.PendingFungalCue ?? peer.FungalCue) is { } previous && cue.Revision <= previous.Revision)
				throw new InvalidDataException("unexpected fungal cue");
			peer.PendingFungalCue = cue;
			UI.FungalShiftBannerLayer.Preload(cue.Banner);
			RuntimeDiagnostics.Observer?.Event("fungal_cue_pending", new {
				stream = peer.Guard.Stream, revision = cue.Revision, afterFrame = cue.Frame, displayFrame = ClientMatter.World?.Frame,
			});
		});
	}

	internal static void RevealCue()
	{
		if (NetworkSession.Client is not { PendingFungalCue: { } cue } peer || ClientMatter.World is not { } shown) return;
		if (cue.VisibleAge(shown.Frame) > FungalShiftCue.Lifetime || peer.FungalAppliedFrame > cue.Frame) {
			peer.PendingFungalCue = null;
			return;
		}
		if (!ClientMatter.CanRevealFungalCue(cue.Frame)) return;
		peer.PendingFungalCue = null;
		peer.FungalCue = cue;
		RuntimeDiagnostics.Observer?.Event("fungal_cue_revealed", new {
			stream = peer.Guard.Stream, revision = cue.Revision, afterFrame = cue.Frame, displayFrame = shown.Frame,
		});
	}

	internal static void ReceiveIcon(NetworkPeer peer, BinaryReader reader)
	{
		var icon = new FungalShiftIcon(Protocol.Text(reader, 128), Protocol.Text(reader, 128), Protocol.Text(reader, 128));
		Protocol.End(reader);
		NetworkSession.QueueClientAction(peer, () => {
			if (peer.FungalApplied == null || peer.FungalIcon.Texture != null)
				throw new InvalidDataException("unexpected fungal icon");
			peer.FungalIcon = icon;
		});
	}
}
