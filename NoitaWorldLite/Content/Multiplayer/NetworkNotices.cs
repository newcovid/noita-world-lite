using System.IO;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.UI;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Transient script notices scoped to the live owner or all ready players in this world.</summary>
internal static class NetworkNotices
{
	private enum Source : byte { Script, HostEvent, HostBoss }

	internal static void Publish(Player owner, string title, string description = "", string decoration = "")
	{
		if (!ImportantNotice.TryCreate(title, description, decoration, out var notice)) return;
		Publish(owner, notice, Source.Script);
	}

	internal static void ShowLocal(string title, string description)
	{
		if (!Main.dedServ && ImportantNotice.TryCreate(title, description, "", out var notice))
			Show(notice, Source.Script);
	}

	internal static bool PublishModNotice(string key, bool boss)
	{
		bool inWorld = Main.netMode switch {
			NetmodeID.SinglePlayer => !Main.gameMenu,
			NetmodeID.Server => NetworkSession.Identity.Session != System.Guid.Empty,
			_ => false,
		};
		if (!inWorld || !HostNoticeBanners.ModTextKey(key)) return false;
		Publish(null, new(key, "", ""), boss ? Source.HostBoss : Source.HostEvent);
		return true;
	}

	private static void Publish(Player owner, ImportantNotice notice, Source source)
	{
		if (Main.netMode == NetmodeID.SinglePlayer) {
			if (owner == null || owner == Main.LocalPlayer) Show(notice, source);
			return;
		}
		if (Main.netMode != NetmodeID.Server) return;
		foreach (NetworkPeer peer in NetworkSession.Peers.Values) {
			Player recipient = Main.player[peer.Guard.Sender];
			if (peer.Projection.InitialReady && recipient.active && (owner == null || owner == recipient))
				NetworkSession.Send(peer, PacketKind.ImportantNotice, writer => {
					writer.Write((byte)source);
					notice.Write(writer);
				});
		}
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		var source = (Source)reader.ReadByte();
		ImportantNotice notice = ImportantNotice.Read(reader);
		Protocol.End(reader);
		if (source > Source.HostBoss || source != Source.Script &&
			(!notice.Title.StartsWith("Mods.", System.StringComparison.Ordinal) || notice.Description.Length != 0 || notice.Decoration.Length != 0))
			throw new InvalidDataException("invalid notice source");
		NetworkSession.QueueClientAction(peer, () => Show(notice, source));
	}

	private static void Show(ImportantNotice notice, Source source)
	{
		if (Main.gameMenu || !Main.LocalPlayer.active) return;
		if (source != Source.Script) {
			HostNoticeBanners.ShowModNotice(notice.Title, source == Source.HostBoss);
			return;
		}
		if (ModContent.GetInstance<NoitaWorldClientConfig>().ImportantNoticeBanner)
			Main.LocalPlayer.GetModPlayer<BiomeEntryPlayer>().EnqueueImportant(notice);
		else
			Main.NewText(NoitaRuntime.T(notice.Title), Color.Gold);
	}
}
