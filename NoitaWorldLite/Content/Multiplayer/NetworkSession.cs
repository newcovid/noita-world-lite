using NoitaWorld.Content.Diagnostics;
using NoitaWorld.Content.Runtime;
using NoitaWorld.Content.Perks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Xna.Framework;
using NoitaWorld.Content.Cells;
using NoitaWorld.Content.Items;
using NoitaWorld.Content.World;
using NoitaWorld.Core.Data;
using NoitaWorld.Core.Cells;
using NoitaWorld.Core.Entities;
using NoitaWorld.Core.Lua;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace NoitaWorld.Content.Multiplayer;

public sealed class NetworkPeer
{
	public StreamGuard Guard;
	internal readonly CastTimeGrants CastClock = new();
	internal sealed record ClockProbe(long Sent, long Received);
	internal ClockProbe PendingProbe;
	internal readonly CastArrivalClock CastArrival = new();
	internal CellWorld.WorkerClock ObservedWorkerClock;
	internal long WorkerClockSentAt = -1;
	internal sealed record ProjectileOrderSample(long Frame, uint ResolvedInput, ComponentSlots.ReuseOrder Order);
	internal ProjectileOrderSample ObservedProjectileOrder;
	internal long ProjectileOrderSent = -1;
	internal long LastProbeSent;
	public Guid Nonce;
	public uint Sent;
	public readonly ProjectionDelivery Projection = new();
	public readonly ProjectionPreparation ProjectionImages = new();
	public readonly long JoinedAt = Environment.TickCount64;
	public bool PolymorphLoaded;
	public int ViewWidth, ViewHeight;
	internal CastActorSamples.Delivery CastActors;
	public ChunkRect? CaptureInterest;
	internal ChunkRect? NativeInterest;
	internal (ChunkRect Area, ulong Updated)? CastMatterHalo;
	internal ulong NextMatterFrontierHint;
	internal int MatterFrontiersExpanded;
	public readonly MatterCaptureDelivery Captures = new();
	internal readonly Dictionary<ChunkKey, long> WorkerCursors = new();
	internal int WorkerCursorOffset;
	internal readonly NativeLoopPeer AudioLoops = new();
	public readonly LatestQueue<ChunkKey, ChunkProjection> Pending = new(1536);
	public readonly LatestQueue<ChunkKey, ChunkProjection> PendingMatter = new(1536);
	/// <summary>What this peer was last sent of the entities around it (<see cref="EntityReplica"/>).</summary>
	public readonly EntityDeltaTracker Entities = new();
	internal readonly Dictionary<int, Dictionary<uint, (uint Revision, uint At)>> SpriteStains = new();
	public readonly TrafficBudget Budget = new(ReplicationTraffic.PlayerRate, 96 * 1024, Environment.TickCount64);
	internal readonly WireTrafficWindow WireWindow = new(ReplicationTraffic.PlayerRate, System.Diagnostics.Stopwatch.Frequency);
	internal readonly OrderedWireQueue<ReplicationTraffic.Packet> Outbound = new();
	public readonly TrafficBudget JoinBudget = new(2 * 1024 * 1024, 128 * 1024, Environment.TickCount64);
	public uint Biomes;
	public uint SceneBackdrops;
	public Vector2 Aim;
	public uint LastInput;
	internal long CastCheckpointOrder;
	public long LastWandCastFrame = long.MinValue;
	public long CastLoggedAt;
	public CastStatus LastCastStatus;
	public readonly DamageReceipt Damage = new();
	internal long SpellMoveSeen;
	internal long SpellMoveFinished;
	internal (SpellMove Move, SpellPositions After)? SpellMovePrepared;
	internal bool SpellRefreshDeferred;
	internal bool SpellPickupRefreshDeferred;
	internal long PerkUseSeen, PerkUseFinished;
	internal bool? PerkUseBottleCommitted;
	internal NetworkPerkActions.Prepared PerkUsePrepared;
	internal long NativeFoodSeen;
	internal NetworkNativeFood.Pending NativeFoodPending;
	internal Guid PerkCharacter;
	internal bool FungalWelcomeSent, FungalIconSent;
	internal FungalProfileJournal FungalSent, FungalReceived, FungalApplied;
	internal long FungalSentFrame = -1, FungalAppliedFrame = -1, FungalRefreshFrame = -1;
	internal NoitaMaterials FungalRules;
	internal FungalShiftIcon FungalIcon;
	internal FungalShiftCue? PendingFungalCue, FungalCue;
	internal bool PerkVitalityUploaded;
	internal long MatterFlightFrame = -1;
	internal bool SentMatterFlight;
	internal MatterFlightPlayback FlightPlayback;
	internal PortalFlashReceipt PortalFlash;
	internal BiomeAtmosphereProfile BiomeAtmosphere;
	internal readonly MinaAppearanceReplica MinaAppearance = new();
	internal WandShotFlashReplica.Pending PendingWandShotFlash;
	internal LateSpriteDelivery LateSprites;
	internal LateSpriteAssembly LateSpriteAssembly;
	internal uint LateSpriteRevision;
	internal long PerkPouchSeen;
	internal readonly HashSet<int> PerkPouchLockedSlots = new();
	internal long PerkPouchLockUntil;
}

internal sealed record PortalFlashReceipt(Vector2 Destination, long ExpiresAt);

/// <summary>One bounded stream per vanilla connection and loaded world. S1 has no cross-server control messages.</summary>
public sealed class NetworkSession : ModSystem
{
	public static readonly Dictionary<int, NetworkPeer> Peers = new();
	/// <summary>Clients told to start their session again whose hello has not arrived yet.</summary>
	private static readonly HashSet<int> Renewing = new();
	public static WorldIdentity Identity { get; private set; }
	public static NetworkPeer Client { get; private set; }
	internal static CellWorld.WorkerClock LatestCastWorkerClock => Client is { } peer ? Volatile.Read(ref peer.ObservedWorkerClock) : null;
	internal static NetworkPeer.ProjectileOrderSample LatestProjectileOrder =>
		Client is { } peer ? Volatile.Read(ref peer.ObservedProjectileOrder) : null;
	public static ReplicaWorld Replica { get; private set; }
	public static bool Ready => Client?.Guard.Ready == true;
	internal static BiomeAtmosphereProfile ClientBiomeProfile =>
		Client is { } peer ? Volatile.Read(ref peer.BiomeAtmosphere) : null;
	public static long WireBytes, Rejected;
	public static int EnvelopeBytes { get; private set; } = 5;
	public static string Failure { get; private set; }
	private static Guid _run, _main, _nonce;
	private static uint _actor, _stream;
	private static bool _helloSent;
	private static bool _refreshInventory;
	private static byte[] _fingerprint;
	[ThreadStatic] private static long _packetEnd;
	[ThreadStatic] private static bool _receivingOwnerTeleport;

	public override void Load()
	{
		On_MessageBuffer.GetData += ReadVanilla;
		On_Player.HasLockedInventory += NetworkBossSummon.ReceiveLockedInventory;
		On_Player.DropSelectedItem += NetworkTabletThrow.KeepPendingTablet;
		On_Player.ToggleInv += NetworkTabletThrow.KeepPendingInventory;
		if (Main.dedServ) IL_WorldGen.KillTile += TileBreakSounds.ObserveNativeDecision;
	}
	public override void Unload()
	{
		On_MessageBuffer.GetData -= ReadVanilla;
		On_Player.HasLockedInventory -= NetworkBossSummon.ReceiveLockedInventory;
		On_Player.DropSelectedItem -= NetworkTabletThrow.KeepPendingTablet;
		On_Player.ToggleInv -= NetworkTabletThrow.KeepPendingInventory;
		if (Main.dedServ) IL_WorldGen.KillTile -= TileBreakSounds.ObserveNativeDecision;
		_fingerprint = null; ClearSession();
	}
	public override void OnWorldLoad()
	{
		ClearSession();
		Identity = new(_run, new(_main, SubworldTravel.Index, (uint)SubworldRun.NewGamePlusCount), Guid.NewGuid());
	}
	public override void OnWorldUnload() => ClearSession();
	public override void ClearWorld() { _run = _main = Guid.Empty; ClearSession(); }
	/// <summary>
	/// Server: the run's epoch changed (New Game+, MP S5). Every client is told to start its session again; packets on the
	/// old session are ignored until its hello.
	/// </summary>
	internal static void Renew()
	{
		foreach (NetworkPeer peer in Peers.Values.ToArray()) {
			ReplicationTraffic.RenewWire(peer);
			Send(peer, PacketKind.RunNotice, new RunNotice(RunNoticeKind.Renew, 0, SubworldRun.NewGamePlusCount).Write);
			Renewing.Add(peer.Guard.Sender);
		}
		Peers.Clear();
		TileBreakSounds.Clear();
		PotionChestOpening.Clear();
		NetworkPotionStorage.Clear();
		Identity = new(_run, new(_main, SubworldTravel.Index, (uint)SubworldRun.NewGamePlusCount), Guid.NewGuid());
	}
	/// <summary>Client: the server renewed the session; hello again.</summary>
	internal static void Restart()
	{
		ClearSession();
		_refreshInventory = true;
	}
	private static void ClearSession()
	{
		Peers.Clear(); Renewing.Clear(); Client = null; Replica = null; _helloSent = _refreshInventory = false; Failure = null;
		_nonce = Guid.NewGuid(); EntityReplica.Clear(); CosmeticReplica.Clear(); NetworkWands.Clear(); NetworkWandTrigger.Clear(); WandCaster.LastProjectiles.Clear(); NetworkStory.Clear(); ElectricReplica.Clear();
		WorldReplication.Clear(); ReplicationTraffic.Clear(); NetworkSpellMoves.Clear(); NetworkPerkActions.Clear(); MatterFlightReplica.Clear();
		NetworkBossSummon.Clear();
		NetworkTabletThrow.Clear();
		NetworkPerkPouch.Clear();
		TileBreakSounds.Clear();
		WandPickupVisuals.Clear();
		PotionChestOpening.Clear();
		NetworkPotionStorage.Clear();
		LateSpriteReplica.Clear(); NativeLoopReplica.Clear();
		TerrariaMatterCouplingSystem.ClearNetworkState();
		Damage.ClearDps();
		TerrariaProjectileBridge.ClearTransferredSuppression();
		ModContent.GetInstance<SpellRefresh>().ClearPickup();
	}
	public override void SaveWorldData(TagCompound tag)
	{
		if (Runtime.NativeGoldSaving.CopySnapshot<NetworkSession>(tag)) return;
		if (Main.netMode == NetmodeID.MultiplayerClient) return;
		Runtime.NativeGoldSaving.Capture(() => {
			EnsureIdentity(); tag["run"] = _run.ToString(); tag["main"] = _main.ToString();
		});
	}
	public override void LoadWorldData(TagCompound tag)
	{
		Guid.TryParse(tag.GetString("run"), out _run); Guid.TryParse(tag.GetString("main"), out _main);
	}
	internal static void Bootstrap(Guid run, Guid main)
	{
		_run = run; _main = main;
	}
	public static void EnsureIdentity()
	{
		if (_run == Guid.Empty) _run = Guid.NewGuid();
		if (_main == Guid.Empty) _main = Main.ActiveWorldFileData.UniqueId;
		Identity = new(_run, new(_main, SubworldTravel.Index, (uint)SubworldRun.NewGamePlusCount),
			Identity.Session == Guid.Empty ? Guid.NewGuid() : Identity.Session);
	}

	public static byte[] Fingerprint()
	{
		if (_fingerprint != null) return _fingerprint;
		if (!NoitaRuntime.Available || MatterSystem.BaseRules is not { } baseline) throw new InvalidOperationException("Noita data unavailable");
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		string data = Path.Combine(NoitaRuntime.InstallDir, "data");
		byte[] buffer = new byte[128 * 1024];
		foreach (string file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal)) {
			hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(data, file).Replace('\\', '/')));
			using var input = File.OpenRead(file);
			int n; while ((n = input.Read(buffer)) != 0) hash.AppendData(buffer.AsSpan(0, n));
		}
		hash.AppendData(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(NoitaRuntime.Catalog.All)));
		for (int i = 0; i < baseline.Table.Count; i++) hash.AppendData(Encoding.UTF8.GetBytes(i + ":" + baseline.Table.Name(i) + "\n"));
		return _fingerprint = hash.GetHashAndReset();
	}

	private static void ReadVanilla(On_MessageBuffer.orig_GetData orig, MessageBuffer self, int start, int length, out int messageType)
	{
		long previous = _packetEnd; _packetEnd = (long)start + length;
		bool previousOwnerTeleport = _receivingOwnerTeleport;
		// Message65 kind 0 sets an explicit player position. Only the server's local-owner dispatch can use a receipt.
		_receivingOwnerTeleport = Main.netMode == NetmodeID.MultiplayerClient && self.whoAmI == 256 && length >= 13
			&& self.readBuffer[start] == MessageID.TeleportEntity && (self.readBuffer[start + 1] & 7) == 0
			&& BitConverter.ToInt16(self.readBuffer, start + 2) == Main.myPlayer;
		bool previousWorldItem = NoitaLoot.ReceivingWorldItem;
		NoitaLoot.ReceivingWorldItem = false;
		WandPickupVisuals.GroundWand? groundWand = null;
		try {
			if (Main.netMode == NetmodeID.Server && length >= 4 && start >= 0 && start + 4 <= self.readBuffer.Length &&
				self.readBuffer[start] == MessageID.KillProjectile && (uint)self.whoAmI < (uint)Main.maxPlayers) {
				short killedIdentity = BitConverter.ToInt16(self.readBuffer, start + 1);
				TerrariaProjectileBridge.AcknowledgeClientKillProjectile(self.whoAmI, killedIdentity);
			}
			if (Main.netMode == NetmodeID.Server && TerrariaProjectileBridge.ShouldSuppressClientSyncProjectile(self, start, length)) {
				messageType = MessageID.SyncProjectile;
				return;
			}
			if (Main.netMode == NetmodeID.Server && NetworkGroundWands.InterceptVanilla(self, start, length)) {
				messageType = self.readBuffer[start];
				return;
			}
			if (Main.netMode == NetmodeID.Server && (LooseTorchPlacement.RejectPlacement(self, start, length) ||
				GroundBites.RejectShapeEdit(self, start, length))) {
				messageType = self.readBuffer[start];
				return;
			}
			// netDefaults replaces GlobalItem before NetReceive. Capture the server's existing slot identity here,
			// including partial-pickup remainders; slot 400 (a client's new drop) always starts ordinary.
			if (Main.netMode == NetmodeID.Server && length >= 3 &&
				self.readBuffer[start] is MessageID.SyncItem or MessageID.InstancedItem or MessageID.SyncItemsWithShimmer or MessageID.SyncItemCannotBeTakenByEnemies) {
				int slot = BitConverter.ToInt16(self.readBuffer, start + 1);
				NoitaLoot.ReceivingWorldItem = slot >= 0 && slot < Main.maxItems && Main.item[slot].active && NoitaLoot.IsWorldLoot(Main.item[slot]);
				if (self.readBuffer[start] == MessageID.SyncItem)
					groundWand = WandPickupVisuals.BeforeSyncItem(self.whoAmI, slot);
			}
			if (Main.netMode == NetmodeID.Server && NetworkWands.InterceptSlot(self, start, length)) { messageType = MessageID.SyncEquipment; return; }
			if (Main.netMode == NetmodeID.Server && NetworkPerkPouch.RejectVanillaWhileLocked(self, start, length, out messageType)) return;
			if (Main.netMode == NetmodeID.Server && length >= 1 && self.readBuffer[start] == MessageID.PlayerMana && NetworkOwnerCasts.HasPendingInputs(self.whoAmI)) {
				messageType = MessageID.PlayerMana;
				return;
			}
			if (Main.netMode == NetmodeID.Server && NetworkDamage.Intercept(self, start, length)) { messageType = self.readBuffer[start]; return; }
			if (Main.netMode == NetmodeID.Server && NetworkDamage.ReadControls(orig, self, start, length, out messageType)) return;
			if (CooperativeMovement.ClientOwns && CastMovementReplica.ReadNativeControls(orig, self, start, length, out messageType)) return;
			bool vitals = RuntimeTestHooks.Multiplayer && Main.netMode == NetmodeID.Server && length > 0 &&
				self.readBuffer[start] is MessageID.SyncPlayer or MessageID.PlayerLifeMana or MessageID.PlayerDeathV2 && Peers.ContainsKey(self.whoAmI);
			int life = vitals ? Main.player[self.whoAmI].statLife : 0;
			if (World.PotionStorageChest.RejectVanillaWrite(self, start, length)) {
				messageType = MessageID.SyncChestItem;
				return;
			}
			var chestRequest = PotionChestOpening.ObserveRequest(self, start, length);
			var food = Main.netMode == NetmodeID.Server && length >= 4 && self.readBuffer[start] == MessageID.SyncEquipment
				? NetworkNativeFood.BeforeEquipment(self.whoAmI, BitConverter.ToInt16(self.readBuffer, start + 2)) : null;
			NetworkBossSummon.DispatchEquipment(orig, self, start, length, out messageType);
			NetworkGroundWands.ObserveWorldItem(self, start, length);
			if (messageType == MessageID.PlayerSpawn && length >= 2) {
				if (Main.netMode == NetmodeID.Server) CooperativeMovement.PublishEpoch(CooperativeMovement.Seal(self.whoAmI));
				else if (CooperativeMovement.ClientOwns) CastMovementReplica.NativeIdentityChanged(self.readBuffer[start + 1]);
			}
			if (Main.netMode == NetmodeID.MultiplayerClient && self.whoAmI == 256 && length >= 3 &&
				messageType == MessageID.PlayerActive && self.readBuffer[start + 2] == 0)
				CastMovementReplica.NativeIdentityChanged(self.readBuffer[start + 1]);
			if (messageType == MessageID.SyncEquipment)
				NetworkNativeFood.AfterEquipment(food);
			if (PotionChestOpening.ObserveResult(self.whoAmI, messageType, chestRequest) is { } chestOpened) {
				NetworkPotionStorage.NotifyOpen(chestOpened);
				RuntimeDiagnostics.Observer?.Event("potion_native_chest_open", new {
					sender = self.whoAmI, chestOpened.Index, chestOpened.X, chestOpened.Y, chestOpened.Generation,
				});
			}
			if (groundWand is { } pickup) WandPickupVisuals.AfterSyncItem(pickup);
			if (Main.netMode == NetmodeID.Server && messageType == MessageID.PlayerDeathV2 && Main.player[self.whoAmI].dead) {
				Main.player[self.whoAmI].GetModPlayer<Runtime.PlayerShape>().CloseResumeEntry();
				Main.player[self.whoAmI].GetModPlayer<Runtime.PlayerCessation>().CloseResumeEntry();
			}
			if (vitals) {
				Player p = Main.player[self.whoAmI]; var receipt = Peers[self.whoAmI].Damage;
				RuntimeDiagnostics.Observer?.Event("native_vitals", new { player = p.whoAmI, type = messageType, before = life, life = p.statLife,
					max = p.statLifeMax2, regen = p.lifeRegenTime, count = p.lifeRegenCount, issued = receipt.Issued, applied = receipt.Applied });
			}
			if (messageType == MessageID.SyncEquipment && Main.netMode == NetmodeID.Server && length >= 4)
				NetworkWands.AfterSlot(self.whoAmI, self.readBuffer[start + 2] | self.readBuffer[start + 3] << 8);
			if (messageType == MessageID.TileSquare && Main.netMode == NetmodeID.MultiplayerClient)
				WorldReplication.InvalidateTileSquare(self.readBuffer, start, length);
			if (messageType == MessageID.TileManipulation && Main.netMode == NetmodeID.Server && length >= 6)
				GroundClears.NativeEdit(BitConverter.ToInt16(self.readBuffer, start + 2), BitConverter.ToInt16(self.readBuffer, start + 4));
			if (messageType == MessageID.LiquidUpdate && Main.netMode == NetmodeID.Server && length >= 7)
				MatterSystem.SyncExternalHostLiquid(BitConverter.ToInt16(self.readBuffer, start + 1), BitConverter.ToInt16(self.readBuffer, start + 3), fromServerNet: true);
		}
		finally {
			_packetEnd = previous;
			_receivingOwnerTeleport = previousOwnerTeleport;
			NoitaLoot.ReceivingWorldItem = previousWorldItem;
		}
	}

	public static void Receive(BinaryReader reader, int sender)
	{
		try {
			if (Main.netMode == NetmodeID.Server && sender is < 0 or >= 255) throw new InvalidDataException("cross-server direction");
			int length = checked((int)(_packetEnd - reader.BaseStream.Position));
			Packet p = Protocol.Decode(reader, length);
			Protocol.Direction(p.Kind, Authority.Role(), sender);
			if (Main.netMode == NetmodeID.Server && !Main.player[sender].active && p.Kind != PacketKind.Hello) return;
			using var r = Protocol.Reader(p.Body);
			if (p.Kind == PacketKind.Hello) { ReceiveHello(p, r, sender); Protocol.End(r); return; }
			if (p.Kind == PacketKind.Welcome) { ReceiveWelcome(p, r); Protocol.End(r); return; }
			if (Protocol.Sessionless(p.Kind)) throw new InvalidDataException("World travel is unavailable in Noita World Lite.");
			NetworkPeer peer = Main.netMode == NetmodeID.Server ? Peers.GetValueOrDefault(sender) : Client;
			// a client told to start its session again (a new run epoch) may still send on the old one until its hello
			if (Main.netMode == NetmodeID.Server && peer == null && Renewing.Contains(sender)) return;
			if (Main.netMode == NetmodeID.MultiplayerClient && (peer == null || !peer.Guard.Matches(p))) {
				RuntimeDiagnostics.Observer?.Event("stale_ignored", new { stream = p.Stream, current = peer?.Guard.Stream, session = p.WorldSession,
					currentSession = peer?.Guard.World.Session, epoch = p.RunEpoch, currentEpoch = peer?.Guard.World.Key.RunEpoch, hash = Replica?.Hash }); return;
			}
			if (peer == null) throw new InvalidDataException("no handshake");
			if (!peer.Guard.Accept(p, sender, Identity)) return;
			switch (p.Kind) {
				case PacketKind.Biomes: WorldReplication.ReadBiomes(r); break;
				case PacketKind.BiomeAtmosphere:
					BiomeAtmosphereProfile profile = BiomeAtmosphereProfile.Read(r);
					if (Interlocked.CompareExchange(ref peer.BiomeAtmosphere, profile, null) != null)
						throw new InvalidDataException("duplicate biome atmosphere profile");
					break;
				case PacketKind.SceneBackdrops: WorldReplication.ReadSceneBackdrops(r); break;
				case PacketKind.FungalProfiles: NetworkFungalProfiles.Receive(peer, r); break;
				case PacketKind.FungalProfilesApplied: NetworkFungalProfiles.Acknowledge(peer, r); break;
				case PacketKind.FungalIcon: NetworkFungalProfiles.ReceiveIcon(peer, r); break;
				case PacketKind.FungalCue: NetworkFungalProfiles.ReceiveCue(peer, r); break;
				case PacketKind.ImportantNotice: NetworkNotices.Receive(peer, r); break;
				case PacketKind.WandPickupFx: WandPickupVisuals.Receive(peer, r); break;
				case PacketKind.SpellRefreshPickup:
					Protocol.End(r);
					QueueClientAction(peer, () => ModContent.GetInstance<SpellRefresh>().RequestPickup());
					break;
				case PacketKind.Begin: WorldReplication.Begin(r); break;
				case PacketKind.Matter: WorldReplication.ReadMatter(r); break;
				case PacketKind.ProjectionPreparation: WorldReplication.ReadPreparation(r); break;
				case PacketKind.Terrain: WorldReplication.ReadTerrain(r); break;
				case PacketKind.GroundClear: GroundClears.Receive(r); break;
				case PacketKind.Commit: WorldReplication.Commit(r); break;
				case PacketKind.Applied: WorldReplication.Applied(peer, r); break;
				case PacketKind.Recover: WorldReplication.Recover(peer, r); break;
				case PacketKind.Viewport:
					int width = r.ReadUInt16(), height = r.ReadUInt16();
					if (width is < 320 or > 4096 || height is < 200 or > 2160) throw new InvalidDataException("viewport bounds");
					peer.ViewWidth = width; peer.ViewHeight = height;
					break;
				case PacketKind.Probe: {
					long sent = r.ReadInt64();
					Protocol.End(r);
					Interlocked.Exchange(ref peer.PendingProbe, new(sent, Environment.TickCount64));
					break;
				}
				case PacketKind.ProbeReply: ReadCastProbeReply(peer, r); break;
				case PacketKind.ProjectileOrder: ReadProjectileOrder(peer, r); break;
				case PacketKind.CastObserverMotion: GamePacket(peer, p, r, static (_, reader) => CastMovementReplica.Receive(reader)); return;
				case PacketKind.NativeWalletPrepare: Runtime.NativeGoldWallet.ReceivePrepare(peer, r); break;
				case PacketKind.NativeWalletAck: Runtime.NativeGoldWallet.ReceiveAck(peer, r); break;
				case PacketKind.WandTrigger: GamePacket(peer, p, r, NetworkWandTrigger.Receive); return;
				case PacketKind.CastAttemptResult: GamePacket(peer, p, r, static (_, body) => NetworkWandTrigger.ReceiveReceipt(body, LocalCastWorld)); return;
				case PacketKind.CastEntityBindings: GamePacket(peer, p, r, static (_, body) => CastPredictionBridge.ReceiveBindings(body, LocalCastWorld)); return;
				case PacketKind.CastCheckpoint: GamePacket(peer, p, r, static (_, r) => CastPredictionBridge.ReceiveCheckpoint(r)); return;
				case PacketKind.CastCheckpointRequest: GamePacket(peer, p, r, CastPredictionBridge.ReceiveCheckpointRequest); return;
				case PacketKind.CastFeedback: GamePacket(peer, p, r, static (_, body) => CastPredictionBridge.ReadFeedback(body, LocalCastWorld)); return;
				case PacketKind.CastFlightEnds: GamePacket(peer, p, r, MatterFlightReplica.ReceiveEnds); return;
				case PacketKind.CastMatterReceipt: GamePacket(peer, p, r, static (peer, body) => CastMatterDelivery.Receive(peer, body, LocalCastWorld)); return;
				case PacketKind.CastMatterFrontier: GamePacket(peer, p, r, WorldReplication.ReceiveMatterFrontiers); return;
				case PacketKind.CastOwnerGround: GamePacket(peer, p, r, CastOwnerGround.Receive); return;
				case PacketKind.CastOwnerGroundReply: GamePacket(peer, p, r, CastOwnerGround.ReceiveReply); return;
				case PacketKind.OwnerPosition: GamePacket(peer, p, r, CooperativeMovement.Receive); return;
				case PacketKind.OwnerMovementEpoch: GamePacket(peer, p, r, CooperativeMovement.ReceiveEpoch); return;
				case PacketKind.HookPull: GamePacket(peer, p, r, CooperativeMovement.ReceiveHookPull); return;
				case PacketKind.MatterCursor: GamePacket(peer, p, r, WorldReplication.ReceiveWorkerCursors); return;
				case PacketKind.CastTrajectorySample: GamePacket(peer, p, r, Runtime.OwnerCastReconciliation.Receive); return;
				case PacketKind.CastViewports: GamePacket(peer, p, r, CastViewports.Receive); return;
				case PacketKind.CastScriptState: GamePacket(peer, p, r, static (peer, body) => CastScriptDelivery.Receive(peer, body, LocalCastWorld)); return;
				case PacketKind.CastIsland: GamePacket(peer, p, r, static (peer, body) => CastIslandReplica.Receive(peer, body, LocalCastWorld)); return;
				case PacketKind.IslandApplied: GamePacket(peer, p, r, CastIslandReplica.Applied); return;
				case PacketKind.CastHandleException: GamePacket(peer, p, r, static (peer, body) => CastHandleExceptions.Receive(peer, body, LocalCastWorld)); return;
				case PacketKind.CastActorSample: GamePacket(peer, p, r, static (peer, body) => CastActorSamples.Receive(peer, body, LocalCastWorld)); return;
				case PacketKind.CastRecoilCheck: GamePacket(peer, p, r, CastRecoil.Receive); return;
				case PacketKind.PredictionTerrain: GamePacket(peer, p, r, static (_, r) => (CastPredictionBridge.TerrainReceived ?? throw new InvalidDataException("missing cast terrain receiver"))(r)); return;
				case PacketKind.Dig: LooseDigging.Receive(peer, r); break;
				case PacketKind.BlastWandDig: GamePacket(peer, p, r, ImproveGameMining.Receive); return;
				case PacketKind.TerrariaExplosion: GamePacket(peer, p, r, TerrariaMatterCouplingSystem.ReceiveExplosion); return;
				case PacketKind.CastResult: GamePacket(peer, p, r, static (_, r) => NetworkWands.Result(r)); return;
				case PacketKind.CatalogStats: NetworkWands.Stats(r); break;
				case PacketKind.Entities: GamePacket(peer, p, r, static (_, r) => EntityReplica.Receive(r)); return;
				case PacketKind.RuntimeImages: GamePacket(peer, p, r, static (_, r) => EntityReplica.ReceiveRuntimeImage(r)); return;
				case PacketKind.EntitySpriteFlash: GamePacket(peer, p, r, static (_, r) => EntityReplica.ReceiveSpriteFlashes(r)); return;
				case PacketKind.EntitySpriteStains: GamePacket(peer, p, r, static (_, r) => EntityReplica.ReceiveSpriteStains(r)); return;
				case PacketKind.LateSprites: LateSpriteReplica.Receive(peer, r); break;
				case PacketKind.LateSpriteHits: LateSpriteReplica.ReceiveHits(peer, r); break;
				case PacketKind.Cosmetics: GamePacket(peer, p, r, CosmeticReplica.Receive); return;
				case PacketKind.TileBreakSounds: GamePacket(peer, p, r, static (_, body) => TileBreakSounds.Receive(body)); return;
				case PacketKind.NativeLoopDelta: GamePacket(peer, p, r, NativeLoopReplica.Receive); return;
				case PacketKind.MatterFlight: MatterFlightReplica.Receive(peer, r); break;
				case PacketKind.PortalFlash: ReceivePortalFlash(peer, r); break;
				case PacketKind.MinaAppearance: peer.MinaAppearance.Receive(peer, r); break;
				case PacketKind.WandShotFlash: WandShotFlashReplica.Receive(peer, r); break;
				case PacketKind.Sparks: ElectricReplica.Receive(r); break;
				case PacketKind.PickupHints: NetworkStory.ReceiveHints(r); break;
				case PacketKind.Pickup: NetworkStory.ReceivePickup(peer, r); break;
				case PacketKind.PotionToServer:
				case PacketKind.PotionToClient:
					NetworkPotionDelivery.Receive(peer, r); break;
				case PacketKind.GroundWandToServer: GamePacket(peer, p, r, NetworkGroundWands.ReceiveServer); return;
				case PacketKind.GroundWandToClient: GamePacket(peer, p, r, NetworkGroundWands.ReceiveClient); return;
				case PacketKind.BossSummonToServer: GamePacket(peer, p, r, NetworkBossSummon.ReceiveServer); return;
				case PacketKind.BossSummonToClient: GamePacket(peer, p, r, NetworkBossSummon.ReceiveClient); return;
				case PacketKind.TabletThrowToServer: GamePacket(peer, p, r, NetworkTabletThrow.ReceiveServer); return;
				case PacketKind.TabletThrowToClient: GamePacket(peer, p, r, NetworkTabletThrow.ReceiveClient); return;
				case PacketKind.PerkPouchAction: GamePacket(peer, p, r, NetworkPerkPouch.ReceiveAction); return;
				case PacketKind.PerkPouchResult: GamePacket(peer, p, r, NetworkPerkPouch.ReceiveResult); return;
				case PacketKind.PotionThrowToServer:
				case PacketKind.PotionThrowToClient:
					NetworkPotionThrow.Receive(peer, r); break;
				case PacketKind.PotionStorageToClient:
				case PacketKind.PotionStorageToServer: NetworkPotionStorage.Receive(peer, r); break;
				case PacketKind.MagicCoreToClient:
				case PacketKind.MagicCoreToServer: ModContent.GetInstance<Items.MagicStorageCoreInsertion>().Receive(peer, r); break;
				case PacketKind.Stains: NetworkStains.Receive(r); break;
				case PacketKind.StainUpload: NetworkStains.ReceiveUpload(peer, r); break;
				case PacketKind.PolymorphResume: NetworkPolymorph.SendResult(peer, NetworkPolymorph.Receive(peer, r)); break;
				case PacketKind.PolymorphResumeResult: NetworkPolymorph.Result(r); break;
				case PacketKind.Lore: NetworkStory.ReceiveLore(r); break;
				case PacketKind.LoreState: NetworkStory.ReceiveLoreState(peer, r); break;
				case PacketKind.HeartLives: NetworkStory.ReceiveHeartLives(r); break;
				case PacketKind.LoreAck: NetworkStory.ReceiveLoreAck(peer, r); break;
				case PacketKind.CharacterEffects: NetworkStory.ReceiveCharacterEffects(peer, r); break;
				case PacketKind.Throw: NetworkStory.ReceiveThrow(peer, r); break;
				case PacketKind.WandEdit: NetworkSpellMoves.Prepare(peer, r); break;
				case PacketKind.SpellMoveResult: GamePacket(peer, p, r, NetworkSpellMoves.Result); return;
				case PacketKind.SpellMoveFinish: NetworkSpellMoves.Finish(peer, r); break;
				case PacketKind.SpellMoveFinished: GamePacket(peer, p, r, static (_, reader) => NetworkSpellMoves.Finished(reader)); return;
				case PacketKind.WandLayout: GamePacket(peer, p, r, static (_, r) => NetworkWands.ReceiveLayout(r)); return;
				case PacketKind.PerkUse: NetworkPerkActions.Prepare(peer, r); break;
				case PacketKind.NativeFood: NetworkNativeFood.Receive(peer, r); break;
				case PacketKind.PerkUseResult: NetworkPerkActions.Result(peer, r); break;
				case PacketKind.PerkUseFinish: NetworkPerkActions.Finish(peer, r); break;
				case PacketKind.PerkUseFinished: NetworkPerkActions.Finished(peer, r); break;
				case PacketKind.PerkMotion: NetworkPerkActions.ReceiveMovement(peer, r); break;
				case PacketKind.PerkCharacter: NetworkPerkActions.ReceiveCharacter(peer, r); break;
				case PacketKind.PerkFlight: NetworkPerkActions.ReceiveFlight(r); break;
				case PacketKind.KickPose: NetworkPerkActions.ReceiveKickPose(r); break;
				case PacketKind.PerkVitalityUpload: LitePerkVitality.ReceiveUpload(peer, r); break;
				case PacketKind.PerkVitalitySync: LitePerkVitality.ReceiveSync(r); break;
				case PacketKind.PerkVitalityTrigger: LitePerkVitality.ReceiveTrigger(peer, r); break;
				case PacketKind.PerkSatiety: LitePerkDiet.ReceiveSatiety(peer, r); break;
				case PacketKind.DpsCredit: Damage.ReceiveDpsCredit(peer, r); break;
				case PacketKind.HostProjectileSync: GamePacket(peer, p, r, static (_, reader) => TerrariaProjectileBridge.ReceiveHostSync(reader)); return;
				case PacketKind.HostProjectileTransferAck: {
					HostProjectileTransferAckPacket ack = HostProjectileTransferAckPacket.Read(r);
					Protocol.End(r);
					TerrariaProjectileBridge.AcknowledgeTransferredSuppression(peer.Guard.Sender, ack.OldIdentity, ack.ProjectileType, ack.ExpectedSpawnGeneration);
					break;
				}
				case PacketKind.ClearPlayerBuffs: GamePacket(peer, p, r, static (_, reader) => TerrariaPowderAndInstrumentBridge.ReceiveClearPlayerBuffs(reader)); return;
				case PacketKind.Damage: GamePacket(peer, p, r, static (_, r) => NetworkDamage.Receive(r)); return;
				case PacketKind.DamageAck: GamePacket(peer, p, r, NetworkDamage.Acknowledge); return;
				case PacketKind.Aim:
					peer.Aim = new(Protocol.Finite(r), Protocol.Finite(r)); break;
				case PacketKind.TestCommand: RuntimeTestHooks.Command(r); break;
				case PacketKind.TestReport: RuntimeTestHooks.Report(peer, r); break;
				case PacketKind.Travel:
				case PacketKind.Arrived:
				case PacketKind.CarryIdentity:
				case PacketKind.RunNotice: throw new InvalidDataException("World travel is unavailable in Noita World Lite.");
				case PacketKind.Reject: throw new InvalidDataException(Protocol.Text(r));
				default: throw new InvalidDataException("unexpected packet");
			}
			Protocol.End(r);
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) {
			RejectProtocol(sender, e);
			if (_packetEnd > 0 && _packetEnd <= reader.BaseStream.Length) reader.BaseStream.Position = _packetEnd;
		}
	}

	private static OwnerSpellWorld LocalCastWorld => OwnerCastRuntime.World;

	// tML also dispatches on its TCP reader. Ordered game inputs, visual bindings and their samples
	// mutate Lua, gun state or presentation on the game thread, scoped to the original connection.
	private static void GamePacket(NetworkPeer peer, Packet packet, BinaryReader reader, Action<NetworkPeer, BinaryReader> receive)
	{
		if (Program.IsMainThread) {
			receive(peer, reader);
			Protocol.End(reader);
			return;
		}
		void Apply()
		{
			using var body = Protocol.Reader(packet.Body);
			receive(peer, body);
			Protocol.End(body);
		}
		if (Main.netMode == NetmodeID.Server) QueuePeerAction(peer, Apply);
		else QueueClientAction(peer, Apply);
	}

	internal static void QueuePeerAction(NetworkPeer peer, Action action) => Main.QueueMainThreadAction(() => {
		int sender = peer.Guard.Sender;
		if (peer.Guard.World != Identity || !ReferenceEquals(Peers.GetValueOrDefault(sender), peer)) return;
		try { action(); }
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) {
			RejectProtocol(sender, e);
		}
	});

	internal static void QueueClientAction(NetworkPeer peer, Action action) => Main.QueueMainThreadAction(() => {
		if (peer.Guard.World != Identity || !ReferenceEquals(Client, peer)) return;
		try { action(); }
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or OverflowException) {
			RejectProtocol(peer.Guard.Sender, e);
		}
	});

	private static void RejectProtocol(int sender, Exception error)
	{
		Rejected++; Failure = error.Message;
		NoitaWorldMod.Instance.Logger.Warn($"MP rejected sender {sender}: {error.Message}");
		RuntimeDiagnostics.Observer?.Event("fail", new { error = "protocol: " + error.Message, sender });
		if (Main.netMode == NetmodeID.Server && sender is >= 0 and < 255) {
			if (Peers.Remove(sender, out var ended)) {
				CastMatterDelivery.Disconnected(ended);
				NetworkPerkActions.Disconnected(ended);
				ended.PerkPouchLockedSlots.Clear();
			}
			PotionChestOpening.End(sender);
			NetMessage.SendData(MessageID.Kick, sender, -1, NetworkText.FromKey("Mods.NoitaWorldLite.Multiplayer.ProtocolError"));
		}
		else if (Main.netMode == NetmodeID.MultiplayerClient) Netplay.Disconnect = true;
	}

	private static void ReceiveHello(Packet p, BinaryReader r, int sender)
	{
		if (p.Stream != 0 || p.Sequence != 0 || p.WorldSession != Guid.Empty || p.RunEpoch != 0 || !Main.player[sender].active || Peers.ContainsKey(sender)) throw new InvalidDataException("hello state");
		Renewing.Remove(sender);
		Hello h = Hello.Read(r); Protocol.End(r);
		if (!h.Fingerprint.SequenceEqual(Fingerprint())) throw new InvalidDataException("Noita content mismatch");
		EnsureIdentity(); _stream = Protocol.Next(_stream); _actor = Protocol.Next(_actor);
		var peer = new NetworkPeer { Guard = new(sender, _stream, _actor, Identity), Nonce = h.Nonce,
			ViewWidth = h.ViewWidth, ViewHeight = h.ViewHeight, Aim = Main.player[sender].Center + Vector2.UnitX * 100, SpellMoveSeen = h.SpellMoveNumber };
		Peers[sender] = peer;
		NetworkWands.BeginPeer(Main.player[sender]);
		NoitaWorldMod.Instance.Logger.Info($"MP handshake: player={sender}, stream={_stream}, viewport={h.ViewWidth}x{h.ViewHeight}");
		uint worldSeed = unchecked((uint)(Main.ActiveWorldFileData?.Seed ?? 0));
		Send(peer, PacketKind.Welcome, new Welcome(h.Nonce, Identity, _actor, Main.maxTilesX, Main.maxTilesY, worldSeed, Fingerprint()).Write);
		Send(peer, PacketKind.BiomeAtmosphere, NoitaBiomeModifiers.AuthorityProfile.Write);
		WorldReplication.SendBiomes(peer); NetworkWands.SendStats(peer);
		Volatile.Write(ref peer.FungalWelcomeSent, true);
	}

	private static void ReceiveWelcome(Packet p, BinaryReader r)
	{
		if (!_helloSent || Client != null || p.Stream == 0 || p.Sequence != 1) throw new InvalidDataException("welcome state");
		Welcome w = Welcome.Read(r, _nonce, Fingerprint(), Main.maxTilesX, Main.maxTilesY); Protocol.End(r);
		if (p.WorldSession != w.World.Session || p.RunEpoch != w.World.Key.RunEpoch) throw new InvalidDataException("welcome world");
		Identity = w.World;
		Client = new NetworkPeer { Guard = new(256, p.Stream, w.ActorSession, w.World), FlightPlayback = new() };
		Client.Guard.Accept(p, 256, Identity);
		Replica = new ReplicaWorld(w.Width, w.Height);
		NetworkPolymorph.Upload();
		NetworkSpellMoves.SyncCursor(Main.LocalPlayer);
		var peer = Client;
		QueueClientAction(peer, () => {
			NetworkSpellMoves.SeedSyncBaseline(Main.LocalPlayer);
			if (MatterSystem.BaseRules != null)
				Volatile.Write(ref peer.FungalRules, MatterSystem.SelectWorldRecipes(w.WorldSeed));
			SendClockProbe(peer);
		});
	}

	private static void SendClockProbe(NetworkPeer peer)
	{
		long sent = Environment.TickCount64;
		peer.LastProbeSent = sent;
		Send(peer, PacketKind.Probe, w => w.Write(sent));
	}

	internal static void ProbeAtWandUpdate(NetworkPeer peer)
	{
		if (Volatile.Read(ref peer.PendingProbe) == null || Interlocked.Exchange(ref peer.PendingProbe, null) is not { } probe) return;
		// A probe and a held input travel in the same direction and are dated at the same host phase.
		long host = (long)Main.GameUpdateCount;
		long completed = MatterSystem.LastStepHostUpdate;
		var matter = MatterSystem.World;
		long grid = completed >= 0 && host - completed is 0 or 1 ? matter?.Frame ?? -1 : -1;
		ulong ticket = peer.CastClock.Issue(host);
		long midpoint = probe.Received + (Environment.TickCount64 - probe.Received) / 2;
		// Current held-wand probes already supply the phase. Send a worker snapshot at most
		// once each 60 authoritative updates, independent of a gun/deck checkpoint.
		bool sendWorkers = grid >= 0 && (peer.WorkerClockSentAt < 0 || grid - peer.WorkerClockSentAt >= 60);
		Send(peer, PacketKind.ProbeReply, w => {
			w.Write(probe.Sent); w.Write(midpoint); w.Write(host); w.Write(grid); w.Write(ticket);
			w.Write(sendWorkers);
			if (sendWorkers) matter.WriteClock(w, Protocol.MaxPacket);
		});
		if (sendWorkers) peer.WorkerClockSentAt = grid;
		if (Runtime.TWorld.Instance?.ProjectileSlots is { } slots && slots.ReuseRevision != peer.ProjectileOrderSent) {
			WriteProjectileOrder(peer, host, slots);
			peer.ProjectileOrderSent = slots.ReuseRevision;
		}
	}

	private static void WriteProjectileOrder(NetworkPeer peer, long host, ComponentSlots slots)
	{
		uint through = NetworkOwnerCasts.LastResolved(peer);
		var order = slots.Forecast();
		Send(peer, PacketKind.ProjectileOrder, w => {
			w.Write(host); w.Write(through);
			ComponentSlots.ReuseOrder.Write(w, order);
		});
	}

	internal static void ReadProjectileOrder(NetworkPeer peer, BinaryReader reader)
	{
		long host = reader.ReadInt64();
		uint through = reader.ReadUInt32();
		var order = ComponentSlots.ReuseOrder.Read(reader);
		Protocol.End(reader);
		if (host < 0) throw new InvalidDataException("projectile reuse order tick");
		if (peer.ObservedProjectileOrder is not { } prior || host > prior.Frame)
			Volatile.Write(ref peer.ObservedProjectileOrder, new(host, through, order));
	}

	internal static void ReadCastProbeReply(NetworkPeer peer, BinaryReader reader)
	{
		var sample = WorldReplication.Clock(reader);
		long stamp = reader.ReadInt64(), grid = reader.ReadInt64();
		ulong ticket = reader.ReadUInt64();
		var workers = reader.ReadBoolean() ? CellWorld.ReadWorkerClock(reader) : null;
		if (stamp < 0 || grid < -1 || ticket == 0 || workers != null && workers.Frame != grid)
			throw new InvalidDataException("cast probe tick");
		lock (peer.CastArrival) {
			long previous = peer.CastArrival.Frame;
			peer.CastArrival.Observe(sample.Sent, sample.Server, stamp, grid, ticket);
			if (workers != null && peer.CastArrival.Frame > previous &&
				(peer.ObservedWorkerClock == null || workers.Frame > peer.ObservedWorkerClock.Frame))
				Volatile.Write(ref peer.ObservedWorkerClock, workers);
		}
	}

	internal static void SendPortalFlash(int owner, Vector2 destination)
	{
		if (Peers.GetValueOrDefault(owner) is { Guard.Ready: true } peer)
			Send(peer, PacketKind.PortalFlash, w => { w.Write(destination.X); w.Write(destination.Y); });
	}

	private static void ReceivePortalFlash(NetworkPeer peer, BinaryReader r)
	{
		Vector2 destination = new(Protocol.Finite(r), Protocol.Finite(r));
		Protocol.End(r);
		if (destination.X < 0f || destination.X >= Main.maxTilesX * 16 || destination.Y < 0f || destination.Y >= Main.maxTilesY * 16)
			throw new InvalidDataException("portal flash destination");
		if (peer.Guard.Ready)
			Volatile.Write(ref peer.PortalFlash, new PortalFlashReceipt(destination, Environment.TickCount64 + 1000));
	}

	internal static bool ConsumePortalFlash(Vector2 destination, int style, int extraInfo)
	{
		if (!_receivingOwnerTeleport || Client is not { Guard.Ready: true } peer)
			return false;
		PortalFlashReceipt receipt = Interlocked.Exchange(ref peer.PortalFlash, null);
		return receipt != null && Environment.TickCount64 <= receipt.ExpiresAt
			&& style == TeleportationStyleID.Portal && extraInfo == 0 && receipt.Destination == destination;
	}

	public static void Send(NetworkPeer peer, PacketKind kind, Action<BinaryWriter> body) =>
		SendPacket(peer, kind, body, reserveBytes: 0);

	internal static bool SendPacket(NetworkPeer peer, PacketKind kind, Action<BinaryWriter> body, int reserveBytes)
	{
		bool server = Main.netMode == NetmodeID.Server;
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		byte[] data = Protocol.Encode(kind, peer.Guard.Stream, server ? 0 : peer.Sent = Protocol.Next(peer.Sent), body, peer.Guard.World);
		if (!server) { SendRaw(data, -1); return true; }
		var packet = Prepare(data);
		ReplicationTraffic.LastEncodeMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
		if (reserveBytes > 0) {
			long now = Environment.TickCount64;
			if (packet.BaseStream.Position > Math.Min(peer.Budget.Available(now), ReplicationTraffic.Server.Available(now)) - reserveBytes)
				return false;
		}
		ReplicationTraffic.Queue(peer, kind, packet);
		return true;
	}
	private static ModPacket Prepare(byte[] data)
	{
		var packet = NoitaWorldMod.Instance.GetPacket(data.Length + 5); packet.Write(data);
		EnvelopeBytes = checked((int)packet.BaseStream.Position) - data.Length;
		return packet;
	}
	private static void SendRaw(byte[] data, int to)
	{
		var packet = Prepare(data);
		int length = checked((int)packet.BaseStream.Position);
		packet.Send(to); WireBytes += length;
	}
	public override void PreUpdateWorld()
	{
		if (Main.netMode != NetmodeID.Server || Peers.Count == 0)
			return;
		foreach (NetworkPeer peer in Peers.Values)
			if (peer is { Guard.Ready: true } && Main.player[peer.Guard.Sender].active)
				Damage.FlushDps(peer);
	}

	public override void PostUpdateEverything()
	{
		if (Main.netMode == NetmodeID.MultiplayerClient) {
			Authority.AssertClient();
			if (!_helloSent && !Main.gameMenu && Main.LocalPlayer.active) {
				_helloSent = true;
				if (_refreshInventory) NetworkSpellMoves.SyncBackpack(Main.LocalPlayer);
				SendRaw(Protocol.Encode(PacketKind.Hello, 0, 0, new Hello(_nonce, Fingerprint(),
					(ushort)ClientTerrainView.ViewWidth, (ushort)ClientTerrainView.ViewHeight, Main.LocalPlayer.GetModPlayer<CharacterFormat>().SpellMoveNumber).Write), -1);
			}
			if (Client != null && !Main.gameMenu && (Client.ViewWidth != ClientTerrainView.ViewWidth || Client.ViewHeight != ClientTerrainView.ViewHeight)) {
				Client.ViewWidth = ClientTerrainView.ViewWidth; Client.ViewHeight = ClientTerrainView.ViewHeight;
				Send(Client, PacketKind.Viewport, w => { w.Write((ushort)Client.ViewWidth); w.Write((ushort)Client.ViewHeight); });
			}
			if (Ready && !Main.gameMenu && Main.GameUpdateCount % 3 == 0) {
				Vector2 aim = Runtime.PlayerAim.Of(Main.LocalPlayer);
				Send(Client, PacketKind.Aim, w => { w.Write(aim.X); w.Write(aim.Y); });
			}
			if (Client != null && Environment.TickCount64 - Client.LastProbeSent >= CastArrivalClock.ProbeIntervalMs)
				SendClockProbe(Client);
			NetworkWands.SyncWandSlots(Main.LocalPlayer);
			NetworkSpellMoves.Update();
			NetworkPerkActions.Update();
			if (Ready) Main.LocalPlayer.GetModPlayer<GroundWandRole>().Retry(Client);
			if (Client is { } motionPeer && Ready) CooperativeMovement.SendLocal(motionPeer, Main.LocalPlayer);
			CastMovementReplica.ApplyPending();
			return;
		}
		if (Main.netMode != NetmodeID.Server) return;
		World.GroundWandClaims.Tick();
		ReplicationTraffic.FlushClosing();
		CastOwnerGround.DrainServer();
		TileBreakSounds.Flush();
		CooperativeMovement.PruneGround();
		Renewing.RemoveWhere(id => !Netplay.Clients[id].IsConnected());
		PotionChestOpening.Prune();
		uint groundRevision = GroundClears.BeginFrame();
		WorldReplication.Update();
		var peers = Peers.Values.ToArray();
		CastViewports.Collect(peers);
		CastMovementReplica.Capture(peers);
		NativeLoopReplica.Collect(Main.GameUpdateCount);
		var wandFlashes = WandShotFlashReplica.Collect(peers);
		Runtime.OwnerCastReconciliation.FlushServer();
		foreach (NetworkPeer peer in peers) peer.MinaAppearance.Capture(peer);
		LateSpriteReplica.Collect(); CosmeticReplica.Collect(); ElectricReplica.Collect(); EntityReplica.CollectSpriteFlashes();
		// Earlier peers can take time to prepare a large view; assess every peer's deadline at the same instant.
		long projectionCheckAt = Environment.TickCount64;
		int first = peers.Length == 0 ? 0 : (int)(Main.GameUpdateCount % (uint)peers.Length);
		for (int n = 0; n < peers.Length; n++) {
			var peer = peers[(first + n) % peers.Length];
			int id = peer.Guard.Sender;
			if (!Main.player[id].active) {
				Peers.Remove(id);
				Damage.ClearDps(id);
				CastMatterDelivery.Disconnected(peer);
				NetworkPerkActions.Disconnected(peer);
				PotionChestOpening.End(id);
				continue;
			}
			ReplicationTraffic.FlushWire(peer);
			if (!Volatile.Read(ref peer.FungalWelcomeSent)) continue;
			CastViewports.Send(peer);
			bool scriptFactsSent = CastScriptDelivery.Flush(peer);
			CastPredictionBridge.FlushBirths(peer);
			bool materialsReady = NetworkFungalProfiles.Publish(peer);
			NativeLoopReplica.Send(peer, Main.GameUpdateCount, materialsReady);
			RuntimeTestHooks.Fixture?.BeforePublish(peer);
			bool holdWorld = RuntimeTestHooks.HoldWorldProjection?.Invoke(peer) == true;
			if (!holdWorld) GroundClears.Publish(peer, groundRevision);
			// Live flight frames expire on the display clock. Publish them from acknowledged pages
			// before the bulk projection can use this update's remaining traffic budget.
			if (peer.Guard.Ready && (materialsReady || NetworkFungalProfiles.SentLiveCutover(peer)) && !ProjectionStale(peer, projectionCheckAt))
				MatterFlightReplica.Send(peer, fungalPriority: !materialsReady);
			if (!materialsReady) continue;
			NetworkFungalProfiles.SendCue(peer);
			WandShotFlashReplica.Send(peer, wandFlashes);
			if (peer.Guard.Ready) peer.MinaAppearance.Send(peer, peers);
			if (!holdWorld && RuntimeTestHooks.HoldBulkWorldProjection?.Invoke(peer) != true) {
				WorldReplication.Publish(peer);
				WorldReplication.PublishWorkerCursors(peer);
			}
			CastMovementReplica.Send(peer);
			if (ProjectionStale(peer, projectionCheckAt)) continue;
			if (peer.Guard.Ready && Main.GameUpdateCount % 15 == 0) NetworkWands.SendHeld(peer);
			if (peer.Guard.Ready) CastActorSamples.Send(peer);
			if (peer.Guard.Ready && Main.GameUpdateCount % 2 == 0) EntityReplica.Send(peer);
			if (peer.Guard.Ready) {
				LateSpriteReplica.SendHits(peer); EntityReplica.SendSpriteFlashes(peer); CosmeticReplica.Send(peer);
				ElectricReplica.Send(peer); EntityReplica.SendSpriteStains(peer); LateSpriteReplica.Send(peer);
				Damage.FlushDps(peer);
			}
			NetworkStory.Update(peer);
			NetworkFungalProfiles.SendIcon(peer);
			if (peer.Guard.Ready) {
				bool matterReceiptsSent = CastMatterDelivery.Flush(peer);
				if (matterReceiptsSent && MatterFlightReplica.PublishEnds(peer) && scriptFactsSent && CastIslandReplica.Published(peer) && CastActorSamples.HitsPublished(peer)) CastPredictionBridge.FlushFeedback(peer);
			}
		}
		GroundClears.EndFrame();
		for (int slot = 0; slot < Main.maxPlayers; slot++)
			if (!Peers.ContainsKey(slot))
				Damage.ClearDps(slot);
	}

	internal static bool ProjectionStale(NetworkPeer peer, long now) => peer.Projection.AwaitingAck && !peer.Projection.AwaitingTransport &&
		now - peer.Projection.PublishedAt > 1000;
}
