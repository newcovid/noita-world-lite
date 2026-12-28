using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>In the cooperative world, each player owns their ordinary Terraria movement. The server
/// stores the latest report and orders it with shared terrain and explicitly authoritative motion.</summary>
internal sealed partial class CooperativeMovement : ModSystem
{
	private const int SampleInterval = 2;
	private const float SpeedLimit = 96;
	private const ulong MaxReportGap = 15, GroundHistory = 1200;
	private sealed class Track
	{
		internal uint Sequence, Epoch, RequiredEpoch, RecoilThrough, GroundThrough;
		internal ulong OwnerFrame, ReceivedAt;
		internal CastPlayerPose Pose;
		internal bool NeedsReport;
		internal HookPullHistory HookPulls;
		internal (uint Epoch, CastInputKey Cast)? ExpectedRecoilEpoch;
	}
	private static readonly ConditionalWeakTable<NetworkPeer, Track> Tracks = new();
	private static readonly Dictionary<Point, (uint Revision, ulong At)> Ground = new();
	private static readonly List<Point> Expired = new();
	private sealed class NativeDrain { internal int Queued; }
	private static readonly ConditionalWeakTable<NetworkPeer, NativeDrain> NativeReaders = new();

	internal static bool ClientOwns => Main.netMode == NetmodeID.MultiplayerClient && NetworkSession.Client != null;
	internal static bool Owns(NetworkPeer peer) => peer.Guard.Ready || peer.Projection.InitialReady;
	internal static bool IsOwnedRemote(int slot) => Main.netMode == NetmodeID.Server &&
		NetworkSession.Peers.TryGetValue(slot, out var peer) && Owns(peer);
	internal static CastPlayerPose Pose(Player player) => new(player.position.X, player.position.Y, player.velocity.X, player.velocity.Y);
	internal static void Apply(Player player, CastPlayerPose pose)
	{
		player.position = new(pose.X, pose.Y);
		player.velocity = new(pose.VX, pose.VY);
		Runtime.NoitaImpulsePlayer.SyncHostVelocity(player);
	}

	public override void Load()
	{
		CastPredictionBridge.Resetting += Clear;
		CastPredictionBridge.Resolved += ResolveHookPulls;
		On_NetMessage.CheckBytes += OrderServerControls;
		On_NetMessage.SendData += PublishTeleport;
		On_Player.Update += UpdatePlayer;
		On_Player.Teleport += ObserveTeleport;
		On_Player.Spawn += ObserveSpawn;
	}

	public override void Unload()
	{
		CastPredictionBridge.Resetting -= Clear;
		CastPredictionBridge.Resolved -= ResolveHookPulls;
		On_NetMessage.CheckBytes -= OrderServerControls;
		On_NetMessage.SendData -= PublishTeleport;
		On_Player.Update -= UpdatePlayer;
		On_Player.Teleport -= ObserveTeleport;
		On_Player.Spawn -= ObserveSpawn;
		Clear();
	}

	private static void OrderServerControls(On_NetMessage.orig_CheckBytes orig, int index)
	{
		if (Main.netMode != NetmodeID.Server || Program.IsMainThread || index is < 0 or >= 255 ||
			!NetworkSession.Peers.TryGetValue(index, out var peer) || !Owns(peer)) {
			orig(index);
			return;
		}
		var reader = NativeReaders.GetOrCreateValue(peer);
		if (Interlocked.Exchange(ref reader.Queued, 1) != 0) return;
		// The optional TCP reader and the mod packet stream share the game thread's update order.
		Main.QueueMainThreadAction(() => {
			try {
				if (ReferenceEquals(peer, NetworkSession.Peers.GetValueOrDefault(index)) && NetMessage.buffer[index].checkBytes)
					orig(index);
			}
			finally { Volatile.Write(ref reader.Queued, 0); }
		});
	}

	private static void PublishTeleport(On_NetMessage.orig_SendData orig, int type, int remote, int ignore, NetworkText text,
		int number, float n2, float n3, float n4, int n5, int n6, int n7)
	{
		var source = type == MessageID.TeleportEntity && number is 0 or 2 && (int)n2 is >= 0 and < 255 ? Seal((int)n2) : null;
		orig(type, remote, ignore, text, number, n2, n3, n4, n5, n6, n7);
		PublishEpoch(source);
	}

	private static void ObserveTeleport(On_Player.orig_Teleport orig, Player player, Vector2 destination, int style, int extraInfo)
	{
		var before = Pose(player);
		orig(player, destination, style, extraInfo);
		if (Main.netMode != NetmodeID.MultiplayerClient) return;
		if (style == TeleportationStyleID.RodOfDiscord && extraInfo == Runtime.TeleportProjectileBehaviour.ResetYVelocityMark) {
			Runtime.TeleportProjectileBehaviour.ApplyYVelocityReset(player);
			Runtime.NoitaImpulsePlayer.SyncHostVelocity(player);
		}
		if (player.whoAmI == Main.myPlayer && Pose(player) != before) {
			ExpectRecoilEpoch(null);
			SupersedeHookPull(player);
		}
		else if (player.whoAmI != Main.myPlayer && player.position != new Vector2(before.X, before.Y))
			CastMovementReplica.NativeIdentityChanged(player.whoAmI);
	}

	private static void ObserveSpawn(On_Player.orig_Spawn orig, Player self, PlayerSpawnContext context)
	{
		orig(self, context);
		Runtime.NoitaImpulsePlayer.Reset(self);
		if (Main.netMode == NetmodeID.MultiplayerClient && self.whoAmI == Main.myPlayer) {
			ExpectRecoilEpoch(null);
			SupersedeHookPull(self);
		}
	}

	internal static void SendLocal(NetworkPeer peer, Player player)
	{
		if (!ClientOwns || Main.gameMenu || !player.active || player.dead || player.ghost) return;
		var track = Tracks.GetOrCreateValue(peer);
		ulong frame = Main.GameUpdateCount;
		if (track.Sequence != 0 && track.HookPulls?.DeferPositionReport(frame, MaxReportGap) == true) return;
		if (track.Sequence != 0 && !track.NeedsReport && frame % SampleInterval != 0) return;
		CastOwnerGround.FlushClient();
		uint ground = CastOwnerGround.PagesThrough(peer);
		uint recoil = CastRecoil.LocalThrough;
		var pose = Pose(player);
		if (track.Sequence != 0 && !track.NeedsReport && track.Pose == pose && track.GroundThrough == ground && track.RecoilThrough == recoil) return;
		track.NeedsReport = false;
		track.Pose = pose;
		track.GroundThrough = ground;
		track.RecoilThrough = recoil;
		track.Sequence = Protocol.Next(track.Sequence);
		NetworkSession.Send(peer, PacketKind.OwnerPosition, writer => {
			writer.Write(track.Sequence); writer.Write(track.Epoch); writer.Write(frame); writer.Write(ground); writer.Write(recoil); pose.Write(writer);
		});
		RuntimeDiagnostics.Observer?.Event("cast_chain_coop_position_report", new { track.Sequence, track.Epoch, ground, recoil, pose });
	}

	internal static void Receive(NetworkPeer peer, BinaryReader reader)
	{
		uint sequence = reader.ReadUInt32(), epoch = reader.ReadUInt32();
		ulong ownerFrame = reader.ReadUInt64();
		uint ground = reader.ReadUInt32(), recoil = reader.ReadUInt32();
		var pose = CastPlayerPose.Read(reader);
		Protocol.End(reader);
		if (Main.netMode != NetmodeID.Server || sequence == 0 || ground > CastOwnerGround.PagesThrough(peer))
			throw new InvalidDataException("cooperative movement report");
		if (!Owns(peer) || Main.player[peer.Guard.Sender] is not { active: true, dead: false, ghost: false } player) return;
		var track = Tracks.GetOrCreateValue(peer);
		ulong frame = Main.GameUpdateCount;
		// Both hosts apply a wand's own deterministic impulse. A report can include it
		// while the confirmation is on its way; external motion always seals the epoch.
		bool includesRecoil = track.RecoilThrough != 0 && recoil >= track.RecoilThrough;
		bool epochFits = epoch == track.Epoch || epoch >= track.RequiredEpoch && epoch < track.Epoch && includesRecoil;
		bool old = !epochFits || sequence <= track.Sequence || track.Sequence != 0 && ownerFrame <= track.OwnerFrame;
		bool early = recoil > track.RecoilThrough && recoil > NetworkWandTrigger.LastResolved(peer);
		if (old || early || !Plausible(player, track, pose, ownerFrame, frame)) {
			RuntimeDiagnostics.Observer?.Event("cast_chain_coop_position_ignored", new { slot = player.whoAmI, sequence, epoch, currentEpoch = track.Epoch, old, early, recoil, pose });
			return;
		}
		track.Sequence = sequence;
		track.OwnerFrame = ownerFrame;
		track.ReceivedAt = frame;
		track.GroundThrough = ground;
		var position = player.position;
		Apply(player, pose);
		if (position != player.position) RemoteClient.CheckSection(player.whoAmI, player.position);
		RuntimeDiagnostics.Observer?.Event("cast_chain_coop_position_accepted", new { slot = player.whoAmI, sequence, epoch, currentEpoch = track.Epoch, ground, recoil, pose });
	}

	private static bool Plausible(Player player, Track track, CastPlayerPose pose, ulong ownerFrame, ulong frame)
	{
		if (pose.X < 0 || pose.Y < 0 || pose.X > Main.maxTilesX * 16 - player.width || pose.Y > Main.maxTilesY * 16 - player.height ||
			Math.Abs(pose.VX) > SpeedLimit || Math.Abs(pose.VY) > SpeedLimit) return false;
		ulong elapsed = track.Sequence == 0 ? MaxReportGap : Math.Min(ownerFrame - track.OwnerFrame, frame - track.ReceivedAt + 4);
		float reach = 64 + SpeedLimit * Math.Min(MaxReportGap, elapsed);
		return Vector2.DistanceSquared(player.position, new(pose.X, pose.Y)) <= reach * reach;
	}

	private static void UpdatePlayer(On_Player.orig_Update update, Player player, int index)
	{
		if (Main.netMode == NetmodeID.MultiplayerClient && index != Main.myPlayer &&
			index is >= 0 and < 255 && Alive(player) && CastMovementReplica.TryPose(index, out var reported)) {
			Apply(player, reported);
			update(player, index);
			if (Alive(player) && CastMovementReplica.TryPose(index, out reported)) Apply(player, reported);
		}
		else if (Main.netMode == NetmodeID.MultiplayerClient && index == Main.myPlayer) {
			update(player, index);
			if (!Alive(player)) SupersedeHookPull(player);
			else if (NetworkSession.Client is { } client && Tracks.TryGetValue(client, out var track))
				track.HookPulls?.ObserveOwner(BodyOf(player));
		}
		else if (Main.netMode == NetmodeID.Server && NetworkSession.Peers.TryGetValue(index, out var peer) &&
			Owns(peer) && Alive(player) && ReferenceEquals(Main.player[index], player)) {
			uint epoch = Epoch(peer);
			var before = Pose(player);
			update(player, index);
			if (Alive(player) && epoch == Epoch(peer)) Apply(player, before);
		}
		else update(player, index);
	}

	private static bool Alive(Player player) => player.active && !player.dead && !player.ghost;

	internal static uint Epoch(NetworkPeer peer) => Tracks.TryGetValue(peer, out var track) ? track.Epoch : 0;
	internal static uint RequiredEpoch(NetworkPeer peer) => Tracks.TryGetValue(peer, out var track) ? track.RequiredEpoch : 0;
	internal static uint GroundThrough(NetworkPeer peer) => Tracks.TryGetValue(peer, out var track) ? track.GroundThrough : 0;

	internal static NetworkPeer Seal(int slot, uint recoil = 0)
	{
		if (Main.netMode != NetmodeID.Server || NetworkSession.Peers.GetValueOrDefault(slot) is not { } peer || !Owns(peer)) return null;
		var track = Tracks.GetOrCreateValue(peer);
		track.Epoch = Protocol.Next(track.Epoch);
		if (recoil != 0) track.RecoilThrough = Math.Max(track.RecoilThrough, recoil);
		else track.RequiredEpoch = track.Epoch;
		return peer;
	}

	internal static void PublishEpoch(NetworkPeer source, bool includeOwner = true)
	{
		if (source == null) return;
		uint epoch = Epoch(source);
		foreach (var peer in NetworkSession.Peers.Values) {
			if (!includeOwner && ReferenceEquals(peer, source)) continue;
			NetworkSession.Send(peer, PacketKind.OwnerMovementEpoch, writer => {
				writer.Write((byte)source.Guard.Sender); writer.Write(source.Guard.ActorSession); writer.Write(epoch);
			});
		}
		RuntimeDiagnostics.Observer?.Event("cast_chain_coop_motion_epoch", new { slot = source.Guard.Sender, epoch });
	}

	internal static void ExpectRecoilEpoch(CastInputKey? cast)
	{
		if (!ClientOwns) return;
		var peer = NetworkSession.Client;
		if (cast is { } input && Alive(Main.LocalPlayer) && HookOwner(peer, input)) {
			var track = Tracks.GetOrCreateValue(peer);
			// Correct queues the owner's sequenced recoil before publishing its epoch.
			track.ExpectedRecoilEpoch = (Protocol.Next(track.Epoch), input);
		}
		else if (Tracks.TryGetValue(peer, out var existing)) existing.ExpectedRecoilEpoch = null;
	}

	internal static void ReceiveEpoch(NetworkPeer peer, BinaryReader reader)
	{
		byte slot = reader.ReadByte(); uint actor = reader.ReadUInt32(), epoch = reader.ReadUInt32();
		Protocol.End(reader);
		if (!ClientOwns || slot == 255 || actor == 0 || epoch == 0 || slot == Main.myPlayer && actor != peer.Guard.ActorSession)
			throw new InvalidDataException("cooperative movement epoch");
		if (slot != Main.myPlayer) { CastMovementReplica.Seal(slot, actor, epoch); return; }
		var track = Tracks.GetOrCreateValue(peer);
		if (epoch <= track.Epoch) return;
		var recoil = track.ExpectedRecoilEpoch;
		track.ExpectedRecoilEpoch = null;
		if (recoil is { } paired && paired.Epoch == epoch && Alive(Main.LocalPlayer))
			track.HookPulls?.ConfirmRecoil(paired.Cast);
		else
			track.HookPulls?.Supersede();
		track.Epoch = epoch;
		// An official event is followed by a fresh report even when its player is standing still.
		track.NeedsReport = true;
		RuntimeDiagnostics.Observer?.Event("cast_chain_coop_motion_epoch", new { slot, epoch });
	}

	internal static void ForegroundChanged(List<Point> tiles)
	{
		if (tiles.Count == 0) return;
		ulong frame = Main.GameUpdateCount;
		uint revision = WorldReplication.ReserveCaptureRevision();
		foreach (var p in tiles) {
			Ground[p] = (revision, frame);
			WorldReplication.RefreshForeground(Page(p));
		}
	}

	internal static void PruneGround()
	{
		if (Ground.Count == 0 || Main.GameUpdateCount % 60 != 0) return;
		foreach (var (tile, change) in Ground) {
			if (Main.GameUpdateCount - change.At <= GroundHistory) continue;
			var key = Page(tile);
			bool waiting = false;
			foreach (var peer in NetworkSession.Peers.Values) {
				if (!WorldReplication.CastReady(peer) || !WorldReplication.Interest(peer).Contains(key) ||
					(peer.Projection.Chunks.GetValueOrDefault(key)?.Revision ?? 0) >= change.Revision) continue;
				waiting = true;
				break;
			}
			if (!waiting) Expired.Add(tile);
		}
		foreach (var tile in Expired) Ground.Remove(tile);
		Expired.Clear();
	}

	internal static bool GroundSent(NetworkPeer observer, ChunkRect view, CastPlayerPose from, CastPlayerPose to, int width, int height, out uint through)
	{
		through = 0;
		if (Ground.Count == 0) return true;
		const int side = 16, tiles = CellChunk.TilesPerSide;
		// Include the actual body and its immediately adjacent support along the observer's last shown route.
		int left = Math.Max(view.X0 * tiles, (int)Math.Floor((Math.Min(from.X, to.X) - 4) / side));
		int top = Math.Max(view.Y0 * tiles, (int)Math.Floor((Math.Min(from.Y, to.Y) - 4) / side));
		int right = Math.Min((view.X1 + 1) * tiles - 1, (int)((Math.Max(from.X, to.X) + width + 4) / side));
		int bottom = Math.Min((view.Y1 + 1) * tiles - 1, (int)((Math.Max(from.Y, to.Y) + height + 4) / side));
		for (int y = top; y <= bottom; y++) for (int x = left; x <= right; x++) {
			var tile = new Point(x, y);
			if (!Ground.TryGetValue(tile, out var change)) continue;
			var key = Page(tile);
			if ((observer.Projection.AppliedChunks?.GetValueOrDefault(key)?.Revision ?? 0) >= change.Revision) continue;
			if ((observer.Projection.Chunks.GetValueOrDefault(key)?.Revision ?? 0) < change.Revision) return false;
			through = observer.Projection.Revision;
		}
		return true;
	}

	private static ChunkKey Page(Point tile) =>
		new((ushort)(tile.X >> CellChunk.TileSideBits), (ushort)(tile.Y >> CellChunk.TileSideBits));

	private static void Clear()
	{
		Tracks.Clear();
		NativeReaders.Clear();
		Ground.Clear();
		Expired.Clear();
		CastMovementReplica.Clear();
		CastRecoil.Clear();
	}
}
