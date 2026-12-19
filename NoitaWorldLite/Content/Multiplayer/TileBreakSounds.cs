using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>Relays the native sound decision for spell terrain edits published as foreground state.</summary>
internal static class TileBreakSounds
{
	private static readonly List<TileBreakCue> Pending = new();
	[System.ThreadStatic] private static bool _capturing;

	// The dedicated server skips playback. Observe the same branch after Terraria and TileLoader
	// have decided breakability, effectOnly, drop suppression and protection, with the final fail flag.
	internal static void ObserveNativeDecision(ILContext il)
	{
		var cursor = new ILCursor(il);
		cursor.GotoNext(i => i.MatchCall<WorldGen>(nameof(WorldGen.KillTile_PlaySounds)));
		cursor.GotoPrev(MoveType.AfterLabel, i => i.MatchLdsfld<Main>(nameof(Main.dedServ)));
		cursor.Emit(OpCodes.Ldarg_0);
		cursor.Emit(OpCodes.Ldarg_1);
		cursor.Emit(OpCodes.Ldarg_2);
		cursor.EmitDelegate<RecordDecision>(Record);
	}

	private delegate void RecordDecision(int x, int y, bool failed);
	private static void Record(int x, int y, bool failed)
	{
		if (_capturing && !WorldGen.gen)
			Pending.Add(new((ushort)x, (ushort)y, Main.tile[x, y].TileType, failed));
	}

	internal static void KillTile(int x, int y, bool noItem = false, bool nativeRelayOnClear = false)
	{
		if (Main.netMode != NetmodeID.Server) {
			WorldGen.KillTile(x, y, noItem: noItem);
			return;
		}
		bool previous = _capturing;
		int start = Pending.Count;
		try {
			_capturing = true;
			WorldGen.KillTile(x, y, noItem: noItem);
			// TileManipulation repeats this native operation (including child tiles) on each client.
			if (nativeRelayOnClear && !Main.tile[x, y].HasTile)
				Pending.RemoveRange(start, Pending.Count - start);
		}
		finally { _capturing = previous; }
	}

	internal static void Clear() => Pending.Clear();

	internal static void Flush()
	{
		if (Pending.Count == 0) return;
		foreach (NetworkPeer peer in NetworkSession.Peers.Values) {
			int slot = peer.Guard.Sender;
			if (!peer.Projection.InitialReady || !Main.player[slot].active) continue;
			// Spectator cameras can be away from their player. Terraria attenuates at the actual camera.
			var sections = Netplay.Clients[slot].TileSections;
			var known = Pending.Where(cue => sections[Netplay.GetSectionX(cue.X), Netplay.GetSectionY(cue.Y)]);
			foreach (var batch in known.Chunk(TileBreakCue.MaxPerPacket))
				NetworkSession.Send(peer, PacketKind.TileBreakSounds, w => TileBreakCue.Write(w, batch));
		}
		Pending.Clear();
	}

	internal static void Receive(BinaryReader reader)
	{
		var cues = TileBreakCue.Read(reader, Main.maxTilesX, Main.maxTilesY, TileLoader.TileCount);
		foreach (var (x, y, type, failed) in cues) {
			// A clear may already have removed collision, or a later placement may have replaced the tile.
			Tile tile = Main.tile[x, y];
			if (tile.TileType == type) WorldGen.KillTile_PlaySounds(x, y, failed, tile);
		}
	}
}
