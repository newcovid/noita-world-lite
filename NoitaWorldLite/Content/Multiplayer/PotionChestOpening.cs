using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using NoitaWorld.Content.Runtime;
using Terraria;
using Terraria.ID;
using Terraria.IO;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Tracks the actual vanilla open that authorizes a managed potion operation at a shared chest.</summary>
internal static class PotionChestOpening
{
	private static readonly ConcurrentDictionary<int, Open> Current = new();

	internal sealed record Open(NetworkPeer Peer, Player Player, WorldFileData File, TWorld World,
		Chest Chest, int Index, int X, int Y, ushort Type, short FrameX, short FrameY, Guid Generation);

	internal static Open ObserveRequest(MessageBuffer message, int start, int length)
	{
		int sender = message.whoAmI;
		if (Main.netMode != NetmodeID.Server || length < 5 || message.readBuffer[start] != MessageID.RequestChestOpen ||
			!NetworkSession.Peers.TryGetValue(sender, out var peer) || !peer.Guard.Ready ||
			Main.player[sender] is not { active: true, dead: false } player ||
			Main.ActiveWorldFileData is not { IsCloudSave: false } file || TWorld.Instance is not { } world)
			return null;

		var address = message.readBuffer.AsSpan(start + 1, 4);
		int x = BinaryPrimitives.ReadInt16LittleEndian(address);
		int y = BinaryPrimitives.ReadInt16LittleEndian(address[2..]);
		if (!WorldGen.InWorld(x, y) || !player.IsInInteractionRangeToMultiTileHitbox(x, y))
			return null;
		int index = Chest.FindChest(x, y);
		if (index < 0 || Chest.UsingChest(index) != -1 || Main.chest[index] is not { } chest)
			return null;
		Tile tile = Main.tile[x, y];
		if (!tile.HasTile) return null;
		return new(peer, player, file, world, chest, index, x, y, tile.TileType, tile.TileFrameX, tile.TileFrameY, Guid.Empty);
	}

	/// <summary>Call after the native packet commits the requested player's actual chest state.</summary>
	internal static Open ObserveResult(int sender, int message, Open request)
	{
		if (Main.netMode != NetmodeID.Server) return null;
		if (message == MessageID.SyncPlayerChest && Current.TryGetValue(sender, out var prior) && !IsCurrent(prior))
			Revoke(sender, prior);
		if (message != MessageID.RequestChestOpen || request == null || !IsCurrent(request))
			return null;
		var accepted = request with { Generation = Guid.NewGuid() };
		Current[sender] = accepted;
		return accepted;
	}

	internal static Open Find(NetworkPeer peer, Guid generation)
	{
		if (generation == Guid.Empty || !Current.TryGetValue(peer.Guard.Sender, out var open) ||
			!ReferenceEquals(peer, open.Peer) || open.Generation != generation)
			return null;
		if (IsCurrent(open)) return open;
		Revoke(peer.Guard.Sender, open);
		return null;
	}

	internal static void Prune()
	{
		foreach (var (sender, open) in Current)
			if (!IsCurrent(open))
				Revoke(sender, open);
	}

	internal static void End(int sender) => Current.TryRemove(sender, out _);
	internal static void Clear() => Current.Clear();

	private static void Revoke(int sender, Open open) =>
		((ICollection<KeyValuePair<int, Open>>)Current).Remove(new(sender, open));

	private static bool IsCurrent(Open open)
	{
		int sender = open.Peer.Guard.Sender;
		if (!ReferenceEquals(NetworkSession.Peers.GetValueOrDefault(sender), open.Peer) || !open.Peer.Guard.Ready ||
			!ReferenceEquals(Main.ActiveWorldFileData, open.File) || !ReferenceEquals(TWorld.Instance, open.World) ||
			!ReferenceEquals(Main.player[sender], open.Player) ||
			open.Player is not { active: true, dead: false } player || player.chest != open.Index ||
			!ReferenceEquals(Main.chest[open.Index], open.Chest) ||
			open.Chest.x != open.X || open.Chest.y != open.Y || Chest.UsingChest(open.Index) != sender ||
			!player.IsInInteractionRangeToMultiTileHitbox(open.X, open.Y))
			return false;
		Tile tile = Main.tile[open.X, open.Y];
		return tile.HasTile && tile.TileType == open.Type && tile.TileFrameX == open.FrameX && tile.TileFrameY == open.FrameY;
	}
}
