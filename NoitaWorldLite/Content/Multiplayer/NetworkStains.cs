using System.Collections.Generic;
using System.IO;
using System.Linq;
using NoitaWorld.Content.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Like character lore, stains travel with the client; after the join upload only the server changes them.</summary>
public sealed class NetworkStains : ModSystem
{
	private static readonly Dictionary<int, NetworkPeer> Joined = new();
	private static readonly Dictionary<int, StainState> Sent = new();

	public override void OnWorldUnload() { Joined.Clear(); Sent.Clear(); }

	private static StainState Capture(Player player)
	{
		if (player.dead) return new(0, 0, []);
		TagCompound tag = player.GetModPlayer<StainPlayer>().Capture();
		return new(tag.GetInt("width"), tag.GetInt("height"), tag.GetList<string>("materials").ToArray());
	}

	private static void Restore(Player player, StainState state) => player.GetModPlayer<StainPlayer>().Restore(
		state.Materials.Length == 0 ? new() : new TagCompound {
			["width"] = state.Width, ["height"] = state.Height, ["materials"] = state.Materials.ToList()
		});

	internal static bool Ready(Player player) => Main.netMode != NetmodeID.Server ||
		NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer) && Joined.GetValueOrDefault(player.whoAmI) == peer;

	internal static void Upload() => NetworkSession.Send(NetworkSession.Client, PacketKind.StainUpload, Capture(Main.LocalPlayer).Write);

	internal static void ReceiveUpload(NetworkPeer peer, BinaryReader reader)
	{
		StainState state = StainState.Read(reader);
		Protocol.End(reader);
		int slot = peer.Guard.Sender;
		if (Joined.GetValueOrDefault(slot) == peer) throw new InvalidDataException("repeated stain upload");
		Joined[slot] = peer;
		Sent.Remove(slot);
		Restore(Main.player[slot], Main.player[slot].dead ? new(0, 0, []) : state);
	}

	internal static void Receive(BinaryReader reader)
	{
		StainState state = StainState.Read(reader);
		Protocol.End(reader);
		Restore(Main.LocalPlayer, state);
		Stains.ReceiveHudStains(state);
	}

	internal static void Send(Player player)
	{
		if (!Ready(player) || !NetworkSession.Peers.TryGetValue(player.whoAmI, out var peer)) return;
		StainState state = Capture(player);
		if (Sent.TryGetValue(player.whoAmI, out var last) && last.Width == state.Width && last.Height == state.Height &&
			last.Materials.SequenceEqual(state.Materials)) return;
		NetworkSession.Send(peer, PacketKind.Stains, state.Write);
		Sent[player.whoAmI] = state;
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode != NetmodeID.Server) return;
		foreach (Player player in Main.ActivePlayers) Send(player);
	}
}
